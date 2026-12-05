using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace VetroAudioBridge
{
    internal sealed class TrackInfo
    {
        public int StreamIndex { get; set; }
        public int AudioOrdinal { get; set; }
        public int CodecId { get; set; }
        public string CodecName { get; set; } = "";
        public string CodecFamily { get; set; } = "";
        public int SampleRate { get; set; }
        public int Channels { get; set; }
        public long ChannelLayout { get; set; }
        public string? Language { get; set; }
        public string? Title { get; set; }
        public int InitialPadding { get; set; }
        public int TimeBaseNum { get; set; }
        public int TimeBaseDen { get; set; }
        public double DurationMs { get; set; }
        public bool BridgeEligible { get; set; }
        public string BridgeReason { get; set; } = "";
    }

    internal sealed unsafe class AudioDecoder : IDisposable
    {
        private HttpRangeAvio? _httpAvio;
        private IntPtr _fmtCtx = IntPtr.Zero;
        private IntPtr _pkt60 = IntPtr.Zero;
        private IntPtr _codecCtx60 = IntPtr.Zero;
        private IntPtr _frame60 = IntPtr.Zero;
        private IntPtr _codecCtx55 = IntPtr.Zero;
        private IntPtr _frame55 = IntPtr.Zero;
        private IntPtr _pkt55 = IntPtr.Zero;

        private readonly List<TrackInfo> _tracks = new List<TrackInfo>();
        private TrackInfo? _activeTrack;
        private bool _useLib55;
        private bool _eof;
        private long _decodedSamplesSinceOpen;
        private double _currentPtsMs;
        private bool _hasCurrentPts;
        private bool _decodedSinceSeek;
        private uint _pendingInitialPadding;
        private long _decodeErrorCount;
        private int _lastDecodeErrorRc;
        private long _decodedPacketCount;
        private long _decodedFrameCount;
        private long _emptyFrameCount;
        private long _skippedPreRollPackets;
        private int _midStreamFormatChanges;
        private bool _capturedFirstRawFrame;
        private object? _firstRawFrameInfo;
        private string? _lastFormatSignature;
        private bool _awaitingTrueHdMajorSync;
        private int _trueHdSyncSkippedCount;
        private long _trueHdSyncSkippedPackets;
        private bool _flushedSinceLastDecode = true;

        public IReadOnlyList<TrackInfo> Tracks => _tracks;
        public TrackInfo? ActiveTrack => _activeTrack;
        public bool IsEof => _eof;
        public bool HasCurrentPts => _hasCurrentPts;
        public bool HasDecodedSinceSeek => _decodedSinceSeek;
        public double CurrentPtsMs => _currentPtsMs;
        public long HttpBytesRead => _httpAvio?.BytesRead ?? 0;
        public long HttpRequestCount => _httpAvio?.RequestCount ?? 0;
        public int HttpBufferedKB => (_httpAvio?.BufferedBytes ?? 0) / 1024;
        public bool IsHttpStream => _httpAvio != null;
        public bool IsHttpRingEof => _httpAvio?.IsRingEof ?? true;
        public long HttpTotalLength => _httpAvio?.TotalLength ?? -1;
        public void SetReadAheadPaused(bool paused, int prefillBytes = 0, bool gentlePacing = true) =>
            _httpAvio?.SetReadAheadPaused(paused, prefillBytes, gentlePacing);
        public void PrewarmStreaming() => _httpAvio?.PrewarmStreaming();

        internal static bool HasTrueHdMajorSync(ReadOnlySpan<byte> packet) =>
            packet.Length >= 8 &&
            packet[4] == 0xF8 &&
            packet[5] == 0x72 &&
            packet[6] == 0x6F &&
            (packet[7] == 0xBA || packet[7] == 0xBB);

        private static bool IsTrueHdOrMlp(TrackInfo? track) =>
            track != null &&
            (string.Equals(track.CodecName, "truehd", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(track.CodecName, "mlp", StringComparison.OrdinalIgnoreCase));

        public void Open(string urlOrPath, Dictionary<string, string>? headers = null, int timeoutMs = 15000)
        {
            NativeInterop.EnsureInitialized();

            bool isHttp = urlOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                          urlOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (isHttp)
            {
                _httpAvio = new HttpRangeAvio(urlOrPath, headers, timeoutMs);
                _fmtCtx = NativeInterop.avformat_alloc_context!();
                if (_fmtCtx == IntPtr.Zero) throw new OutOfMemoryException("avformat_alloc_context failed");
                *(IntPtr*)(_fmtCtx + NativeInterop.OFF_AVFMT_PB) = _httpAvio.AvioContext;
                // Bound initial probe/analysis so 4K UHD Remuxes with sporadic PGS subtitle streams
                // do not burn 5 MB / 5 s of sequential HTTP Range requests before playback starts.
                NativeInterop.av_opt_set_int?.Invoke(_fmtCtx, "probesize", 524288, 0);
                NativeInterop.av_opt_set_int?.Invoke(_fmtCtx, "analyzeduration", 500000, 0);
                int orc = NativeInterop.avformat_open_input!(ref _fmtCtx, string.Empty, IntPtr.Zero, IntPtr.Zero);
                if (orc != 0) throw new InvalidOperationException($"avformat_open_input(http) failed rc={orc}");
                NativeInterop.av_opt_set_int?.Invoke(_fmtCtx, "probesize", 524288, 0);
                NativeInterop.av_opt_set_int?.Invoke(_fmtCtx, "analyzeduration", 500000, 0);
            }
            else
            {
                int orc = NativeInterop.avformat_open_input!(ref _fmtCtx, urlOrPath, IntPtr.Zero, IntPtr.Zero);
                if (orc != 0) throw new InvalidOperationException($"avformat_open_input(file) failed rc={orc}");
            }

            int frc = NativeInterop.avformat_find_stream_info!(_fmtCtx, IntPtr.Zero);
            if (frc < 0) throw new InvalidOperationException($"avformat_find_stream_info failed rc={frc}");

            _pkt60 = NativeInterop.av_packet_alloc!();
            if (_pkt60 == IntPtr.Zero) throw new OutOfMemoryException("av_packet_alloc failed");

            ReadAudioTracks();
        }

        private void ReadAudioTracks()
        {
            _tracks.Clear();
            int nbStreams = *(int*)(_fmtCtx + NativeInterop.OFF_AVFMT_NB_STREAMS);
            IntPtr* streams = *(IntPtr**)(_fmtCtx + NativeInterop.OFF_AVFMT_STREAMS);

            int ordinal = 0;
            for (int i = 0; i < nbStreams; i++)
            {
                IntPtr st = streams[i];
                if (st == IntPtr.Zero) continue;
                IntPtr par = *(IntPtr*)(st + NativeInterop.OFF_AVSTREAM_CODECPAR);
                if (par == IntPtr.Zero) continue;

                int codecType = *(int*)(par + NativeInterop.OFF_AVPAR_CODEC_TYPE);
                if (codecType != NativeInterop.AVMEDIA_TYPE_AUDIO) continue;

                int codecId = *(int*)(par + NativeInterop.OFF_AVPAR_CODEC_ID);
                int sr = *(int*)(par + NativeInterop.OFF_AVPAR_SAMPLE_RATE);
                int ch = *(int*)(par + NativeInterop.OFF_AVPAR_CH_LAYOUT_NB_CHANNELS);
                if (ch <= 0 || ch > 32)
                {
                    ch = *(int*)(par + NativeInterop.OFF_AVPAR_CHANNELS_DEPRECATED);
                }
                long layout = *(long*)(par + NativeInterop.OFF_AVPAR_CH_LAYOUT_MASK);
                if (layout == 0)
                {
                    layout = *(long*)(par + NativeInterop.OFF_AVPAR_CHANNEL_LAYOUT_DEPRECATED);
                }
                if (layout == 0 && ch > 0)
                {
                    layout = NativeInterop.DefaultLayoutForChannels(ch);
                }

                int initPad = *(int*)(par + NativeInterop.OFF_AVPAR_INITIAL_PADDING);
                int tbNum = *(int*)(st + NativeInterop.OFF_AVSTREAM_TIMEBASE_NUM);
                int tbDen = *(int*)(st + NativeInterop.OFF_AVSTREAM_TIMEBASE_DEN);
                long rawDur = *(long*)(st + NativeInterop.OFF_AVSTREAM_DURATION);
                double durMs = (rawDur > 0 && tbNum > 0 && tbDen > 0) ? (rawDur * 1000.0 * tbNum / tbDen) : 0.0;

                IntPtr meta = *(IntPtr*)(st + NativeInterop.OFF_AVSTREAM_METADATA);
                string? lang = NativeInterop.ReadDictValue(meta, "language");
                string? title = NativeInterop.ReadDictValue(meta, "title");

                var (cname, cfamily) = ClassifyCodec(codecId);
                var (eligible, reason) = EvaluateEligibility(cfamily, sr);

                _tracks.Add(new TrackInfo
                {
                    StreamIndex = i,
                    AudioOrdinal = ordinal++,
                    CodecId = codecId,
                    CodecName = cname,
                    CodecFamily = cfamily,
                    SampleRate = sr,
                    Channels = ch,
                    ChannelLayout = layout,
                    Language = lang,
                    Title = title,
                    InitialPadding = initPad,
                    TimeBaseNum = tbNum > 0 ? tbNum : 1,
                    TimeBaseDen = tbDen > 0 ? tbDen : 1000,
                    DurationMs = durMs,
                    BridgeEligible = eligible,
                    BridgeReason = reason
                });
            }
        }

        private static (string name, string family) ClassifyCodec(int codecId)
        {
            string? canonical = null;
            if (NativeInterop.avcodec_get_name_60 != null)
            {
                IntPtr p = NativeInterop.avcodec_get_name_60(codecId);
                if (p != IntPtr.Zero) canonical = Marshal.PtrToStringUTF8(p);
            }
            if (!string.IsNullOrEmpty(canonical))
            {
                string low = canonical.ToLowerInvariant();
                if (low == "dts" || low == "dca") return ("dca", "dts");
                if (low == "truehd") return ("truehd", "truehd");
                if (low == "mlp") return ("mlp", "mlp");
                if (low.StartsWith("pcm_", StringComparison.Ordinal)) return (low, "pcm");
                return (low, low);
            }

            if (codecId == NativeInterop.AV_CODEC_ID_DTS) return ("dca", "dts");
            if (codecId == 86060) return ("truehd", "truehd");
            if (codecId == 86044) return ("mlp", "mlp");
            if (codecId == NativeInterop.AV_CODEC_ID_FLAC) return ("flac", "flac");
            if (codecId == NativeInterop.AV_CODEC_ID_AC3) return ("ac3", "ac3");
            if (codecId == NativeInterop.AV_CODEC_ID_EAC3) return ("eac3", "eac3");
            if (codecId == NativeInterop.AV_CODEC_ID_AAC) return ("aac", "aac");
            if (codecId == NativeInterop.AV_CODEC_ID_OPUS) return ("opus", "opus");
            if (codecId == NativeInterop.AV_CODEC_ID_MP3) return ("mp3", "mp3");
            return ($"codec_{codecId}", $"codec_{codecId}");
        }

        public static (bool eligible, string reason) EvaluateEligibility(string family, int sampleRate)
        {
            if (family == "dts" || family == "truehd" || family == "mlp")
            {
                return (true, "unsupported-avplay-codec");
            }
            if ((family == "flac" || family == "pcm") && sampleRate > 48000)
            {
                return (true, "hi-res-sample-rate");
            }
            return (false, "native-avplay-supported");
        }

        public TrackInfo SelectTrack(int? streamIndex, int? audioOrdinal)
        {
            TrackInfo? chosen = null;
            if (streamIndex.HasValue)
            {
                chosen = _tracks.Find(t => t.StreamIndex == streamIndex.Value);
            }
            if (chosen == null && audioOrdinal.HasValue)
            {
                chosen = _tracks.Find(t => t.AudioOrdinal == audioOrdinal.Value);
            }
            if (chosen == null)
            {
                chosen = _tracks.Find(t => t.BridgeEligible) ?? (_tracks.Count > 0 ? _tracks[0] : null);
            }
            if (chosen == null)
            {
                throw new InvalidOperationException("No audio tracks found in media");
            }

            CloseDecoders();

            _activeTrack = chosen;
            _eof = false;
            _decodedSamplesSinceOpen = 0;
            _currentPtsMs = 0;
            _hasCurrentPts = false;
            _decodedSinceSeek = false;
            _pendingInitialPadding = (uint)Math.Max(0, chosen.InitialPadding);
            _awaitingTrueHdMajorSync = IsTrueHdOrMlp(chosen);
            _trueHdSyncSkippedCount = 0;
            _flushedSinceLastDecode = true;

            if (chosen.CodecFamily == "dts" || chosen.CodecFamily == "truehd" || chosen.CodecFamily == "mlp")
            {
                _useLib55 = true;
                IntPtr codec = NativeInterop.avcodec_find_decoder_by_name_55!(chosen.CodecName);
                if (codec == IntPtr.Zero) throw new InvalidOperationException("Decoder55 not found: " + chosen.CodecName);
                _codecCtx55 = NativeInterop.avcodec_alloc_context3_55!(codec);
                if (_codecCtx55 == IntPtr.Zero) throw new OutOfMemoryException("avcodec_alloc_context3_55 failed");
                if (NativeInterop.avcodec_open2_55!(_codecCtx55, codec, IntPtr.Zero) < 0)
                {
                    throw new InvalidOperationException("avcodec_open2_55 failed for " + chosen.CodecName);
                }
                _frame55 = NativeInterop.av_frame_alloc_52!();
                _pkt55 = Marshal.AllocHGlobal(256);
            }
            else
            {
                _useLib55 = false;
                IntPtr codec = NativeInterop.avcodec_find_decoder_60!(chosen.CodecId);
                if (codec == IntPtr.Zero) codec = NativeInterop.avcodec_find_decoder_by_name_60!(chosen.CodecName);
                if (codec == IntPtr.Zero) throw new InvalidOperationException("Decoder60 not found: " + chosen.CodecName);
                _codecCtx60 = NativeInterop.avcodec_alloc_context3_60!(codec);
                if (_codecCtx60 == IntPtr.Zero) throw new OutOfMemoryException("avcodec_alloc_context3_60 failed");

                IntPtr* streams = *(IntPtr**)(_fmtCtx + NativeInterop.OFF_AVFMT_STREAMS);
                IntPtr par = *(IntPtr*)(streams[chosen.StreamIndex] + NativeInterop.OFF_AVSTREAM_CODECPAR);
                if (NativeInterop.avcodec_parameters_to_context_60!(_codecCtx60, par) < 0 ||
                    NativeInterop.avcodec_open2_60!(_codecCtx60, codec, IntPtr.Zero) < 0)
                {
                    throw new InvalidOperationException("avcodec_open2_60 failed for " + chosen.CodecName);
                }
                _frame60 = NativeInterop.av_frame_alloc_58!();
            }

            ApplyStreamDiscard(true);
            _httpAvio?.EnableStreaming();
            return chosen;
        }

        private void ApplyStreamDiscard(bool discardInactive)
        {
            if (_fmtCtx == IntPtr.Zero) return;
            int nbStreams = *(int*)(_fmtCtx + NativeInterop.OFF_AVFMT_NB_STREAMS);
            IntPtr* streams = *(IntPtr**)(_fmtCtx + NativeInterop.OFF_AVFMT_STREAMS);
            if (streams == null || nbStreams <= 0) return;
            for (int i = 0; i < nbStreams; i++)
            {
                IntPtr st = streams[i];
                if (st == IntPtr.Zero) continue;
                bool keep = !discardInactive || (_activeTrack != null && i == _activeTrack.StreamIndex);
                *(int*)(st + NativeInterop.OFF_AVSTREAM_DISCARD) = keep
                    ? NativeInterop.AVDISCARD_DEFAULT
                    : NativeInterop.AVDISCARD_ALL;
            }
        }

        private void FlushActiveDecoder()
        {
            if (_useLib55 && _codecCtx55 != IntPtr.Zero)
            {
                NativeInterop.avcodec_flush_buffers_55!(_codecCtx55);
            }
            else if (!_useLib55 && _codecCtx60 != IntPtr.Zero)
            {
                NativeInterop.avcodec_flush_buffers_60!(_codecCtx60);
            }
        }

        public bool Seek(long targetMs, bool allowForwardCue = false, double? minForwardPtsMs = null)
        {
            if (_activeTrack == null || _fmtCtx == IntPtr.Zero) return false;
            long clampedMs = Math.Max(0, targetMs);
            // AV_TIME_BASE = 1,000,000 (microseconds). Seeking with stream_index = -1 uses the
            // container's default stream (video in MKV), which Matroska Cues actually index.
            // Passing the audio stream_index directly often sees 0 Cue entries and triggers a
            // multi-round-trip binary search across 50+ GB remote files.
            long tsUs = clampedMs * 1000L;
            bool forwardOnly = allowForwardCue && minForwardPtsMs.HasValue;

            // Use keep-alive 256 KB LRU Range blocks while avformat locates the cluster (Cues/binary search),
            // avoiding repeated open-ended stream teardowns and TLS handshakes during seek.
            _httpAvio?.SetStreaming(false);
            ApplyStreamDiscard(false);
            int rc;
            try
            {
                if (forwardOnly)
                {
                    // Leapfrog catch-up: only jump to a CuePoint strictly ahead of our current PTS
                    // so we NEVER jump backward onto an earlier GOP and re-download tens of MB.
                    long minUs = Math.Max(0L, (long)Math.Ceiling(minForwardPtsMs!.Value * 1000.0));
                    long maxUs = Math.Max(minUs + 500_000L, tsUs + 2_000_000L);
                    rc = NativeInterop.avformat_seek_file!(_fmtCtx, -1, minUs, Math.Max(tsUs, minUs), maxUs, 0);
                    if (rc < 0)
                    {
                        return false;
                    }
                }
                else
                {
                    if (clampedMs == 0)
                    {
                        rc = NativeInterop.avformat_seek_file!(_fmtCtx, -1, long.MinValue, 0, 0, 0);
                    }
                    else if (allowForwardCue)
                    {
                        long minUs = Math.Max(0L, tsUs - 600_000L);
                        long maxUs = tsUs + 800_000L;
                        rc = NativeInterop.avformat_seek_file!(_fmtCtx, -1, minUs, tsUs, maxUs, 0);
                        if (rc < 0)
                        {
                            rc = NativeInterop.avformat_seek_file!(_fmtCtx, -1, long.MinValue, tsUs, tsUs, 0);
                        }
                    }
                    else
                    {
                        // Backward Cue seek lands on the exact same video keyframe AVPlay settles on,
                        // avoiding 2-3 s silent waits for a future CuePoint or redundant double-seeks.
                        rc = NativeInterop.avformat_seek_file!(_fmtCtx, -1, long.MinValue, tsUs, tsUs, 0);
                    }
                    if (rc < 0)
                    {
                        rc = NativeInterop.av_seek_frame!(_fmtCtx, -1, tsUs, NativeInterop.AVSEEK_FLAG_BACKWARD);
                    }
                    if (rc < 0)
                    {
                        long tsStream = (long)Math.Round(clampedMs * (double)_activeTrack.TimeBaseDen / (1000.0 * _activeTrack.TimeBaseNum));
                        rc = NativeInterop.avformat_seek_file!(_fmtCtx, _activeTrack.StreamIndex, long.MinValue, tsStream, tsStream, 0);
                        if (rc < 0)
                        {
                            rc = NativeInterop.av_seek_frame!(_fmtCtx, _activeTrack.StreamIndex, tsStream, NativeInterop.AVSEEK_FLAG_BACKWARD);
                        }
                    }
                }
            }
            finally
            {
                ApplyStreamDiscard(true);
                _httpAvio?.SetStreaming(true);
            }
            if (rc < 0)
            {
                throw new InvalidOperationException($"Seek failed rc={rc} targetMs={clampedMs}");
            }

            FlushActiveDecoder();

            _eof = false;
            _hasCurrentPts = false;
            _decodedSinceSeek = false;
            _currentPtsMs = clampedMs;
            _decodedSamplesSinceOpen = 0;
            _pendingInitialPadding = clampedMs == 0 ? (uint)Math.Max(0, _activeTrack.InitialPadding) : 0;
            _awaitingTrueHdMajorSync = IsTrueHdOrMlp(_activeTrack);
            _trueHdSyncSkippedCount = 0;
            _flushedSinceLastDecode = true;
            return true;
        }

        // Decodes next audio chunk and emits packed S24LE via Resampler, handling Skip Samples trimming,
        // small-frame coalescing (e.g. TrueHD 40-sample frames -> 1024-sample DEC1 fragments), and seek/catch-up discard.
        public bool DecodeNext(Resampler resampler, bool stereoDownmix, int? forcedOutChannels, DspParams dsp, double discardBeforeMs,
            Action<byte[], int, int, double, double> onPcm, Func<double>? getLiveDiscardBeforeMs = null, Func<bool>? shouldAbort = null,
            int minBatchSamples = 0)
        {
            if (_activeTrack == null || _eof) return false;

            if (minBatchSamples > 0 && resampler.StagedSamples >= minBatchSamples)
            {
                int emitCount = (resampler.StagedSamples / minBatchSamples) * minBatchSamples;
                var (sbuf, sbytes, ssamples, spts, send) = resampler.PackStaged(emitCount, dsp);
                if (sbytes > 0 && ssamples > 0)
                {
                    onPcm(sbuf, sbytes, ssamples, spts, send);
                    return true;
                }
            }

            while (true)
            {
                if (shouldAbort != null && shouldAbort()) return false;
                int rrc = NativeInterop.av_read_frame!(_fmtCtx, _pkt60);
                if (rrc < 0)
                {
                    if (shouldAbort != null && shouldAbort()) return false;
                    // Drain decoder at EOF
                    double effectiveDiscard = getLiveDiscardBeforeMs != null ? getLiveDiscardBeforeMs() : discardBeforeMs;
                    DrainDecoder(resampler, stereoDownmix, forcedOutChannels, dsp, effectiveDiscard, onPcm);
                    _eof = true;
                    return false;
                }

                try
                {
                    int streamIdx = *(int*)(_pkt60 + NativeInterop.OFF_AVPKT_STREAM_INDEX);
                    if (streamIdx != _activeTrack.StreamIndex)
                    {
                        continue;
                    }

                    long rawPts = *(long*)(_pkt60 + NativeInterop.OFF_AVPKT_PTS);
                    if (rawPts == NativeInterop.AV_NOPTS_VALUE)
                    {
                        rawPts = *(long*)(_pkt60 + NativeInterop.OFF_AVPKT_DTS);
                    }
                    double pktPtsMs = rawPts != NativeInterop.AV_NOPTS_VALUE
                        ? rawPts * 1000.0 * _activeTrack.TimeBaseNum / _activeTrack.TimeBaseDen
                        : _currentPtsMs;

                    double effectiveDiscard = getLiveDiscardBeforeMs != null ? getLiveDiscardBeforeMs() : discardBeforeMs;

                    // Fast-skip packets well before the target seek/catch-up timestamp without decoding/resampling;
                    // keep a 120 ms pre-roll window (350 ms for TrueHD/MLP so a Major Sync frame is captured cleanly).
                    double preRollMs = IsTrueHdOrMlp(_activeTrack) ? 350.0 : 120.0;
                    if (effectiveDiscard > 0 && rawPts != NativeInterop.AV_NOPTS_VALUE && pktPtsMs < (effectiveDiscard - preRollMs))
                    {
                        if (!_flushedSinceLastDecode)
                        {
                            FlushActiveDecoder();
                            _flushedSinceLastDecode = true;
                        }
                        _awaitingTrueHdMajorSync = IsTrueHdOrMlp(_activeTrack);
                        _trueHdSyncSkippedCount = 0;
                        _skippedPreRollPackets++;
                        _currentPtsMs = pktPtsMs;
                        _hasCurrentPts = true;
                        _decodedSinceSeek = true;
                        _pendingInitialPadding = 0;
                        continue;
                    }

                    uint skipFront = 0;
                    uint discardEnd = 0;
                    IntPtr sidePtr = NativeInterop.av_packet_get_side_data!(_pkt60, NativeInterop.AV_PKT_DATA_SKIP_SAMPLES, out int sideSize);
                    if (sidePtr != IntPtr.Zero && sideSize >= 8)
                    {
                        skipFront = *(uint*)sidePtr;
                        discardEnd = *(uint*)(sidePtr + 4);
                    }
                    if (_pendingInitialPadding > 0)
                    {
                        if (skipFront > 0)
                        {
                            _pendingInitialPadding = 0;
                        }
                        else
                        {
                            skipFront = _pendingInitialPadding;
                        }
                    }

                    if (!_hasCurrentPts && rawPts != NativeInterop.AV_NOPTS_VALUE)
                    {
                        _currentPtsMs = pktPtsMs;
                        _hasCurrentPts = true;
                    }
                    _decodedSinceSeek = true;

                    if (_awaitingTrueHdMajorSync)
                    {
                        IntPtr dataPtr = *(IntPtr*)(_pkt60 + NativeInterop.OFF_AVPKT_DATA);
                        int dataSize = *(int*)(_pkt60 + NativeInterop.OFF_AVPKT_SIZE);
                        bool hasSync = dataPtr != IntPtr.Zero && dataSize >= 8 &&
                            HasTrueHdMajorSync(new ReadOnlySpan<byte>((void*)dataPtr, Math.Min(dataSize, 16)));
                        if (!hasSync && _trueHdSyncSkippedCount < 1500)
                        {
                            _trueHdSyncSkippedCount++;
                            _trueHdSyncSkippedPackets++;
                            if (rawPts != NativeInterop.AV_NOPTS_VALUE)
                            {
                                _currentPtsMs = pktPtsMs;
                                _hasCurrentPts = true;
                            }
                            continue;
                        }
                        _awaitingTrueHdMajorSync = false;
                    }
                    _flushedSinceLastDecode = false;

                    uint initialPadBefore = _pendingInitialPadding;
                    bool emitted = DecodePacket(resampler, stereoDownmix, forcedOutChannels, dsp, pktPtsMs,
                        ref skipFront, discardEnd, effectiveDiscard, onPcm, minBatchSamples);
                    if (initialPadBefore > 0 && _pendingInitialPadding > 0)
                    {
                        _pendingInitialPadding = skipFront;
                    }
                    if (emitted) return true;
                }
                finally
                {
                    NativeInterop.av_packet_unref!(_pkt60);
                }
            }
        }

        private bool DecodePacket(Resampler resampler, bool stereoDownmix, int? forcedOutChannels, DspParams dsp,
            double pktPtsMs, ref uint skipFront, uint discardEnd, double discardBeforeMs, Action<byte[], int, int, double, double> onPcm,
            int minBatchSamples)
        {
            bool emitted = false;
            double frameCursorMs = pktPtsMs;
            _decodedPacketCount++;

            if (_useLib55)
            {
                for (int i = 0; i < 64; i++) ((int*)_pkt55)[i] = 0;
                NativeInterop.av_init_packet_55!(_pkt55);
                *(IntPtr*)(_pkt55 + NativeInterop.OFF_AVPKT_DATA) = *(IntPtr*)(_pkt60 + NativeInterop.OFF_AVPKT_DATA);
                *(int*)(_pkt55 + NativeInterop.OFF_AVPKT_SIZE) = *(int*)(_pkt60 + NativeInterop.OFF_AVPKT_SIZE);

                while (*(int*)(_pkt55 + NativeInterop.OFF_AVPKT_SIZE) > 0)
                {
                    int used = NativeInterop.avcodec_decode_audio4_55!(_codecCtx55, _frame55, out int got, _pkt55);
                    if (used < 0)
                    {
                        _decodeErrorCount++;
                        _lastDecodeErrorRc = used;
                        if (_decodeErrorCount <= 5)
                        {
                            DebugLog.RecordEvent("decoder", "decode_error_55", new { rc = used, count = _decodeErrorCount, ptsMs = Math.Round(pktPtsMs, 1) });
                        }
                        break;
                    }
                    if (got != 0)
                    {
                        int remainingSizeAfter = *(int*)(_pkt55 + NativeInterop.OFF_AVPKT_SIZE) - used;
                        uint frameDiscardEnd = remainingSizeAfter <= 0 ? discardEnd : 0;
                        if (ProcessFrame(_frame55, true, resampler, stereoDownmix, forcedOutChannels, dsp,
                            ref frameCursorMs, ref skipFront, frameDiscardEnd, discardBeforeMs, onPcm, minBatchSamples))
                        {
                            emitted = true;
                        }
                    }
                    *(IntPtr*)(_pkt55 + NativeInterop.OFF_AVPKT_DATA) = *(IntPtr*)(_pkt55 + NativeInterop.OFF_AVPKT_DATA) + used;
                    *(int*)(_pkt55 + NativeInterop.OFF_AVPKT_SIZE) -= used;
                    if (used == 0 && got == 0) break;
                }
            }
            else
            {
                int sendRc = NativeInterop.avcodec_send_packet_60!(_codecCtx60, _pkt60);
                if (sendRc == 0)
                {
                    while (NativeInterop.avcodec_receive_frame_60!(_codecCtx60, _frame60) == 0)
                    {
                        if (ProcessFrame(_frame60, false, resampler, stereoDownmix, forcedOutChannels, dsp,
                            ref frameCursorMs, ref skipFront, discardEnd, discardBeforeMs, onPcm, minBatchSamples))
                        {
                            emitted = true;
                        }
                    }
                }
                else
                {
                    _decodeErrorCount++;
                    _lastDecodeErrorRc = sendRc;
                    if (_decodeErrorCount <= 5)
                    {
                        DebugLog.RecordEvent("decoder", "decode_error_60", new { rc = sendRc, count = _decodeErrorCount, ptsMs = Math.Round(pktPtsMs, 1) });
                    }
                }
            }

            return emitted;
        }

        private void DrainDecoder(Resampler resampler, bool stereoDownmix, int? forcedOutChannels, DspParams dsp,
            double discardBeforeMs, Action<byte[], int, int, double, double> onPcm)
        {
            uint skip0 = 0;
            double cursor = _currentPtsMs;

            if (_useLib55 && _codecCtx55 != IntPtr.Zero)
            {
                for (int i = 0; i < 64; i++) ((int*)_pkt55)[i] = 0;
                NativeInterop.av_init_packet_55!(_pkt55);
                while (true)
                {
                    int used = NativeInterop.avcodec_decode_audio4_55!(_codecCtx55, _frame55, out int got, _pkt55);
                    if (used < 0 || got == 0) break;
                    ProcessFrame(_frame55, true, resampler, stereoDownmix, forcedOutChannels, dsp,
                        ref cursor, ref skip0, 0, discardBeforeMs, onPcm, 0);
                }
            }
            else if (!_useLib55 && _codecCtx60 != IntPtr.Zero)
            {
                NativeInterop.avcodec_send_packet_60!(_codecCtx60, IntPtr.Zero);
                while (NativeInterop.avcodec_receive_frame_60!(_codecCtx60, _frame60) == 0)
                {
                    ProcessFrame(_frame60, false, resampler, stereoDownmix, forcedOutChannels, dsp,
                        ref cursor, ref skip0, 0, discardBeforeMs, onPcm, 0);
                }
            }

            if (resampler.StagedSamples > 0)
            {
                var (sbuf, sbytes, ssamples, spts, send) = resampler.FlushStagedAndPack(dsp);
                if (sbytes > 0 && ssamples > 0)
                {
                    onPcm(sbuf, sbytes, ssamples, spts, send);
                    cursor = send;
                }
            }

            while (true)
            {
                var (buf, bytes, outSamples) = resampler.FlushAndPack(dsp);
                if (bytes <= 0 || outSamples <= 0) break;
                double chunkDurMs = outSamples * 1000.0 / Resampler.OutSampleRate;
                onPcm(buf, bytes, outSamples, cursor, cursor + chunkDurMs);
                cursor += chunkDurMs;
            }
        }

        private bool ProcessFrame(IntPtr frm, bool is55, Resampler resampler, bool stereoDownmix, int? forcedOutChannels,
            DspParams dsp, ref double cursorMs, ref uint skipFront, uint discardEnd, double discardBeforeMs,
            Action<byte[], int, int, double, double> onPcm, int minBatchSamples)
        {
            IntPtr extData = *(IntPtr*)(frm + NativeInterop.OFF_AVFRAME_EXTENDED_DATA);
            int nbSamples = *(int*)(frm + NativeInterop.OFF_AVFRAME_NB_SAMPLES);
            int fmt = *(int*)(frm + NativeInterop.OFF_AVFRAME_FORMAT);
            int sr = *(int*)(frm + (is55 ? NativeInterop.OFF_AVFRAME_SAMPLE_RATE_55 : NativeInterop.OFF_AVFRAME_SAMPLE_RATE_60));
            long layout = *(long*)(frm + (is55 ? NativeInterop.OFF_AVFRAME_CHANNEL_LAYOUT_55 : NativeInterop.OFF_AVFRAME_CHANNEL_LAYOUT_60));

            int rawSr = sr;
            long rawLayout = layout;

            if (sr <= 0) sr = _activeTrack?.SampleRate > 0 ? _activeTrack.SampleRate : 48000;
            int ch = _activeTrack?.Channels > 0 ? _activeTrack.Channels : 2;
            if (layout != 0)
            {
                int pop = CountBits((ulong)layout);
                if (pop > 0 && pop <= 16) ch = pop;
            }
            else
            {
                layout = NativeInterop.DefaultLayoutForChannels(ch);
            }

            if (!_capturedFirstRawFrame)
            {
                _capturedFirstRawFrame = true;
                _firstRawFrameInfo = new
                {
                    is55,
                    rawSr,
                    rawFmt = fmt,
                    rawLayoutHex = "0x" + rawLayout.ToString("X"),
                    rawNbSamples = nbSamples,
                    resolvedSr = sr,
                    resolvedCh = ch,
                    resolvedLayoutHex = "0x" + layout.ToString("X")
                };
            }

            string fmtSig = $"{sr}:{fmt}:{layout:X}:{ch}";
            if (_lastFormatSignature == null)
            {
                _lastFormatSignature = fmtSig;
            }
            else if (!string.Equals(_lastFormatSignature, fmtSig, StringComparison.Ordinal))
            {
                _midStreamFormatChanges++;
                _lastFormatSignature = fmtSig;
                DebugLog.RecordEvent("decoder", "mid_stream_format_change", new { count = _midStreamFormatChanges, fmtSig });
            }

            if (nbSamples <= 0 || extData == IntPtr.Zero)
            {
                _emptyFrameCount++;
                return false;
            }
            _decodedFrameCount++;

            // Update track metadata if probe didn't see real runtime values yet
            if (_activeTrack != null)
            {
                if (_activeTrack.SampleRate <= 0) _activeTrack.SampleRate = sr;
                if (_activeTrack.Channels <= 0) _activeTrack.Channels = ch;
                if (_activeTrack.ChannelLayout == 0) _activeTrack.ChannelLayout = layout;
            }

            // Apply Skip Samples trimming before resampling
            int start = (int)Math.Min((uint)nbSamples, skipFront);
            skipFront -= (uint)start;
            int end = Math.Max(start, nbSamples - (int)Math.Min((uint)nbSamples, discardEnd));
            int keep = end - start;
            if (keep <= 0) return false;

            double frameStartMs = cursorMs + (start * 1000.0 / sr);
            double frameDurMs = keep * 1000.0 / sr;
            cursorMs += nbSamples * 1000.0 / sr;
            _currentPtsMs = cursorMs;
            _decodedSamplesSinceOpen += keep;

            // Seek pre-roll discard: skip frames strictly before seek target minus 20 ms
            if (discardBeforeMs > 0 && (frameStartMs + frameDurMs) < (discardBeforeMs - 20.0))
            {
                return false;
            }

            bool emitted = false;
            if (resampler.StagedSamples > 0 &&
                (minBatchSamples <= 0 ||
                 resampler.NeedsReconfigure(sr, fmt, layout, ch, stereoDownmix, forcedOutChannels, dsp.DialogBoostDb) ||
                 resampler.ShouldFlushStagedForPts(frameStartMs)))
            {
                var (fbuf, fbytes, fsamples, fpts, fend) = resampler.FlushStagedAndPack(dsp);
                if (fbytes > 0 && fsamples > 0)
                {
                    onPcm(fbuf, fbytes, fsamples, fpts, fend);
                    emitted = true;
                }
            }

            resampler.Configure(sr, fmt, layout, ch, stereoDownmix, forcedOutChannels, dsp.DialogBoostDb);

            int bps = BytesPerSample(fmt);
            bool planar = IsPlanar(fmt);
            IntPtr* inPtrs = stackalloc IntPtr[Math.Max(ch, 1)];
            if (start == 0)
            {
                int ptrCount = planar ? ch : 1;
                for (int c = 0; c < ptrCount; c++) inPtrs[c] = ((IntPtr*)extData)[c];
            }
            else if (planar)
            {
                int byteShift = start * bps;
                for (int c = 0; c < ch; c++) inPtrs[c] = ((IntPtr*)extData)[c] + byteShift;
            }
            else
            {
                inPtrs[0] = *(IntPtr*)extData + (start * ch * bps);
            }

            if (minBatchSamples > 0)
            {
                resampler.ConvertAndStage(inPtrs, keep, frameStartMs, frameDurMs);
                if (resampler.StagedSamples >= minBatchSamples)
                {
                    int emitCount = (resampler.StagedSamples / minBatchSamples) * minBatchSamples;
                    var (buf, bytes, outSamples, pts, endPts) = resampler.PackStaged(emitCount, dsp);
                    if (bytes > 0 && outSamples > 0)
                    {
                        onPcm(buf, bytes, outSamples, pts, endPts);
                        emitted = true;
                    }
                }
                return emitted;
            }

            var (pbuf, pbytes, poutSamples) = resampler.ConvertAndPack(inPtrs, keep, dsp);
            if (pbytes > 0 && poutSamples > 0)
            {
                onPcm(pbuf, pbytes, poutSamples, frameStartMs, frameStartMs + frameDurMs);
                return true;
            }
            return emitted;
        }

        private static int CountBits(ulong v)
        {
            int c = 0;
            while (v != 0) { c += (int)(v & 1); v >>= 1; }
            return c;
        }

        private static bool IsPlanar(int fmt) =>
            fmt == NativeInterop.AV_SAMPLE_FMT_U8P ||
            fmt == NativeInterop.AV_SAMPLE_FMT_S16P ||
            fmt == NativeInterop.AV_SAMPLE_FMT_S32P ||
            fmt == NativeInterop.AV_SAMPLE_FMT_FLTP ||
            fmt == NativeInterop.AV_SAMPLE_FMT_DBLP ||
            fmt == NativeInterop.AV_SAMPLE_FMT_S64P;

        private static int BytesPerSample(int fmt) => fmt switch
        {
            NativeInterop.AV_SAMPLE_FMT_U8 or NativeInterop.AV_SAMPLE_FMT_U8P => 1,
            NativeInterop.AV_SAMPLE_FMT_S16 or NativeInterop.AV_SAMPLE_FMT_S16P => 2,
            NativeInterop.AV_SAMPLE_FMT_S32 or NativeInterop.AV_SAMPLE_FMT_S32P => 4,
            NativeInterop.AV_SAMPLE_FMT_FLT or NativeInterop.AV_SAMPLE_FMT_FLTP => 4,
            NativeInterop.AV_SAMPLE_FMT_DBL or NativeInterop.AV_SAMPLE_FMT_DBLP => 8,
            NativeInterop.AV_SAMPLE_FMT_S64 or NativeInterop.AV_SAMPLE_FMT_S64P => 8,
            _ => 4
        };

        private void CloseDecoders()
        {
            if (_frame60 != IntPtr.Zero && NativeInterop.av_frame_free_58 != null)
            {
                NativeInterop.av_frame_free_58(ref _frame60);
                _frame60 = IntPtr.Zero;
            }
            if (_codecCtx60 != IntPtr.Zero && NativeInterop.avcodec_free_context_60 != null)
            {
                NativeInterop.avcodec_free_context_60(ref _codecCtx60);
                _codecCtx60 = IntPtr.Zero;
            }
            if (_frame55 != IntPtr.Zero && NativeInterop.av_frame_free_52 != null)
            {
                NativeInterop.av_frame_free_52(ref _frame55);
                _frame55 = IntPtr.Zero;
            }
            if (_pkt55 != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_pkt55);
                _pkt55 = IntPtr.Zero;
            }
            if (_codecCtx55 != IntPtr.Zero)
            {
                NativeInterop.avcodec_close_55?.Invoke(_codecCtx55);
                NativeInterop.av_free_52?.Invoke(_codecCtx55);
                _codecCtx55 = IntPtr.Zero;
            }
        }

        public void CancelNetwork() => _httpAvio?.Cancel();

        public object GetDebugInfo()
        {
            var allTracks = new List<object>(_tracks.Count);
            foreach (var t in _tracks)
            {
                allTracks.Add(PlaybackSession.FormatTrack(t));
            }
            return new
            {
                useLib55 = _useLib55,
                tracksCount = _tracks.Count,
                activeTrack = _activeTrack != null ? PlaybackSession.FormatTrack(_activeTrack) : null,
                allTracks,
                decodedPacketCount = _decodedPacketCount,
                decodedFrameCount = _decodedFrameCount,
                decodeErrorCount = _decodeErrorCount,
                lastDecodeErrorRc = _lastDecodeErrorRc,
                emptyFrameCount = _emptyFrameCount,
                skippedPreRollPackets = _skippedPreRollPackets,
                trueHdSyncSkippedPackets = _trueHdSyncSkippedPackets,
                midStreamFormatChanges = _midStreamFormatChanges,
                firstRawFrame = _firstRawFrameInfo,
                http = _httpAvio?.GetDebugInfo()
            };
        }

        public void Dispose()
        {
            CancelNetwork();
            CloseDecoders();
            if (_pkt60 != IntPtr.Zero && NativeInterop.av_packet_free != null)
            {
                NativeInterop.av_packet_free(ref _pkt60);
                _pkt60 = IntPtr.Zero;
            }
            if (_fmtCtx != IntPtr.Zero && NativeInterop.avformat_close_input != null)
            {
                NativeInterop.avformat_close_input(ref _fmtCtx);
                _fmtCtx = IntPtr.Zero;
            }
            if (_httpAvio != null)
            {
                _httpAvio.Dispose();
                _httpAvio = null;
            }
        }
    }
}
