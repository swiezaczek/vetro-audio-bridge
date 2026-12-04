using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace VetroAudioBridge
{
    internal static class AlsaControl
    {
        private const string CtrlSourceSelect = "name=main out source select";
        private const string CtrlMainMute = "name=main out mute";
        private const string CtrlSourceDisconnect = "name=main out source disconnect";
        private const string CtrlEarcEnable = "name=earc out enable";
        private const string CtrlArcEnable = "name=arc out enable";
        private const string CtrlSpdifFormat = "name=spdif out format";
        private const string CtrlPassThrough = "name=pass through out";

        private static readonly Regex EnumItemRe = new Regex(@"Item\s+#(\d+)\s+'([^']+)'", RegexOptions.Compiled);
        private static readonly object _alsaLock = new object();
        private static volatile bool _routeActive;
        private static volatile bool _earcActive;

        private static bool _indicesResolved;
        private static string _dec1Idx = "11";
        private static string _pcmFormatIdx = "3";
        private static string _mchPcmFormatIdx = "7";
        private static Dictionary<string, string> _spdifFormatLabels = new Dictionary<string, string>();

        private static bool _savedDigitalState;
        private static string? _prevSpdifFormat;
        private static string? _prevPassThrough;
        private static object? _cachedStatus;
        private static long _cachedStatusTickMs;
        private static string _lastArcEnabled = "off";
        private static string _lastSpdifLabel = "PCM";
        private static string _lastPassThrough = "off";

        private static object? _lastResolveInfo;
        private static object? _lastBeforeActivate;
        private static object? _lastAfterActivate;
        private static object? _lastRestoreInfo;
        private static readonly List<object> _recentAlsaErrors = new List<object>(16);

        public static bool IsRouteActive => _routeActive;
        public static bool IsEarcActive => _earcActive;

        private static void RecordAlsaErrorLocked(string op, string control, int rc, string detail)
        {
            var errObj = new
            {
                tsUtc = DateTime.UtcNow.ToString("O"),
                op,
                control,
                rc,
                detail = DebugLog.RedactString(detail)
            };
            if (_recentAlsaErrors.Count >= 16) _recentAlsaErrors.RemoveAt(0);
            _recentAlsaErrors.Add(errObj);
            DebugLog.RecordEvent("alsa", "error", errObj);
        }

        private static string ExecuteAmixer(ProcessStartInfo psi, out int exitCode)
        {
            using var p = new Process { StartInfo = psi };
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

        public static string RunAmixer(string args, out int exitCode)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "amixer",
                Arguments = "-c 0 " + args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            return ExecuteAmixer(psi, out exitCode);
        }

        public static string RunAmixerArgs(out int exitCode, params string[] args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "amixer",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("0");
            for (int i = 0; i < args.Length; i++)
            {
                psi.ArgumentList.Add(args[i]);
            }
            return ExecuteAmixer(psi, out exitCode);
        }

        private static Dictionary<string, string> ParseEnumItems(string text)
        {
            var map = new Dictionary<string, string>();
            foreach (Match m in EnumItemRe.Matches(text ?? ""))
            {
                map[m.Groups[1].Value] = m.Groups[2].Value;
            }
            return map;
        }

        private static string? FindIndexByLabel(Dictionary<string, string> items, string targetLabel)
        {
            foreach (var kv in items)
            {
                if (string.Equals(kv.Value.Trim(), targetLabel, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Key;
                }
            }
            return null;
        }

        private static void EnsureIndicesResolvedLocked()
        {
            if (_indicesResolved) return;
            try
            {
                string srcOut = RunAmixerArgs(out int srcRc, "cget", CtrlSourceSelect);
                if (srcRc == 0)
                {
                    var srcItems = ParseEnumItems(srcOut);
                    string? foundDec1 = FindIndexByLabel(srcItems, "MULTIMEDIA DEC1");
                    if (!string.IsNullOrEmpty(foundDec1))
                    {
                        _dec1Idx = foundDec1;
                    }
                }
                else
                {
                    RecordAlsaErrorLocked("resolve", CtrlSourceSelect, srcRc, srcOut);
                }

                string fmtOut = RunAmixerArgs(out int fmtRc, "cget", CtrlSpdifFormat);
                if (fmtRc == 0)
                {
                    var fmtItems = ParseEnumItems(fmtOut);
                    if (fmtItems.Count > 0)
                    {
                        _spdifFormatLabels = fmtItems;
                        string? foundPcm = FindIndexByLabel(fmtItems, "PCM");
                        if (!string.IsNullOrEmpty(foundPcm)) _pcmFormatIdx = foundPcm;
                        string? foundMch = FindIndexByLabel(fmtItems, "MCH PCM");
                        if (!string.IsNullOrEmpty(foundMch)) _mchPcmFormatIdx = foundMch;
                    }
                    _indicesResolved = true;
                }
                else
                {
                    RecordAlsaErrorLocked("resolve", CtrlSpdifFormat, fmtRc, fmtOut);
                }

                _lastResolveInfo = new
                {
                    tsUtc = DateTime.UtcNow.ToString("O"),
                    indicesResolved = _indicesResolved,
                    dec1Idx = _dec1Idx,
                    pcmFormatIdx = _pcmFormatIdx,
                    mchPcmFormatIdx = _mchPcmFormatIdx,
                    spdifFormatLabels = new Dictionary<string, string>(_spdifFormatLabels),
                    srcRc,
                    fmtRc
                };
                DebugLog.RecordEvent("alsa", "resolve", _lastResolveInfo);
            }
            catch (Exception ex)
            {
                RecordAlsaErrorLocked("resolve", "exception", -1, ex.Message);
            }
        }

        private static string GetControlValue(string controlName)
        {
            try
            {
                string outText = RunAmixerArgs(out int rc, "cget", controlName);
                return rc == 0 ? ExtractValue(outText) : "unknown";
            }
            catch
            {
                return "unknown";
            }
        }

        private static void ApplyDigitalOutputForDec1Locked(bool multiChannel)
        {
            try
            {
                EnsureIndicesResolvedLocked();
                string earc = GetControlValue(CtrlEarcEnable);
                string arc = GetControlValue(CtrlArcEnable);
                bool earcOn = string.Equals(earc, "on", StringComparison.OrdinalIgnoreCase);
                _earcActive = earcOn;
                _lastArcEnabled = arc;
                int ptRc = 0;
                int fmtRc = 0;
                string? targetFmt = null;
                string beforeFmt = GetControlValue(CtrlSpdifFormat);
                string beforePt = GetControlValue(CtrlPassThrough);

                if (earcOn)
                {
                    if (!_savedDigitalState)
                    {
                        _prevSpdifFormat = beforeFmt;
                        _prevPassThrough = beforePt;
                        _savedDigitalState = true;
                    }
                    if (string.Equals(beforePt, "on", StringComparison.OrdinalIgnoreCase))
                    {
                        string ptOut = RunAmixerArgs(out ptRc, "cset", CtrlPassThrough, "off");
                        if (ptRc != 0) RecordAlsaErrorLocked("cset", CtrlPassThrough, ptRc, ptOut);
                    }
                    targetFmt = multiChannel ? _mchPcmFormatIdx : _pcmFormatIdx;
                    if (!string.Equals(beforeFmt, targetFmt, StringComparison.Ordinal))
                    {
                        string fOut = RunAmixerArgs(out fmtRc, "cset", CtrlSpdifFormat, targetFmt);
                        if (fmtRc != 0) RecordAlsaErrorLocked("cset", CtrlSpdifFormat, fmtRc, fOut);
                    }
                    _lastSpdifLabel = _spdifFormatLabels.TryGetValue(targetFmt, out string? ml) ? ml : (multiChannel ? "MCH PCM" : "PCM");
                    _lastPassThrough = "off";
                }
                else if (string.Equals(arc, "on", StringComparison.OrdinalIgnoreCase))
                {
                    bool ptOn = string.Equals(beforePt, "on", StringComparison.OrdinalIgnoreCase);
                    bool notPcm = !string.Equals(beforeFmt, _pcmFormatIdx, StringComparison.Ordinal);
                    targetFmt = _pcmFormatIdx;
                    if (ptOn || notPcm)
                    {
                        if (!_savedDigitalState)
                        {
                            _prevSpdifFormat = beforeFmt;
                            _prevPassThrough = beforePt;
                            _savedDigitalState = true;
                        }
                        if (ptOn)
                        {
                            string ptOut = RunAmixerArgs(out ptRc, "cset", CtrlPassThrough, "off");
                            if (ptRc != 0) RecordAlsaErrorLocked("cset", CtrlPassThrough, ptRc, ptOut);
                        }
                        if (notPcm)
                        {
                            string fOut = RunAmixerArgs(out fmtRc, "cset", CtrlSpdifFormat, _pcmFormatIdx);
                            if (fmtRc != 0) RecordAlsaErrorLocked("cset", CtrlSpdifFormat, fmtRc, fOut);
                        }
                    }
                    _lastSpdifLabel = _spdifFormatLabels.TryGetValue(_pcmFormatIdx, out string? pl) ? pl : "PCM";
                    _lastPassThrough = "off";
                }
                else
                {
                    _lastSpdifLabel = _spdifFormatLabels.TryGetValue(beforeFmt, out string? cl) ? cl : beforeFmt;
                    _lastPassThrough = beforePt;
                }
                DebugLog.RecordEvent("alsa", "digital_sync", new
                {
                    multiChannel,
                    earc,
                    arc,
                    beforeFmt,
                    beforePt,
                    targetFmt,
                    afterLabel = _lastSpdifLabel,
                    afterPt = _lastPassThrough,
                    ptRc,
                    fmtRc,
                    savedDigitalState = _savedDigitalState,
                    prevSpdifFormat = _prevSpdifFormat,
                    prevPassThrough = _prevPassThrough
                });
                UpdateCachedStatusLocked(_routeActive ? _dec1Idx : "unknown", _routeActive ? "off" : "on", "0");
            }
            catch (Exception ex)
            {
                RecordAlsaErrorLocked("digital_sync", "exception", -1, ex.Message);
                UpdateCachedStatusLocked(_routeActive ? _dec1Idx : "unknown", _routeActive ? "off" : "on", "0");
            }
        }

        public static void ActivateDec1(bool multiChannel = true)
        {
            lock (_alsaLock)
            {
                EnsureIndicesResolvedLocked();
                _lastBeforeActivate = new
                {
                    tsUtc = DateTime.UtcNow.ToString("O"),
                    uptimeSec = DebugLog.ReadProcUptimeSec(),
                    sourceSelect = GetControlValue(CtrlSourceSelect),
                    mainOutMute = GetControlValue(CtrlMainMute),
                    disconnect = GetControlValue(CtrlSourceDisconnect),
                    earcEnabled = GetControlValue(CtrlEarcEnable),
                    arcEnabled = GetControlValue(CtrlArcEnable),
                    spdifFormatRaw = GetControlValue(CtrlSpdifFormat),
                    passThrough = GetControlValue(CtrlPassThrough)
                };

                string out1 = RunAmixerArgs(out int rc1, "cset", CtrlSourceSelect, _dec1Idx);
                if (rc1 != 0)
                {
                    RecordAlsaErrorLocked("activate", CtrlSourceSelect, rc1, out1);
                    throw new InvalidOperationException("Failed to set ALSA main out source select=" + _dec1Idx + " (rc=" + rc1 + ")");
                }
                string out2 = RunAmixerArgs(out int rc2, "cset", CtrlMainMute, "off");
                if (rc2 != 0)
                {
                    RecordAlsaErrorLocked("activate", CtrlMainMute, rc2, out2);
                    RestoreBestEffortLocked();
                    throw new InvalidOperationException("Failed to set ALSA main out mute=off (rc=" + rc2 + ")");
                }
                _routeActive = true;
                ApplyDigitalOutputForDec1Locked(multiChannel);
                _lastAfterActivate = new
                {
                    tsUtc = DateTime.UtcNow.ToString("O"),
                    uptimeSec = DebugLog.ReadProcUptimeSec(),
                    multiChannel,
                    rc1,
                    rc2,
                    sourceSelect = _dec1Idx,
                    mainOutMute = "off",
                    earcEnabled = _earcActive ? "on" : "off",
                    arcEnabled = _lastArcEnabled,
                    spdifFormat = _lastSpdifLabel,
                    passThrough = _lastPassThrough
                };
                DebugLog.RecordEvent("alsa", "activate_dec1", new { before = _lastBeforeActivate, after = _lastAfterActivate });
            }
        }

        public static void UpdateOutputMode(bool multiChannel)
        {
            lock (_alsaLock)
            {
                if (_routeActive)
                {
                    ApplyDigitalOutputForDec1Locked(multiChannel);
                }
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
            int muteRc = -1, discRc = -1, fmtRc = 0, ptRc = 0;
            string? restoredFmt = null;
            string? restoredPt = null;
            try
            {
                string mOut = RunAmixerArgs(out muteRc, "cset", CtrlMainMute, "on");
                if (muteRc != 0) RecordAlsaErrorLocked("restore", CtrlMainMute, muteRc, mOut);
            }
            catch (Exception ex) { RecordAlsaErrorLocked("restore", CtrlMainMute, -1, ex.Message); }
            try
            {
                string dOut = RunAmixerArgs(out discRc, "cset", CtrlSourceDisconnect, "0");
                if (discRc != 0) RecordAlsaErrorLocked("restore", CtrlSourceDisconnect, discRc, dOut);
            }
            catch (Exception ex) { RecordAlsaErrorLocked("restore", CtrlSourceDisconnect, -1, ex.Message); }
            if (_savedDigitalState)
            {
                string prevFmt = _prevSpdifFormat ?? "";
                string prevPt = _prevPassThrough ?? "";
                restoredFmt = prevFmt;
                restoredPt = prevPt;
                try
                {
                    if (!string.IsNullOrEmpty(prevFmt) && !string.Equals(prevFmt, "unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        string fOut = RunAmixerArgs(out fmtRc, "cset", CtrlSpdifFormat, prevFmt);
                        if (fmtRc != 0) RecordAlsaErrorLocked("restore", CtrlSpdifFormat, fmtRc, fOut);
                    }
                }
                catch (Exception ex) { RecordAlsaErrorLocked("restore", CtrlSpdifFormat, -1, ex.Message); }
                try
                {
                    if (string.Equals(prevPt, "on", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(prevPt, "off", StringComparison.OrdinalIgnoreCase))
                    {
                        string pOut = RunAmixerArgs(out ptRc, "cset", CtrlPassThrough, prevPt);
                        if (ptRc != 0) RecordAlsaErrorLocked("restore", CtrlPassThrough, ptRc, pOut);
                    }
                }
                catch (Exception ex) { RecordAlsaErrorLocked("restore", CtrlPassThrough, -1, ex.Message); }
                _savedDigitalState = false;
                _prevSpdifFormat = null;
                _prevPassThrough = null;
            }
            _routeActive = false;
            _lastRestoreInfo = new
            {
                tsUtc = DateTime.UtcNow.ToString("O"),
                uptimeSec = DebugLog.ReadProcUptimeSec(),
                muteRc,
                discRc,
                fmtRc,
                ptRc,
                restoredFmt,
                restoredPt,
                afterSourceSelect = GetControlValue(CtrlSourceSelect),
                afterMainOutMute = GetControlValue(CtrlMainMute),
                afterSpdifFormat = GetControlValue(CtrlSpdifFormat),
                afterPassThrough = GetControlValue(CtrlPassThrough)
            };
            DebugLog.RecordEvent("alsa", "restore", _lastRestoreInfo);
            UpdateCachedStatusLocked("disconnected", "on", "0");
        }

        private static void UpdateCachedStatusLocked(string src, string mute, string disc)
        {
            _cachedStatus = new
            {
                routeActive = _routeActive,
                sourceSelect = src,
                mainOutMute = mute,
                disconnect = disc,
                earcEnabled = _earcActive ? "on" : "off",
                arcEnabled = _lastArcEnabled,
                spdifFormat = _lastSpdifLabel,
                passThrough = _lastPassThrough
            };
            _cachedStatusTickMs = Environment.TickCount64;
        }

        public static object GetCachedStatus()
        {
            lock (_alsaLock)
            {
                if (_cachedStatus != null)
                {
                    return _cachedStatus;
                }
                return new
                {
                    routeActive = _routeActive,
                    sourceSelect = _routeActive ? _dec1Idx : "unknown",
                    mainOutMute = _routeActive ? "off" : "unknown",
                    disconnect = "0",
                    earcEnabled = _earcActive ? "on" : "off",
                    arcEnabled = _lastArcEnabled,
                    spdifFormat = _lastSpdifLabel,
                    passThrough = _lastPassThrough
                };
            }
        }

        public static object ReadStatusCached(int maxAgeMs)
        {
            lock (_alsaLock)
            {
                if (_cachedStatus != null && (Environment.TickCount64 - _cachedStatusTickMs) < maxAgeMs)
                {
                    return _cachedStatus;
                }
            }
            return ReadStatus();
        }

        public static object ReadStatus()
        {
            Dictionary<string, string> labelsSnapshot;
            lock (_alsaLock)
            {
                EnsureIndicesResolvedLocked();
                labelsSnapshot = _spdifFormatLabels;
            }

            string src = GetControlValue(CtrlSourceSelect);
            string mute = GetControlValue(CtrlMainMute);
            string disc = GetControlValue(CtrlSourceDisconnect);
            string earc = GetControlValue(CtrlEarcEnable);
            _earcActive = string.Equals(earc, "on", StringComparison.OrdinalIgnoreCase);
            string arc = GetControlValue(CtrlArcEnable);
            string spdifRaw = GetControlValue(CtrlSpdifFormat);
            string spdifLabel = labelsSnapshot.TryGetValue(spdifRaw, out string? mapped) ? mapped : spdifRaw;
            string pt = GetControlValue(CtrlPassThrough);

            var status = new
            {
                routeActive = _routeActive,
                sourceSelect = src,
                mainOutMute = mute,
                disconnect = disc,
                earcEnabled = earc,
                arcEnabled = arc,
                spdifFormat = spdifLabel,
                passThrough = pt
            };
            lock (_alsaLock)
            {
                _lastArcEnabled = arc;
                _lastSpdifLabel = spdifLabel;
                _lastPassThrough = pt;
                _cachedStatus = status;
                _cachedStatusTickMs = Environment.TickCount64;
            }
            return status;
        }

        public static object CapturePlaybackDiagnosticSnapshot(string tag)
        {
            string utcIso = DateTime.UtcNow.ToString("O");
            double? uptime = DebugLog.ReadProcUptimeSec();
            if (!OperatingSystem.IsLinux())
            {
                return new
                {
                    tag,
                    tsUtc = utcIso,
                    uptimeSec = uptime,
                    routeActive = _routeActive,
                    earcActive = _earcActive,
                    rc = -1,
                    rawSnapshot = "(non-linux host)"
                };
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
                    "CARD=0; if ! amixer -c 0 controls >/dev/null 2>&1; then if amixer -c 1 controls >/dev/null 2>&1; then CARD=1; fi; fi; " +
                    "echo \"card=$CARD\"; " +
                    "for c in 'main out source select' 'main out mute' 'main out source disconnect' 'main out gain' 'speaker out gain' " +
                    "'earc out enable' 'arc out enable' 'arc out dev select' 'spdif out format' 'pass through out' 'all out mute' " +
                    "'hdmi in decoder' 'audio dec1 control' 'audio dec1 avsync' 'audio info dec1 buf total size' 'audio info dec1 buf free size' " +
                    "'audio dec1 playback rate' 'main out current pts'; do " +
                    "amixer -c $CARD cget \"name=$c\" 2>/dev/null || true; " +
                    "done; " +
                    "for n in $(amixer -c $CARD controls 2>/dev/null | grep -iE 'spdiftx|earc|spdif' | cut -d, -f1 | cut -d= -f2 | head -n 16); do " +
                    "amixer -c $CARD cget numid=$n 2>/dev/null || true; " +
                    "done");

                string raw = ExecuteAmixer(psi, out int rc);
                string clean = DebugLog.RedactString(raw);
                if (clean.Length > 16384) clean = clean.Substring(0, 16384) + "\n...(truncated)";
                return new
                {
                    tag,
                    tsUtc = utcIso,
                    uptimeSec = uptime,
                    routeActive = _routeActive,
                    earcActive = _earcActive,
                    rc,
                    rawSnapshot = clean
                };
            }
            catch (Exception ex)
            {
                return new
                {
                    tag,
                    tsUtc = utcIso,
                    uptimeSec = uptime,
                    routeActive = _routeActive,
                    earcActive = _earcActive,
                    rc = -1,
                    error = DebugLog.RedactString(ex.Message),
                    rawSnapshot = ""
                };
            }
        }

        public static object GetDebugSummary()
        {
            lock (_alsaLock)
            {
                return new
                {
                    routeActive = _routeActive,
                    earcActive = _earcActive,
                    indicesResolved = _indicesResolved,
                    dec1Idx = _dec1Idx,
                    pcmFormatIdx = _pcmFormatIdx,
                    mchPcmFormatIdx = _mchPcmFormatIdx,
                    spdifFormatLabels = new Dictionary<string, string>(_spdifFormatLabels),
                    savedDigitalState = _savedDigitalState,
                    prevSpdifFormat = _prevSpdifFormat,
                    prevPassThrough = _prevPassThrough,
                    lastResolve = _lastResolveInfo,
                    lastBeforeActivate = _lastBeforeActivate,
                    lastAfterActivate = _lastAfterActivate,
                    lastRestore = _lastRestoreInfo,
                    recentErrors = _recentAlsaErrors.ToArray(),
                    cachedStatus = _cachedStatus
                };
            }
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
