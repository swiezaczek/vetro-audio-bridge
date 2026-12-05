using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VetroAudioBridge
{
    internal sealed class DaemonServer
    {
        private readonly int _port;
        private readonly int _idleTimeoutSec;
        private readonly int _parentPid;
        private readonly long _parentStartTicks;
        private readonly object _sessionLock = new object();
        private readonly CancellationTokenSource _shutdownCts = new CancellationTokenSource();

        private PlaybackSession? _session;
        private PlaybackSession? _openingSession;
        private object? _lastSessionDebugSummary;
        private long _openGeneration;
        private long _lastActivityTickMs = Environment.TickCount64;
        private TcpListener? _listener;
        private int _watchdogRunning;

        public DaemonServer(int port, int idleTimeoutSec, int parentPid = 0, long parentStartTicks = 0)
        {
            _port = port;
            _idleTimeoutSec = Math.Clamp(idleTimeoutSec, 5, 3600);
            _parentPid = parentPid > 0 ? parentPid : 0;
            _parentStartTicks = parentStartTicks > 0 ? parentStartTicks : 0;
        }

        internal static long ComputeSessionWatchdogMs(bool activeDec1) =>
            activeDec1 ? PlaybackSession.ActiveDec1DeadmanMs : 12000L;

        internal static bool TryParseProcStat(string? statText, out char state, out long startTicks)
        {
            state = '\0';
            startTicks = 0;
            if (string.IsNullOrEmpty(statText)) return false;
            int closeParen = statText.LastIndexOf(')');
            if (closeParen < 0 || closeParen + 1 >= statText.Length) return false;
            string[] tokens = statText.Substring(closeParen + 1).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length <= 19 || tokens[0].Length == 0) return false;
            if (!long.TryParse(tokens[19], NumberStyles.Integer, CultureInfo.InvariantCulture, out startTicks) || startTicks <= 0) return false;
            state = tokens[0][0];
            return true;
        }

        internal static bool IsParentAlive(int parentPid, long expectedStartTicks)
        {
            if (parentPid <= 0 || !OperatingSystem.IsLinux() || !Directory.Exists("/proc")) return true;
            try
            {
                string statText = File.ReadAllText($"/proc/{parentPid}/stat");
                if (!TryParseProcStat(statText, out char state, out long actualStartTicks)) return false;
                if (state == 'Z' || state == 'X' || state == 'x') return false;
                if (expectedStartTicks > 0 && actualStartTicks != expectedStartTicks) return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void RequestShutdown()
        {
            try { _shutdownCts.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
        }

        public int Run()
        {
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();

            using var watchdogTimer = new Timer(_ => CheckWatchdogAndIdle(), null, 250, 250);

            try
            {
                while (!_shutdownCts.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = _listener.AcceptTcpClientAsync(_shutdownCts.Token).AsTask().GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        if (_shutdownCts.IsCancellationRequested) break;
                        continue;
                    }
                    _ = Task.Run(() => HandleClient(client));
                }
            }
            finally
            {
                StopActiveSession();
                if (AlsaControl.IsRouteActive || AlsaControl.IsTvDspGuardEngaged || AlsaControl.IsTvDspDirty)
                {
                    AlsaControl.Restore();
                }
                try { _listener.Stop(); } catch { }
            }
            return 0;
        }

        private void CheckWatchdogAndIdle()
        {
            if (_shutdownCts.IsCancellationRequested) return;
            if (Interlocked.CompareExchange(ref _watchdogRunning, 1, 0) != 0) return;

            try
            {
                long now = Environment.TickCount64;
                bool shouldExit = false;
                bool parentDead = !IsParentAlive(_parentPid, _parentStartTicks);

                lock (_sessionLock)
                {
                    if (parentDead)
                    {
                        DebugLog.RecordEvent("watchdog", "parent_exited", new
                        {
                            parentPid = _parentPid,
                            parentStartTicks = _parentStartTicks
                        }, _session?.SessionId);
                        _openGeneration++;
                        _openingSession?.CancelNetwork();
                        StopActiveSessionLocked();
                        shouldExit = true;
                    }
                    else if (_session != null)
                    {
                        if (!_session.HasActiveControlOp)
                        {
                            bool activeDec1 = _session.IsActivelyFeedingDec1;
                            bool deadmanTripped = _session.WasDeadmanTripped;
                            long limitMs = ComputeSessionWatchdogMs(activeDec1);
                            long idleSessionMs = now - _session.LastActivityTickMs;
                            // 3s dead-man's switch while actively feeding DEC1 (12s when paused/preparing)
                            if (deadmanTripped || idleSessionMs > limitMs)
                            {
                                DebugLog.RecordEvent("watchdog", "daemon_session_expired", new
                                {
                                    idleSessionMs,
                                    limitMs,
                                    activeDec1,
                                    deadmanTripped,
                                    hasActiveControlOp = _session.HasActiveControlOp
                                }, _session.SessionId);
                                StopActiveSessionLocked();
                            }
                        }
                    }
                    else
                    {
                        if ((now - _lastActivityTickMs) > (_idleTimeoutSec * 1000L))
                        {
                            shouldExit = true;
                        }
                    }
                }

                if (shouldExit)
                {
                    RequestShutdown();
                }
            }
            finally
            {
                Volatile.Write(ref _watchdogRunning, 0);
            }
        }

        private void StopActiveSession()
        {
            lock (_sessionLock)
            {
                _openGeneration++;
                _openingSession?.CancelNetwork();
                StopActiveSessionLocked();
            }
        }

        private void StopActiveSessionLocked(bool forceAlsaRestore = false)
        {
            if (_session != null)
            {
                var dying = _session;
                _session = null;
                try { dying.Dispose(); } catch { }
                _lastSessionDebugSummary = dying.LastDebugSummary;
                if (forceAlsaRestore)
                {
                    AlsaControl.Restore(forceTvDsp: true);
                }
            }
            else if (forceAlsaRestore || AlsaControl.IsRouteActive || AlsaControl.IsTvDspGuardEngaged || AlsaControl.IsTvDspDirty)
            {
                AlsaControl.Restore(forceTvDsp: forceAlsaRestore);
            }
            Volatile.Write(ref _lastActivityTickMs, Environment.TickCount64);
        }

        private void HandleClient(TcpClient client)
        {
            using (client)
            {
                client.ReceiveTimeout = 10000;
                client.SendTimeout = 10000;
                try
                {
                    using var stream = client.GetStream();
                    var (method, path, query, bodyText) = ReadHttpRequest(stream);
                    if (string.IsNullOrEmpty(method)) return;

                    Volatile.Write(ref _lastActivityTickMs, Environment.TickCount64);
                    long t0 = Environment.TickCount64;
                    var (status, jsonObj) = Dispatch(method, path, query, bodyText);
                    long elapsedMs = Math.Max(0L, Environment.TickCount64 - t0);
                    if (path != "/internal/health" && path != "/internal/debug/snapshot" &&
                        (path != "/internal/session/sync" || DebugLog.IsDebugEnabled || status != 200))
                    {
                        DebugLog.RecordEvent("ipc", path, new { method, status, ms = elapsedMs }, verboseOnly: path == "/internal/session/sync");
                    }
                    WriteJsonResponse(stream, status, jsonObj);
                }
                catch (Exception ex)
                {
                    try
                    {
                        using var stream = client.GetStream();
                        WriteJsonResponse(stream, 500, new { ok = false, error = ex.Message });
                    }
                    catch { }
                }
            }
        }

        private (int status, object body) Dispatch(string method, string path, string query, string bodyText)
        {
            JsonElement json = default;
            bool hasJson = false;
            if (!string.IsNullOrWhiteSpace(bodyText))
            {
                using var doc = JsonDocument.Parse(bodyText);
                json = doc.RootElement.Clone();
                hasJson = true;
            }

            if (method == "GET" && path == "/internal/health")
            {
                object? active = null;
                lock (_sessionLock)
                {
                    active = _session?.BuildStatus();
                }
                bool probeAlsa = !string.IsNullOrEmpty(query) && query.Contains("alsa=1", StringComparison.OrdinalIgnoreCase);
                return (200, new
                {
                    ok = true,
                    pid = Environment.ProcessId,
                    parentPid = _parentPid,
                    alsa = probeAlsa ? AlsaControl.ReadStatusCached(10000) : AlsaControl.GetCachedStatus(),
                    activeSession = active
                });
            }

            if (method == "POST" && path == "/internal/probe")
            {
                string url = GetString(json, "url") ?? "";
                if (string.IsNullOrWhiteSpace(url)) return (400, new { ok = false, error = "Missing url" });
                var headers = GetHeaders(json);
                int timeoutMs = GetInt(json, "timeoutMs") ?? 12000;
                using var dec = new AudioDecoder();
                dec.Open(url, headers, timeoutMs);
                var tracks = new List<object>();
                foreach (var t in dec.Tracks) tracks.Add(PlaybackSession.FormatTrack(t));
                return (200, new { ok = true, tracks });
            }

            if (method == "POST" && path == "/internal/session/open")
            {
                if (!hasJson) return (400, new { ok = false, error = "Missing JSON body" });
                string url = GetString(json, "url") ?? "";
                if (string.IsNullOrWhiteSpace(url)) return (400, new { ok = false, error = "Missing url" });

                var headers = GetHeaders(json);
                int? streamIndex = GetInt(json, "streamIndex");
                int? audioOrdinal = GetInt(json, "audioOrdinal");
                long startPos = GetLong(json, "startPositionMs") ?? 0;
                bool paused = GetBool(json, "paused") ?? false;
                double gainDb = GetDouble(json, "gainDb") ?? 0.0;
                double gainTrimDb = GetDouble(json, "gainTrimDb") ?? 0.0;
                double dialogBoostDb = GetDouble(json, "dialogBoostDb") ?? 0.0;
                string? nightMode = GetString(json, "nightMode");
                string? earcDspMode = GetString(json, "earcDspMode");
                string? tvDspGuard = GetString(json, "tvDspGuard");
                string? outputMode = GetString(json, "outputMode");
                int avOffsetMs = GetInt(json, "avOffsetMs") ?? 0;

                long myGen;
                string sid = Guid.NewGuid().ToString("N").Substring(0, 16);
                var s = new PlaybackSession(sid);
                lock (_sessionLock)
                {
                    _openGeneration++;
                    myGen = _openGeneration;
                    _openingSession?.CancelNetwork();
                    _openingSession = s;
                    StopActiveSessionLocked();
                }

                object res;
                try
                {
                    res = s.Open(url, headers, streamIndex, audioOrdinal, startPos, paused, gainDb, outputMode, avOffsetMs, gainTrimDb, dialogBoostDb, nightMode, earcDspMode, tvDspGuard);
                }
                catch
                {
                    lock (_sessionLock)
                    {
                        if (ReferenceEquals(_openingSession, s)) _openingSession = null;
                    }
                    s.Dispose();
                    throw;
                }

                lock (_sessionLock)
                {
                    if (ReferenceEquals(_openingSession, s)) _openingSession = null;
                    if (_openGeneration != myGen || _shutdownCts.IsCancellationRequested)
                    {
                        s.Dispose();
                        return (409, new { ok = false, error = "Superseded by newer session or shutdown" });
                    }
                    _session = s;
                    Volatile.Write(ref _lastActivityTickMs, Environment.TickCount64);
                    return (200, res);
                }
            }

            if (method == "POST" && path == "/internal/session/play")
            {
                var s = RequireSession(GetString(json, "sessionId"));
                if (s == null) return (404, new { ok = false, error = "No matching session" });
                return (200, s.Play(GetLong(json, "positionMs")));
            }

            if (method == "POST" && path == "/internal/session/pause")
            {
                var s = RequireSession(GetString(json, "sessionId"));
                if (s == null) return (404, new { ok = false, error = "No matching session" });
                return (200, s.Pause(GetLong(json, "positionMs")));
            }

            if (method == "POST" && path == "/internal/session/seek-start")
            {
                var s = RequireSession(GetString(json, "sessionId"));
                if (s == null) return (404, new { ok = false, error = "No matching session" });
                long? targetMs = GetLong(json, "targetMs") ?? GetLong(json, "positionMs");
                return (200, s.SeekStart(targetMs));
            }

            if (method == "POST" && path == "/internal/session/seek")
            {
                var s = RequireSession(GetString(json, "sessionId"));
                if (s == null) return (404, new { ok = false, error = "No matching session" });
                long pos = GetLong(json, "positionMs") ?? 0;
                return (200, s.Seek(pos, GetBool(json, "paused")));
            }

            if (method == "POST" && path == "/internal/session/switch-track")
            {
                var s = RequireSession(GetString(json, "sessionId"));
                if (s == null) return (404, new { ok = false, error = "No matching session" });
                long pos = GetLong(json, "positionMs") ?? 0;
                return (200, s.SwitchTrack(GetInt(json, "streamIndex"), GetInt(json, "audioOrdinal"), pos, GetBool(json, "paused")));
            }

            if (method == "POST" && path == "/internal/session/config")
            {
                var s = RequireSession(GetString(json, "sessionId"));
                if (s == null) return (404, new { ok = false, error = "No matching session" });
                return (200, s.UpdateConfig(
                    GetString(json, "outputMode"),
                    GetInt(json, "avOffsetMs"),
                    GetDouble(json, "gainTrimDb"),
                    GetDouble(json, "dialogBoostDb"),
                    GetString(json, "nightMode"),
                    GetString(json, "earcDspMode"),
                    GetString(json, "tvDspGuard")));
            }

            if (method == "POST" && path == "/internal/session/sync")
            {
                var s = RequireSession(GetString(json, "sessionId"));
                if (s == null) return (404, new { ok = false, error = "No matching session" });
                double videoMs = GetDouble(json, "videoTimeMs") ?? 0.0;
                return (200, s.Sync(videoMs, GetBool(json, "buffering"), GetBool(json, "paused"), GetDouble(json, "gainDb"), GetDouble(json, "rttEstimateMs")));
            }

            if (method == "POST" && path == "/internal/session/stop")
            {
                string? sid = hasJson ? GetString(json, "sessionId") : null;
                lock (_sessionLock)
                {
                    if (!string.IsNullOrEmpty(sid) && _session != null && _session.SessionId != sid)
                    {
                        return (200, new { ok = true, ignored = true, alsaRestored = false });
                    }
                    _openGeneration++;
                    _openingSession?.CancelNetwork();
                    StopActiveSessionLocked();
                }
                return (200, new { ok = true, alsaRestored = true });
            }

            if (method == "POST" && path == "/internal/restore-alsa")
            {
                lock (_sessionLock)
                {
                    _openGeneration++;
                    _openingSession?.CancelNetwork();
                    StopActiveSessionLocked(forceAlsaRestore: true);
                }
                return (200, new { ok = true, alsaRestored = true, alsa = AlsaControl.ReadStatus() });
            }

            if (method == "POST" && path == "/internal/debug")
            {
                bool? en = hasJson ? GetBool(json, "enabled") : null;
                if (!en.HasValue) return (400, new { ok = false, error = "Missing boolean enabled" });
                DebugLog.SetDebugEnabled(en.Value);
                return (200, new { ok = true, debugEnabled = DebugLog.IsDebugEnabled });
            }

            if (method == "GET" && path == "/internal/debug/snapshot")
            {
                object? activeSummary = null;
                object? lastSummary = null;
                lock (_sessionLock)
                {
                    activeSummary = _session?.BuildDebugSummary("ipc-snapshot");
                    lastSummary = _lastSessionDebugSummary;
                }
                return (200, new
                {
                    ok = true,
                    pid = Environment.ProcessId,
                    intPtrSize = IntPtr.Size,
                    debugEnabled = DebugLog.IsDebugEnabled,
                    utcIso = DateTime.UtcNow.ToString("O"),
                    uptimeSec = DebugLog.ReadProcUptimeSec(),
                    alsa = AlsaControl.GetDebugSummary(),
                    activeSession = activeSummary,
                    lastSession = lastSummary,
                    events = DebugLog.GetRecentEvents(400)
                });
            }

            if (method == "POST" && path == "/internal/debug/mark")
            {
                string? label = hasJson ? GetString(json, "label") : null;
                PlaybackSession? s;
                lock (_sessionLock) { s = _session; }
                object snap = s != null
                    ? s.CaptureManualLiveSnapshot(label)
                    : new
                    {
                        tag = string.IsNullOrWhiteSpace(label) ? "MANUAL_IDLE" : label.Trim(),
                        tsUtc = DateTime.UtcNow.ToString("O"),
                        uptimeSec = DebugLog.ReadProcUptimeSec(),
                        alsa = AlsaControl.CapturePlaybackDiagnosticSnapshot(string.IsNullOrWhiteSpace(label) ? "MANUAL_IDLE" : label.Trim()),
                        dmesg = DebugLog.CaptureKernelAudioDmesg(120)
                    };
                return (200, new { ok = true, snapshot = snap });
            }

            if (method == "POST" && path == "/internal/shutdown")
            {
                DebugLog.RecordEvent("daemon", "shutdown_requested");
                StopActiveSession();
                DebugLog.Flush();
                _shutdownCts.Cancel();
                return (200, new { ok = true, shuttingDown = true });
            }

            return (404, new { ok = false, error = "Unknown internal endpoint: " + path });
        }

        private PlaybackSession? RequireSession(string? sessionId)
        {
            lock (_sessionLock)
            {
                if (_session == null) return null;
                if (!string.IsNullOrEmpty(sessionId) && _session.SessionId != sessionId) return null;
                return _session;
            }
        }

        internal static (string method, string path, string query, string body) ReadHttpRequest(Stream stream)
        {
            byte[] tmp = new byte[4096];
            using var rawBuf = new MemoryStream(512);
            int headerEnd = -1;
            int totalRead = 0;

            while (headerEnd < 0)
            {
                int n = stream.Read(tmp, 0, tmp.Length);
                if (n <= 0) break;
                rawBuf.Write(tmp, 0, n);
                totalRead += n;
                if (totalRead > 32768 + 1048576) throw new InvalidDataException("Request too large");

                byte[] arr = rawBuf.GetBuffer();
                int scanStart = Math.Max(0, totalRead - n - 3);
                for (int i = scanStart; i <= totalRead - 4; i++)
                {
                    if (arr[i] == '\r' && arr[i + 1] == '\n' && arr[i + 2] == '\r' && arr[i + 3] == '\n')
                    {
                        headerEnd = i + 4;
                        break;
                    }
                }
                if (headerEnd < 0 && totalRead > 32768) throw new InvalidDataException("Headers too large");
            }
            if (totalRead == 0 || headerEnd < 0) return ("", "", "", "");

            byte[] allBytes = rawBuf.GetBuffer();
            string headerText = Encoding.ASCII.GetString(allBytes, 0, headerEnd);
            string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return ("", "", "", "");

            string[] reqParts = lines[0].Split(' ');
            string method = reqParts.Length > 0 ? reqParts[0].ToUpperInvariant() : "";
            string rawPath = reqParts.Length > 1 ? reqParts[1] : "/";
            int q = rawPath.IndexOf('?');
            string path = q >= 0 ? rawPath.Substring(0, q) : rawPath;
            string query = q >= 0 ? rawPath.Substring(q + 1) : "";

            int contentLength = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0 && lines[i].Substring(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(lines[i].Substring(colon + 1).Trim(), out contentLength);
                }
            }

            string body = "";
            if (contentLength > 0)
            {
                if (contentLength > 1048576) throw new InvalidDataException("Body too large");
                byte[] buf = new byte[contentLength];
                int alreadyHave = Math.Min(contentLength, totalRead - headerEnd);
                if (alreadyHave > 0)
                {
                    Buffer.BlockCopy(allBytes, headerEnd, buf, 0, alreadyHave);
                }
                int read = alreadyHave;
                while (read < contentLength)
                {
                    int n = stream.Read(buf, read, contentLength - read);
                    if (n <= 0) break;
                    read += n;
                }
                body = Encoding.UTF8.GetString(buf, 0, read);
            }
            return (method, path, query, body);
        }

        private static void WriteJsonResponse(NetworkStream stream, int status, object obj)
        {
            string json = JsonSerializer.Serialize(obj);
            byte[] payload = Encoding.UTF8.GetBytes(json);
            string reason = status == 200 ? "OK" : (status == 400 ? "Bad Request" : (status == 404 ? "Not Found" : "Error"));
            string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
            byte[] headBytes = Encoding.ASCII.GetBytes(head);
            stream.Write(headBytes, 0, headBytes.Length);
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }

        private static string? GetString(JsonElement el, string prop) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static int? GetInt(JsonElement el, string prop) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;

        private static long? GetLong(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Number)
            {
                return null;
            }
            if (v.TryGetInt64(out long l)) return l;
            if (v.TryGetDouble(out double d) && double.IsFinite(d)) return (long)Math.Round(d);
            return null;
        }

        private static double? GetDouble(JsonElement el, string prop) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) ? d : null;

        private static bool? GetBool(JsonElement el, string prop)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return null;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            return null;
        }

        private static Dictionary<string, string>? GetHeaders(JsonElement el)
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty("headers", out var h) || h.ValueKind != JsonValueKind.Object) return null;
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in h.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String) dict[p.Name] = p.Value.GetString() ?? "";
            }
            return dict;
        }
    }
}
