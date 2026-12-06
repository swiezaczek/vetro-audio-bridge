using System.Text;
using System.Text.RegularExpressions;

namespace AudioBridge;

public enum TvDspGuardMode
{
    Full = 0,
    KeepTone = 1,
    Off = 2
}

public sealed record TvDspGuardSnapshot(
    string State,
    string Mode,
    string Detail,
    bool Engaged,
    bool NightActive,
    bool MmpcmActive);

internal sealed record AvocBatchState(
    bool Sm0Ok, int LiveSm,
    bool Sm1Ok, int DbSm,
    bool Av0Ok, int LiveAv,
    bool Av1Ok, int DbAv,
    bool AiOk, int DbAi,
    int LiveScene);

public static class TvDspGuard
{
    private const string AvocDest = "org.tizen.tv.avoc";
    private const string AvocPath = "/org/tizen/tv/avoc";
    private const string AvocIface = "org.tizen.tv.avoc.AvOutputControl";
    public const int HysteresisMs = 1800;

    private static readonly Regex AvocTwoIntRe = new(@"^\s*[ui]{2}\s+(-?\d+)\s+(-?\d+)\b", RegexOptions.Compiled);
    private static readonly Regex AvocOneIntRe = new(@"^\s*[ui]\s+(-?\d+)\b", RegexOptions.Compiled);
    private static readonly object _guardLock = new();

    private static bool _engaged;
    private static TvDspGuardMode _engagedMode = TvDspGuardMode.Off;
    private static bool _engagedEnableDsp;
    private static bool _engagedNight;
    private static bool _soundModeForced;
    private static DateTime? _inactiveSinceUtc;
    private static string _lastState = "standby";
    private static string _lastDetail = "init";
    private static bool _lastMmpcmActive;

    public static TvDspGuardMode ParseMode(string? s) =>
        string.Equals(s, "keep-tone", StringComparison.OrdinalIgnoreCase) ? TvDspGuardMode.KeepTone :
        (string.Equals(s, "off", StringComparison.OrdinalIgnoreCase) ? TvDspGuardMode.Off : TvDspGuardMode.Full);

    public static string FormatMode(TvDspGuardMode m) => m switch
    {
        TvDspGuardMode.KeepTone => "keep-tone",
        TvDspGuardMode.Off => "off",
        _ => "full"
    };

    public static bool ShouldForceStandardMode(TvDspGuardMode mode, bool enableDsp) =>
        mode == TvDspGuardMode.Full || (mode == TvDspGuardMode.KeepTone && !enableDsp);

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

    internal static AvocBatchState ParseAvocBatch(string stdout)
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

        return new AvocBatchState(sm0Ok, liveSm, sm1Ok, dbSm, av0Ok, liveAv, av1Ok, dbAv, aiOk, dbAi, scn);
    }

    // Pure decision helper for unit-testing gating + hysteresis without live D-Bus
    public static (string Action, string NextState, string Detail) EvaluateTransition(
        bool enabled,
        TvDspGuardMode mode,
        bool standaloneTvSpeakers,
        int? mainOutSource,
        MuseSinkSnapshot sinks,
        bool currentlyEngaged,
        DateTime? inactiveSinceUtc,
        DateTime nowUtc)
    {
        if (!enabled || mode == TvDspGuardMode.Off)
        {
            return (currentlyEngaged ? "restore-now" : "noop", "off", !enabled ? "disabled" : "mode-off");
        }
        if (!standaloneTvSpeakers)
        {
            return (currentlyEngaged ? "restore-now" : "noop", "standby", "standby-external");
        }
        if (mainOutSource == 11)
        {
            return (currentlyEngaged ? "restore-now" : "noop", "standby", "standby-dec1");
        }
        if (sinks.HwComprOpen && !sinks.MmpcmOpen)
        {
            return (currentlyEngaged ? "restore-now" : "noop", "standby", "standby-hw-codec");
        }
        if (sinks.MmpcmOpen)
        {
            return ("engage", "active", "engaged-mmpcmsink");
        }
        if (currentlyEngaged)
        {
            if (inactiveSinceUtc.HasValue && (nowUtc - inactiveSinceUtc.Value).TotalMilliseconds >= HysteresisMs)
            {
                return ("restore-now", "standby", "standby-idle");
            }
            return ("hold", "active", "hysteresis-hold");
        }
        return ("noop", "standby", "standby-idle");
    }

    public static TvDspGuardSnapshot GetSnapshot()
    {
        lock (_guardLock)
        {
            return new TvDspGuardSnapshot(
                _lastState,
                FormatMode(_engaged ? _engagedMode : TvDspGuardMode.Full),
                _lastDetail,
                _engaged,
                _engaged && _engagedNight,
                _lastMmpcmActive);
        }
    }

    public static TvDspGuardSnapshot Update(
        DspConfig cfg,
        AudioOutputState output,
        EffectiveDspPlan plan,
        MuseSinkSnapshot sinks,
        DateTime? nowUtc = null)
    {
        cfg.Clamp();
        TvDspGuardMode mode = ParseMode(cfg.TvDspGuardMode);
        DateTime now = nowUtc ?? DateTime.UtcNow;

        lock (_guardLock)
        {
            _lastMmpcmActive = sinks.MmpcmOpen;
            bool standalone = output.IsStandaloneTvSpeakers;
            if (standalone)
            {
                int? fastSpk = OutputDetector.TryGetFastSpeakerSelection();
                if (fastSpk.HasValue && fastSpk.Value != 0) standalone = false;
            }

            var (action, nextState, detail) = EvaluateTransition(
                cfg.Enabled, mode, standalone, output.MainOutSource, sinks,
                _engaged, _inactiveSinceUtc, now);

            if (action == "engage")
            {
                _inactiveSinceUtc = null;
                bool wantNight = cfg.NightMode;
                bool needApply = !_engaged ||
                    _engagedMode != mode ||
                    _engagedEnableDsp != plan.EnableDsp ||
                    _engagedNight != wantNight;
                if (needApply)
                {
                    ApplyGuardLocked(mode, plan.EnableDsp, wantNight);
                }
                _lastState = "active";
                _lastDetail = wantNight ? "engaged-mmpcmsink-night" : "engaged-mmpcmsink";
            }
            else if (action == "hold")
            {
                if (!_inactiveSinceUtc.HasValue) _inactiveSinceUtc = now;
                _lastState = "active";
                _lastDetail = "hysteresis-hold";
            }
            else if (action == "restore-now")
            {
                _inactiveSinceUtc = null;
                RestoreUnlocked(standaloneHint: standalone);
                _lastState = nextState;
                _lastDetail = detail;
            }
            else
            {
                _inactiveSinceUtc = null;
                _lastState = nextState;
                _lastDetail = detail;
            }

            return new TvDspGuardSnapshot(
                _lastState,
                FormatMode(mode),
                _lastDetail,
                _engaged,
                _engaged && _engagedNight,
                sinks.MmpcmOpen);
        }
    }

    public static bool RestoreUnconditional()
    {
        lock (_guardLock)
        {
            _inactiveSinceUtc = null;
            bool ok = RestoreUnlocked(standaloneHint: null);
            _lastState = "off";
            _lastDetail = "restored-stock";
            return ok;
        }
    }

    private static AvocBatchState ReadAvocBatch()
    {
        string cmd =
            $"echo \"SM0=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetSoundMode u 0 2>/dev/null)\"; " +
            $"echo \"SM1=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetSoundMode u 1 2>/dev/null)\"; " +
            $"echo \"AV0=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetAutoVolume u 0 2>/dev/null)\"; " +
            $"echo \"AV1=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetAutoVolume u 1 2>/dev/null)\"; " +
            $"echo \"AI=$(busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} GetAiAudioSceneBased 2>/dev/null)\"; " +
            $"echo \"SCN=$(amixer -c 0 cget 'name=dnse scene info' 2>/dev/null | grep ': *values=' | tail -n 1)\"";
        string outText = OutputDetector.RunShell(cmd, 3500);
        return ParseAvocBatch(outText);
    }

    private static void ApplyGuardLocked(TvDspGuardMode mode, bool enableDsp, bool nightMode)
    {
        if (!OperatingSystem.IsLinux())
        {
            _engaged = true;
            _engagedMode = mode;
            _engagedEnableDsp = enableDsp;
            _engagedNight = nightMode;
            _soundModeForced = ShouldForceStandardMode(mode, enableDsp);
            return;
        }

        try
        {
            var st = ReadAvocBatch();
            bool wantForceStandard = ShouldForceStandardMode(mode, enableDsp);
            int targetAv = nightMode ? 2 : 0;

            var sb = new StringBuilder();
            if (!st.Av0Ok || st.LiveAv != targetAv)
            {
                sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {targetAv} 0 >/dev/null 2>&1 || true; ");
            }

            bool touchedSm = false;
            if (wantForceStandard)
            {
                if (!st.Sm0Ok || st.LiveSm != 1)
                {
                    sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu 1 0 >/dev/null 2>&1 || true; ");
                    touchedSm = true;
                }
                _soundModeForced = true;
            }
            else
            {
                if (_soundModeForced && st.Sm1Ok && st.DbSm >= 0 && (!st.Sm0Ok || st.LiveSm != st.DbSm))
                {
                    sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {st.DbSm} 0 >/dev/null 2>&1 || true; ");
                    touchedSm = true;
                }
                _soundModeForced = false;
            }

            if (touchedSm)
            {
                // AVOC requires ~200 ms settle after SoundMode transition before SetAiAudioSceneBased(0, 0)
                sb.Append("sleep 0.2; ");
                sb.Append($"SCN=$(amixer -c 0 cget 'name=dnse scene info' 2>/dev/null | grep ': *values=' | tail -n 1); ");
                sb.Append($"case \"$SCN\" in *values=0|*values=0,*) ;; *) busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAiAudioSceneBased ii 0 0 >/dev/null 2>&1 || true ;; esac; ");
            }
            else if (st.LiveScene > 0 || (st.LiveScene < 0 && (!st.AiOk || st.DbAi != 0)))
            {
                sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAiAudioSceneBased ii 0 0 >/dev/null 2>&1 || true; ");
            }

            if (sb.Length > 0)
            {
                OutputDetector.RunShell(sb.ToString(), 4000);
            }

            _engaged = true;
            _engagedMode = mode;
            _engagedEnableDsp = enableDsp;
            _engagedNight = nightMode;
        }
        catch { }
    }

    private static bool RestoreUnlocked(bool? standaloneHint)
    {
        if (!OperatingSystem.IsLinux())
        {
            _engaged = false;
            _engagedMode = TvDspGuardMode.Off;
            _engagedNight = false;
            _soundModeForced = false;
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
                int? fastSpk = OutputDetector.TryGetFastSpeakerSelection();
                standalone = fastSpk.HasValue ? (fastSpk.Value == 0) : OutputDetector.Probe().IsStandaloneTvSpeakers;
            }

            if (!standalone && !_engaged)
            {
                return true;
            }

            var st = ReadAvocBatch();
            var sb = new StringBuilder();
            bool touchedSm = false;

            if (st.Sm1Ok && st.DbSm >= 0 && (!st.Sm0Ok || st.LiveSm != st.DbSm))
            {
                sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetSoundMode uu {st.DbSm} 0 >/dev/null 2>&1 || true; ");
                touchedSm = true;
            }
            if (st.Av1Ok && st.DbAv >= 0 && st.DbAv <= 2 && (!st.Av0Ok || st.LiveAv != st.DbAv))
            {
                sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAutoVolume uu {st.DbAv} 0 >/dev/null 2>&1 || true; ");
            }
            if (st.AiOk && st.DbAi == 1 && (st.LiveScene != 1 || touchedSm))
            {
                if (touchedSm) sb.Append("sleep 0.15; ");
                sb.Append($"busctl --timeout=2 call {AvocDest} {AvocPath} {AvocIface} SetAiAudioSceneBased ii 1 0 >/dev/null 2>&1 || true; ");
            }

            if (sb.Length > 0)
            {
                OutputDetector.RunShell(sb.ToString(), 4000);
            }

            _engaged = false;
            _engagedMode = TvDspGuardMode.Off;
            _engagedNight = false;
            _soundModeForced = false;
            return true;
        }
        catch
        {
            _engaged = false;
            _engagedMode = TvDspGuardMode.Off;
            _engagedNight = false;
            _soundModeForced = false;
            return false;
        }
    }
}
