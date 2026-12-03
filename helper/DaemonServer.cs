using System;
using System.Collections.Generic;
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
        private readonly object _sessionLock = new object();
        private readonly CancellationTokenSource _shutdownCts = new CancellationTokenSource();

        private PlaybackSession? _session;
        private PlaybackSession? _openingSession;
        private long _openGeneration;
        private long _lastActivityTickMs = Environment.TickCount64;
        private TcpListener? _listener;

        public DaemonServer(int port, int idleTimeoutSec)
        {
            _port = port;
            _idleTimeoutSec = Math.Clamp(idleTimeoutSec, 5, 3600);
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

            using var watchdogTimer = new Timer(_ => CheckWatchdogAndIdle(), null, 1000, 1000);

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
                if (AlsaControl.IsRouteActive)
                {
                    AlsaControl.Restore();
                }
                try { _listener.Stop(); } catch { }
            }
            return 0;
        }

        private void CheckWatchdogAndIdle()
        {
            long now = Environment.TickCount64;
            bool shouldExit = false;

            lock (_sessionLock)
            {
                if (_session != null)
                {
                    long idleSessionMs = now - _session.LastActivityTickMs;
                    // 8s heartbeat watchdog while playing (stops & restores ALSA if client crashed/exited)
                    if (idleSessionMs > 8500)
                    {
                        StopActiveSessionLocked();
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
                _shutdownCts.Cancel();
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
                try { _session.Dispose(); } catch { }
                _session = null;
            }
            else if (forceAlsaRestore || AlsaControl.IsRouteActive)
            {
                AlsaControl.Restore();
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
                    var (method, path, bodyText) = ReadHttpRequest(stream);
                    if (string.IsNullOrEmpty(method)) return;

                    Volatile.Write(ref _lastActivityTickMs, Environment.TickCount64);
                    var (status, jsonObj) = Dispatch(method, path, bodyText);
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

        private (int status, object body) Dispatch(string method, string path, string bodyText)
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
                return (200, new
                {
                    ok = true,
                    pid = Environment.ProcessId,
                    alsa = AlsaControl.ReadStatus(),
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
                    res = s.Open(url, headers, streamIndex, audioOrdinal, startPos, paused, gainDb, outputMode, avOffsetMs, gainTrimDb);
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
                return (200, s.UpdateConfig(GetString(json, "outputMode"), GetInt(json, "avOffsetMs"), GetDouble(json, "gainTrimDb")));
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

            if (method == "POST" && path == "/internal/shutdown")
            {
                StopActiveSession();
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

        private static (string method, string path, string body) ReadHttpRequest(NetworkStream stream)
        {
            var headerBytes = new List<byte>(512);
            int b;
            while ((b = stream.ReadByte()) >= 0)
            {
                headerBytes.Add((byte)b);
                int n = headerBytes.Count;
                if (n >= 4 &&
                    headerBytes[n - 4] == '\r' && headerBytes[n - 3] == '\n' &&
                    headerBytes[n - 2] == '\r' && headerBytes[n - 1] == '\n')
                {
                    break;
                }
                if (n > 32768) throw new InvalidDataException("Headers too large");
            }
            if (headerBytes.Count == 0) return ("", "", "");

            string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return ("", "", "");

            string[] reqParts = lines[0].Split(' ');
            string method = reqParts.Length > 0 ? reqParts[0].ToUpperInvariant() : "";
            string rawPath = reqParts.Length > 1 ? reqParts[1] : "/";
            int q = rawPath.IndexOf('?');
            string path = q >= 0 ? rawPath.Substring(0, q) : rawPath;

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
                int read = 0;
                while (read < contentLength)
                {
                    int n = stream.Read(buf, read, contentLength - read);
                    if (n <= 0) break;
                    read += n;
                }
                body = Encoding.UTF8.GetString(buf, 0, read);
            }
            return (method, path, body);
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

        private static long? GetLong(JsonElement el, string prop) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long l) ? l : null;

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
