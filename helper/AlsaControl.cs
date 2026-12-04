using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace VetroAudioBridge
{
    internal enum TvDspGuardMode
    {
        Full = 0,
        KeepTone = 1,
        Off = 2
    }

    internal static class AlsaControl
    {
        private const string CtrlSourceSelect = "name=main out source select";
        private const string CtrlMainMute = "name=main out mute";
        private const string CtrlSourceDisconnect = "name=main out source disconnect";
        private const string CtrlEarcEnable = "name=earc out enable";
        private const string CtrlArcEnable = "name=arc out enable";
        private const string CtrlSpdifFormat = "name=spdif out format";
        private const string CtrlPassThrough = "name=pass through out";
        private const string CtrlSymphonyEnable = "name=symphony sound enable";
        private const string CtrlWifiSpeakerConnected = "name=wifi speaker connected";
        private const string CtrlBtKernelOutEnable = "name=bt kernel out buffer enable";
        private const string CtrlSpeakerOutMute = "name=speaker out mute";
        private const string CtrlDnseSceneInfo = "name=dnse scene info";

        private const string AvocDest = "org.tizen.tv.avoc";
        private const string AvocPath = "/org/tizen/tv/avoc";
        private const string AvocIface = "org.tizen.tv.avoc.AvOutputControl";
        private const string VconfSpeakerSelectionKey = "file/private/sound/feature/SpeakerSelection";

        private static readonly Regex EnumItemRe = new Regex(@"Item\s+#(\d+)\s+'([^']+)'", RegexOptions.Compiled);
        private static readonly Regex AvocTwoIntRe = new Regex(@"^\s*[ui]{2}\s+(-?\d+)\s+(-?\d+)\b", RegexOptions.Compiled | RegexOptions.Multiline);
        private static readonly Regex AvocOneIntRe = new Regex(@"^\s*[ui]\s+(-?\d+)\b", RegexOptions.Compiled | RegexOptions.Multiline);
        private static readonly Regex VconfIntRe = new Regex(@"value\s*=\s*(-?\d+)\b", RegexOptions.Compiled);
        private static readonly object _alsaLock = new object();
        private static volatile bool _routeActive;
        private static volatile bool _earcActive;
        private static volatile bool _arcActive;
        private static volatile int _speakerSelection = -1;
        private static volatile bool _tvDspGuardEngaged;
        private static volatile bool _standaloneTvSpeakers;

        private static TvDspGuardMode _engagedTvDspMode = TvDspGuardMode.Off;
        private static bool _engagedTvDspBitExact;
        private static bool _tvDspSoundModeForced;
        private static object? _lastTvDspGuardInfo;
        private static object? _lastTvDspRestoreInfo;

        [DllImport("libcapi-media-sound-manager-tv.so.0", EntryPoint = "sound_manager_get_speaker_selection", CallingConvention = CallingConvention.Cdecl)]
        private static extern int NativeGetSpeakerSelection(out int speakerSelection);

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
        public static bool IsArcActive => _arcActive;
        public static int SpeakerSelection => _speakerSelection;
        public static bool IsExternalAudioActive => ComputeExternalAudioActive(_earcActive, _arcActive, _speakerSelection);
        public static bool IsTvDspGuardEngaged => _tvDspGuardEngaged;
        public static bool IsStandaloneTvSpeakers => _standaloneTvSpeakers;

        internal static bool ComputeExternalAudioActive(bool earcActive, bool arcActive, int speakerSelection) =>
            earcActive || arcActive || speakerSelection > 0;

        public static TvDspGuardMode ParseTvDspGuardMode(string? s) =>
            string.Equals(s, "keep-tone", StringComparison.OrdinalIgnoreCase) ? TvDspGuardMode.KeepTone :
            (string.Equals(s, "off", StringComparison.OrdinalIgnoreCase) ? TvDspGuardMode.Off : TvDspGuardMode.Full);

        public static string FormatTvDspGuardMode(TvDspGuardMode m) => m switch
        {
            TvDspGuardMode.KeepTone => "keep-tone",
            TvDspGuardMode.Off => "off",
            _ => "full"
        };

        internal static bool ShouldForceStandardMode(TvDspGuardMode mode, bool isBitExact) =>
            mode == TvDspGuardMode.Full || (mode == TvDspGuardMode.KeepTone && isBitExact);

        internal static bool TryParseAvocIntReply(string? text, out int value, out int rc)
        {
            value = -1;
            rc = -1;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var m2 = AvocTwoIntRe.Match(text);
            if (m2.Success &&
                int.TryParse(m2.Groups[1].Value, out int v2) &&
                int.TryParse(m2.Groups[2].Value, out int r2))
            {
                value = v2;
                rc = r2;
                return r2 == 0;
            }
            var m1 = AvocOneIntRe.Match(text);
            if (m1.Success && int.TryParse(m1.Groups[1].Value, out int v1))
            {
                value = v1;
                rc = 0;
                return true;
            }
            return false;
        }

        internal static bool ParseVconfIntValue(string? text, out int value)
        {
            value = -1;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var m = VconfIntRe.Match(text);
            return m.Success && int.TryParse(m.Groups[1].Value, out value);
        }

        internal static bool EvaluateAlsaSpeakerFallback(string earc, string arc, string symphony, string wifiConnected, string btEnable, string speakerMute)
        {
            return string.Equals(earc, "off", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(arc, "off", StringComparison.OrdinalIgnoreCase) &&
                   !string.Equals(symphony, "on", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(wifiConnected, "0", StringComparison.Ordinal) &&
                   !string.Equals(btEnable, "on", StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(speakerMute, "off", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool TryParseDnseSceneFirstValue(string? valueStr, out int sceneVal)
        {
            sceneVal = -1;
            if (string.IsNullOrWhiteSpace(valueStr)) return false;
            string trimmed = valueStr.Trim();
            int commaIdx = trimmed.IndexOf(',');
            string firstToken = commaIdx >= 0 ? trimmed.Substring(0, commaIdx).Trim() : trimmed;
            return int.TryParse(firstToken, out sceneVal);
        }

        private static int ReadDnseSceneLiveLocked()
        {
            string raw = GetControlValue(CtrlDnseSceneInfo);
            return TryParseDnseSceneFirstValue(raw, out int val) ? val : -1;
        }

        private static string ExecuteProcess(string fileName, int timeoutMs, out int exitCode, params string[] args)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            for (int i = 0; i < args.Length; i++) psi.ArgumentList.Add(args[i]);
            using var p = new Process { StartInfo = psi };
            p.Start();
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(true); } catch { }
                try { System.Threading.Tasks.Task.WhenAll(outTask, errTask).Wait(250); } catch { }
                exitCode = -1;
                string toOut = outTask.IsCompletedSuccessfully ? outTask.Result : "";
                string toErr = errTask.IsCompletedSuccessfully ? errTask.Result : "";
                return toOut + (string.IsNullOrEmpty(toErr) ? "" : ("\n" + toErr));
            }
            try { System.Threading.Tasks.Task.WhenAll(outTask, errTask).Wait(500); } catch { }
            string stdout = outTask.IsCompletedSuccessfully ? outTask.Result : "";
            string stderr = errTask.IsCompletedSuccessfully ? errTask.Result : "";
            exitCode = p.ExitCode;
            return stdout + (string.IsNullOrEmpty(stderr) ? "" : ("\n" + stderr));
        }

        private static string RunBusctlAvoc(out int exitCode, params string[] methodAndArgs)
        {
            var args = new string[methodAndArgs.Length + 5];
            args[0] = "--timeout=2";
            args[1] = "call";
            args[2] = AvocDest;
            args[3] = AvocPath;
            args[4] = AvocIface;
            for (int i = 0; i < methodAndArgs.Length; i++) args[i + 5] = methodAndArgs[i];
            return ExecuteProcess("busctl", 3000, out exitCode, args);
        }

        private static bool IsStandaloneTvSpeakersLocked(out string source, out int speakerSelection)
        {
            speakerSelection = -1;
            if (!OperatingSystem.IsLinux())
            {
                source = "non_linux";
                return false;
            }
            try
            {
                int rc = NativeGetSpeakerSelection(out int sel);
                if (rc == 0)
                {
                    speakerSelection = sel;
                    source = "capi";
                    return sel == 0;
                }
            }
            catch
            {
                // Fallback to vconftool
            }
            try
            {
                string vcOut = ExecuteProcess("vconftool", 2000, out int vcRc, "get", VconfSpeakerSelectionKey);
                if (vcRc == 0 && ParseVconfIntValue(vcOut, out int sel))
                {
                    speakerSelection = sel;
                    source = "vconf";
                    return sel == 0;
                }
            }
            catch
            {
                // Fallback to verified Card 0 ALSA fail-closed check
            }
            string earc = GetControlValue(CtrlEarcEnable);
            string arc = GetControlValue(CtrlArcEnable);
            string symphony = GetControlValue(CtrlSymphonyEnable);
            string wifi = GetControlValue(CtrlWifiSpeakerConnected);
            string bt = GetControlValue(CtrlBtKernelOutEnable);
            string spkMute = GetControlValue(CtrlSpeakerOutMute);
            source = "alsa_fallback";
            bool ok = EvaluateAlsaSpeakerFallback(earc, arc, symphony, wifi, bt, spkMute);
            speakerSelection = ok ? 0 : -1;
            return ok;
        }

        private static void ApplyTvDspGuardLocked(TvDspGuardMode mode, bool isBitExact)
        {
            if (mode == TvDspGuardMode.Off)
            {
                bool standaloneOff = IsStandaloneTvSpeakersLocked(out _, out int spkSelOff);
                _standaloneTvSpeakers = standaloneOff;
                _speakerSelection = spkSelOff;
                if (_tvDspGuardEngaged)
                {
                    RestoreTvDspGuardLocked(force: false);
                }
                return;
            }

            bool wantForceStandard = ShouldForceStandardMode(mode, isBitExact);
            if (_tvDspGuardEngaged &&
                _engagedTvDspMode == mode &&
                _engagedTvDspBitExact == isBitExact &&
                _tvDspSoundModeForced == wantForceStandard)
            {
                return;
            }

            bool standalone = IsStandaloneTvSpeakersLocked(out string spkSource, out int spkSel);
            _standaloneTvSpeakers = standalone;
            _speakerSelection = spkSel;
            if (!standalone)
            {
                if (_tvDspGuardEngaged)
                {
                    RestoreTvDspGuardLocked(force: false);
                }
                _lastTvDspGuardInfo = new
                {
                    tsUtc = DateTime.UtcNow.ToString("O"),
                    mode = FormatTvDspGuardMode(mode),
                    isBitExact,
                    engaged = false,
                    skipped = true,
                    reason = "non_tv_speakers",
                    speakerSource = spkSource,
                    speakerSelection = spkSel
                };
                DebugLog.RecordEvent("alsa", "tv_dsp_guard_skip", _lastTvDspGuardInfo);
                return;
            }

            try
            {
                int liveAv = -1, liveMode = -1, dbMode = -1, dbAi = -1;
                string av0Out = RunBusctlAvoc(out int av0Rc, "GetAutoVolume", "u", "0");
                bool av0Ok = av0Rc == 0 && TryParseAvocIntReply(av0Out, out liveAv, out _);
                string sm0Out = RunBusctlAvoc(out int sm0Rc, "GetSoundMode", "u", "0");
                bool sm0Ok = sm0Rc == 0 && TryParseAvocIntReply(sm0Out, out liveMode, out _);
                string sm1Out = RunBusctlAvoc(out int sm1Rc, "GetSoundMode", "u", "1");
                bool sm1Ok = sm1Rc == 0 && TryParseAvocIntReply(sm1Out, out dbMode, out _);
                string aiOut = RunBusctlAvoc(out int aiRc, "GetAiAudioSceneBased");
                bool aiOk = aiRc == 0 && TryParseAvocIntReply(aiOut, out dbAi, out _);
                int dnseSceneBefore = ReadDnseSceneLiveLocked();

                // Step 1: RAM-only disable Auto Volume (save_type = 0)
                int setAvRc = 0;
                if (!av0Ok || liveAv != 0)
                {
                    string rAv = RunBusctlAvoc(out setAvRc, "SetAutoVolume", "uu", "0", "0");
                    if (setAvRc != 0) RecordAlsaErrorLocked("tv_dsp_guard", "SetAutoVolume", setAvRc, rAv);
                }

                // Step 2: RAM-only Sound Mode -> Standard (1) when Full or KeepTone+Bit-Exact,
                //         else restore DB Sound Mode when leaving Full/Bit-Exact -> KeepTone.
                int setSmRc = 0;
                bool touchedSoundMode = false;
                if (wantForceStandard)
                {
                    if (!sm0Ok || liveMode != 1)
                    {
                        string rSm = RunBusctlAvoc(out setSmRc, "SetSoundMode", "uu", "1", "0");
                        if (setSmRc != 0) RecordAlsaErrorLocked("tv_dsp_guard", "SetSoundMode(1)", setSmRc, rSm);
                        touchedSoundMode = true;
                    }
                    _tvDspSoundModeForced = true;
                }
                else
                {
                    if (_tvDspSoundModeForced && sm1Ok && dbMode >= 0 && (!sm0Ok || liveMode != dbMode))
                    {
                        string rSm = RunBusctlAvoc(out setSmRc, "SetSoundMode", "uu", dbMode.ToString(), "0");
                        if (setSmRc != 0) RecordAlsaErrorLocked("tv_dsp_guard", "SetSoundMode(db)", setSmRc, rSm);
                        touchedSoundMode = true;
                    }
                    _tvDspSoundModeForced = false;
                }

                // 200 ms settle ONLY after a SoundMode change so AVOC finishes side effects before Step 3
                int curScene = dnseSceneBefore;
                if (touchedSoundMode)
                {
                    Thread.Sleep(200);
                    curScene = ReadDnseSceneLiveLocked();
                }

                // Step 3: RAM-only disable AI Audio Scene-Based (Adaptive Sound+ scene switching, save_type = 0).
                // GetAiAudioSceneBased reads persistent .avoc.db (which MUST stay untouched), so verify live state via ALSA 'dnse scene info'.
                int setAiRc = 0;
                bool needDisableAi = curScene > 0 || (curScene < 0 && (!aiOk || dbAi != 0));
                if (needDisableAi)
                {
                    string rAi = RunBusctlAvoc(out setAiRc, "SetAiAudioSceneBased", "ii", "0", "0");
                    if (setAiRc != 0) RecordAlsaErrorLocked("tv_dsp_guard", "SetAiAudioSceneBased(0,0)", setAiRc, rAi);
                }

                _tvDspGuardEngaged = true;
                _engagedTvDspMode = mode;
                _engagedTvDspBitExact = isBitExact;

                // Readback live state for telemetry
                string afterSm = RunBusctlAvoc(out _, "GetSoundMode", "u", "0");
                string afterAv = RunBusctlAvoc(out _, "GetAutoVolume", "u", "0");
                string afterAi = RunBusctlAvoc(out _, "GetAiAudioSceneBased");
                TryParseAvocIntReply(afterSm, out int liveSmAfter, out _);
                TryParseAvocIntReply(afterAv, out int liveAvAfter, out _);
                TryParseAvocIntReply(afterAi, out int dbAiAfter, out _);
                int dnseSceneAfter = ReadDnseSceneLiveLocked();

                _lastTvDspGuardInfo = new
                {
                    tsUtc = DateTime.UtcNow.ToString("O"),
                    mode = FormatTvDspGuardMode(mode),
                    isBitExact,
                    wantForceStandard,
                    engaged = _tvDspGuardEngaged,
                    speakerSource = spkSource,
                    speakerSelection = spkSel,
                    beforeLiveMode = sm0Ok ? liveMode : -1,
                    dbMode = sm1Ok ? dbMode : -1,
                    beforeLiveAv = av0Ok ? liveAv : -1,
                    dbAi = aiOk ? dbAi : -1,
                    dbAiAfter,
                    dnseSceneBefore,
                    dnseSceneAfter,
                    setAvRc,
                    setSmRc,
                    setAiRc,
                    afterLiveMode = liveSmAfter,
                    afterLiveAv = liveAvAfter
                };
                DebugLog.RecordEvent("alsa", "tv_dsp_guard_apply", _lastTvDspGuardInfo);
            }
            catch (Exception ex)
            {
                RecordAlsaErrorLocked("tv_dsp_guard", "exception", -1, ex.Message);
            }
        }

        private static void RestoreTvDspGuardLocked(bool force)
        {
            if (!force && !_tvDspGuardEngaged) return;
            if (!OperatingSystem.IsLinux())
            {
                _tvDspGuardEngaged = false;
                _engagedTvDspMode = TvDspGuardMode.Off;
                _tvDspSoundModeForced = false;
                return;
            }

            try
            {
                bool standalone = IsStandaloneTvSpeakersLocked(out string spkSource, out int spkSel);
                _standaloneTvSpeakers = standalone;
                _speakerSelection = spkSel;
                if (force && !_tvDspGuardEngaged && !standalone)
                {
                    return;
                }

                int dbMode = -1, liveMode = -1, dbAv = -1, liveAv = -1, dbAi = -1;
                string sm1Out = RunBusctlAvoc(out int sm1Rc, "GetSoundMode", "u", "1");
                bool sm1Ok = sm1Rc == 0 && TryParseAvocIntReply(sm1Out, out dbMode, out _);
                string sm0Out = RunBusctlAvoc(out int sm0Rc, "GetSoundMode", "u", "0");
                bool sm0Ok = sm0Rc == 0 && TryParseAvocIntReply(sm0Out, out liveMode, out _);

                string av1Out = RunBusctlAvoc(out int av1Rc, "GetAutoVolume", "u", "1");
                bool av1Ok = av1Rc == 0 && TryParseAvocIntReply(av1Out, out dbAv, out _);
                string av0Out = RunBusctlAvoc(out int av0Rc, "GetAutoVolume", "u", "0");
                bool av0Ok = av0Rc == 0 && TryParseAvocIntReply(av0Out, out liveAv, out _);

                string aiOut = RunBusctlAvoc(out int aiRc, "GetAiAudioSceneBased");
                bool aiOk = aiRc == 0 && TryParseAvocIntReply(aiOut, out dbAi, out _);
                int dnseSceneBefore = ReadDnseSceneLiveLocked();

                int setSmRc = 0, setAvRc = 0, setAiRc = 0;
                bool touchedSoundMode = false;
                if (sm1Ok && dbMode >= 0 && (!sm0Ok || liveMode != dbMode))
                {
                    string rSm = RunBusctlAvoc(out setSmRc, "SetSoundMode", "uu", dbMode.ToString(), "0");
                    if (setSmRc != 0) RecordAlsaErrorLocked("tv_dsp_restore", "SetSoundMode", setSmRc, rSm);
                    touchedSoundMode = true;
                }
                if (av1Ok && (dbAv == 0 || dbAv == 1) && (!av0Ok || liveAv != dbAv))
                {
                    string rAv = RunBusctlAvoc(out setAvRc, "SetAutoVolume", "uu", dbAv.ToString(), "0");
                    if (setAvRc != 0) RecordAlsaErrorLocked("tv_dsp_restore", "SetAutoVolume", setAvRc, rAv);
                }

                // Read untouched DB preference directly from GetAiAudioSceneBased (never guess from db/aitech/enable).
                // Restore RAM-only (save_type = 0) when DB preference is 1 and live ALSA 'dnse scene info'[0] != 1.
                if (aiOk && dbAi == 1 && (dnseSceneBefore != 1 || (touchedSoundMode && ReadDnseSceneLiveLocked() != 1)))
                {
                    Thread.Sleep(150);
                    string rAi = RunBusctlAvoc(out setAiRc, "SetAiAudioSceneBased", "ii", "1", "0");
                    if (setAiRc != 0) RecordAlsaErrorLocked("tv_dsp_restore", "SetAiAudioSceneBased(1,0)", setAiRc, rAi);
                }

                _tvDspGuardEngaged = false;
                _engagedTvDspMode = TvDspGuardMode.Off;
                _tvDspSoundModeForced = false;

                string afterSm = RunBusctlAvoc(out _, "GetSoundMode", "u", "0");
                string afterAv = RunBusctlAvoc(out _, "GetAutoVolume", "u", "0");
                string afterAi = RunBusctlAvoc(out _, "GetAiAudioSceneBased");
                TryParseAvocIntReply(afterSm, out int liveSmAfter, out _);
                TryParseAvocIntReply(afterAv, out int liveAvAfter, out _);
                TryParseAvocIntReply(afterAi, out int dbAiAfter, out _);
                int dnseSceneAfter = ReadDnseSceneLiveLocked();

                _lastTvDspRestoreInfo = new
                {
                    tsUtc = DateTime.UtcNow.ToString("O"),
                    force,
                    speakerSource = spkSource,
                    speakerSelection = spkSel,
                    dbMode = sm1Ok ? dbMode : -1,
                    dbAv = av1Ok ? dbAv : -1,
                    dbAi = aiOk ? dbAi : -1,
                    dbAiAfter,
                    dnseSceneBefore,
                    dnseSceneAfter,
                    setSmRc,
                    setAvRc,
                    setAiRc,
                    afterLiveMode = liveSmAfter,
                    afterLiveAv = liveAvAfter
                };
                DebugLog.RecordEvent("alsa", "tv_dsp_guard_restore", _lastTvDspRestoreInfo);
            }
            catch (Exception ex)
            {
                _tvDspGuardEngaged = false;
                _engagedTvDspMode = TvDspGuardMode.Off;
                _tvDspSoundModeForced = false;
                RecordAlsaErrorLocked("tv_dsp_restore", "exception", -1, ex.Message);
            }
        }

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
                _arcActive = string.Equals(arc, "on", StringComparison.OrdinalIgnoreCase);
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

        public static void ActivateDec1(bool multiChannel = true, TvDspGuardMode tvDspGuard = TvDspGuardMode.Full, bool isBitExact = false)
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
                    RestoreBestEffortLocked(forceTvDsp: false);
                    throw new InvalidOperationException("Failed to set ALSA main out mute=off (rc=" + rc2 + ")");
                }
                _routeActive = true;
                ApplyDigitalOutputForDec1Locked(multiChannel);
                ApplyTvDspGuardLocked(tvDspGuard, isBitExact);
                UpdateCachedStatusLocked(_dec1Idx, "off", "0");
                _lastAfterActivate = new
                {
                    tsUtc = DateTime.UtcNow.ToString("O"),
                    uptimeSec = DebugLog.ReadProcUptimeSec(),
                    multiChannel,
                    tvDspGuard = FormatTvDspGuardMode(tvDspGuard),
                    tvDspGuardEngaged = _tvDspGuardEngaged,
                    standaloneTvSpeakers = _standaloneTvSpeakers,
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

        public static void UpdateTvDspGuard(TvDspGuardMode tvDspGuard, bool isBitExact)
        {
            lock (_alsaLock)
            {
                if (_routeActive || _tvDspGuardEngaged)
                {
                    ApplyTvDspGuardLocked(tvDspGuard, isBitExact);
                    UpdateCachedStatusLocked(_routeActive ? _dec1Idx : "disconnected", _routeActive ? "off" : "on", "0");
                }
            }
        }

        public static void Restore(bool forceTvDsp = false)
        {
            lock (_alsaLock)
            {
                RestoreBestEffortLocked(forceTvDsp);
            }
        }

        private static void RestoreBestEffortLocked(bool forceTvDsp = false)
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
            RestoreTvDspGuardLocked(forceTvDsp);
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
                tvDspRestored = _lastTvDspRestoreInfo,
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
                passThrough = _lastPassThrough,
                tvDspGuardEngaged = _tvDspGuardEngaged,
                tvDspGuardMode = FormatTvDspGuardMode(_engagedTvDspMode),
                standaloneTvSpeakers = _standaloneTvSpeakers,
                speakerSelection = _speakerSelection,
                externalAudioActive = IsExternalAudioActive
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
                    passThrough = _lastPassThrough,
                    tvDspGuardEngaged = _tvDspGuardEngaged,
                    tvDspGuardMode = FormatTvDspGuardMode(_engagedTvDspMode),
                    standaloneTvSpeakers = _standaloneTvSpeakers,
                    speakerSelection = _speakerSelection,
                    externalAudioActive = IsExternalAudioActive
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
            _arcActive = string.Equals(arc, "on", StringComparison.OrdinalIgnoreCase);
            bool standalone = IsStandaloneTvSpeakersLocked(out _, out int spkSel);
            _standaloneTvSpeakers = standalone;
            _speakerSelection = spkSel;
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
                passThrough = pt,
                tvDspGuardEngaged = _tvDspGuardEngaged,
                tvDspGuardMode = FormatTvDspGuardMode(_engagedTvDspMode),
                standaloneTvSpeakers = _standaloneTvSpeakers,
                speakerSelection = _speakerSelection,
                externalAudioActive = IsExternalAudioActive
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
                    "'audio dec1 playback rate' 'main out current pts' " +
                    "'dnse ai sound' 'dnse scene info' 'dnse auto vol' 'dnse auto volume level mode' 'ai ava enable' 'speaker out mute' 'symphony sound enable' 'wifi speaker connected' 'bt kernel out buffer enable'; do " +
                    "amixer -c $CARD cget \"name=$c\" 2>/dev/null || true; " +
                    "done; " +
                    "amixer -c 1 cget 'name=amp eq enable' 2>/dev/null || true; " +
                    "amixer -c 1 cget 'name=amp speaker out mute' 2>/dev/null || true; " +
                    "echo '===AVOC==='; " +
                    "echo \"sm0=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetSoundMode u 0 2>/dev/null)\"; " +
                    "echo \"sm1=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetSoundMode u 1 2>/dev/null)\"; " +
                    "echo \"av0=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetAutoVolume u 0 2>/dev/null)\"; " +
                    "echo \"av1=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetAutoVolume u 1 2>/dev/null)\"; " +
                    "echo \"ai=$(busctl --timeout=1 call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetAiAudioSceneBased 2>/dev/null)\"; " +
                    "echo \"spk=$(vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null)\"; " +
                    "echo \"aitech=$(vconftool get db/aitech/enable 2>/dev/null)\"; " +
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
                    tvDspGuardEngaged = _tvDspGuardEngaged,
                    tvDspGuardMode = FormatTvDspGuardMode(_engagedTvDspMode),
                    standaloneTvSpeakers = _standaloneTvSpeakers,
                    tvDspSoundModeForced = _tvDspSoundModeForced,
                    lastTvDspGuard = _lastTvDspGuardInfo,
                    lastTvDspRestore = _lastTvDspRestoreInfo,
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
