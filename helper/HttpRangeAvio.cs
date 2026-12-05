using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Threading;

namespace VetroAudioBridge
{
    internal sealed unsafe class HttpRangeAvio : IDisposable
    {
        private const int AvioBufSize = 262144; // 256 KB for high-bitrate 4K UHD Remux streaming
        private const int BlockSize = 262144; // 256 KB
        private const int MaxCachedBlocks = 16; // 4 MB cache
        private const int RingCapacity = 20 * 1024 * 1024; // 20 MB async read-ahead circular buffer (~1.7-2.0s of 90-100 Mbps 4K Remux; freed on Dispose)
        private const int RingChunkSize = 262144; // 256 KB pacing quantum & read buffer
        private const int RingBatchLowWaterBytes = 512 * 1024; // Flush 16 KB immediately while ring < 512 KB for fast startup
        private const int RingBatchHighBytes = 65536; // Batch 64 KB per lock/pulse once ring is healthy
        private const int RingPacingThreshold = 12 * 1024 * 1024; // 12 MB full-speed pre-roll/recovery, then rate-capped refill
        private const int RingPacingTargetMs = 12; // ~21 MB/s (~170 Mbps) non-additive cap above 12 MB so wlan0 yields to AVPlay when fast without starving 4K peaks
        private const int RingPrewarmFullSpeedBytes = 1 * 1024 * 1024; // First 1 MB of paused pre-warm at full speed
        private const int RingPrewarmTargetMs = 32; // ~64 Mbps gentle cap for 1..4 MB paused pre-warm while AVPlay prepares
        private const int StreamingReadStallMs = 4000; // Reconnect streaming Range socket if zero bytes arrive for 4 s
        private const int AverrorEio = -5;

        private readonly string _url;
        private readonly string _originalHost;
        private string _effectiveUrl;
        private bool _redirectedCrossHost;
        private readonly int _requestTimeoutMs;
        private readonly Dictionary<string, string>? _headers;
        private readonly HttpClient _http;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _cacheLock = new object();
        private readonly Dictionary<long, byte[]> _blocks = new Dictionary<long, byte[]>();
        private readonly LinkedList<long> _lru = new LinkedList<long>();

        private readonly NativeInterop.AvioReadPacketDel _readDel;
        private readonly NativeInterop.AvioSeekDel _seekDel;
        private GCHandle _selfHandle;

        private IntPtr _avioCtx;
        private long _totalLength = -1;
        private bool _supportsRanges;
        private volatile bool _streamingEnabled;
        private volatile bool _readAheadPaused;
        private volatile bool _readAheadGentlePacing = true;
        private int _pausedPrefillBytes;
        private long _pos;
        private bool _disposed;

        // Persistent open-ended Range stream + 20 MB async read-ahead ring buffer
        private readonly object _ringLock = new object();
        private byte[]? _ringBuf;
        private long _ringStartPos;
        private int _ringRead;
        private int _ringWrite;
        private int _ringCount;
        private bool _ringEof;
        private bool _ringError;
        private int _ringGen;
        private CancellationTokenSource? _ringCts;
        private Thread? _ringThread;

        // Sequential fallback if upstream returns 200 without Range support
        private Stream? _seqStream;
        private HttpResponseMessage? _seqResp;
        private long _seqPos;

        public IntPtr AvioContext => _avioCtx;
        public long TotalLength => _totalLength;
        public string EffectiveUrl => _effectiveUrl;
        public long BytesRead => Interlocked.Read(ref _bytesRead);
        public long RequestCount => Interlocked.Read(ref _requestCount);
        public int BufferedBytes { get { lock (_ringLock) { return _ringCount; } } }
        public bool IsRingEof { get { lock (_ringLock) { return _ringEof; } } }

        private long _bytesRead;
        private long _requestCount;
        private volatile int _lastHttpStatus;
        private volatile string? _lastNetworkError;
        private int _stallReconnectCount;
        private int _errorReconnectCount;
        private int _minRingBytesObserved = int.MaxValue;
        private long _throughputWindowStartMs = Environment.TickCount64;
        private long _throughputWindowBytes;
        private double _recentThroughputMbps;

        public object GetDebugInfo()
        {
            int curBufKB;
            int minBufKB;
            bool ringEof;
            lock (_ringLock)
            {
                curBufKB = _ringCount / 1024;
                minBufKB = _minRingBytesObserved == int.MaxValue ? curBufKB : (_minRingBytesObserved / 1024);
                ringEof = _ringEof;
            }
            return new
            {
                urlFingerprint = DebugLog.RedactUrlFingerprint(_url),
                supportsRanges = _supportsRanges,
                totalLength = _totalLength,
                bytesRead = BytesRead,
                requestCount = RequestCount,
                bufferedKB = curBufKB,
                minRingKB = minBufKB,
                isRingEof = ringEof,
                redirectedCrossHost = _redirectedCrossHost,
                lastHttpStatus = _lastHttpStatus,
                stallReconnectCount = _stallReconnectCount,
                errorReconnectCount = _errorReconnectCount,
                recentThroughputMbps = Math.Round(_recentThroughputMbps, 2),
                lastNetworkError = _lastNetworkError
            };
        }

        public void EnableStreaming()
        {
            SetStreaming(true);
        }

        public void SetStreaming(bool enabled)
        {
            _streamingEnabled = enabled;
            if (!enabled)
            {
                CloseRangeStream();
            }
        }

        public void SetReadAheadPaused(bool paused, int prefillBytes = 0, bool gentlePacing = true)
        {
            lock (_ringLock)
            {
                _readAheadPaused = paused;
                _pausedPrefillBytes = paused ? Math.Clamp(prefillBytes, 0, RingCapacity - RingChunkSize) : 0;
                _readAheadGentlePacing = paused ? gentlePacing : true;
                Monitor.PulseAll(_ringLock);
            }
        }

        public void PrewarmStreaming()
        {
            if (!_streamingEnabled || !_supportsRanges || _disposed || _cts.IsCancellationRequested) return;
            if (_totalLength >= 0 && _pos >= _totalLength) return;
            bool needStart = false;
            lock (_ringLock)
            {
                if (_ringThread == null && _ringCount == 0 && !_ringEof)
                {
                    needStart = true;
                }
            }
            if (needStart)
            {
                StartRingReaderAt(_pos);
            }
        }

        public HttpRangeAvio(string url, Dictionary<string, string>? headers, int timeoutMs = 15000)
        {
            _url = url;
            _effectiveUrl = url;
            _originalHost = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Host : "";
            _requestTimeoutMs = Math.Clamp(timeoutMs, 3000, 60000);
            _headers = headers;

            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 8,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 2000, 30000)),
                AutomaticDecompression = DecompressionMethods.None
            };
            _http = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };

            _readDel = ReadPacketCallback;
            _seekDel = SeekCallback;
            _selfHandle = GCHandle.Alloc(this);

            ProbeInitialRange();

            IntPtr buf = NativeInterop.av_malloc_58!((UIntPtr)AvioBufSize);
            if (buf == IntPtr.Zero) throw new OutOfMemoryException("av_malloc failed for AVIO buffer");

            IntPtr readPtr = Marshal.GetFunctionPointerForDelegate(_readDel);
            IntPtr seekPtr = Marshal.GetFunctionPointerForDelegate(_seekDel);
            _avioCtx = NativeInterop.avio_alloc_context!(buf, AvioBufSize, 0, GCHandle.ToIntPtr(_selfHandle), readPtr, IntPtr.Zero, seekPtr);
            if (_avioCtx == IntPtr.Zero)
            {
                NativeInterop.av_free_58!(buf);
                throw new InvalidOperationException("avio_alloc_context failed");
            }
        }

        private void ApplyHeaders(HttpRequestMessage req, bool crossHost)
        {
            if (_headers == null) return;
            foreach (var kv in _headers)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                string k = kv.Key.Trim();
                if (k.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (crossHost && (k.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                    k.Equals("Cookie", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                req.Headers.TryAddWithoutValidation(k, kv.Value);
            }
        }

        private void UpdateEffectiveUrl(HttpResponseMessage resp)
        {
            Uri? finalUri = resp.RequestMessage?.RequestUri;
            if (finalUri == null) return;
            string abs = finalUri.AbsoluteUri;
            if (!string.IsNullOrEmpty(abs) && !string.Equals(abs, _effectiveUrl, StringComparison.Ordinal))
            {
                _effectiveUrl = abs;
                _redirectedCrossHost = !string.Equals(finalUri.Host, _originalHost, StringComparison.OrdinalIgnoreCase);
            }
        }

        private HttpResponseMessage SendWithRedirectFallback(
            Func<string, bool, HttpRequestMessage> buildReq,
            HttpCompletionOption completion,
            CancellationToken ct)
        {
            using var req = buildReq(_effectiveUrl, _redirectedCrossHost);
            Interlocked.Increment(ref _requestCount);
            var resp = _http.Send(req, completion, ct);
            if (!string.Equals(_effectiveUrl, _url, StringComparison.Ordinal) &&
                (resp.StatusCode == HttpStatusCode.Unauthorized ||
                 resp.StatusCode == HttpStatusCode.Forbidden ||
                 resp.StatusCode == HttpStatusCode.NotFound ||
                 resp.StatusCode == HttpStatusCode.Gone))
            {
                resp.Dispose();
                _effectiveUrl = _url;
                _redirectedCrossHost = false;
                using var retryReq = buildReq(_url, false);
                Interlocked.Increment(ref _requestCount);
                resp = _http.Send(retryReq, completion, ct);
            }
            if (resp.IsSuccessStatusCode || resp.StatusCode == HttpStatusCode.PartialContent)
            {
                UpdateEffectiveUrl(resp);
            }
            _lastHttpStatus = (int)resp.StatusCode;
            return resp;
        }

        private void ProbeInitialRange()
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            reqCts.CancelAfter(_requestTimeoutMs);
            using var resp = SendWithRedirectFallback((u, crossHost) =>
            {
                var r = new HttpRequestMessage(HttpMethod.Get, u);
                ApplyHeaders(r, crossHost);
                r.Headers.Range = new RangeHeaderValue(0, BlockSize - 1);
                return r;
            }, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);

            if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
            {
                throw new HttpRequestException("HTTP status " + (int)resp.StatusCode + " opening " + _url);
            }

            if (resp.StatusCode == HttpStatusCode.PartialContent)
            {
                _supportsRanges = true;
                if (resp.Content.Headers.ContentRange?.Length is long len && len > 0)
                {
                    _totalLength = len;
                }
                byte[] data = resp.Content.ReadAsByteArrayAsync(reqCts.Token).GetAwaiter().GetResult();
                if (data.Length > 0)
                {
                    PutBlock(0, data);
                }
            }
            else
            {
                // Server returned 200 OK; check Content-Length & Accept-Ranges
                _supportsRanges = string.Equals(
                    resp.Headers.AcceptRanges?.ToString(), "bytes", StringComparison.OrdinalIgnoreCase);
                if (resp.Content.Headers.ContentLength is long cl && cl > 0)
                {
                    _totalLength = cl;
                }
                using var s = resp.Content.ReadAsStream(reqCts.Token);
                byte[] first = ReadExactUpTo(s, BlockSize, reqCts.Token);
                if (first.Length > 0) PutBlock(0, first);
            }
        }

        private static byte[] ReadExactUpTo(Stream s, int maxBytes, CancellationToken ct)
        {
            byte[] tmp = new byte[maxBytes];
            int total = 0;
            while (total < maxBytes)
            {
                int n = s.ReadAsync(tmp, total, maxBytes - total, ct).GetAwaiter().GetResult();
                if (n <= 0) break;
                total += n;
            }
            if (total == maxBytes) return tmp;
            byte[] exact = new byte[total];
            Buffer.BlockCopy(tmp, 0, exact, 0, total);
            return exact;
        }

        private void PutBlock(long blockIndex, byte[] data)
        {
            lock (_cacheLock)
            {
                if (_blocks.ContainsKey(blockIndex))
                {
                    _blocks[blockIndex] = data;
                    _lru.Remove(blockIndex);
                    _lru.AddFirst(blockIndex);
                    return;
                }
                while (_blocks.Count >= MaxCachedBlocks && _lru.Last != null)
                {
                    long evict = _lru.Last.Value;
                    _lru.RemoveLast();
                    _blocks.Remove(evict);
                }
                _blocks[blockIndex] = data;
                _lru.AddFirst(blockIndex);
            }
        }

        private byte[]? GetCachedBlock(long blockIndex)
        {
            lock (_cacheLock)
            {
                if (_blocks.TryGetValue(blockIndex, out byte[]? data))
                {
                    _lru.Remove(blockIndex);
                    _lru.AddFirst(blockIndex);
                    return data;
                }
                return null;
            }
        }

        private byte[]? FetchBlock(long blockIndex)
        {
            byte[]? cached = GetCachedBlock(blockIndex);
            if (cached != null) return cached;

            long start = blockIndex * BlockSize;
            if (_totalLength >= 0 && start >= _totalLength)
            {
                return Array.Empty<byte>();
            }
            long end = _totalLength > 0 ? Math.Min(_totalLength - 1, start + BlockSize - 1) : (start + BlockSize - 1);

            if (_supportsRanges)
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                reqCts.CancelAfter(_requestTimeoutMs);
                using var resp = SendWithRedirectFallback((u, crossHost) =>
                {
                    var r = new HttpRequestMessage(HttpMethod.Get, u);
                    ApplyHeaders(r, crossHost);
                    r.Headers.Range = new RangeHeaderValue(start, end);
                    return r;
                }, HttpCompletionOption.ResponseContentRead, reqCts.Token);

                if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    return Array.Empty<byte>();
                }
                if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
                {
                    throw new HttpRequestException("HTTP range failed: " + (int)resp.StatusCode);
                }
                if (_totalLength < 0 && resp.Content.Headers.ContentRange?.Length is long len && len > 0)
                {
                    _totalLength = len;
                }
                byte[] data = resp.Content.ReadAsByteArrayAsync(reqCts.Token).GetAwaiter().GetResult();
                PutBlock(blockIndex, data);
                return data;
            }

            // Non-range sequential fallback
            EnsureSequentialStreamAt(start);
            if (_seqStream == null) return null;
            using var seqCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            seqCts.CancelAfter(_requestTimeoutMs);
            byte[] chunk = ReadExactUpTo(_seqStream, BlockSize, seqCts.Token);
            _seqPos += chunk.Length;
            if (chunk.Length > 0) PutBlock(blockIndex, chunk);
            return chunk;
        }

        private void EnsureSequentialStreamAt(long offset)
        {
            if (_seqStream != null && _seqPos == offset) return;
            CloseSeq();
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            reqCts.CancelAfter(_requestTimeoutMs);
            var resp = SendWithRedirectFallback((u, crossHost) =>
            {
                var r = new HttpRequestMessage(HttpMethod.Get, u);
                ApplyHeaders(r, crossHost);
                return r;
            }, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                resp.Dispose();
                throw new HttpRequestException("HTTP GET failed: " + (int)resp.StatusCode);
            }
            var s = resp.Content.ReadAsStream(reqCts.Token);
            long skip = offset;
            byte[] discard = new byte[32768];
            while (skip > 0)
            {
                int n = s.ReadAsync(discard, 0, (int)Math.Min(discard.Length, skip), _cts.Token).GetAwaiter().GetResult();
                if (n <= 0) break;
                skip -= n;
            }
            _seqResp = resp;
            _seqStream = s;
            _seqPos = offset - skip;
        }

        private void CloseSeq()
        {
            try { _seqStream?.Dispose(); } catch { }
            try { _seqResp?.Dispose(); } catch { }
            _seqStream = null;
            _seqResp = null;
            _seqPos = 0;
        }

        private void CloseRangeStream()
        {
            CancellationTokenSource? oldCts;
            Thread? oldThread;
            lock (_ringLock)
            {
                _ringGen++;
                oldCts = _ringCts;
                oldThread = _ringThread;
                _ringCts = null;
                _ringThread = null;
                _ringRead = 0;
                _ringWrite = 0;
                _ringCount = 0;
                _ringEof = false;
                _ringError = false;
                Monitor.PulseAll(_ringLock);
            }
            try { oldCts?.Cancel(); } catch { }
            bool exited = true;
            if (oldThread != null && oldThread != Thread.CurrentThread && oldThread.IsAlive)
            {
                try { exited = oldThread.Join(500); } catch { exited = false; }
            }
            if (exited)
            {
                try { oldCts?.Dispose(); } catch { }
            }
        }

        private void StartRingReaderAt(long offset)
        {
            CloseRangeStream();
            lock (_ringLock)
            {
                if (_disposed || _cts.IsCancellationRequested) return;
                _ringBuf ??= new byte[RingCapacity];
                int gen = ++_ringGen;
                _ringStartPos = offset;
                _ringRead = 0;
                _ringWrite = 0;
                _ringCount = 0;
                _ringEof = false;
                _ringError = false;
                var ringCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                _ringCts = ringCts;
                var thread = new Thread(() => RingReaderLoop(gen, offset, ringCts.Token))
                {
                    IsBackground = true,
                    Name = "vab-http-ra"
                };
                _ringThread = thread;
                thread.Start();
            }
        }

        private void RingReaderLoop(int gen, long startOffset, CancellationToken ct)
        {
            long streamPos = startOffset;
            byte[] ioTmp = new byte[RingChunkSize];
            HttpResponseMessage? resp = null;
            Stream? stream = null;
            CancellationTokenRegistration cancelReg = default;
            Timer? stallTimer = null;
            long lastIoTickMs = Environment.TickCount64;
            int inRead = 0;
            int consecutiveErrors = 0;
            int bytesSincePace = 0;
            long paceWindowStartMs = Environment.TickCount64;

            void CloseCurrentStream()
            {
                Volatile.Write(ref inRead, 0);
                try { stallTimer?.Dispose(); } catch { }
                stallTimer = null;
                try { cancelReg.Dispose(); } catch { }
                cancelReg = default;
                try { stream?.Dispose(); } catch { }
                try { resp?.Dispose(); } catch { }
                stream = null;
                resp = null;
            }

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    lock (_ringLock)
                    {
                        if (_ringGen != gen || _disposed) return;
                    }

                    try
                    {
                        if (stream == null)
                        {
                            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            reqCts.CancelAfter(_requestTimeoutMs);
                            resp = SendWithRedirectFallback((u, crossHost) =>
                            {
                                var r = new HttpRequestMessage(HttpMethod.Get, u);
                                ApplyHeaders(r, crossHost);
                                r.Headers.Range = new RangeHeaderValue(streamPos, null);
                                return r;
                            }, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);

                            if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                            {
                                CloseCurrentStream();
                                lock (_ringLock)
                                {
                                    if (_ringGen == gen) _ringEof = true;
                                    Monitor.PulseAll(_ringLock);
                                }
                                return;
                            }
                            if (resp.StatusCode == HttpStatusCode.PartialContent)
                            {
                                if (_totalLength < 0 && resp.Content.Headers.ContentRange?.Length is long len && len > 0)
                                {
                                    _totalLength = len;
                                }
                                stream = resp.Content.ReadAsStream(reqCts.Token);
                            }
                            else if (resp.IsSuccessStatusCode && streamPos == 0)
                            {
                                if (_totalLength < 0 && resp.Content.Headers.ContentLength is long cl && cl > 0)
                                {
                                    _totalLength = cl;
                                }
                                stream = resp.Content.ReadAsStream(reqCts.Token);
                            }
                            else
                            {
                                bool isSuccess = resp.IsSuccessStatusCode;
                                int statusCode = (int)resp.StatusCode;
                                CloseCurrentStream();
                                if (isSuccess && streamPos > 0)
                                {
                                    _supportsRanges = false;
                                    lock (_ringLock)
                                    {
                                        if (_ringGen == gen) _ringError = true;
                                        Monitor.PulseAll(_ringLock);
                                    }
                                    return;
                                }
                                throw new HttpRequestException("HTTP streaming range failed: " + statusCode);
                            }

                            var localStream = stream;
                            var localResp = resp;
                            Volatile.Write(ref lastIoTickMs, Environment.TickCount64);
                            cancelReg = ct.Register(() =>
                            {
                                try { localStream.Dispose(); } catch { }
                                try { localResp.Dispose(); } catch { }
                            });
                            int stallLimitMs = Math.Min(_requestTimeoutMs, StreamingReadStallMs);
                            stallTimer = new Timer(_ =>
                            {
                                if (Volatile.Read(ref inRead) == 1 &&
                                    (Environment.TickCount64 - Volatile.Read(ref lastIoTickMs)) > stallLimitMs)
                                {
                                    Interlocked.Increment(ref _stallReconnectCount);
                                    _lastNetworkError = "Streaming read stall >" + stallLimitMs + "ms";
                                    DebugLog.RecordEvent("http", "stall_reconnect", new { pos = streamPos, stallLimitMs });
                                    try { localStream.Dispose(); } catch { }
                                    try { localResp.Dispose(); } catch { }
                                }
                            }, null, 1000, 1000);
                            paceWindowStartMs = Environment.TickCount64;
                            bytesSincePace = 0;
                        }

                        int want;
                        bool lowWater;
                        lock (_ringLock)
                        {
                            while (((_readAheadPaused && _ringCount >= _pausedPrefillBytes) || RingCapacity - _ringCount < RingChunkSize) && !ct.IsCancellationRequested && _ringGen == gen && !_disposed)
                            {
                                Monitor.Wait(_ringLock, 50);
                            }
                            if (ct.IsCancellationRequested || _ringGen != gen || _disposed) return;
                            int freeSpace = RingCapacity - _ringCount;
                            if (_readAheadPaused && _pausedPrefillBytes > _ringCount)
                            {
                                freeSpace = Math.Min(freeSpace, _pausedPrefillBytes - _ringCount);
                            }
                            want = Math.Min(RingChunkSize, freeSpace);
                            lowWater = _ringCount < RingBatchLowWaterBytes;
                        }
                        if (want <= 0) continue;

                        // Synchronous stream.Read avoids per-16KB ThreadPool hops & TimerQueue CancelAfter locks.
                        // Batch up to 64 KB when ring is healthy (16 KB when low-water) to reduce lock/pulse churn.
                        int batchTarget = lowWater ? Math.Min(want, 16384) : Math.Min(want, RingBatchHighBytes);
                        int filled = 0;
                        bool hitStreamEnd = false;
                        while (filled < batchTarget && !ct.IsCancellationRequested)
                        {
                            Volatile.Write(ref lastIoTickMs, Environment.TickCount64);
                            Volatile.Write(ref inRead, 1);
                            int n = stream.Read(ioTmp, filled, want - filled);
                            Volatile.Write(ref inRead, 0);
                            if (n <= 0)
                            {
                                hitStreamEnd = true;
                                break;
                            }
                            filled += n;
                            if (lowWater) break;
                        }

                        if (filled > 0)
                        {
                            consecutiveErrors = 0;
                            Interlocked.Add(ref _bytesRead, filled);
                            _throughputWindowBytes += filled;
                            long tpNow = Environment.TickCount64;
                            long tpDt = tpNow - _throughputWindowStartMs;
                            if (tpDt >= 1000)
                            {
                                _recentThroughputMbps = (_throughputWindowBytes * 8.0) / (tpDt * 1000.0);
                                _throughputWindowStartMs = tpNow;
                                _throughputWindowBytes = 0;
                            }
                            streamPos += filled;
                            bytesSincePace += filled;
                            bool shouldPace = false;
                            if (bytesSincePace >= RingChunkSize)
                            {
                                bytesSincePace -= RingChunkSize;
                                shouldPace = true;
                            }
                            int paceSleepMs = 0;
                            lock (_ringLock)
                            {
                                if (_ringGen != gen || _disposed) return;
                                byte[]? ring = _ringBuf;
                                if (ring == null) return;
                                int first = Math.Min(filled, RingCapacity - _ringWrite);
                                Buffer.BlockCopy(ioTmp, 0, ring, _ringWrite, first);
                                if (filled > first)
                                {
                                    Buffer.BlockCopy(ioTmp, first, ring, 0, filled - first);
                                }
                                _ringWrite = (_ringWrite + filled) % RingCapacity;
                                _ringCount += filled;
                                Monitor.PulseAll(_ringLock);
                                // Non-additive rate-cap pacing: only sleep if the 256 KB quantum arrived faster
                                // than the target interval, so slow/contended wlan0 is NEVER artificially throttled.
                                if (shouldPace && !ct.IsCancellationRequested && _ringGen == gen && !_disposed)
                                {
                                    long nowMs = Environment.TickCount64;
                                    long elapsedMs = Math.Max(0L, nowMs - paceWindowStartMs);
                                    int targetMs = 0;
                                    if (!_readAheadPaused && _ringCount >= RingPacingThreshold)
                                    {
                                        targetMs = RingPacingTargetMs;
                                    }
                                    else if (_readAheadPaused && _readAheadGentlePacing && _ringCount >= RingPrewarmFullSpeedBytes && _ringCount < _pausedPrefillBytes)
                                    {
                                        targetMs = RingPrewarmTargetMs;
                                    }
                                    if (targetMs > 0 && elapsedMs < targetMs)
                                    {
                                        paceSleepMs = (int)(targetMs - elapsedMs);
                                    }
                                    else
                                    {
                                        paceWindowStartMs = nowMs;
                                    }
                                }
                            }
                            // Sleep outside _ringLock on ct.WaitHandle so consumer Monitor.PulseAll does not
                            // defeat the rate cap, while cancellation (Seek/Stop) still wakes immediately.
                            if (paceSleepMs > 0 && !ct.IsCancellationRequested)
                            {
                                ct.WaitHandle.WaitOne(paceSleepMs);
                                paceWindowStartMs = Environment.TickCount64;
                            }
                        }

                        if (hitStreamEnd)
                        {
                            CloseCurrentStream();

                            if (_totalLength < 0 || streamPos >= _totalLength)
                            {
                                lock (_ringLock)
                                {
                                    if (_ringGen == gen) _ringEof = true;
                                    Monitor.PulseAll(_ringLock);
                                }
                                return;
                            }
                            consecutiveErrors++;
                            if (consecutiveErrors > 5)
                            {
                                lock (_ringLock)
                                {
                                    if (_ringGen == gen) _ringError = true;
                                    Monitor.PulseAll(_ringLock);
                                }
                                return;
                            }
                            Thread.Sleep(Math.Min(1500, consecutiveErrors * 200));
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        CloseCurrentStream();

                        if (ct.IsCancellationRequested) return;
                        Interlocked.Increment(ref _errorReconnectCount);
                        _lastNetworkError = ex.GetType().Name + ": " + DebugLog.RedactString(ex.Message);
                        DebugLog.RecordEvent("http", "ring_error", new { consecutiveErrors = consecutiveErrors + 1, error = _lastNetworkError, pos = streamPos });
                        consecutiveErrors++;
                        if (consecutiveErrors > 5)
                        {
                            lock (_ringLock)
                            {
                                if (_ringGen == gen) _ringError = true;
                                Monitor.PulseAll(_ringLock);
                            }
                            return;
                        }
                        Thread.Sleep(Math.Min(1500, consecutiveErrors * 250));
                    }
                }
            }
            finally
            {
                CloseCurrentStream();
                lock (_ringLock)
                {
                    Monitor.PulseAll(_ringLock);
                }
            }
        }

        private int ReadFromStreamingRange(IntPtr buf, int bufSize)
        {
            int toRead = Math.Min(bufSize, AvioBufSize);
            if (toRead <= 0) return NativeInterop.AVERROR_EOF;

            bool needRestart = false;
            lock (_ringLock)
            {
                if (_disposed || _cts.IsCancellationRequested) return NativeInterop.AVERROR_EOF;
                if (_ringThread == null && _ringCount == 0 && !_ringEof)
                {
                    needRestart = true;
                }
                else if (_pos > _ringStartPos)
                {
                    long delta = _pos - _ringStartPos;
                    if (delta <= _ringCount)
                    {
                        if (delta > 0)
                        {
                            int adv = (int)delta;
                            _ringRead = (_ringRead + adv) % RingCapacity;
                            _ringCount -= adv;
                            _ringStartPos = _pos;
                            Monitor.PulseAll(_ringLock);
                        }
                    }
                    else
                    {
                        needRestart = true;
                    }
                }
                else if (_pos < _ringStartPos)
                {
                    needRestart = true;
                }
            }

            if (needRestart)
            {
                StartRingReaderAt(_pos);
            }

            int copied = 0;
            lock (_ringLock)
            {
                while (_ringCount == 0 && !_ringEof && !_ringError && !_disposed && !_cts.IsCancellationRequested)
                {
                    Monitor.Wait(_ringLock, 50);
                }
                if (_disposed || _cts.IsCancellationRequested) return NativeInterop.AVERROR_EOF;
                if (_ringCount > 0 && _ringBuf != null)
                {
                    int n = Math.Min(toRead, _ringCount);
                    int first = Math.Min(n, RingCapacity - _ringRead);
                    Marshal.Copy(_ringBuf, _ringRead, buf, first);
                    if (n > first)
                    {
                        Marshal.Copy(_ringBuf, 0, buf + first, n - first);
                    }
                    _ringRead = (_ringRead + n) % RingCapacity;
                    _ringCount -= n;
                    if (_ringCount < _minRingBytesObserved) _minRingBytesObserved = _ringCount;
                    _ringStartPos += n;
                    copied = n;
                    Monitor.PulseAll(_ringLock);
                }
                else if (_ringEof)
                {
                    return NativeInterop.AVERROR_EOF;
                }
            }

            if (copied > 0)
            {
                _pos += copied;
                return copied;
            }

            if (!_supportsRanges)
            {
                CloseRangeStream();
                return -2;
            }
            CloseRangeStream();
            return AverrorEio;
        }

        private int ReadPacketCallback(IntPtr opaque, IntPtr buf, int bufSize)
        {
            if (_disposed || _cts.IsCancellationRequested) return NativeInterop.AVERROR_EOF;
            try
            {
                if (_totalLength >= 0 && _pos >= _totalLength)
                {
                    return NativeInterop.AVERROR_EOF;
                }

                if (_streamingEnabled && _supportsRanges)
                {
                    int streamed = ReadFromStreamingRange(buf, bufSize);
                    if (streamed != -2)
                    {
                        return streamed;
                    }
                }

                long blockIndex = _pos / BlockSize;
                int offsetInBlock = (int)(_pos % BlockSize);
                byte[]? block = FetchBlock(blockIndex);
                if (block == null || offsetInBlock >= block.Length)
                {
                    return NativeInterop.AVERROR_EOF;
                }

                int avail = Math.Min(bufSize, block.Length - offsetInBlock);
                if (avail <= 0) return NativeInterop.AVERROR_EOF;
                Marshal.Copy(block, offsetInBlock, buf, avail);
                _pos += avail;
                return avail;
            }
            catch (OperationCanceledException)
            {
                return NativeInterop.AVERROR_EOF;
            }
            catch (Exception ex)
            {
                _lastNetworkError = ex.GetType().Name + ": " + DebugLog.RedactString(ex.Message);
                return AverrorEio;
            }
        }

        private long SeekCallback(IntPtr opaque, long offset, int whence)
        {
            if (_disposed || _cts.IsCancellationRequested) return -1;
            if ((whence & NativeInterop.AVSEEK_SIZE) != 0)
            {
                return _totalLength >= 0 ? _totalLength : -1;
            }

            int baseWhence = whence & 0xFFFF;
            long target = baseWhence switch
            {
                0 => offset, // SEEK_SET
                1 => _pos + offset, // SEEK_CUR
                2 => _totalLength >= 0 ? _totalLength + offset : -1, // SEEK_END
                _ => -1
            };

            if (target < 0) return -1;
            if (_totalLength >= 0 && target > _totalLength) target = _totalLength;
            _pos = target;
            return _pos;
        }

        public void Cancel()
        {
            try { _cts.Cancel(); } catch { }
            CancellationTokenSource? rcts;
            lock (_ringLock)
            {
                rcts = _ringCts;
                Monitor.PulseAll(_ringLock);
            }
            try { rcts?.Cancel(); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Cancel();
            CloseRangeStream();
            lock (_ringLock)
            {
                _ringBuf = null;
            }
            CloseSeq();
            if (_avioCtx != IntPtr.Zero && NativeInterop.avio_context_free != null)
            {
                try { NativeInterop.avio_context_free(ref _avioCtx); } catch { }
                _avioCtx = IntPtr.Zero;
            }
            if (_selfHandle.IsAllocated) _selfHandle.Free();
            try { _http.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }
}
