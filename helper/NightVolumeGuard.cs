using System.Runtime.InteropServices;
using System.Text.Json;

namespace AudioBridge;

/// <summary>
/// Standalone one-shot TV Master Volume step-down helper invoked ONLY via `--night-vol-guard`
/// before exiting Night Deep (AutoVolume AGC). Kept isolated from `--watch` so
/// libcapi-media-sound-manager-tv.so.0 (71 transitive deps + 3 GLib/GDBus threads) is NEVER
/// loaded into the long-lived watcher process.
/// </summary>
public static class NightVolumeGuard
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private static class NativeSoundManager
    {
        private const string Lib = "libcapi-media-sound-manager-tv.so.0";

        [DllImport(Lib, EntryPoint = "sound_manager_get_master_volume", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int GetMasterVolume(out int volume);

        [DllImport(Lib, EntryPoint = "sound_manager_set_master_volume", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int SetMasterVolume(int volume);

        [DllImport(Lib, EntryPoint = "sound_manager_get_speaker_selection", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int GetSpeakerSelection(out int speakerSelection);
    }

    public const int TargetFullDropQuarterDb = 38;   // -9.50 dB (exiting Night Deep AV=1 + SM=1 -> SM=5/AI=1 or stock)
    public const int TargetGentleDropQuarterDb = 30; // -7.50 dB (exiting Night Deep AV=1 -> Night Gentle or SM=1 Cinema)

    /// <summary>
    /// Universal Samsung TV 100-step Master Volume attenuation curve verified from S90C
    /// tztv_audio_amp_api.ko (TAS5807, TAS880021A, WA6829B identical within 0.0006 dB,
    /// matching live RT9119 step law), expressed in exact quarter-dB units relative to vol=100 (0).
    /// Piecewise slopes:
    /// - vol 1->2: +6.0 dB; 2->3: +5.0 dB; 3->6: +4.0 dB/step; 6->8: +3.0 dB/step;
    /// - vol 8->11: +2.0 dB/step; 11->19: +1.0 dB/step; 19->30: +0.5 dB/step; 30->100: +0.25 dB/step.
    /// </summary>
    public static int VolumeToRelativeQuarterDb(int volume)
    {
        int v = Math.Clamp(volume, 1, 100);
        return v switch
        {
            1 => -264,  // -66.00 dB
            2 => -240,  // -60.00 dB
            3 => -220,  // -55.00 dB
            4 => -204,  // -51.00 dB
            5 => -188,  // -47.00 dB
            6 => -172,  // -43.00 dB
            7 => -160,  // -40.00 dB
            8 => -148,  // -37.00 dB
            9 => -140,  // -35.00 dB
            10 => -132, // -33.00 dB
            <= 19 => -124 + (v - 11) * 4, // -31.00 .. -23.00 dB (+1.00 dB/step)
            <= 30 => -92 + (v - 19) * 2,  // -22.50 .. -17.50 dB (+0.50 dB/step)
            _ => -70 + (v - 30)           // -17.25 ..   0.00 dB (+0.25 dB/step)
        };
    }

    public static string NormalizeProfile(string? profile) =>
        string.Equals(profile, "gentle", StringComparison.OrdinalIgnoreCase) ? "gentle" : "full";

    /// <summary>
    /// Computes downward-only TV Master Volume target when exiting Night Deep/Spatial (AV=1)
    /// using Samsung's exact piecewise-logarithmic 100-step dB curve.
    /// Invariants:
    /// - currentVolume &lt;= 0 -> returns 0 (never raises 0 -> 1 on soft-mute!)
    /// - currentVolume == 1 -> returns 1 (never mutes 1 -> 0!)
    /// - When minVolume &gt; 0 (recorded pre-Night entry volume):
    ///   * currentVolume &lt;= minVolume -> returns currentVolume (never drops if user did not raise volume!)
    ///   * currentVolume &gt; minVolume -> steps down toward -9.5/-7.5 dB, clamped &gt;= minVolume (never ratchets below baseline!)
    /// - Otherwise currentVolume &gt;= 2 -> strictly downward (1 &lt;= result &lt; currentVolume), matching
    ///   -9.5 dB ("full") or -7.5 dB ("gentle") with tie-break toward the safer lower volume.
    /// </summary>
    public static int ComputeExitVolume(int currentVolume, string? profile = "full", int? minVolume = null)
    {
        if (currentVolume <= 0) return 0;
        if (currentVolume == 1) return 1;
        int vol = Math.Min(currentVolume, 100);
        int floor = minVolume.HasValue ? Math.Clamp(minVolume.Value, 0, 100) : 0;
        if (floor > 0 && vol <= floor) return vol;
        int dropQdb = NormalizeProfile(profile) == "gentle"
            ? TargetGentleDropQuarterDb
            : TargetFullDropQuarterDb;
        int targetQdb = VolumeToRelativeQuarterDb(vol) - dropQdb;
        int bestVol = 1;
        int bestErr = Math.Abs(VolumeToRelativeQuarterDb(1) - targetQdb);
        for (int candidate = 2; candidate < vol; candidate++)
        {
            int err = Math.Abs(VolumeToRelativeQuarterDb(candidate) - targetQdb);
            if (err < bestErr)
            {
                bestErr = err;
                bestVol = candidate;
            }
        }
        return floor > 0 ? Math.Max(floor, bestVol) : bestVol;
    }

    public static int RunCli(string[] args)
    {
        string profile = "full";
        bool dryRun = false;
        int? minVol = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--profile" && i + 1 < args.Length)
            {
                profile = NormalizeProfile(args[++i]);
            }
            else if (args[i] == "--min-vol" && i + 1 < args.Length)
            {
                if (int.TryParse(args[++i], out int parsedMin) && parsedMin > 0)
                    minVol = Math.Clamp(parsedMin, 1, 100);
            }
            else if (args[i] == "--dry-run")
            {
                dryRun = true;
            }
        }

        if (!Compat.IsLinux())
        {
            WriteJson(new { ok = false, adjusted = false, profile, reason = "unsupported-os" });
            return 0;
        }

        // Fail closed on external outputs (eARC / ARC / Optical / BT / Q-Symphony):
        // check fast libvconf first, falling back to sound_manager_get_speaker_selection only if unreadable.
        int? spk = OutputDetector.TryGetFastSpeakerSelection(forceRefresh: true);
        if (!spk.HasValue)
        {
            try
            {
                if (NativeSoundManager.GetSpeakerSelection(out int smSpk) == 0)
                    spk = smSpk;
            }
            catch
            {
                spk = null;
            }
        }
        if (spk != 0)
        {
            WriteJson(new
            {
                ok = true,
                adjusted = false,
                profile,
                speakerSelection = spk,
                reason = spk.HasValue ? "external-output" : "speaker-unreadable"
            });
            return 0;
        }

        int curVol;
        try
        {
            if (NativeSoundManager.GetMasterVolume(out curVol) != 0 || curVol < 0 || curVol > 100)
            {
                WriteJson(new { ok = false, adjusted = false, profile, reason = "volume-unreadable" });
                return 0;
            }
        }
        catch (Exception ex)
        {
            WriteJson(new { ok = false, adjusted = false, profile, reason = $"volume-get-error:{ex.GetType().Name}" });
            return 0;
        }

        if (curVol <= 0)
        {
            WriteJson(new { ok = true, adjusted = false, from = 0, to = 0, delta = 0, profile, reason = "soft-muted" });
            return 0;
        }

        if (minVol.HasValue && curVol <= minVol.Value)
        {
            WriteJson(new { ok = true, adjusted = false, dryRun, from = curVol, to = curVol, delta = 0, profile, minVol = minVol.Value, reason = "not-raised" });
            return 0;
        }

        int targetVol = ComputeExitVolume(curVol, profile, minVol);
        if (targetVol >= curVol)
        {
            WriteJson(new { ok = true, adjusted = false, dryRun, from = curVol, to = curVol, delta = 0, profile, reason = "already-min" });
            return 0;
        }

        if (dryRun)
        {
            WriteJson(new
            {
                ok = true,
                adjusted = false,
                dryRun = true,
                from = curVol,
                to = targetVol,
                delta = targetVol - curVol,
                profile,
                speakerSelection = spk,
                reason = "dry-run"
            });
            return 0;
        }

        try
        {
            int rc = NativeSoundManager.SetMasterVolume(targetVol);
            if (rc != 0)
            {
                WriteJson(new { ok = false, adjusted = false, from = curVol, to = targetVol, delta = 0, profile, reason = $"volume-set-rc:{rc}" });
                return 0;
            }
        }
        catch (Exception ex)
        {
            WriteJson(new { ok = false, adjusted = false, from = curVol, to = targetVol, delta = 0, profile, reason = $"volume-set-error:{ex.GetType().Name}" });
            return 0;
        }

        WriteJson(new
        {
            ok = true,
            adjusted = true,
            from = curVol,
            to = targetVol,
            delta = targetVol - curVol,
            profile,
            reason = "stepped-down"
        });
        return 0;
    }

    private static void WriteJson(object payload)
    {
        Console.WriteLine(JsonSerializer.Serialize(payload, JsonOpts));
    }
}
