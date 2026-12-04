using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VetroAudioBridge
{
    internal static class DebugLog
    {
        private const int MaxRingEvents = 400;
        private const int MaxJsonlBytes = 180 * 1024;
        private const int MaxCrashBytes = 32 * 1024;
        private const int MaxSessionSummaryBytes = 96 * 1024;

        private static readonly object _lock = new object();
        private static readonly List<object> _ring = new List<object>(MaxRingEvents);
        private static readonly List<string> _pendingLines = new List<string>(32);
        private static readonly long _startTickMs = Environment.TickCount64;

        private static string? _stateDir;
        private static volatile bool _debugEnabled;
        private static long _lastFlushTickMs = Environment.TickCount64;

        private static readonly Regex UrlRe = new Regex(@"https?://[^\s""'<>]+", RegexOptions.Compiled);
        private static readonly Regex AuthHdrRe = new Regex(@"(?i)(authorization|cookie|set-cookie)\s*([:=])\s*[^\r\n]+", RegexOptions.Compiled);
        private static readonly Regex QuerySecretRe = new Regex(@"(?i)([?&](?:token|key|apikey|api_key|auth|sig|signature|pass|password|secret)=)[^&\s""']+", RegexOptions.Compiled);
        private static readonly Regex SessionTokenRe = new Regex(@"/s/[0-9a-fA-F]{32}/", RegexOptions.Compiled);
        private static readonly Regex Ip192Re = new Regex(@"\b192\.168\.\d{1,3}\.\d{1,3}\b", RegexOptions.Compiled);
        private static readonly Regex Ip10Re = new Regex(@"\b10\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", RegexOptions.Compiled);
        private static readonly Regex Ip172Re = new Regex(@"\b172\.(?:1[6-9]|2\d|3[0-1])\.\d{1,3}\.\d{1,3}\b", RegexOptions.Compiled);
        private static readonly Regex MacRe = new Regex(@"\b(?:[0-9a-fA-F]{2}[:-]){5}[0-9a-fA-F]{2}\b", RegexOptions.Compiled);

        public static bool IsDebugEnabled => _debugEnabled;
        public static string? StateDir => _stateDir;

        public static void Initialize(string? stateDir, bool debugEnabled)
        {
            lock (_lock)
            {
                _stateDir = string.IsNullOrWhiteSpace(stateDir) ? null : stateDir.Trim();
                if (!string.IsNullOrEmpty(_stateDir))
                {
                    try { Directory.CreateDirectory(_stateDir); } catch { _stateDir = null; }
                }
                _debugEnabled = debugEnabled;
                _lastFlushTickMs = Environment.TickCount64;
            }
        }

        public static void SetDebugEnabled(bool enabled)
        {
            lock (_lock)
            {
                _debugEnabled = enabled;
            }
            RecordEvent("debug", "mode", new { enabled });
            Flush();
        }

        public static void RecordEvent(string category, string name, object? data = null, string? sessionId = null, bool verboseOnly = false)
        {
            if (verboseOnly && !_debugEnabled) return;

            long nowTick = Environment.TickCount64;
            var entry = new
            {
                tsUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                uptimeMs = Math.Max(0L, nowTick - _startTickMs),
                cat = category,
                evt = name,
                sid = sessionId,
                data
            };

            string? jsonLine = null;
            if (_debugEnabled && !string.IsNullOrEmpty(_stateDir))
            {
                try { jsonLine = RedactString(JsonSerializer.Serialize(entry)); } catch { jsonLine = null; }
            }

            lock (_lock)
            {
                if (_ring.Count >= MaxRingEvents)
                {
                    _ring.RemoveAt(0);
                }
                _ring.Add(entry);

                if (jsonLine != null && _debugEnabled && !string.IsNullOrEmpty(_stateDir))
                {
                    _pendingLines.Add(jsonLine);
                    if (!verboseOnly || _pendingLines.Count >= 16 || (nowTick - _lastFlushTickMs) >= 3000)
                    {
                        FlushLocked();
                    }
                }
            }
        }

        public static void Flush()
        {
            lock (_lock)
            {
                FlushLocked();
            }
        }

        private static void FlushLocked()
        {
            _lastFlushTickMs = Environment.TickCount64;
            if (_pendingLines.Count == 0 || string.IsNullOrEmpty(_stateDir))
            {
                _pendingLines.Clear();
                return;
            }
            try
            {
                string logPath = Path.Combine(_stateDir, "daemon-events.jsonl");
                if (File.Exists(logPath))
                {
                    var fi = new FileInfo(logPath);
                    if (fi.Length >= MaxJsonlBytes)
                    {
                        string prevPath = logPath + ".prev";
                        File.Move(logPath, prevPath, overwrite: true);
                    }
                }
                File.AppendAllLines(logPath, _pendingLines, Encoding.UTF8);
            }
            catch
            {
                // Best-effort diagnostics must never impact audio playback
            }
            finally
            {
                _pendingLines.Clear();
            }
        }

        public static object[] GetRecentEvents(int max = MaxRingEvents)
        {
            lock (_lock)
            {
                int count = _ring.Count;
                int take = Math.Clamp(max, 1, MaxRingEvents);
                if (count <= take) return _ring.ToArray();
                var res = new object[take];
                _ring.CopyTo(count - take, res, 0, take);
                return res;
            }
        }

        public static void PersistLastSessionSummary(object summary)
        {
            string? dir;
            lock (_lock) { dir = _stateDir; }
            if (string.IsNullOrEmpty(dir)) return;

            try
            {
                string json = JsonSerializer.Serialize(summary);
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                if (bytes.Length > MaxSessionSummaryBytes)
                {
                    // Trim safely while keeping valid JSON if unexpectedly huge
                    var trimmed = new
                    {
                        truncated = true,
                        originalBytes = bytes.Length,
                        tsUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        preview = RedactString(json.Substring(0, Math.Min(json.Length, 48000)))
                    };
                    json = JsonSerializer.Serialize(trimmed);
                }
                else
                {
                    json = RedactString(json);
                }

                string target = Path.Combine(dir, "last-session-debug.json");
                string tmp = target + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                File.Move(tmp, target, overwrite: true);
            }
            catch
            {
                // Best-effort diagnostics only
            }
        }

        public static void WriteCrashLog(string source, Exception? ex, string? message = null)
        {
            string? dir;
            lock (_lock) { dir = _stateDir; }
            if (string.IsNullOrEmpty(dir)) return;

            try
            {
                string ts = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                string body = ex != null
                    ? $"{ex.GetType().FullName}: {ex.Message}\n{ex.StackTrace}"
                    : (message ?? "Unknown error");
                string line = $"[{ts}] [{source}] {RedactString(body)}\n";
                string crashPath = Path.Combine(dir, "daemon-crash.log");
                if (File.Exists(crashPath))
                {
                    var fi = new FileInfo(crashPath);
                    if (fi.Length > MaxCrashBytes)
                    {
                        string existing = File.ReadAllText(crashPath, Encoding.UTF8);
                        if (existing.Length > MaxCrashBytes / 2)
                        {
                            existing = existing.Substring(existing.Length - (MaxCrashBytes / 2));
                        }
                        File.WriteAllText(crashPath, existing + line, new UTF8Encoding(false));
                        return;
                    }
                }
                File.AppendAllText(crashPath, line, new UTF8Encoding(false));
            }
            catch
            {
            }
        }

        public static object RedactUrlFingerprint(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return new { scheme = "none", hostCategory = "unknown", hostHash = "", ext = "", hasQuery = false, queryParamCount = 0 };
            }

            string trimmed = url.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
            {
                string fileExt = ExtractSafeExt(trimmed);
                return new { scheme = "file", hostCategory = "file", hostHash = "", ext = fileExt, hasQuery = false, queryParamCount = 0 };
            }

            string scheme = (uri.Scheme ?? "unknown").ToLowerInvariant();
            if (scheme == "file")
            {
                return new { scheme = "file", hostCategory = "file", hostHash = "", ext = ExtractSafeExt(uri.AbsolutePath), hasQuery = false, queryParamCount = 0 };
            }

            string host = (uri.Host ?? "").ToLowerInvariant();
            string hostCat = ClassifyHost(host);
            string hostHash = Hash8(host);
            string ext = ExtractSafeExt(uri.AbsolutePath);
            string q = uri.Query ?? "";
            bool hasQuery = q.Length > 1;
            int qCount = 0;
            if (hasQuery)
            {
                string[] parts = q.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
                qCount = parts.Length;
            }
            return new { scheme, hostCategory = hostCat, hostHash, ext, hasQuery, queryParamCount = qCount };
        }

        private static string ClassifyHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return "unknown";
            if (host == "127.0.0.1" || host == "localhost" || host == "::1") return "loopback";
            if (host.StartsWith("192.168.", StringComparison.Ordinal) ||
                host.StartsWith("10.", StringComparison.Ordinal) ||
                Ip172Re.IsMatch(host) ||
                host.EndsWith(".local", StringComparison.Ordinal))
            {
                return "lan";
            }
            return "remote";
        }

        private static string Hash8(string input)
        {
            if (string.IsNullOrEmpty(input)) return "";
            using var sha = SHA256.Create();
            byte[] digest = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(digest).ToLowerInvariant().Substring(0, 8);
        }

        private static string ExtractSafeExt(string? path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext.Length >= 2 && ext.Length <= 8)
                {
                    for (int i = 1; i < ext.Length; i++)
                    {
                        if (!char.IsLetterOrDigit(ext[i])) return "";
                    }
                    return ext;
                }
            }
            catch { }
            return "";
        }

        public static string RedactString(string? text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            string s = text;
            s = UrlRe.Replace(s, "[REDACTED_URL]");
            s = AuthHdrRe.Replace(s, "$1$2 [REDACTED]");
            s = QuerySecretRe.Replace(s, "$1[REDACTED]");
            s = SessionTokenRe.Replace(s, "/s/[REDACTED_TOKEN]/");
            s = Ip192Re.Replace(s, "192.168.X.X");
            s = Ip10Re.Replace(s, "10.X.X.X");
            s = Ip172Re.Replace(s, "172.X.X.X");
            s = MacRe.Replace(s, "XX:XX:XX:XX:XX:XX");
            return s;
        }

        public static double? ReadProcUptimeSec()
        {
            try
            {
                if (!File.Exists("/proc/uptime")) return null;
                string raw = File.ReadAllText("/proc/uptime").Trim();
                int sp = raw.IndexOf(' ');
                string first = sp > 0 ? raw.Substring(0, sp) : raw;
                if (double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
                {
                    return Math.Round(sec, 3);
                }
            }
            catch { }
            return null;
        }

        public static object CaptureKernelAudioDmesg(int maxLines = 120)
        {
            int clamped = Math.Clamp(maxLines, 10, 250);
            string utcIso = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            double? uptime = ReadProcUptimeSec();
            if (!OperatingSystem.IsLinux())
            {
                return new { ok = false, rc = -1, utcIso, uptimeSec = uptime, lines = Array.Empty<string>() };
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "/bin/sh",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(
                    "dmesg 2>/dev/null | grep -iE 'ADBG|AV_SYNC|Codec\\[|UnderFlw|FirstFeed|MCH PCM|dev\\[7\\]|comprC2D|DEC1|earc|spdif|hdmi|arc|sdp_alsa|IsrI2sTx4|pass.?through|edid|cec|(^|[^a-z])oom([^a-z]|$)|killed process|segfault|uep|selp|smack|audio-bridge|dotnet' | tail -n " + clamped);

                using var p = new Process { StartInfo = psi };
                p.Start();
                string stdout = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(2500))
                {
                    try { p.Kill(true); } catch { }
                    return new { ok = false, rc = -1, utcIso, uptimeSec = uptime, lines = Array.Empty<string>() };
                }
                string clean = RedactString(stdout);
                string[] lines = clean.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                return new { ok = p.ExitCode == 0, rc = p.ExitCode, utcIso, uptimeSec = uptime, lines };
            }
            catch (Exception ex)
            {
                return new { ok = false, rc = -1, utcIso, uptimeSec = uptime, error = RedactString(ex.Message), lines = Array.Empty<string>() };
            }
        }
    }
}
