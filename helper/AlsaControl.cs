using System;
using System.Diagnostics;

namespace VetroAudioBridge
{
    internal static class AlsaControl
    {
        private static readonly object _alsaLock = new object();
        private static volatile bool _routeActive;

        public static bool IsRouteActive => _routeActive;

        public static string RunAmixer(string args, out int exitCode)
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "amixer",
                    Arguments = "-c 0 " + args,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            p.Start();
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(4000))
            {
                try { p.Kill(true); } catch { }
                exitCode = -1;
                return stdout + "\n" + stderr;
            }
            exitCode = p.ExitCode;
            return stdout + (string.IsNullOrEmpty(stderr) ? "" : ("\n" + stderr));
        }

        public static void ActivateDec1()
        {
            lock (_alsaLock)
            {
                RunAmixer("cset numid=92 11", out int rc1);
                if (rc1 != 0)
                {
                    throw new InvalidOperationException("Failed to set ALSA numid=92=11 (rc=" + rc1 + ")");
                }
                RunAmixer("cset numid=37 off", out int rc2);
                if (rc2 != 0)
                {
                    // Always restore before throwing
                    RestoreBestEffortLocked();
                    throw new InvalidOperationException("Failed to set ALSA numid=37=off (rc=" + rc2 + ")");
                }
                _routeActive = true;
            }
        }

        public static void Restore()
        {
            lock (_alsaLock)
            {
                RestoreBestEffortLocked();
            }
        }

        private static void RestoreBestEffortLocked()
        {
            try { RunAmixer("cset numid=37 on", out _); } catch { }
            try { RunAmixer("cset numid=40 0", out _); } catch { }
            _routeActive = false;
        }

        public static object ReadStatus()
        {
            string s92 = "", s37 = "", s40 = "";
            try { s92 = RunAmixer("cget numid=92", out _); } catch { }
            try { s37 = RunAmixer("cget numid=37", out _); } catch { }
            try { s40 = RunAmixer("cget numid=40", out _); } catch { }
            return new
            {
                routeActive = _routeActive,
                sourceSelect = ExtractValue(s92),
                mainOutMute = ExtractValue(s37),
                disconnect = ExtractValue(s40)
            };
        }

        private static string ExtractValue(string text)
        {
            int idx = text.LastIndexOf("values=", StringComparison.Ordinal);
            if (idx < 0) return "unknown";
            int end = text.IndexOfAny(new[] { '\r', '\n' }, idx);
            string val = end > idx ? text.Substring(idx + 7, end - (idx + 7)) : text.Substring(idx + 7);
            return val.Trim();
        }
    }
}
