using System.Runtime.InteropServices;

namespace AudioBridge;

public sealed class CodecCapabilities
{
    public bool Probed { get; set; }
    public string LibAvCodecPath { get; set; } = "";
    public bool TrueHd { get; set; }
    public bool Dca { get; set; }
    public bool DcaXll { get; set; }
    public bool Ac3 { get; set; }
    public bool Eac3 { get; set; }
}

public sealed class DeviceCapabilities
{
    public string Arch { get; set; } = "unknown";
    public string MuseArch { get; set; } = "unknown";
    public string PatchMode { get; set; } = "tv-dsp-only"; // "breakthrough-b" | "legacy-layer0a" | "tv-dsp-only"
    public string FailClosedReason { get; set; } = "";
    public bool CoreUnlock { get; set; }
    public bool LiveDspTier1 { get; set; }
    public bool MmpcmS24Align { get; set; }
    public bool TrackCap32 { get; set; }
    public bool HasAlsa { get; set; }
    public int AlsaCardIndex { get; set; } = -1;
    public bool HasAvoc { get; set; }
    public bool HasEarc { get; set; }
    public bool HasDnse3d { get; set; }
    public bool HasAiSound { get; set; }
    public bool Has7BandEq { get; set; }
    public bool HasAmplify { get; set; }
    public int BounceSoundMode { get; set; } = -1;
    public bool Cinema3dComp { get; set; }
    public bool HasGameMode { get; set; }
    public long CgroupMemoryLimitBytes { get; set; }
    public long MemTotalBytes { get; set; }
    public CodecCapabilities Codecs { get; set; } = new();
    public string Fingerprint { get; set; } = "";

    public static DeviceCapabilities CreateDefault()
    {
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm => "armv7l",
            Architecture.Arm64 => "aarch64",
            Architecture.X64 => "x86_64",
            Architecture.X86 => "x86",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
        };
        return new DeviceCapabilities
        {
            Arch = arch,
            MuseArch = arch,
            PatchMode = "tv-dsp-only"
        };
    }

    public static long ReadCgroupMemoryLimitBytes()
    {
        if (!Compat.IsLinux()) return 0;
        string[] paths =
        {
            "/sys/fs/cgroup/memory/system.slice/muse-server.service/memory.limit_in_bytes",
            "/sys/fs/cgroup/system.slice/muse-server.service/memory.max",
            "/sys/fs/cgroup/memory/memory.limit_in_bytes",
            "/sys/fs/cgroup/memory.max"
        };
        foreach (var p in paths)
        {
            try
            {
                if (!File.Exists(p)) continue;
                var txt = File.ReadAllText(p).Trim();
                if (string.Equals(txt, "max", StringComparison.OrdinalIgnoreCase)) continue;
                if (long.TryParse(txt, out long v) && v > 0 && v < (1L << 50))
                    return v;
            }
            catch { }
        }
        return 0;
    }

    public static long ReadMemTotalBytes()
    {
        if (!Compat.IsLinux()) return 0;
        try
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (!line.StartsWith("MemTotal:", StringComparison.Ordinal)) continue;
                var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], out long kb))
                    return kb * 1024L;
            }
        }
        catch { }
        return 0;
    }

    // #82: Cap HttpMaxRingBufferBytes when cgroup <= 320 MiB or MemTotal < 1.2 GiB
    // (S90C 3 GiB TVs expose ~1.73 GiB Linux MemTotal due to GPU/TZ carveout and must keep 64 MiB)
    public int ComputeSafeRingBufferBytes(int requestedBytes)
    {
        if (requestedBytes <= 0) return 0;
        bool constrained = (CgroupMemoryLimitBytes > 0 && CgroupMemoryLimitBytes <= 320L * 1024 * 1024)
            || (MemTotalBytes > 0 && MemTotalBytes < (long)(1.2 * 1024 * 1024 * 1024));
        const int cap32MiB = 32 * 1024 * 1024;
        if (constrained && requestedBytes > cap32MiB)
            return cap32MiB;
        return requestedBytes;
    }

    public void PopulateHalCapabilities()
    {
        if (!Compat.IsLinux())
        {
            Fingerprint = BuildFingerprintSummary();
            return;
        }
        try
        {
            HasAlsa = NativeAlsa.IsAvailable;
            AlsaCardIndex = HasAlsa ? 0 : -1;
            if (HasAlsa)
            {
                HasEarc = NativeAlsa.TryReadBool("earc out enable", out _);
                HasDnse3d = NativeAlsa.TryReadBool("dnse 3d sound enable", out _);
                HasAiSound = NativeAlsa.TryReadIntVector("dnse ai sound", out _)
                    || NativeAlsa.TryReadIntVector("dnse scene info", out _);
            }
        }
        catch { }

        try
        {
            HasAvoc = NativeAvoc.IsAvailable;
            if (HasAvoc)
            {
                if (!HasEarc) HasEarc = NativeAvoc.TryGetEarcEnable(out _);
                Has7BandEq = NativeAvoc.TryGet7bandEqualizer(0, 1, out _);
                HasGameMode = NativeAvoc.TryGetGameMode(out _);
                if (NativeAvoc.TryCheckSoundModeByMode(5, out bool ampSup))
                    HasAmplify = ampSup;
                else
                    HasAmplify = NativeAvoc.TryGetSoundMode(1, out _);
                if (NativeAvoc.TryCheckSoundModeByMode(2, out bool b2) && b2) BounceSoundMode = 2;
                else if (NativeAvoc.TryCheckSoundModeByMode(4, out bool b4) && b4) BounceSoundMode = 4;
                else if (NativeAvoc.TryCheckSoundModeByMode(1, out bool b1) && b1) BounceSoundMode = 1;
                Cinema3dComp = HasDnse3d && Has7BandEq;
            }
        }
        catch { }

        Fingerprint = BuildFingerprintSummary();
    }

    public string BuildFingerprintSummary()
    {
        var tizenRel = "unknown";
        if (Compat.IsLinux())
        {
            try
            {
                if (File.Exists("/etc/tizen-release"))
                {
                    var parts = File.ReadAllText("/etc/tizen-release")
                        .Split(new[] { '\r', '\n', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0) tizenRel = string.Join(" ", parts);
                }
            }
            catch { }
        }
        return $"arch={Arch};muse={MuseArch};mode={PatchMode};tizen={tizenRel};alsa=hw:{AlsaCardIndex};avoc={(HasAvoc ? 1 : 0)};earc={(HasEarc ? 1 : 0)};d3d={(HasDnse3d ? 1 : 0)};eq7={(Has7BandEq ? 1 : 0)};amp={(HasAmplify ? 1 : 0)};codecs=thd:{(Codecs.TrueHd ? 1 : 0)},dca:{(Codecs.Dca ? 1 : 0)},ac3:{(Codecs.Ac3 ? 1 : 0)},eac3:{(Codecs.Eac3 ? 1 : 0)}";
    }
}
