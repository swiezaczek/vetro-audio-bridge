using System.Text;
using System.Text.RegularExpressions;

namespace AudioBridge;

public enum TvDspGuardMode
{
    Full = 0,
    KeepTone = 1,
    Off = 2
}

public sealed record TvDspGuardEvent(
    string TsUtc,
    string Kind,
    string Detail);

public sealed record TvDspGuardSnapshot(
    string State,
    string Mode,
    string Detail,
    bool Engaged,
    bool NightActive,
    bool MmpcmActive,
    bool EqActive = false,
    int[]? EqBands = null,
    bool AiBoostActive = false,
    bool ThreeDActive = false,
    bool AutoVolActive = false,
    TvDspGuardEvent[]? RecentEvents = null,
    long EventSeq = 0);

public sealed record AvocLiveDrift(
    bool SmOk, int LiveSm,
    bool AvOk, int LiveAv,
    bool[] EqOk, int[] LiveEq,
    bool AlsaSmOk = false, int AlsaSm = -1,
    bool AlsaAvOk = false, int AlsaAv = -1,
    bool ShellOk = true,
    int? AlsaScene = null,
    bool? Alsa3dOn = null,
    string? AlsaAiSound = null);

internal sealed record AvocBatchState(
    bool Sm0Ok, int LiveSm,
    bool Sm1Ok, int DbSm,
    bool Av0Ok, int LiveAv,
    bool Av1Ok, int DbAv,
    bool AiOk, int DbAi,
    int LiveScene,
    bool[] EqLiveOk, int[] LiveEq,
    bool[] EqDbOk, int[] DbEq,
    bool D3dOk = false,
    bool Live3d = false,
    bool AiSoundOk = false,
    string? LiveAiSound = null,
    bool AlsaAvOk = false,
    int AlsaAv = -1,
    bool AlsaSmOk = false,
    int AlsaSm = -1,
    bool ShellOk = true);

internal sealed record ApplyCommandPlan(
    string Script,
    int[]? AppliedBands,
    bool TouchedSm,
    bool BouncedSm,
    bool BouncedAv,
    bool TouchedAi,
    bool SoundModeForced,
    bool AutoVolModified,
    bool AiSceneForced,
    bool AiSoundForced,
    bool ThreeDForced,
    bool HasWork = false);

public static class TvDspGuard
{
    private const string AvocDest = "org.tizen.tv.avoc";
    private const string AvocPath = "/org/tizen/tv/avoc";
    private const string AvocIface = "org.tizen.tv.avoc.AvOutputControl";
    public const int HysteresisMs = 1800;
    public const int NightHysteresisMs = 15000;
    public const int PreRollWindowMs = 3000;
    public const int DriftCheckIntervalMs = 3000;
    public const int NativeDriftCheckIntervalMs = 15000;
    public const int QuietNativeDriftCheckIntervalMs = 60000;
    public const int StreamSettleDelayMs = 600;
    public const int ApplyRetryDelayMs = 1000;
    public const int MaxRestoreRetries = 5;
    public const int BounceBackoffThreshold = 3;
    public const int BounceBackoffMs = 30000;
    public const int MaxEvents = 20;
    public const int EqBandCount = 7;

    // RAM-only ALSA 'dnse ai sound' (numid=172) vocal/treble filter verified A/B/A on QE65S90CATXXH:
    // Cuts 100 Hz bass -2.46 dB, boosts 1 kHz vocal core +4.13 dB (+6.6 dB FC-Bas lift), tames 5k-1k to +0.9 dB
    // while keeping 100% of Original's AI=1 spatiality and native Dolby Atmos JOC intact!
    public const string StockAiSoundValue = "0,0,0,0,0,0,0,0";
    private static readonly int[] StockAiSoundInts = new int[8];
    public const string VocalAiSoundValue = "1,0,100,2000,5000,-10,10,-10";

    // 7-band EQ frequencies on Samsung Tizen AVOC: 100 Hz, 200 Hz, 500 Hz, 1 kHz, 2 kHz, 5 kHz, 10 kHz
    // Step: 5 = 1 dB (sdp_alsa.ko computes floor(val/5) - 10; 50 = 0 dB, range 0..100; 10 nominal dB ~= 3.1 dB acoustic)
    // Calibrated anti-muffled curves verified on QE65S90CATXXH (Pakiet 1 & 2):
    private static readonly int[] OpenCinemaDeltasDb           = { 4, 0, 1, 5, 6, 3, -1 };          // [70, 50, 55, 75, 80, 65, 45]
    private static readonly int[] OpenVocalDeltasDb            = { -3, -5, 1, 10, 10, 10, 3 };      // [35, 25, 55, 100, 100, 100, 65]
    private static readonly int[] MaxDialogC500DeltasDb        = { -10, -10, -5, 10, 10, 10, 5 };   // [0, 0, 25, 100, 100, 100, 75]
    private static readonly int[] SwMaxDialogBassTrimDeltasDb  = { -10, -10, 0, 0, 0, 0, 0 };       // [0, 0, 50, 50, 50, 50, 50]
    private static readonly int[] SoftNightEqDeltasDb          = { -10, -8, 0, 7, 7, 2, -7 };       // [0, 10, 50, 85, 85, 60, 15]
    private static readonly int[] SoftNightMaxVocalDeltasDb    = { -10, -9, -2, 10, 10, 6, -5 };    // [0, 5, 40, 100, 100, 80, 25]
    private static readonly int[] SoftNightBassCutDeltasDb     = { -10, -8, 0, 0, 0, 0, -7 };       // [0, 10, 50, 50, 50, 50, 15]

    // [D6]: Avoid RegexOptions.Compiled (eliminates Reflection.Emit + JIT on cold boot; only used on shell fallback).
    private static readonly Regex AvocTwoIntRe = new(@"^\s*[ui]{2}\s+(-?\d+)\s+(-?\d+)\b", RegexOptions.None);
    private static readonly Regex AvocOneIntRe = new(@"^\s*[ui]\s+(-?\d+)\b", RegexOptions.None);
    private static readonly object _guardLock = new();

    private static bool _engaged;
    private static TvDspGuardMode _configuredMode = TvDspGuardMode.Full;
    private static TvDspGuardMode _engagedMode = TvDspGuardMode.Off;
    private static bool _engagedNight;
    private static bool _engagedGuardOverrides;
    private static int _engagedSmTarget = -1;
    private static int _engagedAvTarget = -1;
    private static bool _engaged3d;
    private static string _engagedEqSig = "stock";
    private static int _engagedAiTarget = -1;
    private static string? _engagedAiSoundTarget;
    private static bool _soundModeForced;
    private static bool _autoVolModified;
    private static bool _aiSceneForced;
    private static bool _aiSoundForced;
    private static bool _3dForced;
    private static bool _eqActive;
    private static int[]? _lastEqBands;
    private static bool _lastAtmosPresent;
    private static AudioOutputState? _lastAppliedOutput;
    private static DateTime _lastApplyUtc = DateTime.MinValue;
    private static AvocBatchState? _cachedDbState;
    private static DateTime _lastDriftCheckUtc = DateTime.MinValue;
    private static DateTime? _inactiveSinceUtc;
    private static string _lastState = "standby";
    private static string _lastDetail = "init";
    private static bool _lastMmpcmActive;

    // Stream-open settle re-check, apply failure retry, bounce anti-thrash backoff, and RAM-only event ring buffer
    private static bool _hasStreamBaseline;
    private static bool _prevMmpcmOpen;
    private static bool _prevHwComprOpen;
    private static bool _prevDec0Locked;
    private static string _prevActivePath = "idle";
    private static string _prevDec0Codec = "unknown";
    private static int? _prevMainOutSource;
    private static DateTime? _preRollActiveUntilUtc;
    private static DateTime? _pendingStreamRecheckUtc;
    private static string? _pendingStreamRecheckReason;
    private static int _streamRecheckFailCount;
    private static bool _applyDirty;
    private static bool _anyWriteAttempted;
    private static string _lastAttemptSig = "";
    private static DateTime _retryApplyAfterUtc = DateTime.MinValue;
    private static bool _restoreDirty;
    private static int _restoreFailCount;
    private static DateTime _retryRestoreAfterUtc = DateTime.MinValue;
    private static int _consecutiveAlsaOnlyBounces;
    private static DateTime _alsaBounceBackoffUntilUtc = DateTime.MinValue;
    private static readonly Queue<TvDspGuardEvent> _events = new(MaxEvents + 1);
    private static long _eventSeq;
    private static TvDspGuardEvent[] _cachedEvents = Array.Empty<TvDspGuardEvent>();
    private static long _cachedEventsSeq = -1;
    private static TvDspGuardSnapshot? _cachedSnapshot;
    private static int[]? _cachedSnapEqRef;

    private static string _lastSoundMode = "";

    public static bool IsInHysteresisHold
    {
        get
        {
            lock (_guardLock) return _inactiveSinceUtc.HasValue;
        }
    }

    public static bool HasPendingFastWork
    {
        get
        {
            lock (_guardLock)
            {
                return _inactiveSinceUtc.HasValue ||
                       _preRollActiveUntilUtc.HasValue ||
                       _pendingStreamRecheckUtc.HasValue ||
                       _applyDirty ||
                       _restoreDirty;
            }
        }
    }

    // [CM2]: Exact deadline computation (replaces blunt 250 ms 4 Hz spin during 15 s Night hysteresis / 3 s pre-roll / retries).
    public static int? GetNextWaitMs(DateTime nowUtc)
    {
        lock (_guardLock)
        {
            int? best = null;
            void Consider(DateTime deadlineUtc)
            {
                int rem = Math.Max(50, (int)Math.Ceiling((deadlineUtc - nowUtc).TotalMilliseconds));
                if (!best.HasValue || rem < best.Value) best = rem;
            }
            if (_inactiveSinceUtc.HasValue)
            {
                int holdMs = string.Equals(_lastSoundMode, "night", StringComparison.OrdinalIgnoreCase)
                    ? NightHysteresisMs
                    : HysteresisMs;
                Consider(_inactiveSinceUtc.Value.AddMilliseconds(holdMs));
            }
            if (_preRollActiveUntilUtc.HasValue) Consider(_preRollActiveUntilUtc.Value);
            if (_pendingStreamRecheckUtc.HasValue) Consider(_pendingStreamRecheckUtc.Value);
            if (_applyDirty) Consider(_retryApplyAfterUtc > nowUtc ? _retryApplyAfterUtc : nowUtc.AddMilliseconds(100));
            if (_restoreDirty) Consider(_retryRestoreAfterUtc > nowUtc ? _retryRestoreAfterUtc : nowUtc.AddMilliseconds(100));
            return best;
        }
    }

    internal static Func<string, int, ShellResult>? ShellRunnerOverride;
    internal static Func<(bool Ok, int? MainOutSource, bool MainOutMuted, bool Dec0Locked)>? LivePlaybackRecheckOverride;
    private static bool UseShellPath => Compat.IsLinux() || ShellRunnerOverride != null;
    private static bool UseNativeAvocPath => Compat.IsLinux() && ShellRunnerOverride == null && NativeAvoc.IsAvailable;
    private static bool UseNativeAlsaPath => Compat.IsLinux() && ShellRunnerOverride == null && NativeAlsa.IsAvailable;
    private static bool UseNativePath => UseNativeAvocPath && UseNativeAlsaPath;

    // #80: Power state & Game Mode guard helper (disengage on Game Mode or pm/state == 4|5; keep active on Picture Off == 3)
    public static bool ShouldDisengageForPowerOrGameMode(bool gameModeActive, int? pmState)
    {
        if (gameModeActive) return true;
        if (pmState is 4 or 5) return true; // Standby / Sleep
        return false; // pmState == 3 (Picture Off) keeps Guard active
    }

    private static ShellResult RunGuardShell(string cmd, int timeoutMs) =>
        ShellRunnerOverride != null ? ShellRunnerOverride(cmd, timeoutMs) : OutputDetector.RunShellResult(cmd, timeoutMs);

    private static void RecordEventLocked(DateTime tsUtc, string kind, string detail)
    {
        if (_events.Count >= MaxEvents) _events.Dequeue();
        _events.Enqueue(new TvDspGuardEvent(tsUtc.ToString("o"), kind, detail));
        _eventSeq++;
    }

    public static TvDspGuardEvent[] GetRecentEvents()
    {
        lock (_guardLock)
        {
            return _events.ToArray();
        }
    }

    internal static DateTime? GetPendingStreamRecheckUtcForTest()
    {
        lock (_guardLock) return _pendingStreamRecheckUtc;
    }

    internal static void ResetForTest()
    {
        lock (_guardLock)
        {
            ShellRunnerOverride = null;
            LivePlaybackRecheckOverride = null;
            OutputDetector.FastSpeakerSelectionOverride = null;
            _engaged = false;
            _configuredMode = TvDspGuardMode.Full;
            _engagedMode = TvDspGuardMode.Off;
            _engagedNight = false;
            _engagedGuardOverrides = false;
            _engagedSmTarget = -1;
            _engagedAvTarget = -1;
            _engaged3d = false;
            _engagedEqSig = "stock";
            _engagedAiTarget = -1;
            _engagedAiSoundTarget = null;
            _soundModeForced = false;
            _autoVolModified = false;
            _aiSceneForced = false;
            _aiSoundForced = false;
            _3dForced = false;
            _eqActive = false;
            _lastEqBands = null;
            _lastAtmosPresent = false;
            _lastAppliedOutput = null;
            _lastApplyUtc = DateTime.MinValue;
            _cachedDbState = null;
            _lastDriftCheckUtc = DateTime.MinValue;
            _inactiveSinceUtc = null;
            _lastState = "standby";
            _lastDetail = "init";
            _lastMmpcmActive = false;
            _hasStreamBaseline = false;
            _prevMmpcmOpen = false;
            _prevHwComprOpen = false;
            _prevDec0Locked = false;
            _prevActivePath = "idle";
            _prevDec0Codec = "unknown";
            _prevMainOutSource = null;
            _preRollActiveUntilUtc = null;
            _pendingStreamRecheckUtc = null;
            _pendingStreamRecheckReason = null;
            _streamRecheckFailCount = 0;
            _applyDirty = false;
            _anyWriteAttempted = false;
            _lastAttemptSig = "";
            _retryApplyAfterUtc = DateTime.MinValue;
            _restoreDirty = false;
            _restoreFailCount = 0;
            _retryRestoreAfterUtc = DateTime.MinValue;
            _consecutiveAlsaOnlyBounces = 0;
            _alsaBounceBackoffUntilUtc = DateTime.MinValue;
            _events.Clear();
            _eventSeq = 0;
            _cachedEvents = Array.Empty<TvDspGuardEvent>();
            _cachedEventsSeq = -1;
            _cachedSnapshot = null;
            _cachedSnapEqRef = null;
        }
    }

    private static bool IsUnknownCodec(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec)) return true;
        string c = codec.Trim();
        return c.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
               c.Equals("none", StringComparison.OrdinalIgnoreCase) ||
               c.Equals("0", StringComparison.Ordinal);
    }

    public static (bool Opened, string? Reason, string ActivePath) DetectStreamTransition(
        MuseSinkSnapshot sinks,
        AudioOutputState output,
        bool hasBaseline,
        bool prevMmpcmOpen,
        bool prevHwComprOpen,
        string prevActivePath,
        string prevDec0Codec,
        bool prevDec0Locked = false)
    {
        string activePath = OutputDetector.ClassifyActivePath(output, sinks);
        if (!hasBaseline)
            return (false, null, activePath);
        if (sinks.MmpcmOpen && !prevMmpcmOpen)
            return (true, "mmpcm-open", activePath);
        if (sinks.HwComprOpen && !prevHwComprOpen)
            return (true, "hw-open", activePath);
        if (!string.Equals(activePath, prevActivePath, StringComparison.Ordinal) && activePath != "idle")
        {
            // Closing sw-mmpcmsink / hw-mmaudiosink while SRC=10, MUTE=off, Dec0Locked=false falls back to "plusplayer"
            // on idle menu screens; do NOT treat sink teardown as a new PlusPlayer stream open.
            bool sinkTeardownToUnlockedMenu =
                activePath == "plusplayer" && !output.Dec0Locked &&
                (prevActivePath == "sw-mmpcmsink" || prevActivePath == "hw-mmaudiosink");
            if (!sinkTeardownToUnlockedMenu)
                return (true, $"path:{prevActivePath}->{activePath}", activePath);
        }
        if (activePath != "idle" &&
            !IsUnknownCodec(output.Dec0Codec) &&
            !string.Equals(output.Dec0Codec, prevDec0Codec, StringComparison.OrdinalIgnoreCase))
            return (true, $"codec:{prevDec0Codec}->{output.Dec0Codec}", activePath);
        if (activePath != "idle" && output.Dec0Locked && !prevDec0Locked)
            return (true, "dec0-lock", activePath);
        return (false, null, activePath);
    }

    public static TvDspGuardMode ParseMode(string? s) =>
        string.Equals(s, "keep-tone", StringComparison.OrdinalIgnoreCase) ? TvDspGuardMode.KeepTone :
        (string.Equals(s, "off", StringComparison.OrdinalIgnoreCase) ? TvDspGuardMode.Off : TvDspGuardMode.Full);

    public static string FormatMode(TvDspGuardMode m) => m switch
    {
        TvDspGuardMode.KeepTone => "keep-tone",
        TvDspGuardMode.Off => "off",
        _ => "full"
    };

    // Bug Fix #1: KeepTone must NEVER force SoundMode to Standard (1), even when SW DSP is disabled/bypassed.
    public static bool ShouldForceStandardMode(TvDspGuardMode mode, bool enableDsp = true) =>
        mode == TvDspGuardMode.Full;

    public static bool TryParseAvocIntReply(string? text, out int value, out int rc)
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

    public static int ParseDnseSceneValue(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return -1;
        var m = Regex.Match(text, @"values=([^\r\n]+)");
        if (!m.Success) return -1;
        string valPart = m.Groups[1].Value.Trim();
        int comma = valPart.IndexOf(',');
        string first = comma >= 0 ? valPart.Substring(0, comma).Trim() : valPart;
        return int.TryParse(first, out int v) ? v : -1;
    }

    internal static AvocBatchState ParseAvocBatch(string stdout, bool shellOk = true)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in (stdout ?? "").Split('\n'))
        {
            string line = raw.Trim();
            int idx = line.IndexOf('=');
            if (idx > 0) map[line.Substring(0, idx)] = line.Substring(idx + 1);
        }

        bool sm0Ok = TryParseAvocIntReply(map.GetValueOrDefault("SM0"), out int liveSm, out _);
        bool sm1Ok = TryParseAvocIntReply(map.GetValueOrDefault("SM1"), out int dbSm, out _);
        bool av0Ok = TryParseAvocIntReply(map.GetValueOrDefault("AV0"), out int liveAv, out _);
        bool av1Ok = TryParseAvocIntReply(map.GetValueOrDefault("AV1"), out int dbAv, out _);
        bool aiOk = TryParseAvocIntReply(map.GetValueOrDefault("AI"), out int dbAi, out _);
        int scn = ParseDnseSceneValue(map.GetValueOrDefault("SCN"));
        bool d3dOk = TryParseAlsaBool(map.GetValueOrDefault("D3D"), out bool live3d);
        string? liveAiSound = OutputDetector.ParseAlsaVector(map.GetValueOrDefault("AISOUND"));
        bool aiSoundOk = !string.IsNullOrEmpty(liveAiSound);
        int? alsaAv = OutputDetector.ParseAlsaInt(map.GetValueOrDefault("AVALSA"));
        int? alsaSm = OutputDetector.ParseAlsaInt(map.GetValueOrDefault("SMALSA"));

        var eqLiveOk = new bool[EqBandCount];
        var liveEq = new int[EqBandCount];
        var eqDbOk = new bool[EqBandCount];
        var dbEq = new int[EqBandCount];
        for (int b = 0; b < EqBandCount; b++)
        {
            eqLiveOk[b] = TryParseAvocIntReply(map.GetValueOrDefault($"EQ0_{b}"), out int lv, out _) && lv >= 0 && lv <= 100;
            liveEq[b] = eqLiveOk[b] ? lv : 50;
            eqDbOk[b] = TryParseAvocIntReply(map.GetValueOrDefault($"EQ1_{b}"), out int dv, out _) && dv >= 0 && dv <= 100;
            dbEq[b] = eqDbOk[b] ? dv : 50;
        }

        return new AvocBatchState(
            sm0Ok, liveSm, sm1Ok, dbSm, av0Ok, liveAv, av1Ok, dbAv, aiOk, dbAi, scn,
            eqLiveOk, liveEq, eqDbOk, dbEq, d3dOk, live3d, aiSoundOk, liveAiSound,
            alsaAv.HasValue, alsaAv ?? -1, alsaSm.HasValue, alsaSm ?? -1, shellOk);
    }

    private static bool TryParseAlsaBool(string? text, out bool val)
    {
        val = false;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = Regex.Match(text, @"values=(on|off|1|0)\b", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        string v = m.Groups[1].Value.ToLowerInvariant();
        val = v == "on" || v == "1";
        return true;
    }

    public static AvocLiveDrift ParseAvocLiveDrift(string stdout, bool shellOk = true)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in (stdout ?? "").Split('\n'))
        {
            string line = raw.Trim();
            int idx = line.IndexOf('=');
            if (idx > 0) map[line.Substring(0, idx)] = line.Substring(idx + 1);
        }

        bool smOk = TryParseAvocIntReply(map.GetValueOrDefault("SM0"), out int liveSm, out _);
        bool avOk = TryParseAvocIntReply(map.GetValueOrDefault("AV0"), out int liveAv, out _);
        int? alsaSm = OutputDetector.ParseAlsaInt(map.GetValueOrDefault("SMALSA"));
        int? alsaAv = OutputDetector.ParseAlsaInt(map.GetValueOrDefault("AVALSA"));
        int? alsaScn = map.ContainsKey("SCN") ? ParseDnseSceneValue(map.GetValueOrDefault("SCN")) : (int?)null;
        if (alsaScn.HasValue && alsaScn.Value < 0) alsaScn = null;
        bool? alsa3d = TryParseAlsaBool(map.GetValueOrDefault("D3D"), out bool d3dVal) ? d3dVal : (bool?)null;
        string? alsaAiSound = OutputDetector.ParseAlsaVector(map.GetValueOrDefault("AISOUND"));
        var eqOk = new bool[EqBandCount];
        var liveEq = new int[EqBandCount];
        for (int b = 0; b < EqBandCount; b++)
        {
            eqOk[b] = TryParseAvocIntReply(map.GetValueOrDefault($"EQ0_{b}"), out int lv, out _) && lv >= 0 && lv <= 100;
            liveEq[b] = eqOk[b] ? lv : 50;
        }
        return new AvocLiveDrift(
            smOk, liveSm, avOk, liveAv, eqOk, liveEq,
            alsaSm.HasValue, alsaSm ?? -1, alsaAv.HasValue, alsaAv ?? -1,
            shellOk, alsaScn, alsa3d, alsaAiSound);
    }

    public static bool IsOutputFreshSinceApply(AudioOutputState output, AudioOutputState? lastAppliedOutput, DateTime lastApplyUtc)
    {
        if (lastApplyUtc == DateTime.MinValue) return true;
        if (ReferenceEquals(output, lastAppliedOutput)) return false;
        if (output.ProbedAtUtc != DateTime.MinValue && output.ProbedAtUtc < lastApplyUtc) return false;
        return true;
    }

    public static string? DescribeLiveAvocDrift(
        int engagedAiTarget,
        bool engaged3d,
        int engagedSmTarget,
        int engagedAvTarget,
        bool eqActive,
        int[]? expectedEqBands,
        AudioOutputState? output,
        AvocLiveDrift? liveAvoc = null,
        string? engagedAiSoundTarget = null,
        bool checkAlsaAvSm = true)
    {
        if (output != null)
        {
            if (output.DnseScene.HasValue && output.DnseScene.Value > 0 && output.Dnse3dOn == true)
                return "ai+3d-collision";
            if (engagedAiTarget == 0 && output.DnseScene.HasValue && output.DnseScene.Value > 0)
                return $"scn={output.DnseScene.Value}!=0";
            if (engagedAiTarget == 1 && output.DnseScene.HasValue && output.DnseScene.Value == 0)
                return "scn=0!=1";
            if (engaged3d && output.Dnse3dOn == false)
                return "3d=off!=on";
            if (!engaged3d && output.Dnse3dOn == true)
                return "3d=on!=off";
            if (engagedAiTarget >= 0 && !string.IsNullOrEmpty(output.DnseAiSound))
            {
                string expectedAiSound = engagedAiSoundTarget ?? StockAiSoundValue;
                if (output.DnseAiSound != expectedAiSound)
                    return "aiSound";
            }
            if (checkAlsaAvSm && engagedSmTarget >= 0 && output.AlsaSoundMode.HasValue && output.AlsaSoundMode.Value != engagedSmTarget)
                return $"alsaSm={output.AlsaSoundMode.Value}!={engagedSmTarget}";
            if (checkAlsaAvSm && engagedAvTarget >= 0 && output.AlsaAutoVol.HasValue && output.AlsaAutoVol.Value != engagedAvTarget)
                return $"alsaAv={output.AlsaAutoVol.Value}!={engagedAvTarget}";
        }
        if (liveAvoc != null)
        {
            if (liveAvoc.AlsaScene.HasValue && liveAvoc.AlsaScene.Value > 0 && liveAvoc.Alsa3dOn == true)
                return "ai+3d-collision";
            if (engagedAiTarget == 0 && liveAvoc.AlsaScene.HasValue && liveAvoc.AlsaScene.Value > 0)
                return $"scn={liveAvoc.AlsaScene.Value}!=0";
            if (engagedAiTarget == 1 && liveAvoc.AlsaScene.HasValue && liveAvoc.AlsaScene.Value == 0)
                return "scn=0!=1";
            if (engaged3d && liveAvoc.Alsa3dOn == false)
                return "3d=off!=on";
            if (!engaged3d && liveAvoc.Alsa3dOn == true)
                return "3d=on!=off";
            if (engagedAiTarget >= 0 && !string.IsNullOrEmpty(liveAvoc.AlsaAiSound))
            {
                string expectedAiSound = engagedAiSoundTarget ?? StockAiSoundValue;
                if (liveAvoc.AlsaAiSound != expectedAiSound)
                    return "aiSound";
            }
            if (engagedSmTarget >= 0 && liveAvoc.SmOk && liveAvoc.LiveSm != engagedSmTarget)
                return $"sm0={liveAvoc.LiveSm}!={engagedSmTarget}";
            if (engagedAvTarget >= 0 && liveAvoc.AvOk && liveAvoc.LiveAv != engagedAvTarget)
                return $"av0={liveAvoc.LiveAv}!={engagedAvTarget}";
            if (checkAlsaAvSm && engagedSmTarget >= 0 && liveAvoc.AlsaSmOk && liveAvoc.AlsaSm != engagedSmTarget)
                return $"alsaSm={liveAvoc.AlsaSm}!={engagedSmTarget}";
            if (checkAlsaAvSm && engagedAvTarget >= 0 && liveAvoc.AlsaAvOk && liveAvoc.AlsaAv != engagedAvTarget)
                return $"alsaAv={liveAvoc.AlsaAv}!={engagedAvTarget}";
            if (eqActive && expectedEqBands != null && expectedEqBands.Length == EqBandCount &&
                liveAvoc.EqOk != null && liveAvoc.LiveEq != null)
            {
                for (int b = 0; b < EqBandCount; b++)
                {
                    if (liveAvoc.EqOk[b] && liveAvoc.LiveEq[b] != expectedEqBands[b])
                        return $"eq[{b}]={liveAvoc.LiveEq[b]}!={expectedEqBands[b]}";
                }
            }
        }
        return null;
    }

    public static bool HasLiveAvocDrift(
        int engagedAiTarget,
        bool engaged3d,
        int engagedSmTarget,
        int engagedAvTarget,
        bool eqActive,
        int[]? expectedEqBands,
        AudioOutputState? output,
        AvocLiveDrift? liveAvoc = null,
        string? engagedAiSoundTarget = null) =>
        DescribeLiveAvocDrift(
            engagedAiTarget, engaged3d, engagedSmTarget, engagedAvTarget,
            eqActive, expectedEqBands, output, liveAvoc, engagedAiSoundTarget) != null;

    // Spatial AI=1 routing:
    // - Spatial Cinema (spatial-ai / spatial-smooth): AI=1 (100% Original spatiality, D3D strictly off!)
    // - Clear Dialog (HW/2.0/4.0 & SW MCH) and Max Dialog (SW MCH): AI=1 (full spatiality + vocal filter or discrete FC!)
    // - Max Dialog (HW/2.0/4.0 C500 7-band EQ), Night (7-band EQ + AV=1), Cinema Loud/Warm/3D/Pure: AI=0
    public static int ComputeTargetAiScene(DspConfig cfg, TvDspGuardMode mode, bool allow7BandEq)
    {
        cfg.Clamp();
        if (!cfg.Enabled || cfg.SoundMode == "original" || mode == TvDspGuardMode.Off)
            return -1;
        if (cfg.SoundMode == "cinema")
            return (cfg.CinemaStyle == "spatial-ai" || cfg.CinemaStyle == "spatial-smooth") ? 1 : 0;
        if (cfg.SoundMode == "dialog")
        {
            if (!allow7BandEq) return 1;
            int d = (int)Math.Round(cfg.TotalDialogBoostDb());
            return d >= 9 ? 0 : 1;
        }
        if (cfg.SoundMode == "night")
            return cfg.NightStyle == "spatial" ? 1 : 0;
        return 0;
    }

    // Calibrated SoundMode routing:
    // - Spatial Cinema (spatial-ai / spatial-smooth) & Cinema Loud (amplify-3d): SM=5 Amplify (all paths)
    // - Clear Dialog (all paths) & Max Dialog on SW MCH with discrete FC (!allow7BandEq): SM=5 Amplify
    // - Night Spatial ("spatial"): SM=5 Amplify (keeps full AI=1 spatiality + AV=1 AGC + vocal filter / SW FC)
    // - Max Dialog on HW / PlusPlayer / SW 1.0/2.0/4.0 (allow7BandEq, d >= 9): SM=1 Standard (enables C500 7-band EQ)
    // - Warm Cinema / 3D Surround / Pure / Night Deep / Night Gentle: SM=1 Standard
    public static int ComputeTargetSoundMode(DspConfig cfg, TvDspGuardMode mode, bool allow7BandEq = true)
    {
        cfg.Clamp();
        if (!cfg.Enabled || cfg.SoundMode == "original" || mode != TvDspGuardMode.Full)
            return -1;
        if (cfg.SoundMode == "cinema" &&
            (cfg.CinemaStyle == "spatial-ai" || cfg.CinemaStyle == "spatial-smooth" || cfg.CinemaStyle == "amplify-3d"))
            return 5; // Samsung Amplify
        if (cfg.SoundMode == "dialog")
        {
            if (!allow7BandEq) return 5; // SW MCH with discrete FC stays on Samsung Amplify
            int d = (int)Math.Round(cfg.TotalDialogBoostDb());
            return d >= 9 ? 1 : 5; // Clear Dialog uses SM=5 + AI=1 + numid=172; Max Dialog HW/2.0/4.0 uses SM=1 + C500
        }
        if (cfg.SoundMode == "night" && cfg.NightStyle == "spatial")
            return 5; // Samsung Amplify (verified on S90C: SM=5 + AI=1 + AV=1 keeps AGC active!)
        return 1; // Samsung Standard
    }

    // Calibrated AutoVolume routing (RAM-only save_type=0):
    // - Night Deep ("deep"): AV=1 (AutoVolume Normal AGC) on both HW & SW
    // - Night Gentle ("gentle"): AV=0 (Matched Loudness — bass/treble night EQ without -8.4 dB AGC drop!)
    // - Cinema, Clear Dialog & Max Dialog (ALL paths — AV=1 removed from Max Dialog to eliminate -8.4 dB collapse!): AV=0
    public static int ComputeTargetAutoVolume(DspConfig cfg, TvDspGuardMode mode, bool allow7BandEq)
    {
        cfg.Clamp();
        if (!cfg.Enabled || cfg.SoundMode == "original" || mode == TvDspGuardMode.Off)
            return -1;
        if (cfg.SoundMode == "night" || cfg.NightMode)
            return cfg.NightStyle == "gentle" ? 0 : 1;
        return 0;
    }

    // Hard Safety Interlock: DNSE 3D Sound (numid=188 'dnse 3d sound enable') is ONLY ever allowed
    // when AI=0, Guard != Off, SoundMode == "cinema", and CinemaStyle is "3d-surround" or "amplify-3d".
    // NEVER allowed when targetAi == 1 (AI=1 + D3D=on causes -42..-66 dB cancellation!).
    public static bool ComputeTarget3dSound(DspConfig cfg, TvDspGuardMode mode, int targetAi)
    {
        cfg.Clamp();
        return cfg.Enabled &&
               mode != TvDspGuardMode.Off &&
               targetAi == 0 &&
               cfg.SoundMode == "cinema" &&
               (cfg.CinemaStyle == "3d-surround" || cfg.CinemaStyle == "amplify-3d");
    }

    // RAM-only ALSA 'dnse ai sound' (numid=172) vocal/treble filter target:
    // - Clear Dialog on HW/Atmos/PlusPlayer & SW without discrete FC (1.0/2.0/4.0): VocalAiSoundValue
    // - Cinema Smooth Spatial (spatial-smooth): VocalAiSoundValue (unless SW MCH discrete FC boost is active)
    // - Cinema Spatial (spatial-ai) when user explicitly raises Dialog Boost slider > 0 on HW/2.0/4.0: VocalAiSoundValue
    // - All other modes (default Spatial Cinema @ 0 dB, SW MCH Clear/Max Dialog, HW Max Dialog C500, Night, Original): null (stock 0,0,0,0,0,0,0,0)
    public static string? ComputeTargetAiSoundFilter(DspConfig cfg, TvDspGuardMode mode, bool allow7BandEq, int targetAi)
    {
        cfg.Clamp();
        if (!cfg.Enabled || cfg.SoundMode == "original" || mode == TvDspGuardMode.Off || targetAi != 1)
            return null;
        int d = (int)Math.Round(cfg.TotalDialogBoostDb());
        if (cfg.SoundMode == "cinema")
        {
            if (cfg.CinemaStyle == "spatial-smooth" && (allow7BandEq || d <= 0))
                return VocalAiSoundValue;
            if (cfg.CinemaStyle == "spatial-ai" && allow7BandEq && d > 0)
                return VocalAiSoundValue;
            return null;
        }
        if (cfg.SoundMode == "dialog" && allow7BandEq)
        {
            if (d > 0 && d < 9) return VocalAiSoundValue;
        }
        if (cfg.SoundMode == "night" && cfg.NightStyle == "spatial" && allow7BandEq)
        {
            return VocalAiSoundValue;
        }
        return null;
    }

    /// <summary>
    /// Decides whether full 7-band vocal EQ may be applied without double-stacking on top of CodeProbe's discrete FC mix-matrix.
    /// Allowed for HW mmaudiosink, PlusPlayer, and SW 1.0/2.0/4.0 Quad (no discrete FC channel!) identified via live swChannels or Dec0Channels.
    /// Returns false for SW with discrete FC (3.0/5.0/5.1/7.1), SW unknown channel count (fail-safe), and SW stereo-downmix of FC streams.
    /// </summary>
    public static bool ShouldAllow7BandEq(MuseSinkSnapshot sinks, AudioOutputState output, EffectiveDspPlan plan, int? swChannels = null)
    {
        if (!sinks.MmpcmOpen) return true;
        // When live swChannels from slot 4 sinkpad (pre-downmix input channels) is available:
        // SW 1.0/2.0/4.0 (Quad has NO discrete FC channel) NEVER has discrete FC boost (even in stereo-downmix),
        // so allow full 7-band vocal EQ;
        // SW 3.0/5.0/5.1/7.1 uses discrete FC / multichannel mix-matrix, so stay on SM=5 + FC / non-vocal Night EQ.
        if (swChannels.HasValue) return swChannels.Value <= 2 || swChannels.Value == 4;
        if (string.Equals(plan.OutputMode, "stereo-downmix", StringComparison.Ordinal)) return false;
        return output.Dec0Channels.HasValue && (output.Dec0Channels.Value <= 2 || output.Dec0Channels.Value == 4);
    }

    private static int[] BlendDeltas(int[] a, int[] b, double t)
    {
        var d = new int[EqBandCount];
        double clampedT = Math.Clamp(t, 0.0, 1.0);
        for (int i = 0; i < EqBandCount; i++)
            d[i] = (int)Math.Round(a[i] + (b[i] - a[i]) * clampedT, MidpointRounding.AwayFromZero);
        return d;
    }

    /// <summary>
    /// Computes target 7-band EQ deltas in dB for TV speakers.
    /// - allow7BandEq == true (HW mmaudiosink, Atmos, PlusPlayer, SW 1.0/2.0/4.0): full calibrated curves
    ///   (Open Cinema EQ, Open Vocal EQ, Speech Isolation C500, Soft Night EQ).
    /// - allow7BandEq == false (SW 3.0/5.0/5.1/7.1 or unknown fail-safe): non-vocal curves only
    ///   (Open Cinema EQ for Warm/3D, null for Clear/Max Dialog on SM=5 Amplify, Soft Night Bass-Cut).
    /// Returns null when stock DB EQ should be preserved/restored (Original, Cinema Pure @ 0 dB, Cinema Loud amplify-3d, SW MCH Dialog).
    /// </summary>
    public static int[]? ComputeTargetEqDeltasDb(DspConfig cfg, bool allow7BandEq, TvDspGuardMode mode = TvDspGuardMode.Full)
    {
        cfg.Clamp();
        if (!cfg.Enabled || cfg.SoundMode == "original" || mode == TvDspGuardMode.Off)
            return null;

        int[]? deltas = null;
        int d = (int)Math.Round(cfg.TotalDialogBoostDb());

        if (cfg.SoundMode == "cinema")
        {
            if (cfg.CinemaStyle == "spatial-ai" || cfg.CinemaStyle == "spatial-smooth" || cfg.CinemaStyle == "amplify-3d")
            {
                // Samsung SoundMode=5 (Amplify) hardware ignores 7-band EQ
                return null;
            }
            if (cfg.CinemaStyle == "living-room" || cfg.CinemaStyle == "3d-surround")
            {
                if (allow7BandEq)
                {
                    if (d <= 0) deltas = (int[])OpenCinemaDeltasDb.Clone();
                    else if (d <= 6) deltas = BlendDeltas(OpenCinemaDeltasDb, OpenVocalDeltasDb, d / 6.0);
                    else if (d < 9) deltas = BlendDeltas(OpenVocalDeltasDb, MaxDialogC500DeltasDb, (d - 6) / 3.0);
                    else deltas = (int[])MaxDialogC500DeltasDb.Clone();
                }
                else
                {
                    // SW 3.0..7.1: Open Cinema EQ at d=0 (0 dB FC); at d>=9 bass-trim only; intermediate custom slider leaves FC clean.
                    if (d <= 0) deltas = (int[])OpenCinemaDeltasDb.Clone();
                    else if (d >= 9) deltas = (int[])SwMaxDialogBassTrimDeltasDb.Clone();
                }
            }
            else // "pure"
            {
                if (allow7BandEq && d > 0)
                {
                    if (d <= 6)
                    {
                        deltas = new int[EqBandCount];
                        double t = d / 6.0;
                        for (int b = 0; b < EqBandCount; b++)
                            deltas[b] = (int)Math.Round(OpenVocalDeltasDb[b] * t, MidpointRounding.AwayFromZero);
                    }
                    else if (d < 9) deltas = BlendDeltas(OpenVocalDeltasDb, MaxDialogC500DeltasDb, (d - 6) / 3.0);
                    else deltas = (int[])MaxDialogC500DeltasDb.Clone();
                }
                else if (!allow7BandEq && d >= 9)
                {
                    deltas = (int[])SwMaxDialogBassTrimDeltasDb.Clone();
                }
            }
        }
        else if (cfg.SoundMode == "dialog")
        {
            if (allow7BandEq && d >= 9)
            {
                // Max Dialog on HW / PlusPlayer / SW 1.0/2.0/4.0 uses SM=1 + AI=0 + AV=0 + C500 7-band EQ
                deltas = (int[])MaxDialogC500DeltasDb.Clone();
            }
            else
            {
                // Clear Dialog HW/2.0/4.0 uses SM=5 + AI=1 + numid=172 vocal filter (no 7-band EQ);
                // SW 3.0/5.0/5.1/7.1 uses SM=5 + AI=1 + discrete FC (+6 / +9 dB) (no 7-band EQ).
                return null;
            }
        }
        else if (cfg.SoundMode == "night")
        {
            if (cfg.NightStyle == "spatial")
            {
                // Samsung SoundMode=5 (Amplify) hardware ignores 7-band EQ; Night Spatial uses AI=1 + numid=172 / SW FC + AV=1
                return null;
            }
            if (allow7BandEq && d > 0)
            {
                if (d <= 3)
                    deltas = BlendDeltas(SoftNightBassCutDeltasDb, SoftNightEqDeltasDb, d / 3.0);
                else if (d < 9)
                    deltas = BlendDeltas(SoftNightEqDeltasDb, SoftNightMaxVocalDeltasDb, (d - 3) / 6.0);
                else
                    deltas = (int[])SoftNightMaxVocalDeltasDb.Clone();
            }
            else
            {
                deltas = (int[])SoftNightBassCutDeltasDb.Clone();
            }
        }

        if (deltas == null) return null;
        bool anyNonZero = false;
        for (int b = 0; b < EqBandCount; b++)
        {
            deltas[b] = Math.Clamp(deltas[b], -10, 10);
            if (deltas[b] != 0) anyNonZero = true;
        }
        return anyNonZero ? deltas : null;
    }

    public static int[] ComputeTargetEqValues(int[] deltasDb, TvDspGuardMode mode, int[]? dbEq = null, bool[]? dbEqOk = null)
    {
        var vals = new int[EqBandCount];
        for (int b = 0; b < EqBandCount; b++)
        {
            int baseVal = (mode != TvDspGuardMode.Full && dbEq != null && dbEqOk != null && dbEqOk[b]) ? dbEq[b] : 50;
            vals[b] = Math.Clamp(baseVal + deltasDb[b] * 5, 0, 100);
        }
        return vals;
    }

    // Pure decision helper for unit-testing active-playback gating + hysteresis without live D-Bus
    public static (string Action, string NextState, string Detail) EvaluateTransition(
        bool enabled,
        string soundMode,
        TvDspGuardMode mode,
        bool hasAnyAvocWork,
        bool standaloneTvSpeakers,
        int? mainOutSource,
        bool dec0Locked,
        MuseSinkSnapshot sinks,
        bool currentlyEngaged,
        DateTime? inactiveSinceUtc,
        DateTime nowUtc,
        bool mainOutMuted = false,
        bool preRollActive = false,
        bool hwSpatialV2bActive = false)
    {
        if (!enabled)
        {
            return (currentlyEngaged ? "restore-now" : "noop", "off", "disabled");
        }
        if (string.Equals(soundMode, "original", StringComparison.OrdinalIgnoreCase))
        {
            return (currentlyEngaged ? "restore-now" : "noop", "bypass", "original-bypass");
        }
        if (mode == TvDspGuardMode.Off || !hasAnyAvocWork)
        {
            return (currentlyEngaged ? "restore-now" : "noop", "off", "mode-off");
        }
        if (!standaloneTvSpeakers)
        {
            return (currentlyEngaged ? "restore-now" : "noop", "standby", "standby-external");
        }
        if (mainOutSource == 11 && !hwSpatialV2bActive)
        {
            return (currentlyEngaged ? "restore-now" : "noop", "standby", "standby-dec1");
        }

        bool playbackActive = hwSpatialV2bActive || sinks.MmpcmOpen || sinks.HwComprOpen || (mainOutSource == 10 && (dec0Locked || !mainOutMuted || preRollActive));
        if (playbackActive)
        {
            string pathTag = hwSpatialV2bActive
                ? "engaged-hw-ms12-atmos"
                : (sinks.MmpcmOpen
                    ? "engaged-mmpcmsink"
                    : (sinks.HwComprOpen ? "engaged-hw-codec" : "engaged-plusplayer"));
            return ("engage", "active", pathTag);
        }

        int holdMs = string.Equals(soundMode, "night", StringComparison.OrdinalIgnoreCase)
            ? NightHysteresisMs
            : HysteresisMs;
        if (currentlyEngaged)
        {
            if (inactiveSinceUtc.HasValue && (nowUtc - inactiveSinceUtc.Value).TotalMilliseconds >= holdMs)
            {
                return ("restore-now", "standby", "standby-idle");
            }
            return ("hold", "active", "hysteresis-hold");
        }
        return ("noop", "standby", "standby-idle");
    }

    public static bool ComputeReported3dActive(bool engaged, bool target3d, bool atmosPresent) =>
        engaged && target3d && !atmosPresent;

    private static TvDspGuardSnapshot GetOrBuildSnapshotLocked(string modeStr, bool mmpcmActive, bool effectiveAtmos)
    {
        if (_cachedEventsSeq != _eventSeq)
        {
            _cachedEvents = _events.Count == 0 ? Array.Empty<TvDspGuardEvent>() : _events.ToArray();
            _cachedEventsSeq = _eventSeq;
        }
        bool nightActive = _engaged && _engagedNight;
        bool eqActive = _engaged && _eqActive;
        bool aiBoostActive = _engaged && _engagedAiSoundTarget != null;
        bool threeDActive = ComputeReported3dActive(_engaged, _engaged3d, effectiveAtmos);
        bool autoVolActive = _engaged && _engagedAvTarget == 1;
        int[]? eqSrc = eqActive ? _lastEqBands : null;

        var cached = _cachedSnapshot;
        if (cached != null &&
            cached.EventSeq == _eventSeq &&
            cached.Engaged == _engaged &&
            cached.NightActive == nightActive &&
            cached.MmpcmActive == mmpcmActive &&
            cached.EqActive == eqActive &&
            cached.AiBoostActive == aiBoostActive &&
            cached.ThreeDActive == threeDActive &&
            cached.AutoVolActive == autoVolActive &&
            ReferenceEquals(_cachedSnapEqRef, eqSrc) &&
            string.Equals(cached.State, _lastState, StringComparison.Ordinal) &&
            string.Equals(cached.Mode, modeStr, StringComparison.Ordinal) &&
            string.Equals(cached.Detail, _lastDetail, StringComparison.Ordinal))
        {
            return cached;
        }

        _cachedSnapEqRef = eqSrc;
        _cachedSnapshot = new TvDspGuardSnapshot(
            _lastState,
            modeStr,
            _lastDetail,
            _engaged,
            nightActive,
            mmpcmActive,
            eqActive,
            eqSrc != null ? (int[])eqSrc.Clone() : null,
            aiBoostActive,
            threeDActive,
            autoVolActive,
            _cachedEvents,
            _eventSeq);
        return _cachedSnapshot;
    }

    public static TvDspGuardSnapshot GetSnapshot()
    {
        lock (_guardLock)
        {
            return GetOrBuildSnapshotLocked(FormatMode(_engaged ? _engagedMode : _configuredMode), _lastMmpcmActive, _lastAtmosPresent);
        }
    }

    public static TvDspGuardSnapshot Update(
        DspConfig cfg,
        AudioOutputState output,
        EffectiveDspPlan plan,
        MuseSinkSnapshot sinks,
        DateTime? nowUtc = null,
        int? swChannels = null,
        bool alsaMonitorQuiet = false,
        bool hwSpatialV2bActive = false)
    {
        cfg.Clamp();
        TvDspGuardMode mode = ParseMode(cfg.TvDspGuardMode);
        DateTime now = nowUtc ?? DateTime.UtcNow;

        // When V2b HW Dolby MS12 Atmos is active on TV Speakers, treat as native HW MS12 Atmos
        // (never force SW mmpcmsink profile or suppress hardware DAP/OTS virtualization).
        var effectiveSinks = hwSpatialV2bActive
            ? sinks with { MmpcmOpen = false, HwComprOpen = true }
            : sinks;

        lock (_guardLock)
        {
            _configuredMode = mode;
            _lastSoundMode = cfg.SoundMode;
            _lastMmpcmActive = effectiveSinks.MmpcmOpen;
            bool effectiveAtmos = (output.AtmosPresent && !effectiveSinks.MmpcmOpen) || hwSpatialV2bActive;
            _lastAtmosPresent = effectiveAtmos;
            bool standalone = output.IsStandaloneTvSpeakers;
            if (standalone)
            {
                int? fastSpk = OutputDetector.TryGetFastSpeakerSelection();
                if (fastSpk.HasValue && fastSpk.Value != 0) standalone = false;
            }

            // Detect new stream opens (MmpcmOpen/HwComprOpen/Dec0Locked false->true, active path change, or codec change)
            var (streamOpened, transitionReason, activePath) = DetectStreamTransition(
                effectiveSinks, output, _hasStreamBaseline, _prevMmpcmOpen, _prevHwComprOpen, _prevActivePath, _prevDec0Codec, _prevDec0Locked);
            _hasStreamBaseline = true;
            _prevMmpcmOpen = effectiveSinks.MmpcmOpen;
            _prevHwComprOpen = effectiveSinks.HwComprOpen;
            _prevDec0Locked = output.Dec0Locked;
            _prevActivePath = activePath;
            _prevDec0Codec = output.Dec0Codec;

            // Only treat output.DnseScene / output.Dnse3dOn / output.Alsa* as drift when probed AFTER our last ApplyGuardLocked()
            // so stale pre-apply 1.5s async probes never trigger redundant AVOC thrash or kill freshly enabled 3D!
            bool outputFresh = IsOutputFreshSinceApply(output, _lastAppliedOutput, _lastApplyUtc);

            // Hard Safety Interlock: if live Adaptive Sound+ (dnse scene info > 0) ever collides with 3D=on,
            // kill dnse 3d sound enable IMMEDIATELY to prevent -38..-50 dB surround cancellation!
            // Gate on standalone TV speakers so Q-Symphony (route 8/9/10/16/17/18) DNSE is never disturbed.
            bool liveAiCollision = standalone && outputFresh && output.DnseScene.HasValue && output.DnseScene.Value > 0 && output.Dnse3dOn == true;
            if (liveAiCollision && UseShellPath)
            {
                bool ilOk = UseNativeAlsaPath
                    ? NativeAlsa.TryWriteBool("dnse 3d sound enable", false)
                    : RunGuardShell("amixer -c 0 cset 'name=dnse 3d sound enable' off >/dev/null 2>&1 || true", 2000).Ok;
                RecordEventLocked(now, "interlock", $"killed-3d scn={output.DnseScene} ok={ilOk}");
                _lastAppliedOutput = output;
                _lastApplyUtc = ShellRunnerOverride != null ? now : DateTime.UtcNow;
            }

            // Pre-roll arming: when DEC0 attaches fresh (mainOutSource != 10 -> 10) while still muted,
            // engage Guard immediately during the ~1.6 s muted pre-roll so Night/Dialog/Cinema is active
            // BEFORE omxaudiodec-omx unmutes. Idle SRC=10 MUTE=on (e.g. YouTube Home) never triggers this.
            if (output.Ok && output.MainOutSource == 10 && output.MainOutMuted && !output.Dec0Locked &&
                _prevMainOutSource.HasValue && _prevMainOutSource.Value != 10)
            {
                _preRollActiveUntilUtc = now.AddMilliseconds(PreRollWindowMs);
                RecordEventLocked(now, "stream-preroll", $"src={_prevMainOutSource.Value}->10 window={PreRollWindowMs}ms");
            }
            else if (output.MainOutSource != 10 || !output.MainOutMuted || output.Dec0Locked)
            {
                _preRollActiveUntilUtc = null;
            }
            if (output.Ok && output.MainOutSource.HasValue)
            {
                _prevMainOutSource = output.MainOutSource;
            }
            bool preRollActive = _preRollActiveUntilUtc.HasValue && now < _preRollActiveUntilUtc.Value && output.MainOutSource == 10;

            // Never double-stack vocal EQ / numid=172 with CodeProbe discrete FC mix-matrix (SW 3.0/5.0/5.1/7.1)!
            // Allow vocal filter / C500 EQ on HW mmaudiosink, PlusPlayer, HW MS12 V2b Atmos, and SW 1.0/2.0/4.0 Quad.
            bool allow7BandEq = ShouldAllow7BandEq(effectiveSinks, output, plan, swChannels);
            int[]? targetEqDeltas = ComputeTargetEqDeltasDb(cfg, allow7BandEq, mode);
            int targetAi = ComputeTargetAiScene(cfg, mode, allow7BandEq);
            int targetSm = ComputeTargetSoundMode(cfg, mode, allow7BandEq);
            int targetAv = ComputeTargetAutoVolume(cfg, mode, allow7BandEq);
            bool target3d = !hwSpatialV2bActive && ComputeTarget3dSound(cfg, mode, targetAi);
            string? targetAiSound = ComputeTargetAiSoundFilter(cfg, mode, allow7BandEq, targetAi);
            bool wantNight = mode != TvDspGuardMode.Off && (cfg.SoundMode == "night" || cfg.NightMode) && targetAv == 1;
            bool wantGuardOverrides = mode != TvDspGuardMode.Off;
            bool hasAnyAvocWork = wantGuardOverrides && (wantNight || targetEqDeltas != null || targetAi >= 0 || targetSm >= 0 || targetAv >= 0 || target3d || targetAiSound != null || wantGuardOverrides);

            var (action, nextState, detail) = EvaluateTransition(
                cfg.Enabled, cfg.SoundMode, mode, hasAnyAvocWork,
                standalone, output.MainOutSource, output.Dec0Locked, effectiveSinks,
                _engaged, _inactiveSinceUtc, now, output.MainOutMuted, preRollActive, hwSpatialV2bActive);

            if (action == "engage")
            {
                _inactiveSinceUtc = null;
                if (streamOpened)
                {
                    _pendingStreamRecheckUtc = now.AddMilliseconds(StreamSettleDelayMs);
                    _pendingStreamRecheckReason = transitionReason ?? "stream-open";
                    _streamRecheckFailCount = 0;
                    _consecutiveAlsaOnlyBounces = 0;
                    _alsaBounceBackoffUntilUtc = DateTime.MinValue;
                    RecordEventLocked(now, "stream-transition",
                        $"{_pendingStreamRecheckReason} path={activePath} codec={output.Dec0Codec} settle={StreamSettleDelayMs}ms");
                }

                string eqSig = targetEqDeltas == null ? "stock" : string.Join(",", targetEqDeltas);
                string attemptSig = $"{FormatMode(mode)}|{wantGuardOverrides}|{wantNight}|{targetSm}|{targetAv}|{target3d}|{eqSig}|{targetAi}|{targetAiSound}";
                bool targetsChanged = !_engaged ||
                    _engagedMode != mode ||
                    _engagedGuardOverrides != wantGuardOverrides ||
                    _engagedNight != wantNight ||
                    _engagedSmTarget != targetSm ||
                    _engagedAvTarget != targetAv ||
                    _engaged3d != target3d ||
                    _engagedEqSig != eqSig ||
                    _engagedAiTarget != targetAi ||
                    _engagedAiSoundTarget != targetAiSound;

                bool targetsChangedSinceLastAttempt = attemptSig != _lastAttemptSig;
                if (targetsChanged && targetsChangedSinceLastAttempt)
                {
                    _consecutiveAlsaOnlyBounces = 0;
                    _alsaBounceBackoffUntilUtc = DateTime.MinValue;
                }

                bool allowAlsaBounceChecks = now >= _alsaBounceBackoffUntilUtc;
                string? outputDriftWhy = null;
                if (_engaged && outputFresh)
                {
                    outputDriftWhy = DescribeLiveAvocDrift(
                        _engagedAiTarget, _engaged3d, _engagedSmTarget, _engagedAvTarget,
                        _eqActive, _lastEqBands, output, liveAvoc: null, _engagedAiSoundTarget,
                        checkAlsaAvSm: allowAlsaBounceChecks);
                    bool alsaClean =
                        (_engagedSmTarget < 0 || !output.AlsaSoundMode.HasValue || output.AlsaSoundMode.Value == _engagedSmTarget) &&
                        (_engagedAvTarget < 0 || !output.AlsaAutoVol.HasValue || output.AlsaAutoVol.Value == _engagedAvTarget) &&
                        (output.AlsaSoundMode.HasValue || output.AlsaAutoVol.HasValue);
                    if (alsaClean)
                    {
                        _consecutiveAlsaOnlyBounces = 0;
                        _alsaBounceBackoffUntilUtc = DateTime.MinValue;
                    }
                }

                bool needApply = targetsChanged || _applyDirty || liveAiCollision || outputDriftWhy != null;
                string applyReason = targetsChanged
                    ? (!_engaged ? "engage" : "config-change")
                    : (_applyDirty ? "retry" : (liveAiCollision ? "interlock" : (outputDriftWhy != null ? $"drift({outputDriftWhy})" : "apply")));

                if (outputDriftWhy != null && !targetsChanged && !_applyDirty)
                {
                    RecordEventLocked(now, "drift", $"probe {outputDriftWhy}");
                }

                bool streamSettleDue = _pendingStreamRecheckUtc.HasValue && now >= _pendingStreamRecheckUtc.Value;
                if (streamSettleDue)
                {
                    string recheckWhy = _pendingStreamRecheckReason ?? "stream-open";
                    _pendingStreamRecheckUtc = null;
                    _pendingStreamRecheckReason = null;
                    if (!needApply && _engaged)
                    {
                        if (UseShellPath)
                        {
                            _lastDriftCheckUtc = now;
                            var liveAvoc = ReadLiveAvocDrift(_engagedSmTarget >= 0, _engagedAvTarget >= 0, _eqActive, includeAlsaDsp: true);
                            if (!liveAvoc.ShellOk)
                            {
                                RecordEventLocked(now, "stream-recheck-fail", $"{recheckWhy} shell-failed");
                                if (_streamRecheckFailCount < 2)
                                {
                                    _streamRecheckFailCount++;
                                    _pendingStreamRecheckUtc = now.AddMilliseconds(ApplyRetryDelayMs);
                                    _pendingStreamRecheckReason = recheckWhy;
                                }
                                else
                                {
                                    needApply = true;
                                    applyReason = $"stream-recheck-fallback({recheckWhy})";
                                }
                            }
                            else
                            {
                                string? driftWhy = DescribeLiveAvocDrift(
                                    _engagedAiTarget, _engaged3d, _engagedSmTarget, _engagedAvTarget,
                                    _eqActive, _lastEqBands, outputFresh ? output : null, liveAvoc, _engagedAiSoundTarget,
                                    checkAlsaAvSm: true);
                                if (driftWhy != null)
                                {
                                    RecordEventLocked(now, "stream-recheck-drift", $"{recheckWhy} {driftWhy}");
                                    needApply = true;
                                    applyReason = $"stream-recheck({driftWhy})";
                                }
                                else
                                {
                                    _streamRecheckFailCount = 0;
                                    bool alsaMissing = (_engagedAvTarget >= 0 && !liveAvoc.AlsaAvOk) || (_engagedSmTarget >= 0 && !liveAvoc.AlsaSmOk);
                                    if (!alsaMissing)
                                    {
                                        _consecutiveAlsaOnlyBounces = 0;
                                        _alsaBounceBackoffUntilUtc = DateTime.MinValue;
                                    }
                                    RecordEventLocked(now, "stream-recheck-ok",
                                        $"{recheckWhy} sm={liveAvoc.LiveSm}/{liveAvoc.AlsaSm} av={liveAvoc.LiveAv}/{liveAvoc.AlsaAv}{(alsaMissing ? " alsa=na" : "")}");
                                }
                            }
                        }
                        else
                        {
                            RecordEventLocked(now, "stream-recheck-ok", $"{recheckWhy} stub");
                        }
                    }
                }
                else if (!needApply && !_restoreDirty && _engaged && UseShellPath &&
                         (now - _lastDriftCheckUtc).TotalMilliseconds >= (UseNativePath ? (alsaMonitorQuiet ? QuietNativeDriftCheckIntervalMs : NativeDriftCheckIntervalMs) : DriftCheckIntervalMs) &&
                         (_engagedSmTarget >= 0 || _engagedAvTarget >= 0 || _eqActive))
                {
                    _lastDriftCheckUtc = now;
                    try
                    {
                        var liveAvoc = ReadLiveAvocDrift(_engagedSmTarget >= 0, _engagedAvTarget >= 0, _eqActive, includeAlsaDsp: false);
                        if (!liveAvoc.ShellOk)
                        {
                            RecordEventLocked(now, "drift-read-fail", "periodic-shell-failed");
                        }
                        else
                        {
                            string? driftWhy = DescribeLiveAvocDrift(
                                _engagedAiTarget, _engaged3d, _engagedSmTarget, _engagedAvTarget,
                                _eqActive, _lastEqBands, outputFresh ? output : null, liveAvoc, _engagedAiSoundTarget,
                                checkAlsaAvSm: allowAlsaBounceChecks);
                            if (driftWhy != null)
                            {
                                RecordEventLocked(now, "drift", $"periodic {driftWhy}");
                                needApply = true;
                                applyReason = $"drift({driftWhy})";
                            }
                            else if ((_engagedSmTarget < 0 || (liveAvoc.AlsaSmOk && liveAvoc.AlsaSm == _engagedSmTarget)) &&
                                     (_engagedAvTarget < 0 || (liveAvoc.AlsaAvOk && liveAvoc.AlsaAv == _engagedAvTarget)))
                            {
                                _consecutiveAlsaOnlyBounces = 0;
                                _alsaBounceBackoffUntilUtc = DateTime.MinValue;
                            }
                        }
                    }
                    catch { }
                }

                bool throttledRetry = _applyDirty && !targetsChangedSinceLastAttempt && now < _retryApplyAfterUtc;
                bool checkFreshSpk = (needApply && !throttledRetry) || _restoreDirty;
                if (checkFreshSpk &&
                    ((Compat.IsLinux() && ShellRunnerOverride == null) || OutputDetector.FastSpeakerSelectionOverride != null))
                {
                    int? freshSpk = OutputDetector.TryGetFastSpeakerSelection(forceRefresh: true);
                    if (freshSpk.HasValue && freshSpk.Value != 0)
                    {
                        _inactiveSinceUtc = null;
                        _pendingStreamRecheckUtc = null;
                        _pendingStreamRecheckReason = null;
                        if ((_engaged || _anyWriteAttempted || _restoreDirty) && (!_restoreDirty || now >= _retryRestoreAfterUtc))
                        {
                            RestoreUnlocked(standaloneHint: false, nowUtc: now, reason: "standby-external", allowRetryOnFailure: true);
                        }
                        _lastState = _restoreDirty ? "retrying" : "standby";
                        _lastDetail = _restoreDirty ? "standby-external-restore-retry" : "standby-external";
                        return GetSnapshot();
                    }
                }
                bool hadRestoreDirty = _restoreDirty;
                _restoreDirty = false;
                _restoreFailCount = 0;
                _retryRestoreAfterUtc = DateTime.MinValue;
                if (hadRestoreDirty && !needApply)
                {
                    needApply = true;
                    applyReason = "resume-after-restore-fail";
                }
                if (needApply && !throttledRetry)
                {
                    _lastAttemptSig = attemptSig;
                    ApplyGuardLocked(mode, wantGuardOverrides, wantNight, targetSm, targetAv, target3d, targetEqDeltas, eqSig, targetAi, targetAiSound, output, now, applyReason);
                }

                if (_applyDirty && !_engaged)
                {
                    _lastState = "retrying";
                    _lastDetail = "apply-retry";
                }
                else
                {
                    _lastState = "active";
                    var detailParts = new List<string>(9) { detail };
                    if (wantNight) detailParts.Add("night");
                    else if (targetAv == 1) detailParts.Add("av");
                    if (targetSm == 5) detailParts.Add("amp");
                    if (targetAi == 1) detailParts.Add("ai");
                    if (targetAiSound != null) detailParts.Add("vocal");
                    if (target3d && !effectiveAtmos) detailParts.Add("3d");
                    if (_eqActive) detailParts.Add("eq");
                    if (_applyDirty) detailParts.Add("retry");
                    _lastDetail = string.Join("-", detailParts);
                }
            }
            else if (action == "hold")
            {
                if (!_inactiveSinceUtc.HasValue) _inactiveSinceUtc = now;
                _lastState = "active";
                _lastDetail = "hysteresis-hold";
            }
            else if (action == "restore-now")
            {
                // Guard against stale mainOutMuted=true snapshots (e.g. YouTube OPUS pre-roll where sdp_alsa.ko
                // omits snd_ctl_notify on 'main out mute: put 0' and dec0 out lock state remains 0 / Unlock(skip)).
                if (detail == "standby-idle" && !_restoreDirty &&
                    TryReadLivePlaybackForIdleRestore(out int? liveSrc, out bool liveMuted, out bool liveLocked) &&
                    liveSrc == 10 && (!liveMuted || liveLocked))
                {
                    _inactiveSinceUtc = null;
                    _lastState = "active";
                    _lastDetail = "engaged-plusplayer";
                    RecordEventLocked(now, "restore-cancelled",
                        $"reason=standby-idle src={liveSrc} mute={(liveMuted ? 1 : 0)} lock={(liveLocked ? 1 : 0)}");
                    return GetOrBuildSnapshotLocked(FormatMode(mode), effectiveSinks.MmpcmOpen, effectiveAtmos);
                }

                bool restored = true;
                if (!_restoreDirty || now >= _retryRestoreAfterUtc)
                {
                    restored = RestoreUnlocked(standaloneHint: standalone, nowUtc: now, reason: detail, allowRetryOnFailure: true);
                }
                else
                {
                    restored = false;
                }
                if (!restored && _restoreDirty)
                {
                    // Preserve _inactiveSinceUtc across restore retries so standby-idle never flickers back to hysteresis-hold
                    _lastState = "retrying";
                    _lastDetail = $"{detail}-restore-retry";
                }
                else
                {
                    _inactiveSinceUtc = null;
                    _lastState = nextState;
                    _lastDetail = detail;
                }
            }
            else
            {
                _inactiveSinceUtc = null;
                _pendingStreamRecheckUtc = null;
                _pendingStreamRecheckReason = null;
                if ((_anyWriteAttempted || _applyDirty || _restoreDirty) && now >= _retryRestoreAfterUtc)
                {
                    RestoreUnlocked(
                        standaloneHint: standalone,
                        nowUtc: now,
                        reason: _restoreDirty ? $"retry-restore({detail})" : "cleanup-failed-apply",
                        allowRetryOnFailure: true);
                }
                _lastState = _restoreDirty ? "retrying" : nextState;
                _lastDetail = _restoreDirty ? $"{detail}-restore-retry" : detail;
            }

            return GetOrBuildSnapshotLocked(FormatMode(mode), effectiveSinks.MmpcmOpen, effectiveAtmos);
        }
    }

    private static bool TryReadLivePlaybackForIdleRestore(out int? mainOutSource, out bool mainOutMuted, out bool dec0Locked)
    {
        mainOutSource = null;
        mainOutMuted = true;
        dec0Locked = false;
        if (LivePlaybackRecheckOverride != null)
        {
            var r = LivePlaybackRecheckOverride();
            if (!r.Ok) return false;
            mainOutSource = r.MainOutSource;
            mainOutMuted = r.MainOutMuted;
            dec0Locked = r.Dec0Locked;
            return true;
        }
        if (!Compat.IsLinux() || ShellRunnerOverride != null || !NativeAlsa.IsAvailable)
            return false;
        bool srcOk = NativeAlsa.TryReadMainOutSource(out int srcVal);
        if (!srcOk) return false;
        bool muteOk = NativeAlsa.TryReadBool("main out mute", out bool muteVal);
        bool lockOk = NativeAlsa.TryReadDec0Locked(out bool lockVal);
        if (!muteOk && !lockOk) return false;
        mainOutSource = srcVal;
        mainOutMuted = muteOk ? muteVal : true;
        dec0Locked = lockOk && lockVal;
        return true;
    }

    public static bool RestoreUnconditional(DateTime? nowUtc = null)
    {
        lock (_guardLock)
        {
            _inactiveSinceUtc = null;
            bool ok = RestoreUnlocked(standaloneHint: null, nowUtc: nowUtc ?? DateTime.UtcNow, reason: "unconditional");
            _lastState = "off";
            _lastDetail = "restored-stock";
            _cachedSnapshot = null;
            return ok;
        }
    }

#if DEV_CLI
    internal static (AvocBatchState State, double ElapsedMs) BenchmarkReadAvocBatch()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var st = ReadAvocBatch();
        sw.Stop();
        return (st, sw.Elapsed.TotalMilliseconds);
    }
#endif

    private static AvocBatchState ReadAvocBatchNative()
    {
        bool sm0Ok = NativeAvoc.TryGetSoundMode(0, out int liveSm);
        bool sm1Ok = NativeAvoc.TryGetSoundMode(1, out int dbSm);
        bool av0Ok = NativeAvoc.TryGetAutoVolume(0, out int liveAv);
        bool av1Ok = NativeAvoc.TryGetAutoVolume(1, out int dbAv);
        bool aiOk = NativeAvoc.TryGetAiAudioSceneBased(out int dbAi);

        int scn = NativeAlsa.TryReadInt("dnse scene info", out int scnVal) ? scnVal : -1;
        bool d3dOk = NativeAlsa.TryReadBool("dnse 3d sound enable", out bool live3d);
        bool aiSoundOk = NativeAlsa.TryReadIntVector("dnse ai sound", out string liveAiSound);
        bool alsaAvOk = NativeAlsa.TryReadInt("dnse auto vol", out int alsaAv);
        bool alsaSmOk = NativeAlsa.TryReadInt("sound mode", out int alsaSm);

        var eqLiveOk = new bool[EqBandCount];
        var liveEq = new int[EqBandCount];
        var eqDbOk = new bool[EqBandCount];
        var dbEq = new int[EqBandCount];
        for (int b = 0; b < EqBandCount; b++)
        {
            eqLiveOk[b] = NativeAvoc.TryGet7bandEqualizer((uint)b, 0, out int lv) && lv >= 0 && lv <= 100;
            liveEq[b] = eqLiveOk[b] ? lv : 50;
            eqDbOk[b] = NativeAvoc.TryGet7bandEqualizer((uint)b, 1, out int dv) && dv >= 0 && dv <= 100;
            dbEq[b] = eqDbOk[b] ? dv : 50;
        }

        bool ok = sm0Ok || sm1Ok || av0Ok || av1Ok || aiOk;
        return new AvocBatchState(
            sm0Ok, liveSm, sm1Ok, dbSm, av0Ok, liveAv, av1Ok, dbAv, aiOk, dbAi, scn,
            eqLiveOk, liveEq, eqDbOk, dbEq, d3dOk, live3d, aiSoundOk, aiSoundOk ? liveAiSound : null,
            alsaAvOk, alsaAvOk ? alsaAv : -1, alsaSmOk, alsaSmOk ? alsaSm : -1, ok);
    }

    private static AvocBatchState ReadAvocBatch()
    {
        if (UseNativePath) return ReadAvocBatchNative();

        string cmd =
            $"echo \"SM0=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetSoundMode u 0 2>/dev/null)\"; " +
            $"echo \"SM1=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetSoundMode u 1 2>/dev/null)\"; " +
            $"echo \"AV0=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetAutoVolume u 0 2>/dev/null)\"; " +
            $"echo \"AV1=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetAutoVolume u 1 2>/dev/null)\"; " +
            $"echo \"AI=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetAiAudioSceneBased 2>/dev/null)\"; " +
            $"echo \"SCN=$(amixer -c 0 cget 'name=dnse scene info' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
            $"echo \"D3D=$(amixer -c 0 cget 'name=dnse 3d sound enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
            $"echo \"AISOUND=$(amixer -c 0 cget 'name=dnse ai sound' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
            $"echo \"AVALSA=$(amixer -c 0 cget 'name=dnse auto vol' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
            $"echo \"SMALSA=$(amixer -c 0 cget 'name=sound mode' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
            $"for b in 0 1 2 3 4 5 6; do " +
            $"echo \"EQ0_$b=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} Get7bandEqualizer uu $b 0 2>/dev/null)\"; " +
            $"echo \"EQ1_$b=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} Get7bandEqualizer uu $b 1 2>/dev/null)\"; " +
            $"done";
        var res = RunGuardShell(cmd, 4500);
        return ParseAvocBatch(res.Stdout, res.Ok);
    }

    private static AvocBatchState ReadAvocBatchFastNative(bool needLiveEq, AvocBatchState dbCache)
    {
        bool sm0Ok = NativeAvoc.TryGetSoundMode(0, out int liveSm);
        bool av0Ok = NativeAvoc.TryGetAutoVolume(0, out int liveAv);
        int scn = NativeAlsa.TryReadInt("dnse scene info", out int scnVal) ? scnVal : -1;
        bool d3dOk = NativeAlsa.TryReadBool("dnse 3d sound enable", out bool live3d);
        bool aiSoundOk = NativeAlsa.TryReadIntVector("dnse ai sound", out string liveAiSound);
        bool alsaAvOk = NativeAlsa.TryReadInt("dnse auto vol", out int alsaAv);
        bool alsaSmOk = NativeAlsa.TryReadInt("sound mode", out int alsaSm);

        var eqLiveOk = new bool[EqBandCount];
        var liveEq = new int[EqBandCount];
        if (needLiveEq)
        {
            for (int b = 0; b < EqBandCount; b++)
            {
                eqLiveOk[b] = NativeAvoc.TryGet7bandEqualizer((uint)b, 0, out int lv) && lv >= 0 && lv <= 100;
                liveEq[b] = eqLiveOk[b] ? lv : 50;
            }
        }
        else
        {
            for (int b = 0; b < EqBandCount; b++)
            {
                eqLiveOk[b] = dbCache.EqDbOk[b];
                liveEq[b] = dbCache.DbEq[b];
            }
        }

        bool ok = sm0Ok || av0Ok;
        return new AvocBatchState(
            sm0Ok, liveSm,
            dbCache.Sm1Ok, dbCache.DbSm,
            av0Ok, liveAv,
            dbCache.Av1Ok, dbCache.DbAv,
            dbCache.AiOk, dbCache.DbAi,
            scn,
            eqLiveOk, liveEq,
            dbCache.EqDbOk, dbCache.DbEq,
            d3dOk, live3d,
            aiSoundOk, aiSoundOk ? liveAiSound : null,
            alsaAvOk, alsaAvOk ? alsaAv : -1,
            alsaSmOk, alsaSmOk ? alsaSm : -1,
            ok);
    }

    private static AvocBatchState ReadAvocBatchFast(bool needLiveEq, AvocBatchState dbCache)
    {
        if (UseNativePath) return ReadAvocBatchFastNative(needLiveEq, dbCache);

        var sb = new StringBuilder();
        sb.Append($"echo \"SM0=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetSoundMode u 0 2>/dev/null)\"; ");
        sb.Append($"echo \"AV0=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetAutoVolume u 0 2>/dev/null)\"; ");
        sb.Append("echo \"SCN=$(amixer -c 0 cget 'name=dnse scene info' 2>/dev/null | grep ': *values=' | tail -n 1)\"; ");
        sb.Append("echo \"D3D=$(amixer -c 0 cget 'name=dnse 3d sound enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; ");
        sb.Append("echo \"AISOUND=$(amixer -c 0 cget 'name=dnse ai sound' 2>/dev/null | grep ': *values=' | tail -n 1)\"; ");
        sb.Append("echo \"AVALSA=$(amixer -c 0 cget 'name=dnse auto vol' 2>/dev/null | grep ': *values=' | tail -n 1)\"; ");
        sb.Append("echo \"SMALSA=$(amixer -c 0 cget 'name=sound mode' 2>/dev/null | grep ': *values=' | tail -n 1)\"; ");
        if (needLiveEq)
        {
            sb.Append("for b in 0 1 2 3 4 5 6; do ");
            sb.Append($"echo \"EQ0_$b=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} Get7bandEqualizer uu $b 0 2>/dev/null)\"; ");
            sb.Append("done");
        }
        var res = RunGuardShell(sb.ToString(), 3500);
        var live = ParseAvocBatch(res.Stdout, res.Ok);
        bool[] eqLiveOk;
        int[] liveEq;
        if (needLiveEq)
        {
            eqLiveOk = live.EqLiveOk;
            liveEq = live.LiveEq;
        }
        else
        {
            eqLiveOk = new bool[EqBandCount];
            liveEq = new int[EqBandCount];
            for (int b = 0; b < EqBandCount; b++)
            {
                eqLiveOk[b] = dbCache.EqDbOk[b];
                liveEq[b] = dbCache.DbEq[b];
            }
        }
        return new AvocBatchState(
            live.Sm0Ok, live.LiveSm,
            dbCache.Sm1Ok, dbCache.DbSm,
            live.Av0Ok, live.LiveAv,
            dbCache.Av1Ok, dbCache.DbAv,
            dbCache.AiOk, dbCache.DbAi,
            live.LiveScene,
            eqLiveOk, liveEq,
            dbCache.EqDbOk, dbCache.DbEq,
            live.D3dOk, live.Live3d,
            live.AiSoundOk, live.LiveAiSound,
            live.AlsaAvOk, live.AlsaAv,
            live.AlsaSmOk, live.AlsaSm,
            live.ShellOk);
    }

    private static AvocLiveDrift ReadLiveAvocDriftNative(bool checkSm, bool checkAv, bool checkEq, bool includeAlsaDsp)
    {
        bool smOk = false, avOk = false, alsaSmOk = false, alsaAvOk = false;
        int liveSm = -1, liveAv = -1, alsaSm = -1, alsaAv = -1;
        int? alsaScn = null;
        bool? alsa3d = null;
        string? alsaAiSound = null;
        var eqOk = new bool[EqBandCount];
        var liveEq = new int[EqBandCount];

        if (checkSm)
        {
            smOk = NativeAvoc.TryGetSoundMode(0, out liveSm);
            alsaSmOk = NativeAlsa.TryReadInt("sound mode", out alsaSm);
        }
        if (checkAv)
        {
            avOk = NativeAvoc.TryGetAutoVolume(0, out liveAv);
            alsaAvOk = NativeAlsa.TryReadInt("dnse auto vol", out alsaAv);
        }
        if (includeAlsaDsp)
        {
            if (NativeAlsa.TryReadInt("dnse scene info", out int sVal) && sVal >= 0) alsaScn = sVal;
            if (NativeAlsa.TryReadBool("dnse 3d sound enable", out bool d3d)) alsa3d = d3d;
            if (NativeAlsa.TryReadIntVector("dnse ai sound", out string aiVec)) alsaAiSound = aiVec;
        }
        bool anyEqOk = false;
        if (checkEq)
        {
            for (int b = 0; b < EqBandCount; b++)
            {
                eqOk[b] = NativeAvoc.TryGet7bandEqualizer((uint)b, 0, out int lv) && lv >= 0 && lv <= 100;
                liveEq[b] = eqOk[b] ? lv : 50;
                if (eqOk[b]) anyEqOk = true;
            }
        }
        bool anyParsed = smOk || avOk || alsaSmOk || alsaAvOk || alsaScn.HasValue || alsa3d.HasValue || !string.IsNullOrEmpty(alsaAiSound) || anyEqOk;
        return new AvocLiveDrift(smOk, liveSm, avOk, liveAv, eqOk, liveEq, alsaSmOk, alsaSm, alsaAvOk, alsaAv, anyParsed, alsaScn, alsa3d, alsaAiSound);
    }

    private static AvocLiveDrift ReadLiveAvocDrift(bool checkSm, bool checkAv, bool checkEq, bool includeAlsaDsp = false)
    {
        if (UseNativePath) return ReadLiveAvocDriftNative(checkSm, checkAv, checkEq, includeAlsaDsp);

        var sb = new StringBuilder();
        if (checkSm)
        {
            sb.Append($"echo \"SM0=$(busctl --timeout=1 call {AvocDest} {AvocPath} {AvocIface} GetSoundMode u 0 2>/dev/null)\"; ");
            sb.Append("echo \"SMALSA=$(amixer -c 0 cget 'name=sound mode' 2>/dev/null | grep ': *values=' | tail -n 1)\"; ");
        }
        if (checkAv)
        {
            sb.Append($"echo \"AV0=$(busctl --timeout=1 call {AvocDest} {AvocPath} {AvocIface} GetAutoVolume u 0 2>/dev/null)\"; ");
            sb.Append("echo \"AVALSA=$(amixer -c 0 cget 'name=dnse auto vol' 2>/dev/null | grep ': *values=' | tail -n 1)\"; ");
        }
        if (includeAlsaDsp)
        {
            sb.Append("echo \"SCN=$(amixer -c 0 cget 'name=dnse scene info' 2>/dev/null | grep ': *values=' | tail -n 1)\"; ");
            sb.Append("echo \"D3D=$(amixer -c 0 cget 'name=dnse 3d sound enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; ");
            sb.Append("echo \"AISOUND=$(amixer -c 0 cget 'name=dnse ai sound' 2>/dev/null | grep ': *values=' | tail -n 1)\"; ");
        }
        if (checkEq)
        {
            sb.Append("for b in 0 1 2 3 4 5 6; do ");
            sb.Append($"echo \"EQ0_$b=$(busctl --timeout=1 call {AvocDest} {AvocPath} {AvocIface} Get7bandEqualizer uu $b 0 2>/dev/null)\"; ");
            sb.Append("done");
        }
        if (sb.Length == 0)
            return new AvocLiveDrift(false, -1, false, -1, new bool[EqBandCount], new int[EqBandCount]);
        var res = RunGuardShell(sb.ToString(), 3500);
        var parsed = ParseAvocLiveDrift(res.Stdout, res.Ok);
        bool anyEqOk = false;
        for (int b = 0; b < parsed.EqOk.Length; b++)
            if (parsed.EqOk[b]) { anyEqOk = true; break; }
        bool anyParsed = parsed.SmOk || parsed.AvOk || parsed.AlsaSmOk || parsed.AlsaAvOk ||
                         parsed.AlsaScene.HasValue || parsed.Alsa3dOn.HasValue ||
                         !string.IsNullOrEmpty(parsed.AlsaAiSound) || anyEqOk;
        return parsed.ShellOk && !anyParsed ? parsed with { ShellOk = false } : parsed;
    }

    internal static ApplyCommandPlan BuildApplyPlan(
        TvDspGuardMode mode,
        int targetSm,
        int targetAv,
        bool target3d,
        int[]? targetEqDeltas,
        int targetAi,
        string? targetAiSound,
        AvocBatchState st,
        bool soundModeForced,
        bool autoVolModified,
        bool aiSceneForced,
        bool aiSoundForced,
        bool threeDForced,
        bool needLiveEq,
        bool eqPreviouslyActive = false,
        bool buildScript = true)
    {
        if (targetAi != 0) target3d = false;

        // [D9]: Skip StringBuilder & interpolated busctl/amixer shell script allocations when executing natively.
        var sb = buildScript ? new StringBuilder() : null;
        bool hasWork = false;
        bool nextSoundModeForced = soundModeForced;
        bool nextAutoVolModified = autoVolModified;
        bool nextAiSceneForced = aiSceneForced;
        bool nextAiSoundForced = aiSoundForced;
        bool next3dForced = threeDForced;

        bool alsaSmTargetDesync = targetSm >= 0 && st.AlsaSmOk && st.AlsaSm != targetSm;
        bool alsaSmRestoreDesync = targetSm < 0 && soundModeForced && st.Sm1Ok && st.DbSm >= 0 && st.AlsaSmOk && st.AlsaSm != st.DbSm;

        // 0. Hard Safety Interlock: ALWAYS turn dnse 3d sound enable OFF BEFORE any SoundMode/AI transition
        //    whenever target3d is false, AI != 0, OR SoundMode is about to change (AI=1 + 3D=on causes -42..-66 dB cancellation!).
        //    Step 5 re-enables 3D only after AI=0 & SCN==0!
        bool willTouchSm = targetSm >= 0
            ? (!st.Sm0Ok || st.LiveSm != targetSm || alsaSmTargetDesync)
            : (soundModeForced && st.Sm1Ok && st.DbSm >= 0 && (!st.Sm0Ok || st.LiveSm != st.DbSm || alsaSmRestoreDesync));
        if ((!target3d || willTouchSm || targetAi != 0) && (st.Live3d || !st.D3dOk || threeDForced))
        {
            hasWork = true;
            if (sb != null)
            {
                string d3dFail = st.D3dOk ? "err=1" : "true";
                sb.Append($"amixer -c 0 cset 'name=dnse 3d sound enable' off >/dev/null 2>&1 || {d3dFail}; ");
            }
            if (!target3d) next3dForced = false;
        }

        // 1. SoundMode (RAM-only save_type=0): Standard (1) or Amplify (5) in Full mode; restore DB in KeepTone/Off.
        //    When AVOC D-Bus cache (SM0) already matches targetSm while hardware ALSA ('sound mode') drifted, bounce SM!
        bool touchedSm = false;
        bool bouncedSm = false;
        if (targetSm >= 0)
        {
            if (!st.Sm0Ok || st.LiveSm != targetSm)
            {
                hasWork = true;
                if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {targetSm} 0 >/dev/null 2>&1 || err=1; ");
                touchedSm = true;
            }
            else if (alsaSmTargetDesync)
            {
                hasWork = true;
                if (sb != null)
                {
                    int bounceSm = targetSm == 1 ? 5 : 1;
                    sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {bounceSm} 0 >/dev/null 2>&1 || err=1; ");
                    sb.Append("sleep 0.2; ");
                    sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {targetSm} 0 >/dev/null 2>&1 || err=1; ");
                }
                touchedSm = true;
                bouncedSm = true;
            }
            nextSoundModeForced = true;
        }
        else
        {
            if (soundModeForced && st.Sm1Ok && st.DbSm >= 0)
            {
                if (!st.Sm0Ok || st.LiveSm != st.DbSm)
                {
                    hasWork = true;
                    if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {st.DbSm} 0 >/dev/null 2>&1 || err=1; ");
                    touchedSm = true;
                }
                else if (alsaSmRestoreDesync)
                {
                    hasWork = true;
                    if (sb != null)
                    {
                        int bounceSm = st.DbSm == 1 ? 5 : 1;
                        sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {bounceSm} 0 >/dev/null 2>&1 || err=1; ");
                        sb.Append("sleep 0.2; ");
                        sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {st.DbSm} 0 >/dev/null 2>&1 || err=1; ");
                    }
                    touchedSm = true;
                    bouncedSm = true;
                }
            }
            nextSoundModeForced = false;
        }

        // AVOC requires ~350 ms settle after SoundMode transition before AI / AutoVolume / 7-band EQ / dnse ai sound writes!
        bool settledSm = false;
        if (touchedSm)
        {
            hasWork = true;
            if (sb != null) sb.Append("sleep 0.35; ");
            settledSm = true;
        }

        // 2. Adaptive Sound+ / AI Scene (RAM-only save_type=0): 1 for Spatial Cinema / Clear Dialog / SW MCH Dialog, 0 for EQ/3D/Night
        bool touchedAi = false;
        if (targetAi == 0)
        {
            if (touchedSm || st.LiveScene > 0 || (st.LiveScene < 0 && (!st.AiOk || st.DbAi != 0)))
            {
                hasWork = true;
                if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAiAudioSceneBased ii 0 0 >/dev/null 2>&1 || err=1; ");
                touchedAi = true;
            }
            nextAiSceneForced = true;
        }
        else if (targetAi == 1)
        {
            if (touchedSm || st.LiveScene == 0 || (st.LiveScene < 0 && (!st.AiOk || st.DbAi != 1)))
            {
                hasWork = true;
                if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAiAudioSceneBased ii 1 0 >/dev/null 2>&1 || err=1; ");
                touchedAi = true;
            }
            nextAiSceneForced = true;
        }
        else if (aiSceneForced)
        {
            if (st.AiOk && st.DbAi == 1 && (st.LiveScene <= 0 || touchedSm))
            {
                hasWork = true;
                if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAiAudioSceneBased ii 1 0 >/dev/null 2>&1 || err=1; ");
                touchedAi = true;
            }
            else if (st.AiOk && st.DbAi == 0 && (st.LiveScene > 0 || touchedSm))
            {
                hasWork = true;
                if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAiAudioSceneBased ii 0 0 >/dev/null 2>&1 || err=1; ");
                touchedAi = true;
            }
            nextAiSceneForced = false;
        }

        // 3. AutoVolume (RAM-only save_type=0, AFTER SoundMode settle so SetSoundMode never clobbers AV!):
        //    Night = 1 (Normal AGC), all other active modes = 0, or restore DB.
        //    When AVOC D-Bus cache (AV0) already matches targetAv while hardware ALSA ('dnse auto vol') drifted, bounce 0<->targetAv!
        bool bouncedAv = false;
        if (targetAv >= 0)
        {
            bool alsaAvTargetDesync = st.AlsaAvOk && st.AlsaAv != targetAv;
            if (alsaAvTargetDesync && st.Av0Ok && st.LiveAv == targetAv)
            {
                hasWork = true;
                if (sb != null)
                {
                    int bounceAv = targetAv == 0 ? 1 : 0;
                    sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {bounceAv} 0 >/dev/null 2>&1 || err=1; ");
                    sb.Append("sleep 0.15; ");
                    sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {targetAv} 0 >/dev/null 2>&1 || err=1; ");
                }
                bouncedAv = true;
            }
            else if (touchedSm || !st.Av0Ok || st.LiveAv != targetAv || alsaAvTargetDesync)
            {
                hasWork = true;
                if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {targetAv} 0 >/dev/null 2>&1 || err=1; ");
            }
            nextAutoVolModified = true;
        }
        else if (autoVolModified && st.Av1Ok && st.DbAv >= 0 && st.DbAv <= 2)
        {
            bool alsaAvRestoreDesync = st.AlsaAvOk && st.AlsaAv != st.DbAv;
            if (alsaAvRestoreDesync && st.Av0Ok && st.LiveAv == st.DbAv)
            {
                hasWork = true;
                if (sb != null)
                {
                    int bounceAv = st.DbAv == 0 ? 1 : 0;
                    sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {bounceAv} 0 >/dev/null 2>&1 || err=1; ");
                    sb.Append("sleep 0.15; ");
                    sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {st.DbAv} 0 >/dev/null 2>&1 || err=1; ");
                }
                bouncedAv = true;
            }
            else if (touchedSm || !st.Av0Ok || st.LiveAv != st.DbAv || alsaAvRestoreDesync)
            {
                hasWork = true;
                if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {st.DbAv} 0 >/dev/null 2>&1 || err=1; ");
            }
            nextAutoVolModified = false;
        }

        // 4. RAM-only 7-band EQ (Set7bandEqualizer iii <band> <val> 0; NEVER Reset7bandEqualizer!)
        //    In KeepTone mode, Samsung hardware ignores 7-band EQ whenever live/DB SoundMode != Standard (1) (e.g. SM=5 Amplify),
        //    so skip unused EQ writes and avoid falsely reporting tvEqActive.
        if (touchedSm && !settledSm)
        {
            hasWork = true;
            if (sb != null) sb.Append("sleep 0.35; ");
            settledSm = true;
        }
        int effectiveSm = targetSm >= 0
            ? targetSm
            : (soundModeForced && st.Sm1Ok && st.DbSm >= 0
                ? st.DbSm
                : (st.Sm0Ok ? st.LiveSm : (st.Sm1Ok ? st.DbSm : -1)));
        bool skipUnusedKeepToneEq = mode == TvDspGuardMode.KeepTone && effectiveSm >= 0 && effectiveSm != 1;
        int[]? appliedBands = null;
        if (targetEqDeltas != null && !skipUnusedKeepToneEq)
        {
            appliedBands = ComputeTargetEqValues(targetEqDeltas, mode, st.DbEq, st.EqDbOk);
            for (int b = 0; b < EqBandCount; b++)
            {
                int targetVal = appliedBands[b];
                if (touchedSm || !st.EqLiveOk[b] || st.LiveEq[b] != targetVal)
                {
                    hasWork = true;
                    if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} Set7bandEqualizer iii {b} {targetVal} 0 >/dev/null 2>&1 || err=1; ");
                }
            }
        }
        else if (needLiveEq && (targetEqDeltas == null || eqPreviouslyActive))
        {
            // Restore any previously modified 7-band EQ bands back to untouched stock DB (save_type=0)
            for (int b = 0; b < EqBandCount; b++)
            {
                if (st.EqDbOk[b] && (!st.EqLiveOk[b] || st.LiveEq[b] != st.DbEq[b]))
                {
                    hasWork = true;
                    if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} Set7bandEqualizer iii {b} {st.DbEq[b]} 0 >/dev/null 2>&1 || err=1; ");
                }
            }
        }

        // 4b. RAM-only ALSA 'dnse ai sound' (numid=172) vocal/treble filter (written AFTER SoundMode/AI so AVOC never clobbers it!)
        if (targetAiSound != null)
        {
            if (touchedSm || touchedAi || !st.AiSoundOk || st.LiveAiSound != targetAiSound)
            {
                hasWork = true;
                if (sb != null) sb.Append($"amixer -c 0 cset 'name=dnse ai sound' {targetAiSound} >/dev/null 2>&1 || err=1; ");
            }
            nextAiSoundForced = true;
        }
        else if (aiSoundForced || (st.AiSoundOk && st.LiveAiSound != StockAiSoundValue))
        {
            hasWork = true;
            if (sb != null)
            {
                string aiSoundFail = st.AiSoundOk ? "err=1" : "true";
                sb.Append($"amixer -c 0 cset 'name=dnse ai sound' {StockAiSoundValue} >/dev/null 2>&1 || {aiSoundFail}; ");
            }
            nextAiSoundForced = false;
        }

        // 5. Hard Safety Interlock: ONLY enable dnse 3d sound enable AFTER SetAiAudioSceneBased(0, 0)
        //    and ONLY after re-confirming live dnse scene info == 0 (0|0,*)!
        if (target3d && targetAi == 0)
        {
            hasWork = true;
            if (sb != null)
            {
                string d3dOnFail = st.D3dOk ? "err=1" : "true";
                sb.Append("SCN3=$(amixer -c 0 cget 'name=dnse scene info' 2>/dev/null | grep ': *values=' | tail -n 1); ");
                sb.Append("case \"$SCN3\" in *values=0|*values=0,*) ;; *) sleep 0.15; SCN3=$(amixer -c 0 cget 'name=dnse scene info' 2>/dev/null | grep ': *values=' | tail -n 1) ;; esac; ");
                sb.Append($"case \"$SCN3\" in *values=0|*values=0,*) amixer -c 0 cset 'name=dnse 3d sound enable' on >/dev/null 2>&1 || {d3dOnFail} ;; *) amixer -c 0 cset 'name=dnse 3d sound enable' off >/dev/null 2>&1 || true ;; esac; ");
            }
            next3dForced = true;
        }

        string script = (sb != null && sb.Length > 0) ? ("err=0; " + sb.ToString() + "exit $err") : "";
        return new ApplyCommandPlan(
            script, appliedBands, touchedSm, bouncedSm, bouncedAv, touchedAi,
            nextSoundModeForced, nextAutoVolModified, nextAiSceneForced, nextAiSoundForced, next3dForced, hasWork);
    }

    private static bool ApplyGuardLocked(
        TvDspGuardMode mode,
        bool wantGuardOverrides,
        bool nightMode,
        int targetSm,
        int targetAv,
        bool target3d,
        int[]? targetEqDeltas,
        string eqSig,
        int targetAi,
        string? targetAiSound,
        AudioOutputState output,
        DateTime nowUtc,
        string applyReason)
    {
        // Hard interlock invariant: never allow 3D when AI != 0
        if (targetAi != 0) target3d = false;

        if (!UseShellPath)
        {
            _engaged = true;
            _engagedMode = mode;
            _engagedGuardOverrides = wantGuardOverrides;
            _engagedNight = nightMode;
            _engagedSmTarget = targetSm;
            _engagedAvTarget = targetAv;
            _engaged3d = target3d;
            _engagedEqSig = eqSig;
            _engagedAiTarget = targetAi;
            _engagedAiSoundTarget = targetAiSound;
            _soundModeForced = targetSm >= 0;
            _autoVolModified = targetAv >= 0;
            _aiSceneForced = targetAi >= 0;
            _aiSoundForced = targetAiSound != null;
            _3dForced = target3d;
            _eqActive = targetEqDeltas != null;
            _lastEqBands = targetEqDeltas != null ? ComputeTargetEqValues(targetEqDeltas, mode) : null;
            _applyDirty = false;
            _retryApplyAfterUtc = DateTime.MinValue;
            _anyWriteAttempted = false;
            _lastAppliedOutput = output;
            _lastApplyUtc = nowUtc;
            _lastDriftCheckUtc = nowUtc;
            RecordEventLocked(nowUtc, "apply", $"reason={applyReason} mode={FormatMode(mode)} sm={targetSm} av={targetAv} ai={targetAi} 3d={(target3d ? 1 : 0)} stub");
            return true;
        }

        try
        {
            // [NV3]/[D9]: Skip 7x Get7bandEqualizer D-Bus reads in KeepTone when DB SoundMode != 1 (e.g. SM=5 Amplify ignores 7-band EQ) and EQ is not active.
            bool skipUnusedKeepToneEqRead =
                mode == TvDspGuardMode.KeepTone &&
                !_eqActive &&
                _engaged &&
                _cachedDbState != null &&
                _cachedDbState.Sm1Ok &&
                _cachedDbState.DbSm >= 0 &&
                _cachedDbState.DbSm != 1;
            bool needLiveEq = (_eqActive || targetEqDeltas != null) && !skipUnusedKeepToneEqRead;
            AvocBatchState st;
            if (_engaged && _cachedDbState != null)
            {
                st = ReadAvocBatchFast(needLiveEq, _cachedDbState);
                // Fail-safe: if live SoundMode unexpectedly changed to Standard (1), fetch live EQ before building plan.
                if (skipUnusedKeepToneEqRead && st.ShellOk && st.Sm0Ok && st.LiveSm == 1)
                {
                    needLiveEq = true;
                    st = ReadAvocBatchFast(true, _cachedDbState);
                }
            }
            else
            {
                st = ReadAvocBatch();
                if (st.ShellOk)
                {
                    bool allDbEqOk = st.EqDbOk.Length == EqBandCount;
                    for (int b = 0; b < EqBandCount && allDbEqOk; b++)
                        if (!st.EqDbOk[b]) allDbEqOk = false;
                    if (st.Sm1Ok && st.Av1Ok && st.AiOk && allDbEqOk)
                        _cachedDbState = st;
                }
            }

            if (!st.ShellOk || (!st.Sm0Ok && !st.Av0Ok))
            {
                _applyDirty = true;
                _retryApplyAfterUtc = nowUtc.AddMilliseconds(ApplyRetryDelayMs);
                RecordEventLocked(nowUtc, "apply-fail", $"read-failed reason={applyReason} shellOk={st.ShellOk} sm0Ok={st.Sm0Ok} av0Ok={st.Av0Ok}");
                return false;
            }

            var plan = BuildApplyPlan(
                mode, targetSm, targetAv, target3d, targetEqDeltas, targetAi, targetAiSound,
                st, _soundModeForced, _autoVolModified, _aiSceneForced, _aiSoundForced, _3dForced, needLiveEq, _eqActive,
                buildScript: !UseNativePath);

            if (plan.HasWork)
            {
                _anyWriteAttempted = true;
                bool execOk;
                string? execErr = null;
                if (UseNativePath)
                {
                    execOk = ExecuteApplyNative(mode, targetSm, targetAv, target3d, targetEqDeltas, targetAi, targetAiSound, st, plan, needLiveEq);
                    if (!execOk) execErr = "native-avoc-err";
                }
                else
                {
                    var execRes = RunGuardShell(plan.Script, 6500);
                    execOk = execRes.Ok;
                    execErr = execRes.Error;
                }
                if (!execOk)
                {
                    // Defensively latch forced flags when a multi-step script partially fails so switching to KeepTone/Off still restores partial writes
                    _soundModeForced |= plan.SoundModeForced;
                    _autoVolModified |= plan.AutoVolModified;
                    _aiSceneForced |= plan.AiSceneForced;
                    _aiSoundForced |= plan.AiSoundForced;
                    _3dForced |= plan.ThreeDForced;
                    _eqActive |= plan.AppliedBands != null;
                    _applyDirty = true;
                    _retryApplyAfterUtc = nowUtc.AddMilliseconds(ApplyRetryDelayMs);
                    RecordEventLocked(nowUtc, "apply-fail",
                        $"write-failed({execErr ?? "err"}) reason={applyReason} sm={targetSm} av={targetAv}{(plan.BouncedSm ? " bounceSm" : "")}{(plan.BouncedAv ? " bounceAv" : "")}");
                    return false;
                }
            }

            _engaged = true;
            _engagedMode = mode;
            _engagedGuardOverrides = wantGuardOverrides;
            _engagedNight = nightMode;
            _engagedSmTarget = targetSm;
            _engagedAvTarget = targetAv;
            _engaged3d = target3d;
            _engagedEqSig = eqSig;
            _engagedAiTarget = targetAi;
            _engagedAiSoundTarget = targetAiSound;
            _soundModeForced = plan.SoundModeForced;
            _autoVolModified = plan.AutoVolModified;
            _aiSceneForced = plan.AiSceneForced;
            _aiSoundForced = plan.AiSoundForced;
            _3dForced = plan.ThreeDForced;
            _eqActive = plan.AppliedBands != null;
            _lastEqBands = plan.AppliedBands;
            _applyDirty = false;
            _retryApplyAfterUtc = DateTime.MinValue;
            _streamRecheckFailCount = 0;
            _anyWriteAttempted = false;
            _lastAppliedOutput = output;
            _lastApplyUtc = ShellRunnerOverride != null ? nowUtc : DateTime.UtcNow;
            _lastDriftCheckUtc = nowUtc;

            if (plan.BouncedSm || plan.BouncedAv)
            {
                _consecutiveAlsaOnlyBounces++;
                if (_consecutiveAlsaOnlyBounces >= BounceBackoffThreshold)
                {
                    _alsaBounceBackoffUntilUtc = nowUtc.AddMilliseconds(BounceBackoffMs);
                    RecordEventLocked(nowUtc, "bounce-backoff",
                        $"bounces={_consecutiveAlsaOnlyBounces} sm={targetSm}/{st.AlsaSm} av={targetAv}/{st.AlsaAv} pause={BounceBackoffMs}ms");
                }
            }
            else if ((targetSm < 0 || !st.AlsaSmOk || st.AlsaSm == targetSm) &&
                     (targetAv < 0 || !st.AlsaAvOk || st.AlsaAv == targetAv))
            {
                _consecutiveAlsaOnlyBounces = 0;
                _alsaBounceBackoffUntilUtc = DateTime.MinValue;
            }

            RecordEventLocked(nowUtc, "apply",
                $"reason={applyReason} mode={FormatMode(mode)} sm={targetSm} av={targetAv} ai={targetAi} 3d={(target3d ? 1 : 0)} eq={(plan.AppliedBands != null ? 1 : 0)}{(plan.BouncedSm ? " bounceSm" : "")}{(plan.BouncedAv ? " bounceAv" : "")}{(!plan.HasWork ? " noop" : "")}");
            return true;
        }
        catch (Exception ex)
        {
            _applyDirty = true;
            _retryApplyAfterUtc = nowUtc.AddMilliseconds(ApplyRetryDelayMs);
            RecordEventLocked(nowUtc, "apply-fail", $"exception({ex.GetType().Name}) reason={applyReason}");
            return false;
        }
    }

    private static void ClearEngagedStateLocked()
    {
        _engaged = false;
        _engagedMode = TvDspGuardMode.Off;
        _engagedGuardOverrides = false;
        _engagedNight = false;
        _engagedSmTarget = -1;
        _engagedAvTarget = -1;
        _engaged3d = false;
        _engagedEqSig = "stock";
        _engagedAiTarget = -1;
        _engagedAiSoundTarget = null;
        _soundModeForced = false;
        _autoVolModified = false;
        _aiSceneForced = false;
        _aiSoundForced = false;
        _3dForced = false;
        _eqActive = false;
        _lastEqBands = null;
        _lastAtmosPresent = false;
        _lastAppliedOutput = null;
        _lastApplyUtc = DateTime.MinValue;
        _cachedDbState = null;
        _lastDriftCheckUtc = DateTime.MinValue;
        _preRollActiveUntilUtc = null;
        _pendingStreamRecheckUtc = null;
        _pendingStreamRecheckReason = null;
        _streamRecheckFailCount = 0;
        _applyDirty = false;
        _anyWriteAttempted = false;
        _lastAttemptSig = "";
        _retryApplyAfterUtc = DateTime.MinValue;
        _restoreDirty = false;
        _restoreFailCount = 0;
        _retryRestoreAfterUtc = DateTime.MinValue;
        _consecutiveAlsaOnlyBounces = 0;
        _alsaBounceBackoffUntilUtc = DateTime.MinValue;
    }

    private static void HandleRestoreFailureLocked(DateTime nowUtc, string reason, string failureDetail, bool allowRetryOnFailure)
    {
        if (allowRetryOnFailure)
        {
            _restoreFailCount++;
            if (_restoreFailCount < MaxRestoreRetries)
            {
                _restoreDirty = true;
                _retryRestoreAfterUtc = nowUtc.AddMilliseconds(ApplyRetryDelayMs);
                RecordEventLocked(nowUtc, "restore-fail", $"reason={reason} {failureDetail} retry={_restoreFailCount}/{MaxRestoreRetries}");
                return;
            }
            ClearEngagedStateLocked();
            RecordEventLocked(nowUtc, "restore-fail", $"reason={reason} {failureDetail} gave-up");
            return;
        }
        ClearEngagedStateLocked();
        RecordEventLocked(nowUtc, "restore-fail", $"reason={reason} {failureDetail}");
    }

    private static bool RestoreUnlocked(bool? standaloneHint, DateTime nowUtc, string reason, bool allowRetryOnFailure = false)
    {
        if (!UseShellPath)
        {
            ClearEngagedStateLocked();
            RecordEventLocked(nowUtc, "restore", $"reason={reason} stub");
            return true;
        }

        try
        {
            bool standalone;
            if (standaloneHint.HasValue)
            {
                standalone = standaloneHint.Value;
            }
            else
            {
                int? fastSpk = OutputDetector.TryGetFastSpeakerSelection(forceRefresh: true);
                standalone = fastSpk.HasValue ? (fastSpk.Value == 0) : (ShellRunnerOverride != null ? true : OutputDetector.Probe().IsStandaloneTvSpeakers);
            }

            if (!standalone && !_engaged && !_anyWriteAttempted && !_restoreDirty)
            {
                if (_3dForced || _aiSoundForced)
                {
                    if (UseNativeAlsaPath)
                    {
                        if (_3dForced) { NativeAlsa.TryWriteBool("dnse 3d sound enable", false); _3dForced = false; }
                        if (_aiSoundForced) { NativeAlsa.TryWriteIntVector("dnse ai sound", StockAiSoundInts); _aiSoundForced = false; }
                    }
                    else
                    {
                        var extSb = new StringBuilder();
                        if (_3dForced) { extSb.Append("amixer -c 0 cset 'name=dnse 3d sound enable' off >/dev/null 2>&1 || true; "); _3dForced = false; }
                        if (_aiSoundForced) { extSb.Append($"amixer -c 0 cset 'name=dnse ai sound' {StockAiSoundValue} >/dev/null 2>&1 || true; "); _aiSoundForced = false; }
                        RunGuardShell(extSb.ToString(), 2000);
                    }
                }
                ClearEngagedStateLocked();
                RecordEventLocked(nowUtc, "restore", $"reason={reason} external");
                return true;
            }

            var st = ReadAvocBatch();
            if (!st.ShellOk)
            {
                HandleRestoreFailureLocked(nowUtc, reason, "read-failed", allowRetryOnFailure);
                return false;
            }

            // Merge untouched DB targets from _cachedDbState when live AVOC D-Bus DB reads return partial/empty replies
            if (_cachedDbState != null)
            {
                var eqDbOk = (bool[])st.EqDbOk.Clone();
                var dbEq = (int[])st.DbEq.Clone();
                for (int b = 0; b < EqBandCount; b++)
                {
                    if (!eqDbOk[b] && _cachedDbState.EqDbOk[b])
                    {
                        eqDbOk[b] = true;
                        dbEq[b] = _cachedDbState.DbEq[b];
                    }
                }
                st = st with
                {
                    Sm1Ok = st.Sm1Ok || _cachedDbState.Sm1Ok,
                    DbSm = st.Sm1Ok ? st.DbSm : _cachedDbState.DbSm,
                    Av1Ok = st.Av1Ok || _cachedDbState.Av1Ok,
                    DbAv = st.Av1Ok ? st.DbAv : _cachedDbState.DbAv,
                    AiOk = st.AiOk || _cachedDbState.AiOk,
                    DbAi = st.AiOk ? st.DbAi : _cachedDbState.DbAi,
                    EqDbOk = eqDbOk,
                    DbEq = dbEq
                };
            }

            if (!st.Sm1Ok && !st.Av1Ok && !st.AiOk)
            {
                HandleRestoreFailureLocked(nowUtc, reason, "avoc-db-unreadable", allowRetryOnFailure);
                return false;
            }

            // [D9]: Skip StringBuilder allocations when UseNativePath executes ExecuteRestoreNative directly.
            var sb = UseNativePath ? null : new StringBuilder();
            bool hasRestoreWork = false;
            bool touchedSm = false;
            bool bouncedSm = false;
            bool bouncedAv = false;

            // Hard Safety Interlock: ALWAYS force dnse 3d sound enable OFF FIRST before restoring DB SoundMode / AI=1!
            if (st.Live3d || !st.D3dOk || _3dForced)
            {
                hasRestoreWork = true;
                if (sb != null)
                {
                    string d3dFail = st.D3dOk ? "err=1" : "true";
                    sb.Append($"amixer -c 0 cset 'name=dnse 3d sound enable' off >/dev/null 2>&1 || {d3dFail}; ");
                }
            }

            if (st.Sm1Ok && st.DbSm >= 0)
            {
                bool alsaSmDesync = st.AlsaSmOk && st.AlsaSm != st.DbSm;
                if (!st.Sm0Ok || st.LiveSm != st.DbSm)
                {
                    hasRestoreWork = true;
                    if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {st.DbSm} 0 >/dev/null 2>&1 || err=1; ");
                    touchedSm = true;
                }
                else if (alsaSmDesync)
                {
                    hasRestoreWork = true;
                    if (sb != null)
                    {
                        int bounceSm = st.DbSm == 1 ? 5 : 1;
                        sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {bounceSm} 0 >/dev/null 2>&1 || err=1; ");
                        sb.Append("sleep 0.2; ");
                        sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {st.DbSm} 0 >/dev/null 2>&1 || err=1; ");
                    }
                    touchedSm = true;
                    bouncedSm = true;
                }
            }
            if (touchedSm)
            {
                hasRestoreWork = true;
                if (sb != null) sb.Append("sleep 0.35; ");
            }
            if (st.Av1Ok && st.DbAv >= 0 && st.DbAv <= 2)
            {
                bool alsaAvDesync = st.AlsaAvOk && st.AlsaAv != st.DbAv;
                if (alsaAvDesync && st.Av0Ok && st.LiveAv == st.DbAv)
                {
                    hasRestoreWork = true;
                    if (sb != null)
                    {
                        int bounceAv = st.DbAv == 0 ? 1 : 0;
                        sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {bounceAv} 0 >/dev/null 2>&1 || err=1; ");
                        sb.Append("sleep 0.15; ");
                        sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {st.DbAv} 0 >/dev/null 2>&1 || err=1; ");
                    }
                    bouncedAv = true;
                }
                else if (touchedSm || !st.Av0Ok || st.LiveAv != st.DbAv || alsaAvDesync)
                {
                    hasRestoreWork = true;
                    if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {st.DbAv} 0 >/dev/null 2>&1 || err=1; ");
                }
            }
            if (st.AiOk && ((st.DbAi == 1 && (st.LiveScene <= 0 || touchedSm)) || (st.DbAi == 0 && (st.LiveScene > 0 || touchedSm))))
            {
                hasRestoreWork = true;
                if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAiAudioSceneBased ii {st.DbAi} 0 >/dev/null 2>&1 || err=1; ");
            }
            // Restore all 7 EQ bands 0..6 from stock DB via RAM-only save_type=0 (NEVER Reset7bandEqualizer!)
            for (int b = 0; b < EqBandCount; b++)
            {
                if (st.EqDbOk[b] && st.DbEq[b] >= 0 && st.DbEq[b] <= 100 && (!st.EqLiveOk[b] || st.LiveEq[b] != st.DbEq[b]))
                {
                    hasRestoreWork = true;
                    if (sb != null) sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} Set7bandEqualizer iii {b} {st.DbEq[b]} 0 >/dev/null 2>&1 || err=1; ");
                }
            }
            // Restore RAM-only ALSA 'dnse ai sound' (numid=172) back to stock 0,0,0,0,0,0,0,0
            if (_aiSoundForced || !st.AiSoundOk || st.LiveAiSound != StockAiSoundValue)
            {
                hasRestoreWork = true;
                if (sb != null)
                {
                    string aiSoundFail = st.AiSoundOk ? "err=1" : "true";
                    sb.Append($"amixer -c 0 cset 'name=dnse ai sound' {StockAiSoundValue} >/dev/null 2>&1 || {aiSoundFail}; ");
                }
            }

            bool execOk = true;
            string? execErr = null;
            if (hasRestoreWork)
            {
                if (UseNativePath)
                {
                    execOk = ExecuteRestoreNative(st, out bouncedSm, out bouncedAv);
                    if (!execOk) execErr = "native-avoc-err";
                }
                else
                {
                    var res = RunGuardShell("err=0; " + sb!.ToString() + "exit $err", 6500);
                    execOk = res.Ok;
                    execErr = res.Error;
                }
            }

            if (execOk)
            {
                ClearEngagedStateLocked();
                RecordEventLocked(nowUtc, "restore",
                    $"reason={reason}{(bouncedSm ? " bounceSm" : "")}{(bouncedAv ? " bounceAv" : "")}{(!hasRestoreWork ? " noop" : "")}");
                return true;
            }
            HandleRestoreFailureLocked(nowUtc, reason, $"write-failed({execErr ?? "err"})", allowRetryOnFailure);
            return false;
        }
        catch (Exception ex)
        {
            HandleRestoreFailureLocked(nowUtc, reason, $"exception({ex.GetType().Name})", allowRetryOnFailure);
            return false;
        }
    }

    private static int[]? ParseCsvInts(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return null;
        var parts = csv.Split(',');
        var res = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i].Trim(), out res[i])) return null;
        }
        return res;
    }

    private static bool ExecuteApplyNative(
        TvDspGuardMode mode,
        int targetSm,
        int targetAv,
        bool target3d,
        int[]? targetEqDeltas,
        int targetAi,
        string? targetAiSound,
        AvocBatchState st,
        ApplyCommandPlan plan,
        bool needLiveEq)
    {
        if (targetAi != 0) target3d = false;
        bool ok = true;

        bool alsaSmTargetDesync = targetSm >= 0 && st.AlsaSmOk && st.AlsaSm != targetSm;
        bool alsaSmRestoreDesync = targetSm < 0 && _soundModeForced && st.Sm1Ok && st.DbSm >= 0 && st.AlsaSmOk && st.AlsaSm != st.DbSm;
        bool willTouchSm = targetSm >= 0
            ? (!st.Sm0Ok || st.LiveSm != targetSm || alsaSmTargetDesync)
            : (_soundModeForced && st.Sm1Ok && st.DbSm >= 0 && (!st.Sm0Ok || st.LiveSm != st.DbSm || alsaSmRestoreDesync));

        // 0. Hard Safety Interlock: 3D=off BEFORE any SoundMode/AI transition
        if ((!target3d || willTouchSm || targetAi != 0) && (st.Live3d || !st.D3dOk || _3dForced))
        {
            if (!NativeAlsa.TryWriteBool("dnse 3d sound enable", false) && st.D3dOk) ok = false;
        }

        // 1. SoundMode
        bool touchedSm = false;
        if (targetSm >= 0)
        {
            if (!st.Sm0Ok || st.LiveSm != targetSm)
            {
                if (!NativeAvoc.TrySetSoundMode((uint)targetSm, 0)) ok = false;
                touchedSm = true;
            }
            else if (alsaSmTargetDesync)
            {
                uint bounceSm = targetSm == 1 ? 5u : 1u;
                if (!NativeAvoc.TrySetSoundMode(bounceSm, 0)) ok = false;
                Thread.Sleep(200);
                if (!NativeAvoc.TrySetSoundMode((uint)targetSm, 0)) ok = false;
                touchedSm = true;
            }
        }
        else if (_soundModeForced && st.Sm1Ok && st.DbSm >= 0)
        {
            if (!st.Sm0Ok || st.LiveSm != st.DbSm)
            {
                if (!NativeAvoc.TrySetSoundMode((uint)st.DbSm, 0)) ok = false;
                touchedSm = true;
            }
            else if (alsaSmRestoreDesync)
            {
                uint bounceSm = st.DbSm == 1 ? 5u : 1u;
                if (!NativeAvoc.TrySetSoundMode(bounceSm, 0)) ok = false;
                Thread.Sleep(200);
                if (!NativeAvoc.TrySetSoundMode((uint)st.DbSm, 0)) ok = false;
                touchedSm = true;
            }
        }

        if (touchedSm) Thread.Sleep(350);

        // 2. AI Scene
        bool touchedAi = false;
        if (targetAi == 0)
        {
            if (touchedSm || st.LiveScene > 0 || (st.LiveScene < 0 && (!st.AiOk || st.DbAi != 0)))
            {
                if (!NativeAvoc.TrySetAiAudioSceneBased(0, 0)) ok = false;
                touchedAi = true;
            }
        }
        else if (targetAi == 1)
        {
            if (touchedSm || st.LiveScene == 0 || (st.LiveScene < 0 && (!st.AiOk || st.DbAi != 1)))
            {
                if (!NativeAvoc.TrySetAiAudioSceneBased(1, 0)) ok = false;
                touchedAi = true;
            }
        }
        else if (_aiSceneForced)
        {
            if (st.AiOk && st.DbAi == 1 && (st.LiveScene <= 0 || touchedSm))
            {
                if (!NativeAvoc.TrySetAiAudioSceneBased(1, 0)) ok = false;
                touchedAi = true;
            }
            else if (st.AiOk && st.DbAi == 0 && (st.LiveScene > 0 || touchedSm))
            {
                if (!NativeAvoc.TrySetAiAudioSceneBased(0, 0)) ok = false;
                touchedAi = true;
            }
        }

        // 3. AutoVolume
        if (targetAv >= 0)
        {
            bool alsaAvTargetDesync = st.AlsaAvOk && st.AlsaAv != targetAv;
            if (alsaAvTargetDesync && st.Av0Ok && st.LiveAv == targetAv)
            {
                uint bounceAv = targetAv == 0 ? 1u : 0u;
                if (!NativeAvoc.TrySetAutoVolume(bounceAv, 0)) ok = false;
                Thread.Sleep(150);
                if (!NativeAvoc.TrySetAutoVolume((uint)targetAv, 0)) ok = false;
            }
            else if (touchedSm || !st.Av0Ok || st.LiveAv != targetAv || alsaAvTargetDesync)
            {
                if (!NativeAvoc.TrySetAutoVolume((uint)targetAv, 0)) ok = false;
            }
        }
        else if (_autoVolModified && st.Av1Ok && st.DbAv >= 0 && st.DbAv <= 2)
        {
            bool alsaAvRestoreDesync = st.AlsaAvOk && st.AlsaAv != st.DbAv;
            if (alsaAvRestoreDesync && st.Av0Ok && st.LiveAv == st.DbAv)
            {
                uint bounceAv = st.DbAv == 0 ? 1u : 0u;
                if (!NativeAvoc.TrySetAutoVolume(bounceAv, 0)) ok = false;
                Thread.Sleep(150);
                if (!NativeAvoc.TrySetAutoVolume((uint)st.DbAv, 0)) ok = false;
            }
            else if (touchedSm || !st.Av0Ok || st.LiveAv != st.DbAv || alsaAvRestoreDesync)
            {
                if (!NativeAvoc.TrySetAutoVolume((uint)st.DbAv, 0)) ok = false;
            }
        }

        // 4. 7-band EQ (RAM-only save_type=0)
        if (targetEqDeltas != null && plan.AppliedBands != null)
        {
            for (int b = 0; b < EqBandCount; b++)
            {
                int targetVal = plan.AppliedBands[b];
                if (touchedSm || !st.EqLiveOk[b] || st.LiveEq[b] != targetVal)
                {
                    if (!NativeAvoc.TrySet7bandEqualizer(b, targetVal, 0)) ok = false;
                }
            }
        }
        else if (_eqActive)
        {
            for (int b = 0; b < EqBandCount; b++)
            {
                if (st.EqDbOk[b] && (!st.EqLiveOk[b] || st.LiveEq[b] != st.DbEq[b]))
                {
                    if (!NativeAvoc.TrySet7bandEqualizer(b, st.DbEq[b], 0)) ok = false;
                }
            }
        }

        // 4b. RAM-only ALSA 'dnse ai sound'
        if (targetAiSound != null)
        {
            if (touchedSm || touchedAi || !st.AiSoundOk || st.LiveAiSound != targetAiSound)
            {
                var vec = ParseCsvInts(targetAiSound);
                if (vec == null || !NativeAlsa.TryWriteIntVector("dnse ai sound", vec)) ok = false;
            }
        }
        else if (_aiSoundForced || (st.AiSoundOk && st.LiveAiSound != StockAiSoundValue))
        {
            if (!NativeAlsa.TryWriteIntVector("dnse ai sound", StockAiSoundInts) && st.AiSoundOk) ok = false;
        }

        // 5. Hard Safety Interlock: re-confirm SCN==0 before enabling 3D
        if (target3d && targetAi == 0)
        {
            bool scnZero = NativeAlsa.TryReadInt("dnse scene info", out int s3) && s3 == 0;
            if (!scnZero)
            {
                Thread.Sleep(150);
                scnZero = NativeAlsa.TryReadInt("dnse scene info", out s3) && s3 == 0;
            }
            if (scnZero)
            {
                if (!NativeAlsa.TryWriteBool("dnse 3d sound enable", true) && st.D3dOk) ok = false;
            }
            else
            {
                NativeAlsa.TryWriteBool("dnse 3d sound enable", false);
            }
        }

        return ok;
    }

    private static bool ExecuteRestoreNative(AvocBatchState st, out bool bouncedSm, out bool bouncedAv)
    {
        bool ok = true;
        bool touchedSm = false;
        bouncedSm = false;
        bouncedAv = false;

        if (st.Live3d || !st.D3dOk || _3dForced)
        {
            if (!NativeAlsa.TryWriteBool("dnse 3d sound enable", false) && st.D3dOk) ok = false;
        }

        if (st.Sm1Ok && st.DbSm >= 0)
        {
            bool alsaSmDesync = st.AlsaSmOk && st.AlsaSm != st.DbSm;
            if (!st.Sm0Ok || st.LiveSm != st.DbSm)
            {
                if (!NativeAvoc.TrySetSoundMode((uint)st.DbSm, 0)) ok = false;
                touchedSm = true;
            }
            else if (alsaSmDesync)
            {
                uint bounceSm = st.DbSm == 1 ? 5u : 1u;
                if (!NativeAvoc.TrySetSoundMode(bounceSm, 0)) ok = false;
                Thread.Sleep(200);
                if (!NativeAvoc.TrySetSoundMode((uint)st.DbSm, 0)) ok = false;
                touchedSm = true;
                bouncedSm = true;
            }
        }

        if (touchedSm) Thread.Sleep(350);

        if (st.Av1Ok && st.DbAv >= 0 && st.DbAv <= 2)
        {
            bool alsaAvDesync = st.AlsaAvOk && st.AlsaAv != st.DbAv;
            if (alsaAvDesync && st.Av0Ok && st.LiveAv == st.DbAv)
            {
                uint bounceAv = st.DbAv == 0 ? 1u : 0u;
                if (!NativeAvoc.TrySetAutoVolume(bounceAv, 0)) ok = false;
                Thread.Sleep(150);
                if (!NativeAvoc.TrySetAutoVolume((uint)st.DbAv, 0)) ok = false;
                bouncedAv = true;
            }
            else if (touchedSm || !st.Av0Ok || st.LiveAv != st.DbAv || alsaAvDesync)
            {
                if (!NativeAvoc.TrySetAutoVolume((uint)st.DbAv, 0)) ok = false;
            }
        }

        if (st.AiOk && ((st.DbAi == 1 && (st.LiveScene <= 0 || touchedSm)) || (st.DbAi == 0 && (st.LiveScene > 0 || touchedSm))))
        {
            if (!NativeAvoc.TrySetAiAudioSceneBased(st.DbAi, 0)) ok = false;
        }

        for (int b = 0; b < EqBandCount; b++)
        {
            if (st.EqDbOk[b] && st.DbEq[b] >= 0 && st.DbEq[b] <= 100 && (!st.EqLiveOk[b] || st.LiveEq[b] != st.DbEq[b]))
            {
                if (!NativeAvoc.TrySet7bandEqualizer(b, st.DbEq[b], 0)) ok = false;
            }
        }

        if (_aiSoundForced || !st.AiSoundOk || st.LiveAiSound != StockAiSoundValue)
        {
            if (!NativeAlsa.TryWriteIntVector("dnse ai sound", StockAiSoundInts) && st.AiSoundOk) ok = false;
        }

        return ok;
    }
}
