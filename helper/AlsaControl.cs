using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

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
        private static readonly object _tvDspLock = new object();
        private static readonly object _metaLock = new object();
        private static volatile bool _routeActive;
        private static volatile bool _earcActive;
        private static volatile bool _arcActive;
        private static volatile int _speakerSelection = -1;
        private static volatile string _speakerSource = "";
        private static volatile bool _tvDspGuardEngaged;
        private static volatile bool _standaloneTvSpeakers;
        private static long _tvDspGen;
        private static volatile bool _tvDspDirty;

        private static volatile TvDspGuardMode _engagedTvDspMode = TvDspGuardMode.Off;
        private static volatile bool _engagedTvDspBitExact;
        private static volatile bool _tvDspSoundModeForced;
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
        private static volatile string _lastArcEnabled = "off";
        private static volatile string _lastSpdifLabel = "PCM";
        private static volatile string _lastPassThrough = "off";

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
        public static bool IsTvDspDirty => _tvDspDirty;
        public static bool IsStandaloneTvSpeakers => _standaloneTvSpeakers;
        public static void CancelTvDspWarmup() => Interlocked.Increment(ref _tvDspGen);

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

        public static bool HasOutputRouteChangedFast()
        {
            if (!OperatingSystem.IsLinux()) return false;
            if (!string.Equals(_speakerSource, "capi", StringComparison.Ordinal)) return true;
            try
            {
                int rc = NativeGetSpeakerSelection(out int sel);
                if (rc != 0) return true;
                return sel != _speakerSelection;
            }
            catch
            {
                return true;
            }
        }

        private static bool IsStandaloneTvSpeakersProbe(out string source, out int speakerSelection)
        {
            speakerSelection = -1;
            if (!OperatingSystem.IsLinux())
            {
                source = "non_linux";
                _speakerSource = source;
                return false;
            }
            try
            {
                int rc = NativeGetSpeakerSelection(out int sel);
                if (rc == 0)
                {
                    speakerSelection = sel;
                    source = "capi";
                    _speakerSource = source;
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
                    _speakerSource = source;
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
            _speakerSource = source;
            bool ok = EvaluateAlsaSpeakerFallback(earc, arc, symphony, wifi, bt, spkMute);
            speakerSelection = ok ? 0 : -1;
            return ok;
        }

        private static void ApplyTvDspGuardLocked(TvDspGuardMode mode, bool isBitExact, long? expectedGen = null)
        {
            bool IsCancelled() => expectedGen.HasValue && expectedGen.Value != Volatile.Read(ref _tvDspGen);

            if (IsCancelled()) return;

            if (mode == TvDspGuardMode.Off)
            {
                bool standaloneOff = IsStandaloneTvSpeakersProbe(out _, out int spkSelOff);
                _standaloneTvSpeakers = standaloneOff;
                _speakerSelection = spkSelOff;
                if (!IsCancelled() && _tvDspGuardEngaged)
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

            bool standalone = IsStandaloneTvSpeakersProbe(out string spkSource, out int spkSel);
            _standaloneTvSpeakers = standalone;
            _speakerSelection = spkSel;
            if (IsCancelled()) return;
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

            bool dirtiedThisApply = false;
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

                if (IsCancelled()) return;

                // Step 1: RAM-only disable Auto Volume (save_type = 0)
                int setAvRc = 0;
                if (!av0Ok || liveAv != 0)
                {
                    if (IsCancelled()) return;
                    _tvDspDirty = true;
                    dirtiedThisApply = true;
                    string rAv = RunBusctlAvoc(out setAvRc, "SetAutoVolume", "uu", "0", "0");
                    if (setAvRc != 0) RecordAlsaError("tv_dsp_guard", "SetAutoVolume", setAvRc, rAv);
                }

                // Step 2: RAM-only Sound Mode -> Standard (1) when Full or KeepTone+Bit-Exact,
                //         else restore DB Sound Mode when leaving Full/Bit-Exact -> KeepTone.
                int setSmRc = 0;
                bool touchedSoundMode = false;
                if (wantForceStandard)
                {
                    if (!sm0Ok || liveMode != 1)
                    {
                        if (IsCancelled())
                        {
                            if (dirtiedThisApply) RestoreTvDspGuardLocked(force: true);
                            return;
                        }
                        _tvDspDirty = true;
                        dirtiedThisApply = true;
                        string rSm = RunBusctlAvoc(out setSmRc, "SetSoundMode", "uu", "1", "0");
                        if (setSmRc != 0) RecordAlsaError("tv_dsp_guard", "SetSoundMode(1)", setSmRc, rSm);
                        touchedSoundMode = true;
                    }
                    _tvDspSoundModeForced = true;
                }
                else
                {
                    if (_tvDspSoundModeForced && sm1Ok && dbMode >= 0 && (!sm0Ok || liveMode != dbMode))
                    {
                        if (IsCancelled())
                        {
                            if (dirtiedThisApply) RestoreTvDspGuardLocked(force: true);
                            return;
                        }
                        _tvDspDirty = true;
                        dirtiedThisApply = true;
                        string rSm = RunBusctlAvoc(out setSmRc, "SetSoundMode", "uu", dbMode.ToString(), "0");
                        if (setSmRc != 0) RecordAlsaError("tv_dsp_guard", "SetSoundMode(db)", setSmRc, rSm);
                        touchedSoundMode = true;
                    }
                    _tvDspSoundModeForced = false;
                }

                // 200 ms settle ONLY after a SoundMode change so AVOC finishes side effects before Step 3
                int curScene = dnseSceneBefore;
                if (touchedSoundMode)
                {
                    Thread.Sleep(200);
                    if (IsCancelled())
                    {
                        if (dirtiedThisApply) RestoreTvDspGuardLocked(force: true);
                        return;
                    }
                    curScene = ReadDnseSceneLiveLocked();
                }

                // Step 3: RAM-only disable AI Audio Scene-Based (Adaptive Sound+ scene switching, save_type = 0).
                // GetAiAudioSceneBased reads persistent .avoc.db (which MUST stay untouched), so verify live state via ALSA 'dnse scene info'.
                int setAiRc = 0;
                bool needDisableAi = curScene > 0 || (curScene < 0 && (!aiOk || dbAi != 0));
                if (needDisableAi)
                {
                    if (IsCancelled())
                    {
                        if (dirtiedThisApply) RestoreTvDspGuardLocked(force: true);
                        return;
                    }
                    _tvDspDirty = true;
                    dirtiedThisApply = true;
                    string rAi = RunBusctlAvoc(out setAiRc, "SetAiAudioSceneBased", "ii", "0", "0");
                    if (setAiRc != 0) RecordAlsaError("tv_dsp_guard", "SetAiAudioSceneBased(0,0)", setAiRc, rAi);
                }

                if (IsCancelled())
                {
                    if (dirtiedThisApply) RestoreTvDspGuardLocked(force: true);
                    return;
                }

                _tvDspGuardEngaged = true;
                _engagedTvDspMode = mode;
                _engagedTvDspBitExact = isBitExact;

                // Readback live state for telemetry only when full debug is enabled
                int liveSmAfter = -1, liveAvAfter = -1, dbAiAfter = -1, dnseSceneAfter = -1;
                if (DebugLog.IsDebugEnabled)
                {
                    string afterSm = RunBusctlAvoc(out _, "GetSoundMode", "u", "0");
                    string afterAv = RunBusctlAvoc(out _, "GetAutoVolume", "u", "0");
                    string afterAi = RunBusctlAvoc(out _, "GetAiAudioSceneBased");
                    TryParseAvocIntReply(afterSm, out liveSmAfter, out _);
                    TryParseAvocIntReply(afterAv, out liveAvAfter, out _);
                    TryParseAvocIntReply(afterAi, out dbAiAfter, out _);
                    dnseSceneAfter = ReadDnseSceneLiveLocked();
                }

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
                RecordAlsaError("tv_dsp_guard", "exception", -1, ex.Message);
            }
        }

        private static void RestoreTvDspGuardLocked(bool force)
        {
            if (!force && !_tvDspGuardEngaged && !_tvDspDirty) return;
            if (!OperatingSystem.IsLinux())
            {
                _tvDspGuardEngaged = false;
                _engagedTvDspMode = TvDspGuardMode.Off;
                _tvDspSoundModeForced = false;
                _tvDspDirty = false;
                return;
            }

            try
            {
                bool standalone = IsStandaloneTvSpeakersProbe(out string spkSource, out int spkSel);
                _standaloneTvSpeakers = standalone;
                _speakerSelection = spkSel;
                if (force && !_tvDspGuardEngaged && !standalone)
                {
                    _tvDspDirty = false;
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
                    if (setSmRc != 0) RecordAlsaError("tv_dsp_restore", "SetSoundMode", setSmRc, rSm);
                    touchedSoundMode = true;
                }
                if (av1Ok && (dbAv == 0 || dbAv == 1) && (!av0Ok || liveAv != dbAv))
                {
                    string rAv = RunBusctlAvoc(out setAvRc, "SetAutoVolume", "uu", dbAv.ToString(), "0");
                    if (setAvRc != 0) RecordAlsaError("tv_dsp_restore", "SetAutoVolume", setAvRc, rAv);
                }

                // Read untouched DB preference directly from GetAiAudioSceneBased (never guess from db/aitech/enable).
                // Restore RAM-only (save_type = 0) when DB preference is 1 and live ALSA 'dnse scene info'[0] != 1.
                if (aiOk && dbAi == 1 && (dnseSceneBefore != 1 || (touchedSoundMode && ReadDnseSceneLiveLocked() != 1)))
                {
                    Thread.Sleep(150);
                    string rAi = RunBusctlAvoc(out setAiRc, "SetAiAudioSceneBased", "ii", "1", "0");
                    if (setAiRc != 0) RecordAlsaError("tv_dsp_restore", "SetAiAudioSceneBased(1,0)", setAiRc, rAi);
                }

                _tvDspGuardEngaged = false;
                _engagedTvDspMode = TvDspGuardMode.Off;
                _tvDspSoundModeForced = false;
                _tvDspDirty = false;

                int liveSmAfter = -1, liveAvAfter = -1, dbAiAfter = -1, dnseSceneAfter = -1;
                if (DebugLog.IsDebugEnabled)
                {
                    string afterSm = RunBusctlAvoc(out _, "GetSoundMode", "u", "0");
                    string afterAv = RunBusctlAvoc(out _, "GetAutoVolume", "u", "0");
                    string afterAi = RunBusctlAvoc(out _, "GetAiAudioSceneBased");
                    TryParseAvocIntReply(afterSm, out liveSmAfter, out _);
                    TryParseAvocIntReply(afterAv, out liveAvAfter, out _);
                    TryParseAvocIntReply(afterAi, out dbAiAfter, out _);
                    dnseSceneAfter = ReadDnseSceneLiveLocked();
                }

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
                _tvDspDirty = false;
                RecordAlsaError("tv_dsp_restore", "exception", -1, ex.Message);
            }
        }

        private static void RecordAlsaError(string op, string control, int rc, string detail)
        {
            var errObj = new
            {
                tsUtc = DateTime.UtcNow.ToString("O"),
                op,
                control,
                rc,
                detail = DebugLog.RedactString(detail)
            };
            lock (_metaLock)
            {
                if (_recentAlsaErrors.Count >= 16) _recentAlsaErrors.RemoveAt(0);
                _recentAlsaErrors.Add(errObj);
            }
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

        private static string SanitizeDigitsOrDefault(string? val, string fallback)
        {
            if (string.IsNullOrEmpty(val)) return fallback;
            for (int i = 0; i < val.Length; i++)
            {
                if (val[i] < '0' || val[i] > '9') return fallback;
            }
            return val;
        }

        private static string ExtractSection(string text, string startMarker, string? endMarker)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int s = text.IndexOf(startMarker, StringComparison.Ordinal);
            if (s < 0) return "";
            s += startMarker.Length;
            if (string.IsNullOrEmpty(endMarker)) return text.Substring(s);
            int e = text.IndexOf(endMarker, s, StringComparison.Ordinal);
            return e >= 0 ? text.Substring(s, e - s) : text.Substring(s);
        }

        private static void EnsureIndicesResolvedLocked()
        {
            if (_indicesResolved) return;
            try
            {
                string script =
                    "echo '===SRC==='; amixer -c 0 cget 'name=main out source select' 2>&1; echo \"===SRC_RC=$?===\"; " +
                    "echo '===FMT==='; amixer -c 0 cget 'name=spdif out format' 2>&1; echo \"===FMT_RC=$?===\"";
                string batchOut = ExecuteProcess("/bin/sh", 5000, out _, "-c", script);

                string srcOut = ExtractSection(batchOut, "===SRC===", "===SRC_RC=");
                int srcRc = int.TryParse(ExtractSection(batchOut, "===SRC_RC=", "===").Trim(), out int parsedSrcRc) ? parsedSrcRc : -1;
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
                    RecordAlsaError("resolve", CtrlSourceSelect, srcRc, srcOut);
                }

                string fmtOut = ExtractSection(batchOut, "===FMT===", "===FMT_RC=");
                int fmtRc = int.TryParse(ExtractSection(batchOut, "===FMT_RC=", "===").Trim(), out int parsedFmtRc) ? parsedFmtRc : -1;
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
                    RecordAlsaError("resolve", CtrlSpdifFormat, fmtRc, fmtOut);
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
                RecordAlsaError("resolve", "exception", -1, ex.Message);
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

        private static (string earc, string arc) ReadEarcArcBatch()
        {
            string script =
                "echo '===EARC==='; amixer -c 0 cget 'name=earc out enable' 2>/dev/null || true; " +
                "echo '===ARC==='; amixer -c 0 cget 'name=arc out enable' 2>/dev/null || true";
            string outText = ExecuteProcess("/bin/sh", 4000, out _, "-c", script);
            string earc = ExtractValue(ExtractSection(outText, "===EARC===", "===ARC==="));
            string arc = ExtractValue(ExtractSection(outText, "===ARC===", null));
            return (earc, arc);
        }

        private static void ApplyDigitalOutputForDec1Locked(bool multiChannel, string? preReadEarc = null, string? preReadArc = null)
        {
            try
            {
                EnsureIndicesResolvedLocked();
                string earc;
                string arc;
                if (preReadEarc != null && preReadArc != null)
                {
                    earc = preReadEarc;
                    arc = preReadArc;
                }
                else
                {
                    (earc, arc) = ReadEarcArcBatch();
                }
                bool earcOn = string.Equals(earc, "on", StringComparison.OrdinalIgnoreCase);
                bool arcOn = string.Equals(arc, "on", StringComparison.OrdinalIgnoreCase);
                _earcActive = earcOn;
                _arcActive = arcOn;
                _lastArcEnabled = arc;
                int ptRc = 0;
                int fmtRc = 0;
                string? targetFmt = null;
                string beforeFmt = "skipped";
                string beforePt = "skipped";

                if (!earcOn && !arcOn)
                {
                    _lastSpdifLabel = _spdifFormatLabels.TryGetValue(_pcmFormatIdx, out string? defLabel) ? defLabel : "PCM";
                    _lastPassThrough = "off";
                }
                else
                {
                    string readScript =
                        "echo '===FMT==='; amixer -c 0 cget 'name=spdif out format' 2>/dev/null || true; " +
                        "echo '===PT==='; amixer -c 0 cget 'name=pass through out' 2>/dev/null || true";
                    string readOut = ExecuteProcess("/bin/sh", 4000, out _, "-c", readScript);
                    beforeFmt = ExtractValue(ExtractSection(readOut, "===FMT===", "===PT==="));
                    beforePt = ExtractValue(ExtractSection(readOut, "===PT===", null));

                    if (earcOn)
                    {
                        if (!_savedDigitalState)
                        {
                            _prevSpdifFormat = beforeFmt;
                            _prevPassThrough = beforePt;
                            _savedDigitalState = true;
                        }
                        targetFmt = SanitizeDigitsOrDefault(multiChannel ? _mchPcmFormatIdx : _pcmFormatIdx, multiChannel ? "7" : "3");
                        bool needPtOff = string.Equals(beforePt, "on", StringComparison.OrdinalIgnoreCase);
                        bool needFmtSet = !string.Equals(beforeFmt, targetFmt, StringComparison.Ordinal);
                        if (needPtOff && needFmtSet)
                        {
                            string setScript =
                                "amixer -c 0 cset 'name=pass through out' off >/dev/null; PT_RC=$?; " +
                                "amixer -c 0 cset 'name=spdif out format' " + targetFmt + " >/dev/null; FMT_RC=$?; " +
                                "echo \"PT_RC=$PT_RC FMT_RC=$FMT_RC\"";
                            string setOut = ExecuteProcess("/bin/sh", 4000, out int batchRc, "-c", setScript);
                            ptRc = ParseTaggedInt(setOut, "PT_RC=", batchRc);
                            fmtRc = ParseTaggedInt(setOut, "FMT_RC=", batchRc);
                            if (ptRc != 0) RecordAlsaError("cset", CtrlPassThrough, ptRc, setOut);
                            if (fmtRc != 0) RecordAlsaError("cset", CtrlSpdifFormat, fmtRc, setOut);
                        }
                        else if (needPtOff)
                        {
                            string ptOut = RunAmixerArgs(out ptRc, "cset", CtrlPassThrough, "off");
                            if (ptRc != 0) RecordAlsaError("cset", CtrlPassThrough, ptRc, ptOut);
                        }
                        else if (needFmtSet)
                        {
                            string fOut = RunAmixerArgs(out fmtRc, "cset", CtrlSpdifFormat, targetFmt);
                            if (fmtRc != 0) RecordAlsaError("cset", CtrlSpdifFormat, fmtRc, fOut);
                        }
                        _lastSpdifLabel = _spdifFormatLabels.TryGetValue(targetFmt, out string? ml) ? ml : (multiChannel ? "MCH PCM" : "PCM");
                        _lastPassThrough = "off";
                    }
                    else
                    {
                        bool ptOn = string.Equals(beforePt, "on", StringComparison.OrdinalIgnoreCase);
                        string pcmIdx = SanitizeDigitsOrDefault(_pcmFormatIdx, "3");
                        bool notPcm = !string.Equals(beforeFmt, pcmIdx, StringComparison.Ordinal);
                        targetFmt = pcmIdx;
                        if (ptOn || notPcm)
                        {
                            if (!_savedDigitalState)
                            {
                                _prevSpdifFormat = beforeFmt;
                                _prevPassThrough = beforePt;
                                _savedDigitalState = true;
                            }
                            if (ptOn && notPcm)
                            {
                                string setScript =
                                    "amixer -c 0 cset 'name=pass through out' off >/dev/null; PT_RC=$?; " +
                                    "amixer -c 0 cset 'name=spdif out format' " + pcmIdx + " >/dev/null; FMT_RC=$?; " +
                                    "echo \"PT_RC=$PT_RC FMT_RC=$FMT_RC\"";
                                string setOut = ExecuteProcess("/bin/sh", 4000, out int batchRc, "-c", setScript);
                                ptRc = ParseTaggedInt(setOut, "PT_RC=", batchRc);
                                fmtRc = ParseTaggedInt(setOut, "FMT_RC=", batchRc);
                                if (ptRc != 0) RecordAlsaError("cset", CtrlPassThrough, ptRc, setOut);
                                if (fmtRc != 0) RecordAlsaError("cset", CtrlSpdifFormat, fmtRc, setOut);
                            }
                            else if (ptOn)
                            {
                                string ptOut = RunAmixerArgs(out ptRc, "cset", CtrlPassThrough, "off");
                                if (ptRc != 0) RecordAlsaError("cset", CtrlPassThrough, ptRc, ptOut);
                            }
                            else
                            {
                                string fOut = RunAmixerArgs(out fmtRc, "cset", CtrlSpdifFormat, pcmIdx);
                                if (fmtRc != 0) RecordAlsaError("cset", CtrlSpdifFormat, fmtRc, fOut);
                            }
                        }
                        _lastSpdifLabel = _spdifFormatLabels.TryGetValue(pcmIdx, out string? pl) ? pl : "PCM";
                        _lastPassThrough = "off";
                    }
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
                UpdateCachedStatus(_routeActive ? _dec1Idx : "unknown", _routeActive ? "off" : "on", "0");
            }
            catch (Exception ex)
            {
                RecordAlsaError("digital_sync", "exception", -1, ex.Message);
                UpdateCachedStatus(_routeActive ? _dec1Idx : "unknown", _routeActive ? "off" : "on", "0");
            }
        }

        private static int ParseTaggedInt(string text, string tag, int fallback)
        {
            if (string.IsNullOrEmpty(text)) return fallback;
            int idx = text.IndexOf(tag, StringComparison.Ordinal);
            if (idx < 0) return fallback;
            int start = idx + tag.Length;
            int end = start;
            if (end < text.Length && text[end] == '-') end++;
            while (end < text.Length && char.IsDigit(text[end])) end++;
            return int.TryParse(text.Substring(start, end - start), out int v) ? v : fallback;
        }

        public static Task WarmupForSessionAsync(TvDspGuardMode mode, bool isBitExact)
        {
            long gen = Volatile.Read(ref _tvDspGen);
            if (!OperatingSystem.IsLinux())
            {
                return Task.CompletedTask;
            }
            return Task.Run(() =>
            {
                if (gen != Volatile.Read(ref _tvDspGen)) return;
                lock (_alsaLock)
                {
                    if (gen != Volatile.Read(ref _tvDspGen)) return;
                    EnsureIndicesResolvedLocked();
                    bool standalone = IsStandaloneTvSpeakersProbe(out _, out int spkSel);
                    _standaloneTvSpeakers = standalone;
                    _speakerSelection = spkSel;
                    var (earc, arc) = ReadEarcArcBatch();
                    _earcActive = string.Equals(earc, "on", StringComparison.OrdinalIgnoreCase);
                    _arcActive = string.Equals(arc, "on", StringComparison.OrdinalIgnoreCase);
                    _lastArcEnabled = arc;
                }
                if (gen != Volatile.Read(ref _tvDspGen)) return;
                lock (_tvDspLock)
                {
                    if (mode != TvDspGuardMode.Off && gen == Volatile.Read(ref _tvDspGen))
                    {
                        ApplyTvDspGuardLocked(mode, isBitExact, expectedGen: gen);
                    }
                }
                UpdateCachedStatus(_routeActive ? _dec1Idx : "disconnected", _routeActive ? "off" : "on", "0");
            });
        }

        public static void ActivateDec1(bool multiChannel = true, TvDspGuardMode tvDspGuard = TvDspGuardMode.Full, bool isBitExact = false)
        {
            lock (_alsaLock)
            {
                EnsureIndicesResolvedLocked();
                if (DebugLog.IsDebugEnabled)
                {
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
                }
                else
                {
                    _lastBeforeActivate = null;
                }

                string dec1Idx = SanitizeDigitsOrDefault(_dec1Idx, "11");
                string batchScript =
                    "amixer -c 0 cset 'name=main out source select' " + dec1Idx + " >/dev/null || exit 11; " +
                    "amixer -c 0 cset 'name=main out mute' off >/dev/null || exit 12; " +
                    "echo '===EARC==='; amixer -c 0 cget 'name=earc out enable' 2>/dev/null || true; " +
                    "echo '===ARC==='; amixer -c 0 cget 'name=arc out enable' 2>/dev/null || true";
                string batchOut = ExecuteProcess("/bin/sh", 5000, out int batchRc, "-c", batchScript);
                if (batchRc == 12)
                {
                    RecordAlsaError("activate", CtrlMainMute, batchRc, batchOut);
                    RestoreAlsaOnlyLocked();
                    throw new InvalidOperationException("Failed to set ALSA main out mute=off (rc=" + batchRc + ")");
                }
                if (batchRc != 0)
                {
                    RecordAlsaError("activate", CtrlSourceSelect, batchRc, batchOut);
                    throw new InvalidOperationException("Failed to set ALSA main out source select=" + dec1Idx + " (rc=" + batchRc + ")");
                }
                _routeActive = true;
                string preEarc = ExtractValue(ExtractSection(batchOut, "===EARC===", "===ARC==="));
                string preArc = ExtractValue(ExtractSection(batchOut, "===ARC===", null));
                ApplyDigitalOutputForDec1Locked(multiChannel, preEarc, preArc);
                UpdateCachedStatus(dec1Idx, "off", "0");
                _lastAfterActivate = new
                {
                    tsUtc = DateTime.UtcNow.ToString("O"),
                    uptimeSec = DebugLog.ReadProcUptimeSec(),
                    multiChannel,
                    tvDspGuard = FormatTvDspGuardMode(tvDspGuard),
                    tvDspGuardEngaged = _tvDspGuardEngaged,
                    standaloneTvSpeakers = _standaloneTvSpeakers,
                    rc1 = 0,
                    rc2 = 0,
                    sourceSelect = dec1Idx,
                    mainOutMute = "off",
                    earcEnabled = _earcActive ? "on" : "off",
                    arcEnabled = _lastArcEnabled,
                    spdifFormat = _lastSpdifLabel,
                    passThrough = _lastPassThrough
                };
                DebugLog.RecordEvent("alsa", "activate_dec1", new { before = _lastBeforeActivate, after = _lastAfterActivate });
            }

            long tvGen = Volatile.Read(ref _tvDspGen);
            bool needTvDsp = tvDspGuard == TvDspGuardMode.Off
                ? _tvDspGuardEngaged
                : (!_tvDspGuardEngaged || _engagedTvDspMode != tvDspGuard || _engagedTvDspBitExact != isBitExact);
            if (needTvDsp && OperatingSystem.IsLinux())
            {
                _ = Task.Run(() =>
                {
                    if (tvGen != Volatile.Read(ref _tvDspGen)) return;
                    lock (_tvDspLock)
                    {
                        if (tvGen != Volatile.Read(ref _tvDspGen)) return;
                        if (!_routeActive && tvDspGuard != TvDspGuardMode.Off) return;
                        ApplyTvDspGuardLocked(tvDspGuard, isBitExact, expectedGen: tvGen);
                    }
                    UpdateCachedStatus(_routeActive ? _dec1Idx : "disconnected", _routeActive ? "off" : "on", "0");
                });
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
            long tvGen = Volatile.Read(ref _tvDspGen);
            lock (_tvDspLock)
            {
                if (_routeActive || _tvDspGuardEngaged || _tvDspDirty)
                {
                    ApplyTvDspGuardLocked(tvDspGuard, isBitExact, expectedGen: tvGen);
                }
            }
            UpdateCachedStatus(_routeActive ? _dec1Idx : "disconnected", _routeActive ? "off" : "on", "0");
        }

        public static void Restore(bool forceTvDsp = false)
        {
            Interlocked.Increment(ref _tvDspGen);
            int muteRc, discRc, fmtRc, ptRc;
            string? restoredFmt, restoredPt;
            lock (_alsaLock)
            {
                (muteRc, discRc, fmtRc, ptRc, restoredFmt, restoredPt) = RestoreAlsaOnlyLocked();
            }
            lock (_tvDspLock)
            {
                RestoreTvDspGuardLocked(force: forceTvDsp || _tvDspDirty);
                _tvDspDirty = false;
            }
            object restoreInfo = DebugLog.IsDebugEnabled
                ? new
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
                }
                : new
                {
                    tsUtc = DateTime.UtcNow.ToString("O"),
                    uptimeSec = DebugLog.ReadProcUptimeSec(),
                    muteRc,
                    discRc,
                    fmtRc,
                    ptRc,
                    restoredFmt,
                    restoredPt,
                    tvDspRestored = _lastTvDspRestoreInfo
                };
            lock (_alsaLock)
            {
                _lastRestoreInfo = restoreInfo;
            }
            DebugLog.RecordEvent("alsa", "restore", restoreInfo);
            UpdateCachedStatus("disconnected", "on", "0");
        }

        private static (int muteRc, int discRc, int fmtRc, int ptRc, string? restoredFmt, string? restoredPt) RestoreAlsaOnlyLocked()
        {
            int muteRc = -1, discRc = -1, fmtRc = 0, ptRc = 0;
            string? restoredFmt = null;
            string? restoredPt = null;
            if (!OperatingSystem.IsLinux())
            {
                _savedDigitalState = false;
                _prevSpdifFormat = null;
                _prevPassThrough = null;
                _routeActive = false;
                return (0, 0, 0, 0, null, null);
            }
            try
            {
                string mOut = RunAmixerArgs(out muteRc, "cset", CtrlMainMute, "on");
                if (muteRc != 0) RecordAlsaError("restore", CtrlMainMute, muteRc, mOut);
            }
            catch (Exception ex) { RecordAlsaError("restore", CtrlMainMute, -1, ex.Message); }
            try
            {
                string dOut = RunAmixerArgs(out discRc, "cset", CtrlSourceDisconnect, "0");
                if (discRc != 0) RecordAlsaError("restore", CtrlSourceDisconnect, discRc, dOut);
            }
            catch (Exception ex) { RecordAlsaError("restore", CtrlSourceDisconnect, -1, ex.Message); }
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
                        if (fmtRc != 0) RecordAlsaError("restore", CtrlSpdifFormat, fmtRc, fOut);
                    }
                }
                catch (Exception ex) { RecordAlsaError("restore", CtrlSpdifFormat, -1, ex.Message); }
                try
                {
                    if (string.Equals(prevPt, "on", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(prevPt, "off", StringComparison.OrdinalIgnoreCase))
                    {
                        string pOut = RunAmixerArgs(out ptRc, "cset", CtrlPassThrough, prevPt);
                        if (ptRc != 0) RecordAlsaError("restore", CtrlPassThrough, ptRc, pOut);
                    }
                }
                catch (Exception ex) { RecordAlsaError("restore", CtrlPassThrough, -1, ex.Message); }
                _savedDigitalState = false;
                _prevSpdifFormat = null;
                _prevPassThrough = null;
            }
            _routeActive = false;
            return (muteRc, discRc, fmtRc, ptRc, restoredFmt, restoredPt);
        }

        private static void UpdateCachedStatus(string src, string mute, string disc)
        {
            var status = new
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
            lock (_metaLock)
            {
                _cachedStatus = status;
                _cachedStatusTickMs = Environment.TickCount64;
            }
        }

        public static object GetCachedStatus()
        {
            lock (_metaLock)
            {
                if (_cachedStatus != null)
                {
                    return _cachedStatus;
                }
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

        public static object ReadStatusCached(int maxAgeMs)
        {
            lock (_metaLock)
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
                labelsSnapshot = new Dictionary<string, string>(_spdifFormatLabels);
            }

            string src = GetControlValue(CtrlSourceSelect);
            string mute = GetControlValue(CtrlMainMute);
            string disc = GetControlValue(CtrlSourceDisconnect);
            string earc = GetControlValue(CtrlEarcEnable);
            _earcActive = string.Equals(earc, "on", StringComparison.OrdinalIgnoreCase);
            string arc = GetControlValue(CtrlArcEnable);
            _arcActive = string.Equals(arc, "on", StringComparison.OrdinalIgnoreCase);
            bool standalone = IsStandaloneTvSpeakersProbe(out _, out int spkSel);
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
            }
            lock (_metaLock)
            {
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
                string raw = ExecuteProcess("/bin/sh", 5000, out int rc, "-c",
                    "CARD=0; if ! amixer -c 0 controls >/dev/null 2>&1; then if amixer -c 1 controls >/dev/null 2>&1; then CARD=1; fi; fi; " +
                    "echo \"card=$CARD\"; " +
                    "for c in 'main out source select' 'main out mute' 'main out source disconnect' 'main out gain' 'speaker out gain' " +
                    "'earc out enable' 'arc out enable' 'arc out dev select' 'spdif out format' 'pass through out' 'all out mute' " +
                    "'hdmi in decoder' 'audio dec1 control' 'audio dec1 avsync' 'audio info dec1 buf total size' 'audio info dec1 buf free size' " +
                    "'audio dec1 playback rate' 'main out current pts' " +
                    "'mch pcm output channel' 'main out source connect' 'dec1 out all lock state' 'connction main' 'dsp1 working state' 'mm out skip cnt' 'mm out repeat cnt' " +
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
            bool indicesResolved, savedDigitalState;
            string dec1Idx, pcmFormatIdx, mchPcmFormatIdx;
            Dictionary<string, string> spdifFormatLabels;
            string? prevSpdifFormat, prevPassThrough;
            object? lastResolve, lastBeforeActivate, lastAfterActivate, lastRestore;
            lock (_alsaLock)
            {
                indicesResolved = _indicesResolved;
                dec1Idx = _dec1Idx;
                pcmFormatIdx = _pcmFormatIdx;
                mchPcmFormatIdx = _mchPcmFormatIdx;
                spdifFormatLabels = new Dictionary<string, string>(_spdifFormatLabels);
                savedDigitalState = _savedDigitalState;
                prevSpdifFormat = _prevSpdifFormat;
                prevPassThrough = _prevPassThrough;
                lastResolve = _lastResolveInfo;
                lastBeforeActivate = _lastBeforeActivate;
                lastAfterActivate = _lastAfterActivate;
                lastRestore = _lastRestoreInfo;
            }
            object[] recentErrors;
            object? cachedStatus;
            lock (_metaLock)
            {
                recentErrors = _recentAlsaErrors.ToArray();
                cachedStatus = _cachedStatus;
            }
            return new
            {
                routeActive = _routeActive,
                earcActive = _earcActive,
                tvDspGuardEngaged = _tvDspGuardEngaged,
                tvDspGuardMode = FormatTvDspGuardMode(_engagedTvDspMode),
                tvDspDirty = _tvDspDirty,
                standaloneTvSpeakers = _standaloneTvSpeakers,
                tvDspSoundModeForced = _tvDspSoundModeForced,
                lastTvDspGuard = _lastTvDspGuardInfo,
                lastTvDspRestore = _lastTvDspRestoreInfo,
                indicesResolved,
                dec1Idx,
                pcmFormatIdx,
                mchPcmFormatIdx,
                spdifFormatLabels,
                savedDigitalState,
                prevSpdifFormat,
                prevPassThrough,
                lastResolve,
                lastBeforeActivate,
                lastAfterActivate,
                lastRestore,
                recentErrors,
                cachedStatus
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
