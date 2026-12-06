using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AudioBridge;

public sealed record MuseSinkSnapshot(bool MmpcmOpen, bool HwComprOpen);

public sealed record AudioOutputState(
    bool Ok,
    int? SpeakerSelection,
    bool EarcOn,
    bool ArcOn,
    bool SymphonyOn,
    bool WifiConnected,
    bool BtKernelOut,
    bool ExternalSpeaker,
    string SpdifFormat = "unknown",
    string PassThrough = "unknown",
    int? MainOutSource = null)
{
    public string Summary()
    {
        if (!Ok) return "unknown";
        if (EarcOn) return "earc";
        if (ArcOn) return "arc";
        if (SymphonyOn) return "symphony";
        if (WifiConnected) return "wifi-speaker";
        if (BtKernelOut) return "bluetooth";
        if (ExternalSpeaker) return $"external(spk={SpeakerSelection})";
        return "tv-speakers";
    }

    public bool IsStandaloneTvSpeakers => Ok && SpeakerSelection == 0 && !ExternalSpeaker;

    // Only output-routing changes that affect ComputeEffectiveDsp() should trigger UpdateLiveHdr()
    public string Fingerprint() =>
        $"{Ok}|{SpeakerSelection}|{EarcOn}|{ArcOn}|{SymphonyOn}|{WifiConnected}|{BtKernelOut}|{ExternalSpeaker}";

    public string TelemetryFingerprint() =>
        $"{Fingerprint()}|{SpdifFormat}|{PassThrough}|{MainOutSource}";
}

public static class OutputDetector
{
    [DllImport("libcapi-media-sound-manager-tv.so.0", EntryPoint = "sound_manager_get_speaker_selection", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeGetSpeakerSelection(out int speakerSelection);

    public static int? TryGetFastSpeakerSelection()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            return NativeGetSpeakerSelection(out int sel) == 0 ? sel : null;
        }
        catch
        {
            return null;
        }
    }

    public static MuseSinkSnapshot ProbeMuseSinks(int musePid)
    {
        if (!OperatingSystem.IsLinux() || musePid <= 1)
            return new MuseSinkSnapshot(false, false);

        bool mmpcm = false;
        bool hwCompr = false;
        try
        {
            string fdDir = $"/proc/{musePid}/fd";
            foreach (var entry in Directory.EnumerateFiles(fdDir))
            {
                try
                {
                    var fi = new FileInfo(entry);
                    string? target = fi.LinkTarget;
                    if (string.IsNullOrEmpty(target)) continue;
                    if (target.StartsWith("/dev/snd/comprC2D7", StringComparison.Ordinal))
                    {
                        mmpcm = true;
                    }
                    else if (target.StartsWith("/dev/snd/comprC2D10", StringComparison.Ordinal) ||
                             target.Equals("/dev/snd/comprC2D1", StringComparison.Ordinal) ||
                             target.Equals("/dev/snd/comprC2D2", StringComparison.Ordinal))
                    {
                        hwCompr = true;
                    }
                }
                catch { }
            }
        }
        catch { }
        return new MuseSinkSnapshot(mmpcm, hwCompr);
    }

    public static AudioOutputState Probe()
    {
        try
        {
            string script =
                "echo \"SPK|$(vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null)\"; " +
                "echo \"EARC|$(amixer -c 0 cget 'name=earc out enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"ARC|$(amixer -c 0 cget 'name=arc out enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"SYMPH|$(amixer -c 0 cget 'name=symphony sound enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"WIFI|$(amixer -c 0 cget 'name=wifi speaker connected' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"BT|$(amixer -c 0 cget 'name=bt kernel out buffer enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"SPDIF|$(amixer -c 0 cget 'name=spdif out format' 2>/dev/null | grep -E 'Item #|: *values=' | tr '\\n' ';')\"; " +
                "echo \"PT|$(amixer -c 0 cget 'name=pass through out' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"SRC|$(amixer -c 0 cget 'name=main out source select' 2>/dev/null | grep ': *values=' | tail -n 1)\"";

            string stdout = RunShell(script, 3000);
            return Parse(stdout);
        }
        catch
        {
            return new AudioOutputState(false, null, false, false, false, false, false, false);
        }
    }

    public static AudioOutputState Parse(string stdout)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in (stdout ?? "").Split('\n'))
        {
            string line = raw.Trim();
            int idx = line.IndexOf('|');
            if (idx > 0) map[line.Substring(0, idx)] = line.Substring(idx + 1);
        }

        int? spk = ParseVconfInt(map.GetValueOrDefault("SPK"));
        bool? earc = ParseAlsaBool(map.GetValueOrDefault("EARC"));
        bool? arc = ParseAlsaBool(map.GetValueOrDefault("ARC"));
        bool? symph = ParseAlsaBool(map.GetValueOrDefault("SYMPH"));
        int? wifi = ParseAlsaInt(map.GetValueOrDefault("WIFI"));
        bool? bt = ParseAlsaBool(map.GetValueOrDefault("BT"));
        string spdifFmt = ParseSpdifFormat(map.GetValueOrDefault("SPDIF"));
        string passThrough = ParseAlsaRawValue(map.GetValueOrDefault("PT"));
        int? mainOutSrc = ParseAlsaInt(map.GetValueOrDefault("SRC"));

        bool ok = spk.HasValue || earc.HasValue || arc.HasValue;
        bool earcOn = earc == true;
        bool arcOn = arc == true;
        bool symphOn = symph == true;
        bool wifiOn = wifi.HasValue && wifi.Value != 0;
        bool btOn = bt == true;
        bool externalSpk = (spk.HasValue && spk.Value != 0) || earcOn || arcOn || symphOn || wifiOn || btOn;

        return new AudioOutputState(ok, spk, earcOn, arcOn, symphOn, wifiOn, btOn, externalSpk, spdifFmt, passThrough, mainOutSrc);
    }

    private static string ParseAlsaRawValue(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "unknown";
        var m = Regex.Match(s, @"values=([^\r\n;]+)");
        return m.Success ? m.Groups[1].Value.Trim() : "unknown";
    }

    private static string ParseSpdifFormat(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "unknown";
        var mVal = Regex.Match(s, @"values=(\d+)\b");
        if (!mVal.Success) return "unknown";
        string idx = mVal.Groups[1].Value;
        var mItem = Regex.Match(s, @"Item\s+#" + Regex.Escape(idx) + @"\s+'([^']+)'");
        return mItem.Success ? mItem.Groups[1].Value : idx;
    }

    private static int? ParseVconfInt(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = Regex.Match(s, @"value\s*=\s*(-?\d+)\b");
        return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : null;
    }

    private static bool? ParseAlsaBool(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = Regex.Match(s, @"values=(on|off|1|0)\b", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        string v = m.Groups[1].Value.ToLowerInvariant();
        return v == "on" || v == "1";
    }

    private static int? ParseAlsaInt(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = Regex.Match(s, @"values=(-?\d+)\b");
        return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : null;
    }

    public static string RunShell(string cmd, int timeoutMs = 4000)
    {
        var psi = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(cmd);
        using var proc = Process.Start(psi)!;
        var tOut = proc.StandardOutput.ReadToEndAsync();
        var tErr = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(timeoutMs))
        {
            try { proc.Kill(entireProcessTree: true); }
            catch { try { proc.Kill(); } catch { } }
            return tOut.Wait(500) ? tOut.Result : "";
        }
        tErr.Wait(500);
        return tOut.Wait(1000) ? tOut.Result : "";
    }
}
