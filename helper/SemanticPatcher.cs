using System.Buffers.Binary;
using System.Text;

namespace AudioBridge;

public sealed class ElfSegmentInfo
{
    public uint Flags { get; set; }
    public uint Offset { get; set; }
    public uint VAddr { get; set; }
    public uint FileSz { get; set; }
    public uint MemSz { get; set; }

    public bool IsExec => (Flags & 1u) != 0;
    public bool IsWrite => (Flags & 2u) != 0;
    public bool IsRead => (Flags & 4u) != 0;
}

public sealed class ResolvedFirmwarePlan
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public string FirmwareId { get; set; } = "";
    public string DiscoveryMode { get; set; } = "semantic-dynamic";
    public string MmfPath { get; set; } = "";
    public string FfPath { get; set; } = "";
    public string MmpcmPath { get; set; } = "";
    public string MmfSha256 { get; set; } = "";
    public string FfSha256 { get; set; } = "";
    public string MmpcmSha256 { get; set; } = "";

    public uint RegionStart { get; set; }
    public uint HdrOffset { get; set; }
    public int HdrLength { get; set; } = Trampoline.HDR_LEN;
    public int HdrCreateTableOff { get; set; } = Trampoline.HDR_CREATE_TABLE_OFF;
    public uint ProbeOffset { get; set; }
    public int Helper3BOffsetInRegion => (int)SemanticPatcher.REL_HDR + HdrLength;
    public int AttachProbeOffsetInRegion => Helper3BOffsetInRegion + 268; // 266 B Code3BHelper + 2 B pad
    public int ProbeOffsetInRegion => ProbeOffset > RegionStart
        ? (int)(ProbeOffset - RegionStart)
        : (AttachProbeOffsetInRegion + Trampoline.AttachProbe.Length);
    private int _regionLength;
    public int RegionLength
    {
        get => _regionLength > 0 ? _regionLength : (ProbeOffsetInRegion + Trampoline.CodeProbe.Length);
        set => _regionLength = value;
    }

    public uint SwChannelsVaddr { get; set; }
    public uint SwChannelsDiskOffset { get; set; }
    public byte[] SwChannelsStockBytes { get; set; } = Array.Empty<byte>();
    public uint SwChannelsStackOffset { get; set; }

    public uint MmpcmCaveOffset { get; set; }
    public byte[] MmpcmCaveBytes { get; set; } = Array.Empty<byte>();
    public int MmpcmMaxLatenessCount { get; set; }

    public bool HasSpatialCave { get; set; }
    public string SpatialCaveLibPath { get; set; } = "";
    public uint SpatialCaveOffset { get; set; }
    public int SpatialCaveLength { get; set; }
    public List<ElfSegmentInfo> GstSegments { get; set; } = new();

    public byte[] Code3B { get; set; } = Array.Empty<byte>();
    public byte[] CodeAutoplugAc3 { get; set; } = Array.Empty<byte>();
    public byte[] Code3A { get; set; } = Array.Empty<byte>();
    public byte[] CodeWaitMmpcm { get; set; } = Array.Empty<byte>();
    public byte[] CodeIni { get; set; } = Array.Empty<byte>();
    public byte[] CodeTrackCap { get; set; } = Array.Empty<byte>();
    public byte[] CodeTrackInfoCap { get; set; } = Array.Empty<byte>();
    public byte[] CodeSetArgDup { get; set; } = Array.Empty<byte>();
    public byte[] Code3BHelper { get; set; } = Array.Empty<byte>();
    public byte[] AttachProbe { get; set; } = Array.Empty<byte>();
    public byte[] CodeProbe { get; set; } = Array.Empty<byte>();

    public List<string> DegradedOptional { get; set; } = new();
    public List<PatchDef> CorePatches { get; set; } = new();
    public List<PatchDef> MmpcmPatches { get; set; } = new();
    public List<ElfSegmentInfo> MmfSegments { get; set; } = new();
    public List<ElfSegmentInfo> FfSegments { get; set; } = new();
    public List<ElfSegmentInfo> MmpcmSegments { get; set; } = new();

    public List<PatchDef> AllPatches
    {
        get
        {
            var list = new List<PatchDef>(CorePatches.Count + MmpcmPatches.Count);
            list.AddRange(CorePatches);
            list.AddRange(MmpcmPatches);
            return list;
        }
    }

    public byte[] BuildInitRegion(byte[] initialHdr) => Trampoline.BuildInitRegion(initialHdr, this);
}

public static class SemanticPatcher
{
    public const string S95H_MMF_FILE_SHA256 = "02f64960975fdfbe3ebeba09d9459beb99a25b2184dc8ea704bdd39bf3836636";
    public const string S95H_FF_FILE_SHA256 = "d67503aa84e3779f2ba8fde67a8c3139af1b5ddb7836b6c4e4b1521cd86a0c99";
    public const string S95H_MMPCM_FILE_SHA256 = "c3728771e8d993f759b66480a9ef591676b6d8cecc027d92ed74b8ddb969eb20";

    // Fixed relative offsets inside the single-page libmmfplayer.so trampoline region (matches Trampoline.OFF_* - OFF_3B_CODE)
    public const uint REL_3B_CODE = Trampoline.OFF_3B_CODE - Trampoline.OFF_3B_CODE;
    public const uint REL_AUTOPLUG_AC3_CODE = Trampoline.OFF_AUTOPLUG_AC3_CODE - Trampoline.OFF_3B_CODE;
    public const uint REL_3A_CODE = Trampoline.OFF_3A_CODE - Trampoline.OFF_3B_CODE;
    public const uint REL_WAIT_MMPCM_CODE = Trampoline.OFF_WAIT_MMPCM_CODE - Trampoline.OFF_3B_CODE;
    public const uint REL_INI_CODE = Trampoline.OFF_INI_CODE - Trampoline.OFF_3B_CODE;
    public const uint REL_TRACKCAP_CODE = Trampoline.OFF_TRACKCAP_CODE - Trampoline.OFF_3B_CODE;
    public const uint REL_TRACKINFOCAP_CODE = Trampoline.OFF_TRACKINFOCAP_CODE - Trampoline.OFF_3B_CODE;
    public const uint REL_HDR = Trampoline.OFF_HDR - Trampoline.OFF_3B_CODE;
    public const uint REL_SETARGDUP_CODE = Trampoline.OFF_SETARGDUP_CODE - Trampoline.OFF_3B_CODE;
    public const uint REL_3B_HELPER_CODE = Trampoline.OFF_3B_HELPER_CODE - Trampoline.OFF_3B_CODE;
    public const uint REL_ATTACH_PROBE_CODE = Trampoline.OFF_ATTACH_PROBE_CODE - Trampoline.OFF_3B_CODE;
    public const uint REL_PROBE_CODE = Trampoline.OFF_PROBE_CODE - Trampoline.OFF_3B_CODE;

    // Relocatable 84-byte mmf_autoplug_truehd_noini template:
    // +0x00: ldr r7,[pc,#0x40] (or #0x44 when apVa%4==2); +0x02: add r7,pc -> r7 = &HDR
    // +0x04..+0x14: if HDR+0x7c (spatialAttachFnAddr) != 0 -> CodeSpatialAttach(1, fp=GstCaps*, HDR); if !=0 -> EXPOSE (r7=1)!
    // +0x2c: blx strstr@plt (4 B)
    // +0x38: b.w CodeAutoplugAc3 (4 B)
    // +0x3e: b apSkipVa (2 B), +0x40: b apAllowVa (2 B)
    // +0x44 (or +0x46): int32 delta = HDR - (apVa + 0x02 + 4), +0x48 (or +0x4a): "true-hd\0"
    private static readonly byte[] AutoplugReplacementTemplate = Compat.FromHexString(
        "104F7F44FB6F33B1012059463A46984708B1012713E0288846F66F5188420FD1" +
        "A87878280CD15EB1304607A10000000020B9D7F804311BB100000000022709E0" +
        "32E000BF00000000747275652D68640000000000");

    // 10-byte mmf_sec_ctl_10_iso template (bytes +8..+9 are EncodeB16(site + 8, afterLogTarget))
    private static readonly byte[] SecCtlReplacementPrefix = Compat.FromHexString("0CBF0A2007206050");

    private static readonly object _cacheLock = new();
    private static string _cachedStatKey = "";
    private static string _cachedKey = "";
    private static ResolvedFirmwarePlan? _cachedPlan;

    private static bool TryBuildStatStamp(string path, out string stamp)
    {
        stamp = "";
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return false;
            stamp = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static ResolvedFirmwarePlan DiscoverCached(string mmfPath, string ffPath, string mmpcmPath)
    {
        if (!TryBuildStatStamp(mmfPath, out string mmfStamp))
            return Fail($"missing:{mmfPath}");
        if (!TryBuildStatStamp(ffPath, out string ffStamp))
            return Fail($"missing:{ffPath}");
        if (!TryBuildStatStamp(mmpcmPath, out string mmpcmStamp))
            return Fail($"missing:{mmpcmPath}");

        // Fast stat(2)-keyed hit (< 0.1 ms) so cold-boot ApplyMmpcmIfMapped never re-hashes 1.9 MB of
        // read-only VDFS flash inside CodeWaitMmpcm's 150 ms window (which would let stock 0xC000
        // ringbuffer allocate before mmpcm_alloc_ringbuf is patched!).
        string statKey = $"{mmfStamp}||{ffStamp}||{mmpcmStamp}";
        lock (_cacheLock)
        {
            if (_cachedPlan != null && _cachedStatKey == statKey)
                return _cachedPlan;
        }

        // [D5]: Single-read sequential discovery — skip separate Sha256File pre-pass (eliminates 2x VDFS read + 3x simultaneous LOH).
        var plan = DiscoverFromFiles(mmfPath, ffPath, mmpcmPath);
        string key = $"{mmfPath}|{plan.MmfSha256}|{ffPath}|{plan.FfSha256}|{mmpcmPath}|{plan.MmpcmSha256}";
        lock (_cacheLock)
        {
            _cachedStatKey = statKey;
            _cachedKey = key;
            _cachedPlan = plan;
        }
        return plan;
    }

    public static void ClearCache()
    {
        lock (_cacheLock)
        {
            _cachedStatKey = "";
            _cachedKey = "";
            _cachedPlan = null;
        }
    }

    public static ResolvedFirmwarePlan DiscoverFromFiles(
        string mmfPath,
        string ffPath,
        string mmpcmPath,
        string? precomputedMmfSha = null,
        string? precomputedFfSha = null,
        string? precomputedMmpcmSha = null)
    {
        if (string.IsNullOrEmpty(mmfPath) || !File.Exists(mmfPath))
            return Fail($"missing:{mmfPath}");
        if (string.IsNullOrEmpty(ffPath) || !File.Exists(ffPath))
            return Fail($"missing:{ffPath}");
        if (string.IsNullOrEmpty(mmpcmPath) || !File.Exists(mmpcmPath))
            return Fail($"missing:{mmpcmPath}");

        try
        {
            // [D5]: Read, hash, parse, and drop each .so sequentially so only 1 LOH buffer lives at a time.
            var plan = CreateBasePlan(mmfPath, ffPath, mmpcmPath);

            byte[] ffBytes = File.ReadAllBytes(ffPath);
            string ffSha = precomputedFfSha ?? Compat.Sha256HexLower(ffBytes);
            var ffElf = Elf32ArmImage.TryParse(ffBytes, out string ffErr);
            if (ffElf == null) return Fail($"ff-elf:{ffErr}");
            plan.FfSha256 = ffSha;
            plan.FfSegments = ffElf.LoadSegments;
            var ffRes = DiscoverFfmpeg(ffElf, plan);
            ffElf = null; ffBytes = null!;
            if (!ffRes.Ok) return Fail(ffRes.Error);

            byte[] mmfBytes = File.ReadAllBytes(mmfPath);
            string mmfSha = precomputedMmfSha ?? Compat.Sha256HexLower(mmfBytes);
            var mmfElf = Elf32ArmImage.TryParse(mmfBytes, out string mmfErr);
            if (mmfElf == null) return Fail($"mmf-elf:{mmfErr}");
            plan.MmfSha256 = mmfSha;
            plan.MmfSegments = mmfElf.LoadSegments;
            var mmfRes = DiscoverMmfPlayer(mmfElf, plan);
            mmfElf = null; mmfBytes = null!;
            if (!mmfRes.Ok) return Fail(mmfRes.Error);

            byte[] mmpcmBytes = File.ReadAllBytes(mmpcmPath);
            string mmpcmSha = precomputedMmpcmSha ?? Compat.Sha256HexLower(mmpcmBytes);
            var mmpcmElf = Elf32ArmImage.TryParse(mmpcmBytes, out string mpErr);
            if (mmpcmElf == null) return Fail($"mmpcm-elf:{mpErr}");
            plan.MmpcmSha256 = mmpcmSha;
            plan.MmpcmSegments = mmpcmElf.LoadSegments;
            var mpRes = DiscoverMmpcmSink(mmpcmElf, plan);
            mmpcmElf = null; mmpcmBytes = null!;
            if (!mpRes.Ok) return Fail(mpRes.Error);

            DiscoverSpatialCaveInLibGst(plan);

            return FinalizePlan(plan, ffRes.Patches, mmfRes.Patches, mpRes.Patches);
        }
        catch (Exception ex)
        {
            return Fail($"io:{ex.GetType().Name}:{ex.Message}");
        }
    }

    private static ResolvedFirmwarePlan CreateBasePlan(string mmfPath, string ffPath, string mmpcmPath)
        => new ResolvedFirmwarePlan
        {
            MmfPath = mmfPath,
            FfPath = ffPath,
            MmpcmPath = mmpcmPath,
            CodeIni = (byte[])Trampoline.CodeIni.Clone(),
            CodeTrackCap = (byte[])Trampoline.CodeTrackCap.Clone(),
            CodeTrackInfoCap = (byte[])Trampoline.CodeTrackInfoCap.Clone(),
            CodeSetArgDup = (byte[])Trampoline.CodeSetArgDup.Clone(),
            Code3BHelper = (byte[])Trampoline.Code3BHelper.Clone(),
            AttachProbe = (byte[])Trampoline.AttachProbe.Clone(),
            CodeProbe = (byte[])Trampoline.CodeProbe.Clone(),
        };

    private static ResolvedFirmwarePlan FinalizePlan(
        ResolvedFirmwarePlan plan,
        List<PatchDef> ffPatches,
        List<PatchDef> mmfPatches,
        List<PatchDef> mpPatches)
    {
        bool isS90C = string.Equals(plan.MmfSha256, Trampoline.EXPECTED_MMF_FILE_SHA256, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(plan.FfSha256, Trampoline.EXPECTED_FF_FILE_SHA256, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(plan.MmpcmSha256, Trampoline.EXPECTED_MMPCM_FILE_SHA256, StringComparison.OrdinalIgnoreCase);
        bool isS95H = string.Equals(plan.MmfSha256, S95H_MMF_FILE_SHA256, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(plan.FfSha256, S95H_FF_FILE_SHA256, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(plan.MmpcmSha256, S95H_MMPCM_FILE_SHA256, StringComparison.OrdinalIgnoreCase);
        if (isS90C) { plan.FirmwareId = "s90c-tizen9"; plan.DiscoveryMode = "verified-baseline"; }
        else if (isS95H) { plan.FirmwareId = "s95h-tizen9"; plan.DiscoveryMode = "verified-baseline"; }
        else
        {
            string shortHash = plan.MmfSha256.Length >= 8 ? plan.MmfSha256.Substring(0, 8) : plan.MmfSha256;
            plan.FirmwareId = $"semantic-{shortHash}";
            plan.DiscoveryMode = "semantic-dynamic";
        }
        plan.CorePatches.AddRange(ffPatches);
        plan.CorePatches.AddRange(mmfPatches);
        plan.MmpcmPatches.AddRange(mpPatches);
        foreach (var p in plan.AllPatches)
        {
            if (p.Expected.Length == 0 || p.Expected.Length != p.Replacement.Length)
                return Fail($"patch-length-mismatch:{p.Label}:{p.Expected.Length}!={p.Replacement.Length}");
        }
        plan.Ok = true;
        return plan;
    }

    public static ResolvedFirmwarePlan DiscoverFromBuffers(
        string mmfPath, byte[] mmfBytes, string mmfSha,
        string ffPath, byte[] ffBytes, string ffSha,
        string mmpcmPath, byte[] mmpcmBytes, string mmpcmSha)
    {
        try
        {
            return DiscoverFromBuffersCore(mmfPath, mmfBytes, mmfSha, ffPath, ffBytes, ffSha, mmpcmPath, mmpcmBytes, mmpcmSha);
        }
        catch (Exception ex)
        {
            return Fail($"exception:{ex.GetType().Name}:{ex.Message}");
        }
    }

    private static ResolvedFirmwarePlan DiscoverFromBuffersCore(
        string mmfPath, byte[] mmfBytes, string mmfSha,
        string ffPath, byte[] ffBytes, string ffSha,
        string mmpcmPath, byte[] mmpcmBytes, string mmpcmSha)
    {
        var mmfElf = Elf32ArmImage.TryParse(mmfBytes, out string mmfErr);
        if (mmfElf == null) return Fail($"mmf-elf:{mmfErr}");
        var ffElf = Elf32ArmImage.TryParse(ffBytes, out string ffErr);
        if (ffElf == null) return Fail($"ff-elf:{ffErr}");
        var mmpcmElf = Elf32ArmImage.TryParse(mmpcmBytes, out string mpErr);
        if (mmpcmElf == null) return Fail($"mmpcm-elf:{mpErr}");

        var plan = CreateBasePlan(mmfPath, ffPath, mmpcmPath);
        plan.MmfSha256 = mmfSha; plan.FfSha256 = ffSha; plan.MmpcmSha256 = mmpcmSha;
        plan.MmfSegments = mmfElf.LoadSegments; plan.FfSegments = ffElf.LoadSegments; plan.MmpcmSegments = mmpcmElf.LoadSegments;

        var ffRes = DiscoverFfmpeg(ffElf, plan);
        if (!ffRes.Ok) return Fail(ffRes.Error);
        var mmfRes = DiscoverMmfPlayer(mmfElf, plan);
        if (!mmfRes.Ok) return Fail(mmfRes.Error);
        var mpRes = DiscoverMmpcmSink(mmpcmElf, plan);
        if (!mpRes.Ok) return Fail(mpRes.Error);

        return FinalizePlan(plan, ffRes.Patches, mmfRes.Patches, mpRes.Patches);
    }

    private static ResolvedFirmwarePlan Fail(string reason) => new()
    {
        Ok = false,
        Error = $"semantic-mismatch:{reason}"
    };

    // =========================================================================
    //  libgstffmpeg.so Discovery (3 mandatory sites: ff_truehd, ff_dts_1, ff_dts_2)
    // =========================================================================
    private static (bool Ok, string Error, List<PatchDef> Patches) DiscoverFfmpeg(Elf32ArmImage elf, ResolvedFirmwarePlan plan)
    {
        var patches = new List<PatchDef>(3);
        if (!elf.ContainsAscii("audio/x-true-hd") || !elf.ContainsAscii("audio/x-dts"))
            return (false, "ff-missing-codec-strings", patches);

        // Anchor: movw r1, #0x5030; movt r1, #1; cmp r2, r1  (AV_CODEC_ID_TRUEHD = 0x15030)
        byte[] truehdCmp = Compat.FromHexString("45F23001C0F201018A42");
        var hits = FindAllOccurrences(elf.Data, truehdCmp, (int)elf.TextStart, (int)elf.TextEnd, step: 2);
        if (hits.Count != 1)
            return (false, $"ff-truehd-anchor-count={hits.Count}", patches);

        uint truehdBranchOff = (uint)(hits[0] + truehdCmp.Length);
        if (!elf.TryFileOffsetToVAddr(truehdBranchOff, out uint truehdBranchVa))
            return (false, "ff-truehd-va", patches);

        if (!TryDecodeBccW(elf.Data, truehdBranchOff, truehdBranchVa, out uint thdCond, out uint dtsCheckVa) || thdCond != 1u)
            return (false, "ff-truehd-not-bnew", patches);

        if (!elf.TryVAddrToFileOffset(dtsCheckVa, out uint dtsCheckOff))
            return (false, "ff-dts-target-invalid", patches);

        // Verify AV_CODEC_ID_DTS = 0x15004 check at dtsCheckOff
        byte[] dts1Cmp = Compat.FromHexString("45F20401C0F201018A42");
        if (!SliceEquals(elf.Data, (int)dtsCheckOff, dts1Cmp))
            return (false, "ff-dts1-cmp-mismatch", patches);

        uint dts1BranchOff = dtsCheckOff + (uint)dts1Cmp.Length;
        if (!elf.TryFileOffsetToVAddr(dts1BranchOff, out uint dts1BranchVa))
            return (false, "ff-dts1-va", patches);
        if (!TryDecodeBcc16(elf.Data, dts1BranchOff, dts1BranchVa, out uint dts1Cond, out uint dts1TargetVa) || dts1Cond != 0u)
            return (false, "ff-dts1-not-beq", patches);

        // Verify AV_CODEC_ID_DTS_2 = 0x15007 check immediately after dts1 beq
        byte[] dts2Cmp = Compat.FromHexString("45F20701C0F201018A42");
        uint dts2CmpOff = dts1BranchOff + 2u;
        if (!SliceEquals(elf.Data, (int)dts2CmpOff, dts2Cmp))
            return (false, "ff-dts2-cmp-mismatch", patches);

        uint dts2BranchOff = dts2CmpOff + (uint)dts2Cmp.Length;
        if (!elf.TryFileOffsetToVAddr(dts2BranchOff, out uint dts2BranchVa))
            return (false, "ff-dts2-va", patches);
        if (!TryDecodeBcc16(elf.Data, dts2BranchOff, dts2BranchVa, out uint dts2Cond, out uint dts2TargetVa) || dts2Cond != 1u)
            return (false, "ff-dts2-not-bne", patches);
        if (dts1TargetVa != dts2BranchVa + 2u)
            return (false, "ff-dts1-target-mismatch", patches);

        patches.Add(new PatchDef(
            "ff_truehd",
            Trampoline.LIB_FF,
            truehdBranchOff,
            SliceCopy(elf.Data, (int)truehdBranchOff, 4),
            EncodeBW(truehdBranchVa, dtsCheckVa)));
        patches.Add(new PatchDef(
            "ff_dts_1",
            Trampoline.LIB_FF,
            dts1BranchOff,
            SliceCopy(elf.Data, (int)dts1BranchOff, 2),
            new byte[] { 0x00, 0xBF }));
        patches.Add(new PatchDef(
            "ff_dts_2",
            Trampoline.LIB_FF,
            dts2BranchOff,
            SliceCopy(elf.Data, (int)dts2BranchOff, 2),
            EncodeB16(dts2BranchVa, dts2TargetVa)));

        return (true, "", patches);
    }

    internal static bool DiscoverSpatialCaveInLibGst(ResolvedFirmwarePlan plan, string? gstPathOverride = null)
    {
        try
        {
            string? path = gstPathOverride;
            if (string.IsNullOrEmpty(path))
            {
                string? dir = Path.GetDirectoryName(plan.MmfPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    string cand = Path.Combine(dir, "libgstreamer-1.0.so.0");
                    if (File.Exists(cand)) path = cand;
                    else
                    {
                        var matches = Directory.GetFiles(dir, "libgstreamer-1.0.so.0.*");
                        if (matches.Length > 0) path = matches[0];
                    }
                }
                if (string.IsNullOrEmpty(path) && File.Exists(Trampoline.LIB_GST))
                    path = Trampoline.LIB_GST;
            }
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;

            byte[] gstBytes = File.ReadAllBytes(path);
            var gstElf = Elf32ArmImage.TryParse(gstBytes, out _);
            if (gstElf == null) return false;
            plan.GstSegments = gstElf.LoadSegments;
            if (TryFindSinglePageZeroCave(gstElf, Trampoline.SPATIAL_CAVE_LEN, Trampoline.OFF_GST_SPATIAL_CAVE, out uint spatialCaveOff, out _))
            {
                plan.HasSpatialCave = true;
                plan.SpatialCaveLibPath = path;
                plan.SpatialCaveOffset = spatialCaveOff;
                plan.SpatialCaveLength = Trampoline.SPATIAL_CAVE_LEN;
                return true;
            }
        }
        catch { }
        return false;
    }

    // =========================================================================
    //  libmmfplayer.so.0.0.0 Discovery (24 sites + Region Cave + .bss swCh cell)
    // =========================================================================
    private static (bool Ok, string Error, List<PatchDef> Patches) DiscoverMmfPlayer(Elf32ArmImage elf, ResolvedFirmwarePlan plan)
    {
        var corePatches = new List<PatchDef>(24);
        var hookPatches = new List<PatchDef>(8);

        // A. Resolve required PLT stubs dynamically via .rel.plt -> .plt ARM GOT decode
        if (!elf.PltByName.TryGetValue("strstr", out uint pltStrstr))
            return (false, "mmf-plt-strstr-missing", corePatches);
        if (!elf.PltByName.TryGetValue("strcmp", out uint pltStrcmp))
            return (false, "mmf-plt-strcmp-missing", corePatches);
        if (!elf.PltByName.TryGetValue("mm_player_get_position", out uint pltGetPos))
            return (false, "mmf-plt-get-position-missing", corePatches);

        // B. Allocate single-page r-xp zero-cave strictly inside one mapped 4 KiB page:
        //    - Tier 1: full 2,502 B cave (HDR_LEN = 1,312 B, e.g. S90C / S95H)
        //    - Tier 2: compact 2,374 B cave (COMPACT_HDR_LEN = 1,184 B, e.g. 2024 S85D T-PTMDAKUC-0090 w/ 2,412 B cave)
        int hdrLen = Trampoline.HDR_LEN;
        int hdrCreateTableOff = Trampoline.HDR_CREATE_TABLE_OFF;
        if (!TryFindSinglePageZeroCave(elf, Trampoline.REGION_LEN, Trampoline.OFF_3B_CODE, out uint regionStart, out uint regionVa))
        {
            hdrLen = Trampoline.COMPACT_HDR_LEN;
            hdrCreateTableOff = Trampoline.COMPACT_HDR_CREATE_TABLE_OFF;
            if (!TryFindSinglePageZeroCave(elf, Trampoline.COMPACT_REGION_LEN, 0u, out regionStart, out regionVa))
                return (false, "mmf-rxp-cave-not-found", corePatches);
        }

        plan.RegionStart = regionStart;
        plan.HdrOffset = regionStart + REL_HDR;
        plan.HdrLength = hdrLen;
        plan.HdrCreateTableOff = hdrCreateTableOff;
        plan.ProbeOffset = regionStart + (uint)(plan.AttachProbeOffsetInRegion + Trampoline.AttachProbe.Length);
        plan.RegionLength = plan.ProbeOffsetInRegion + Trampoline.CodeProbe.Length;

        // C. Locate .bss swCh 4-byte cell (4-byte aligned p_vaddr + p_memsz of PT_LOAD[rw-p])
        if (!TryFindSwChannelsCell(elf, out uint swChVa, out uint swChDiskOff, out byte[] swChStock))
            return (false, "mmf-bss-swch-cell-invalid", corePatches);

        plan.SwChannelsVaddr = swChVa;
        plan.SwChannelsDiskOffset = swChDiskOff;
        plan.SwChannelsStockBytes = swChStock;

        // D. Single-pass PC-relative string xref collection for all libmmfplayer string anchors
        string[] anchorNeedles =
        {
            "audio data : using ffdec : %s",
            "ffdec not support audio codec: %s",
            "TV product cannot support true hd",
            "x-true-hd",
            "audiocapsfilter2",
            "audio/x-raw, format = (string) S16LE, layout = (string) interleaved",
            "skipping [%s] by exculde keyword [%s]",
            "skipping [%s] by exclude keyword [%s]",
            "set audiosink sync true",
            "pulsesink"
        };
        var needleVAs = new Dictionary<string, HashSet<uint>>(StringComparer.Ordinal);
        var allTargetVAs = new HashSet<uint>();
        foreach (var n in anchorNeedles)
        {
            var vas = elf.FindStringVAs(n);
            needleVAs[n] = vas;
            foreach (var v in vas) allTargetVAs.Add(v);
        }
        var xrefsByVa = elf.CollectStringXrefs(allTargetVAs);

        List<StringXref> GetXrefs(string needle)
        {
            var list = new List<StringXref>();
            if (!needleVAs.TryGetValue(needle, out var vas)) return list;
            foreach (var va in vas)
            {
                if (xrefsByVa.TryGetValue(va, out var xs)) list.AddRange(xs);
            }
            list.Sort((a, b) => a.LdrAddr.CompareTo(b.LdrAddr));
            return list;
        }

        // --- 1. mmf_check_caps ---
        var ffdecOkXrefs = GetXrefs("audio data : using ffdec : %s");
        var ffdecBadXrefs = GetXrefs("ffdec not support audio codec: %s");
        if (ffdecOkXrefs.Count != 1 || ffdecBadXrefs.Count != 1)
            return (false, $"mmf-check-caps-xrefs={ffdecOkXrefs.Count}/{ffdecBadXrefs.Count}", corePatches);

        if (!TryFindCheckCapsBlockStart(elf, ffdecOkXrefs[0].LdrAddr, out uint acceptStartVa) ||
            !TryFindCheckCapsBlockStart(elf, ffdecBadXrefs[0].LdrAddr, out uint rejectStartVa))
            return (false, "mmf-check-caps-block-start", corePatches);

        if (!elf.TryVAddrToFileOffset(rejectStartVa, out uint rejectStartOff))
            return (false, "mmf-check-caps-off", corePatches);
        corePatches.Add(new PatchDef(
            "mmf_check_caps",
            Trampoline.LIB_MMF,
            rejectStartOff,
            SliceCopy(elf.Data, (int)rejectStartOff, 2),
            EncodeB16(rejectStartVa, acceptStartVa)));

        // --- 2. mmf_truehd_pad ---
        var thdErrXrefs = GetXrefs("TV product cannot support true hd");
        var xThdXrefs = GetXrefs("x-true-hd");
        if (thdErrXrefs.Count != 1)
            return (false, $"mmf-truehd-err-xrefs={thdErrXrefs.Count}", corePatches);

        uint thdErrVa = thdErrXrefs[0].LdrAddr;
        var matchedThdPad = new List<uint>();
        foreach (var xr in xThdXrefs)
        {
            if (xr.LdrAddr >= thdErrVa || thdErrVa - xr.LdrAddr > 0x200u) continue;
            if (!elf.TryVAddrToFileOffset(xr.AddAddr, out uint addOff)) continue;
            // Expect: add r1, pc; blx ...; cmp r0, #0 (0028); bne <errBlock>
            for (uint d = 2; d <= 16; d += 2)
            {
                uint cmpOff = addOff + d;
                if (cmpOff + 4 > elf.Data.Length) break;
                if (BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)cmpOff, 2)) == 0x2800)
                {
                    uint bneOff = cmpOff + 2;
                    if (elf.TryFileOffsetToVAddr(bneOff, out uint bneVa) &&
                        TryDecodeBcc16(elf.Data, bneOff, bneVa, out uint c, out uint targetVa) &&
                        c == 1u && targetVa <= thdErrVa && thdErrVa - targetVa <= 0x40u)
                    {
                        matchedThdPad.Add(bneOff);
                        break;
                    }
                }
            }
        }
        if (matchedThdPad.Count != 1)
            return (false, $"mmf-truehd-pad-count={matchedThdPad.Count}", corePatches);

        corePatches.Add(new PatchDef(
            "mmf_truehd_pad",
            Trampoline.LIB_MMF,
            matchedThdPad[0],
            SliceCopy(elf.Data, (int)matchedThdPad[0], 2),
            new byte[] { 0x00, 0xBF }));

        // --- 3. SW audio setup function (mmf_no_2ch_1, mmf_no_2ch_2, mmf_s24le, mmf_resamp_univ, mmf_ret_channels, audiobinCreateFn) ---
        var acf2Xrefs = GetXrefs("audiocapsfilter2");
        if (acf2Xrefs.Count != 1)
            return (false, $"mmf-audiocapsfilter2-xrefs={acf2Xrefs.Count}", corePatches);

        if (!TryFindFunctionBounds(elf, acf2Xrefs[0].LdrAddr, out uint swSetupStartVa, out uint swSetupEndVa, maxBack: 0x300, maxFwd: 0x500))
            return (false, "mmf-sw-setup-bounds", corePatches);

        if (!elf.TryVAddrToFileOffset(swSetupStartVa, out uint swSetupStartOff) ||
            !elf.TryVAddrToFileOffset(swSetupEndVa, out uint swSetupEndOff))
            return (false, "mmf-sw-setup-offs", corePatches);

        // Verify all BL targets inside sw_audio_setup point to the unique audiobin element-create helper
        var swBlTargets = new HashSet<uint>();
        for (uint off = swSetupStartOff; off + 4 <= swSetupEndOff; off += 2)
        {
            if (elf.TryFileOffsetToVAddr(off, out uint va) && TryDecodeBL(elf.Data, off, va, out uint tgt))
                swBlTargets.Add(tgt);
        }
        if (swBlTargets.Count != 1)
            return (false, $"mmf-audiobin-helper-bl-count={swBlTargets.Count}", corePatches);
        uint audiobinCreateHelperVa = swBlTargets.First();

        // mmf_no_2ch_1: bics r3, r3, #2 (33f00203); bne +4 (02d1); ldr r3, [sp, #chOff]; cmp r3, #2 (022b); bgt
        byte[] bicsPat = Compat.FromHexString("33F0020302D1");
        var bicsHits = FindAllOccurrences(elf.Data, bicsPat, (int)swSetupStartOff, (int)swSetupEndOff, step: 2);
        if (bicsHits.Count != 1)
            return (false, $"mmf-no-2ch-1-count={bicsHits.Count}", corePatches);

        uint ldrChOff = (uint)(bicsHits[0] + bicsPat.Length);
        ushort ldrChHw = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)ldrChOff, 2));
        ushort cmp2Hw = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)ldrChOff + 2, 2));
        if ((ldrChHw & 0xFF00) != 0x9B00 || cmp2Hw != 0x2B02)
            return (false, "mmf-no-2ch-1-ldr-cmp-mismatch", corePatches);

        uint chOffFromCmp = (uint)(ldrChHw & 0xFF) * 4u;
        uint no2ch1Off = ldrChOff + 4u;
        if (!elf.TryFileOffsetToVAddr(no2ch1Off, out uint no2ch1Va) ||
            !TryDecodeBcc16(elf.Data, no2ch1Off, no2ch1Va, out uint bgtCond, out _) || bgtCond != 12u)
            return (false, "mmf-no-2ch-1-not-bgt", corePatches);

        // Triple-witness verification for dynamic [sp, #chOff] stack offset (FAIL-CLOSED!)
        // Witness 1: chOffFromCmp (ldr r3, [sp, #chOff] before cmp r3, #2)
        // Witness 2: movs r7, #0 (0027); str r7, [sp, #chOff] (97xx) in prologue
        // Witness 3: add.w fp, sp, #chOff (0df1 <imm8> 0b) in prologue
        ushort expStrR7 = (ushort)(0x9700u | (chOffFromCmp >> 2));
        bool foundStrWitness = false;
        bool foundAddFpWitness = false;
        for (uint off = swSetupStartOff; off + 4 <= no2ch1Off; off += 2)
        {
            ushort h0 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off, 2));
            ushort h1 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off + 2, 2));
            if (h0 == 0x2700 && h1 == expStrR7) foundStrWitness = true;
            // add.w fp, sp, #imm8 -> hw1 = 0xf10d (LE: 0d f1), hw2 = 0x0b00 | imm8 (LE: imm8 0b)
            if (h0 == 0xF10D && (h1 & 0xFF00) == 0x0B00 && (uint)(h1 & 0xFF) == chOffFromCmp)
                foundAddFpWitness = true;
        }
        if (!foundStrWitness || !foundAddFpWitness || chOffFromCmp > 1020u || (chOffFromCmp & 3u) != 0)
            return (false, $"mmf-stack-ch-offset-unverified(cmp=0x{chOffFromCmp:x},str={foundStrWitness},fp={foundAddFpWitness})", corePatches);
        plan.SwChannelsStackOffset = chOffFromCmp;

        // mmf_no_2ch_2: immediately after mmf_no_2ch_1, movw r3, #0x6a7c; ldrb r3, [r4, r3]; cmp r3, #0; bne.w <s16CapsBlockVa>
        byte[] no2ch2Prefix = Compat.FromHexString("46F67C23E35C002B");
        var no2ch2Hits = FindAllOccurrences(elf.Data, no2ch2Prefix, (int)no2ch1Off, (int)Math.Min(no2ch1Off + 24u, swSetupEndOff), step: 2);
        if (no2ch2Hits.Count != 1)
            return (false, $"mmf-no-2ch-2-count={no2ch2Hits.Count}", corePatches);

        uint no2ch2Off = (uint)(no2ch2Hits[0] + no2ch2Prefix.Length);
        if (!elf.TryFileOffsetToVAddr(no2ch2Off, out uint no2ch2Va) ||
            !TryDecodeBccW(elf.Data, no2ch2Off, no2ch2Va, out uint bne2Cond, out uint s16CapsBlockVa) || bne2Cond != 1u)
            return (false, "mmf-no-2ch-2-not-bnew", corePatches);

        // mmf_s24le: disambiguate the 2 identical S16LE strings by matching the exact xref inside [s16CapsBlockVa .. s16CapsBlockVa + 0x40]
        var s16Xrefs = GetXrefs("audio/x-raw, format = (string) S16LE, layout = (string) interleaved")
            .Where(x => x.LdrAddr >= s16CapsBlockVa && x.LdrAddr < s16CapsBlockVa + 0x40u)
            .ToList();
        if (s16Xrefs.Count != 1)
            return (false, $"mmf-s24le-xref-count={s16Xrefs.Count}", corePatches);

        uint s16StrVa = s16Xrefs[0].TargetVa;
        int idx16 = "audio/x-raw, format = (string) S16LE, layout = (string) interleaved".IndexOf("16", StringComparison.Ordinal);
        uint s24PatchVa = s16StrVa + (uint)idx16;
        if (!elf.TryVAddrToFileOffset(s24PatchVa, out uint s24PatchOff) ||
            elf.Data[s24PatchOff] != (byte)'1' || elf.Data[s24PatchOff + 1] != (byte)'6')
            return (false, "mmf-s24le-stock-bytes", corePatches);

        // mmf_resamp_univ: mov.w r2, #0x7700; movt r2, #1 (96000 Hz) -> b <48k check>; nop
        byte[] rate96kPat = Compat.FromHexString("4FF4EE42C0F20102");
        var rate96Hits = FindAllOccurrences(elf.Data, rate96kPat, (int)swSetupStartOff, (int)swSetupEndOff, step: 2);
        if (rate96Hits.Count != 1)
            return (false, $"mmf-resamp-univ-count={rate96Hits.Count}", corePatches);

        uint resampOff = (uint)rate96Hits[0];
        if (!elf.TryFileOffsetToVAddr(resampOff, out uint resampVa))
            return (false, "mmf-resamp-va", corePatches);

        byte[] rate48kPat = Compat.FromHexString("4BF68032"); // movw r2, #0xbb80 (48000 Hz)
        var rate48Hits = FindAllOccurrences(elf.Data, rate48kPat, (int)resampOff + 8, (int)Math.Min(resampOff + 64u, swSetupEndOff), step: 2);
        if (rate48Hits.Count != 1)
            return (false, $"mmf-resamp-48k-target-count={rate48Hits.Count}", corePatches);

        uint target48Off = (uint)rate48Hits[0];
        // Include preceding 16-bit ldr r7, [pc, #imm] (0x4fxx) when present
        if (target48Off >= 2u && (BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)target48Off - 2, 2)) & 0xFF00) == 0x4F00)
            target48Off -= 2u;
        if (!elf.TryFileOffsetToVAddr(target48Off, out uint target48Va))
            return (false, "mmf-resamp-48k-va", corePatches);

        byte[] resampRepl = new byte[4];
        byte[] bTo48k = EncodeB16(resampVa, target48Va);
        resampRepl[0] = bTo48k[0]; resampRepl[1] = bTo48k[1];
        resampRepl[2] = 0x00; resampRepl[3] = 0xBF;

        // mmf_ret_channels: movs r0, #0 (0020); add sp, #imm (b000..b07f); pop.w {r4-r11, pc} (bde8f08f)
        var retHits = new List<uint>();
        for (uint off = swSetupStartOff; off + 8 <= swSetupEndOff; off += 2)
        {
            ushort h0 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off, 2));
            ushort h1 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off + 2, 2));
            uint w2 = BinaryPrimitives.ReadUInt32LittleEndian(elf.Data.AsSpan((int)off + 4, 4));
            if (h0 == 0x2000 && (h1 & 0xFF80) == 0xB000 && w2 == 0x8FF0E8BDu)
                retHits.Add(off);
        }
        if (retHits.Count != 1)
            return (false, $"mmf-ret-channels-count={retHits.Count}", corePatches);
        uint retChOff = retHits[0];

        corePatches.Add(new PatchDef("mmf_no_2ch_1", Trampoline.LIB_MMF, no2ch1Off, SliceCopy(elf.Data, (int)no2ch1Off, 2), new byte[] { 0x00, 0xBF }));
        corePatches.Add(new PatchDef("mmf_no_2ch_2", Trampoline.LIB_MMF, no2ch2Off, SliceCopy(elf.Data, (int)no2ch2Off, 4), EncodeBW(no2ch2Va, s16CapsBlockVa)));
        corePatches.Add(new PatchDef("mmf_s24le", Trampoline.LIB_MMF, s24PatchOff, new byte[] { 0x31, 0x36 }, new byte[] { 0x32, 0x34 }));
        corePatches.Add(new PatchDef("mmf_resamp_univ", Trampoline.LIB_MMF, resampOff, SliceCopy(elf.Data, (int)resampOff, 4), resampRepl));
        corePatches.Add(new PatchDef("mmf_ret_channels", Trampoline.LIB_MMF, retChOff, new byte[] { 0x00, 0x20 }, EncodeLdrSp16(0u, chOffFromCmp)));

        // --- 4. __mmplayer_gst_make_audio_playback_sink group: mmf_hook_3b, mmf_sec_ctl_10_iso, mmf_hook_3a, mmf_sync_audio ---
        var pulsesinkVas = needleVAs["pulsesink"];
        var hook3bCandidates = new List<uint>();
        for (uint off = elf.TextStart; off + 20 <= elf.TextEnd; off += 2)
        {
            if (!elf.TryFileOffsetToVAddr(off, out uint va)) continue;
            if (!TryDecodeBL(elf.Data, off, va, out uint tgt) || tgt != swSetupStartVa) continue;
            // Must be preceded by mov r0, r4 (2046) within 4 B and immediately followed by b.w + ldr.w r8, [pc, #imm]; add r8, pc ("pulsesink")
            if (off < 4u) continue;
            bool hasMovR0R4 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off - 2, 2)) == 0x4620 ||
                              BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off - 4, 2)) == 0x4620;
            if (!hasMovR0R4) continue;
            if (!TryDecodeBW(elf.Data, off + 4u, va + 4u, out _)) continue;
            uint ldrOff = off + 8u;
            if (TryDecodePcRelStringAt(elf, ldrOff, out uint strVa, out _) && pulsesinkVas.Contains(strVa))
                hook3bCandidates.Add(off);
        }
        if (hook3bCandidates.Count != 1)
            return (false, $"mmf-hook-3b-count={hook3bCandidates.Count}", corePatches);

        uint hook3bOff = hook3bCandidates[0];
        if (!elf.TryFileOffsetToVAddr(hook3bOff, out uint hook3bVa))
            return (false, "mmf-hook-3b-va", corePatches);

        uint audioSinkSearchStart = hook3bOff > 0x1000u ? Math.Max(elf.TextStart, hook3bOff - 0x1000u) : elf.TextStart;

        // mmf_sec_ctl_10_iso: add.w r8, r4, #0x1880 (04f5c458); movw r1, #0x6188 (46f28811) followed by ldr.w r2,[pc]; ldr.w r3,[pc]; movs r0, #7 (0720)
        byte[] secCtlPrefix = Compat.FromHexString("04F5C45846F28811");
        var secCtlHits = FindAllOccurrences(elf.Data, secCtlPrefix, (int)audioSinkSearchStart, (int)hook3bOff, step: 2);
        if (secCtlHits.Count != 1)
            return (false, $"mmf-sec-ctl-count={secCtlHits.Count}", corePatches);

        uint secCtlOff = (uint)(secCtlHits[0] + secCtlPrefix.Length);
        if (!elf.TryFileOffsetToVAddr(secCtlOff, out uint secCtlVa))
            return (false, "mmf-sec-ctl-va", corePatches);
        if (BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)secCtlOff + 8, 2)) != 0x2007) // movs r0, #7
            return (false, "mmf-sec-ctl-movs7-mismatch", corePatches);

        // Locate post-log continuation: ldr r3, [sp, #0x24]; movs r2, #0xc; mov r1, r5; mov r0, r4 (099b 0c22 2946 2046)
        byte[] secCtlContPat = Compat.FromHexString("099B0C2229462046");
        var secCtlContHits = FindAllOccurrences(elf.Data, secCtlContPat, (int)secCtlOff + 10, (int)Math.Min(secCtlOff + 0x60u, hook3bOff), step: 2);
        if (secCtlContHits.Count != 1)
            return (false, $"mmf-sec-ctl-cont-count={secCtlContHits.Count}", corePatches);
        if (!elf.TryFileOffsetToVAddr((uint)secCtlContHits[0], out uint secCtlContVa))
            return (false, "mmf-sec-ctl-cont-va", corePatches);

        byte[] secCtlRepl = new byte[10];
        Array.Copy(SecCtlReplacementPrefix, 0, secCtlRepl, 0, 8);
        byte[] secCtlB16 = EncodeB16(secCtlVa + 8u, secCtlContVa);
        secCtlRepl[8] = secCtlB16[0];
        secCtlRepl[9] = secCtlB16[1];

        // mmf_hook_3a: ldr.w sb, [r0, #0x14]; ldr r1, [sp, #0x28]; mov r0, sb; blx strcmp@plt; str r0, [sp, #0x24]; cmp r0, #0; beq.w <eqTarget>
        byte[] hook3aHead = Compat.FromHexString("D0F814900A994846");
        var hook3aCandidates = new List<(uint Off, uint Va, uint EqTargetVa, uint AfterTargetVa)>();
        foreach (int h in FindAllOccurrences(elf.Data, hook3aHead, (int)secCtlOff, (int)hook3bOff, step: 2))
        {
            uint blxOff = (uint)(h + hook3aHead.Length);
            if (!elf.TryFileOffsetToVAddr(blxOff, out uint blxVa)) continue;
            if (!TryDecodeBLX(elf.Data, blxOff, blxVa, out uint blxTgt) || blxTgt != pltStrcmp) continue;
            if (BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)blxOff + 4, 2)) != 0x9009) continue; // str r0, [sp, #0x24]
            if (BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)blxOff + 6, 2)) != 0x2800) continue; // cmp r0, #0
            uint beqOff = blxOff + 8u;
            uint beqVa = blxVa + 8u;
            if (!TryDecodeBccW(elf.Data, beqOff, beqVa, out uint cond, out uint eqTargetVa) || cond != 0u) continue;
            if (!elf.TryVAddrToFileOffset(eqTargetVa, out uint eqTargetOff)) continue;
            // Inside eqTarget block, locate movw fp, #0x616c (46f26c1b); ldr.w r3, [r4, fp] (54f80b30)
            byte[] afterPat = Compat.FromHexString("46F26C1B54F80B30");
            var afterHits = FindAllOccurrences(elf.Data, afterPat, (int)eqTargetOff, (int)Math.Min(eqTargetOff + 0x100u, elf.TextEnd), step: 2);
            if (afterHits.Count != 1) continue;
            if (!elf.TryFileOffsetToVAddr((uint)afterHits[0], out uint afterTargetVa)) continue;
            hook3aCandidates.Add((beqOff, beqVa, eqTargetVa, afterTargetVa));
        }
        if (hook3aCandidates.Count != 1)
            return (false, $"mmf-hook-3a-count={hook3aCandidates.Count}", corePatches);
        var hook3a = hook3aCandidates[0];

        // mmf_sync_audio: near "set audiosink sync true" xref, cbnz r6, <target>; add.w r1, r4, #0x1880; mov r0, sb; ... blx strcmp@plt
        var syncXrefs = GetXrefs("set audiosink sync true")
            .Where(x => x.LdrAddr >= hook3a.Va && x.LdrAddr < hook3bVa)
            .ToList();
        if (syncXrefs.Count != 1)
            return (false, $"mmf-sync-audio-xref-count={syncXrefs.Count}", corePatches);
        if (!elf.TryVAddrToFileOffset(syncXrefs[0].LdrAddr, out uint syncXrefOff))
            return (false, "mmf-sync-audio-xref-off", corePatches);

        byte[] syncAfterPat = Compat.FromHexString("04F5C4514846"); // add.w r1, r4, #0x1880; mov r0, sb
        uint syncSearchStart = syncXrefOff > 0x60u ? Math.Max(hook3a.Off, syncXrefOff - 0x60u) : hook3a.Off;
        var syncHits = FindAllOccurrences(elf.Data, syncAfterPat, (int)syncSearchStart, (int)syncXrefOff, step: 2);
        if (syncHits.Count != 1 || syncHits[0] < 2)
            return (false, $"mmf-sync-audio-pattern-count={syncHits.Count}", corePatches);

        uint syncOff = (uint)(syncHits[0] - 2);
        if (!elf.TryFileOffsetToVAddr(syncOff, out uint syncVa) ||
            !TryDecodeCbzCbnz(elf.Data, syncOff, syncVa, out uint syncRt, out bool syncIsCbnz, out uint syncTargetVa) ||
            syncRt != 6u || !syncIsCbnz)
            return (false, "mmf-sync-audio-not-cbnz-r6", corePatches);

        corePatches.Add(new PatchDef("mmf_sec_ctl_10_iso", Trampoline.LIB_MMF, secCtlOff, SliceCopy(elf.Data, (int)secCtlOff, 10), secCtlRepl));

        // --- 5. mmf_render_tm_1 & mmf_render_tm_2 (from exported mm_player_get_audio_render_time) ---
        if (!elf.ExportedFuncs.TryGetValue("mm_player_get_audio_render_time", out uint renderFnVa) ||
            !elf.TryVAddrToFileOffset(renderFnVa, out uint renderFnOff))
            return (false, "mmf-render-tm-sym-missing", corePatches);

        var renderMatches = new List<(uint CbzOff, uint CbzVa, uint PosOff, uint PosVa)>();
        uint renderEndOff = Math.Min(renderFnOff + 0x100u, elf.TextEnd);
        for (uint off = renderFnOff; off + 6 <= renderEndOff; off += 2)
        {
            if (!elf.TryFileOffsetToVAddr(off, out uint va)) continue;
            if (!TryDecodeBLX(elf.Data, off, va, out uint tgt) || tgt != pltStrcmp) continue;
            uint cbzOff = off + 4u;
            uint cbzVa = va + 4u;
            if (!TryDecodeCbzCbnz(elf.Data, cbzOff, cbzVa, out uint rt, out bool isCbnz, out uint posVa) || rt != 0u || isCbnz)
                continue;
            if (!elf.TryVAddrToFileOffset(posVa, out uint posOff)) continue;
            if (BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)posOff, 2)) != 0x4601) continue; // mov r1, r0
            bool callsGetPos = false;
            for (uint d = 2; d <= 16 && posOff + d + 4 <= elf.TextEnd; d += 2)
            {
                if (elf.TryFileOffsetToVAddr(posOff + d, out uint pVa) &&
                    TryDecodeBLX(elf.Data, posOff + d, pVa, out uint pTgt) && pTgt == pltGetPos)
                {
                    callsGetPos = true;
                    break;
                }
            }
            if (callsGetPos) renderMatches.Add((cbzOff, cbzVa, posOff, posVa));
        }
        if (renderMatches.Count != 1)
            return (false, $"mmf-render-tm-count={renderMatches.Count}", corePatches);

        var rm = renderMatches[0];
        corePatches.Add(new PatchDef("mmf_render_tm_1", Trampoline.LIB_MMF, rm.CbzOff, SliceCopy(elf.Data, (int)rm.CbzOff, 2), EncodeB16(rm.CbzVa, rm.PosVa)));
        corePatches.Add(new PatchDef("mmf_render_tm_2", Trampoline.LIB_MMF, rm.PosOff, new byte[] { 0x01, 0x46 }, new byte[] { 0x00, 0x21 }));
        corePatches.Add(new PatchDef("mmf_sync_audio", Trampoline.LIB_MMF, syncOff, SliceCopy(elf.Data, (int)syncOff, 2), EncodeB16(syncVa, syncTargetVa)));

        // --- 6. mmf_setvol_devvol (optional degradable) ---
        bool hasSetVol = TryDiscoverSetVolDevvol(elf, out PatchDef? setVolPatch);
        if (hasSetVol && setVolPatch != null)
            corePatches.Add(setVolPatch);
        else
            plan.DegradedOptional.Add("mmf_setvol_devvol");

        // --- 7. mmf_autoplug_truehd_noini (mandatory) ---
        var exclXrefs = GetXrefs("skipping [%s] by exculde keyword [%s]");
        if (exclXrefs.Count == 0) exclXrefs = GetXrefs("skipping [%s] by exclude keyword [%s]");
        if (exclXrefs.Count == 0)
            return (false, "mmf-autoplug-xref-count=0", corePatches);

        byte[] autoplugHead = Compat.FromHexString("42F6D453E718E35623B9"); // movw r3, #0x2dd4; adds r7, r4, r3; ldrsb r3, [r4, r3]; cbnz r3
        var apHitsSet = new HashSet<uint>();
        foreach (var ex in exclXrefs)
        {
            if (!elf.TryVAddrToFileOffset(ex.LdrAddr, out uint exclXrefOff)) continue;
            uint apSearchStart = exclXrefOff > 0x100u ? Math.Max(elf.TextStart, exclXrefOff - 0x100u) : elf.TextStart;
            foreach (int h in FindAllOccurrences(elf.Data, autoplugHead, (int)apSearchStart, (int)exclXrefOff, step: 2))
                apHitsSet.Add((uint)h);
        }
        if (apHitsSet.Count != 1)
            return (false, $"mmf-autoplug-head-count={apHitsSet.Count}", corePatches);

        uint apOff = apHitsSet.First();
        if (!elf.TryFileOffsetToVAddr(apOff, out uint apVa))
            return (false, "mmf-autoplug-va", corePatches);
        if (!TryDecodeB16(elf.Data, apOff + 10u, apVa + 10u, out uint apAllowVa))
            return (false, "mmf-autoplug-allow-b16", corePatches);
        if (!TryDecodeBLX(elf.Data, apOff + 0x18u, apVa + 0x18u, out uint apStrstrTgt) || apStrstrTgt != pltStrstr)
            return (false, "mmf-autoplug-strstr-blx", corePatches);
        uint apSkipOff = apOff + 84u;
        if (!elf.TryFileOffsetToVAddr(apSkipOff, out uint apSkipVa) ||
            !TryDecodeCbzCbnz(elf.Data, apSkipOff, apSkipVa, out uint cbzR6, out bool isCbnzR6, out _) ||
            cbzR6 != 6u || isCbnzR6)
            return (false, "mmf-autoplug-end-cbz-r6", corePatches);

        uint codeAutoplugVa = regionVa + REL_AUTOPLUG_AC3_CODE;
        uint hdrVa = regionVa + REL_HDR;
        byte[] apRepl = (byte[])AutoplugReplacementTemplate.Clone();
        Array.Copy(EncodeBLX(apVa + 0x2Cu, pltStrstr), 0, apRepl, 0x2C, 4);
        Array.Copy(EncodeBW(apVa + 0x38u, codeAutoplugVa), 0, apRepl, 0x38, 4);
        // Dynamically relocate +0x3E (b apSkipVa) and +0x40 (b apAllowVa) so shifted allow-OMX blocks never mis-branch
        Array.Copy(EncodeB16(apVa + 0x3Eu, apSkipVa), 0, apRepl, 0x3E, 2);
        Array.Copy(EncodeB16(apVa + 0x40u, apAllowVa), 0, apRepl, 0x40, 2);
        // Align PC-relative literal pool (+0x00 ldr r7,[pc,#0x40|#0x44]) & string (+0x2A adr r1,#0x1c) for both 4-byte & 2-byte aligned apVa
        int litOff = (apVa & 3u) == 0u ? 0x44 : 0x46;
        int strOff = litOff + 4;
        if (litOff != 0x44)
        {
            apRepl[0] = 0x11; // ldr r7, [pc, #0x44]
            Array.Clear(apRepl, 0x44, 16);
            Encoding.ASCII.GetBytes("true-hd").CopyTo(apRepl, strOff);
        }
        int hdrDelta = unchecked((int)hdrVa - (int)(apVa + 0x02u + 4u));
        BinaryPrimitives.WriteInt32LittleEndian(apRepl.AsSpan(litOff, 4), hdrDelta);
        corePatches.Add(new PatchDef("mmf_autoplug_truehd_noini", Trampoline.LIB_MMF, apOff, SliceCopy(elf.Data, (int)apOff, 84), apRepl));

        // --- 8. mmf_q2_5m_1..4 & mmf_q2_cap_2..3 (optional degradable) ---
        DiscoverQueue2Patches(elf, corePatches, plan.DegradedOptional);

        // --- 9. Relocate Trampoline code blobs (Code3B, CodeAutoplugAc3, Code3A, CodeWaitMmpcm, Code3BHelper, CodeProbe) ---
        uint code3bVa = regionVa + REL_3B_CODE;
        uint codeSetArgDupVa = regionVa + REL_SETARGDUP_CODE;
        uint code3bHelperVa = regionVa + (uint)plan.Helper3BOffsetInRegion;
        uint attachProbeVa = regionVa + (uint)plan.AttachProbeOffsetInRegion;
        uint codeProbeVa = regionVa + (uint)plan.ProbeOffsetInRegion;

        byte[] code3b = (byte[])Trampoline.Code3B.Clone();
        Array.Copy(EncodeBL(code3bVa + 0x26u, swSetupStartVa), 0, code3b, 0x26, 4);
        Array.Copy(EncodeThumb2AddWImm12(9u, 7u, (uint)plan.HdrCreateTableOff), 0, code3b, 0x56, 4); // addw sb, r7, #createTableOff
        Array.Copy(EncodeBL(code3bVa + 0x68u, audiobinCreateHelperVa), 0, code3b, 0x68, 4);
        Array.Copy(EncodeBL(code3bVa + 0x9Cu, code3bHelperVa), 0, code3b, 0x9C, 4);
        plan.Code3B = code3b;

        byte[] code3bHelper = (byte[])Trampoline.Code3BHelper.Clone();
        Array.Copy(EncodeBL(code3bHelperVa + 0xB0u, codeSetArgDupVa), 0, code3bHelper, 0xB0, 4);
        Array.Copy(EncodeBL(code3bHelperVa + 0xC0u, codeSetArgDupVa), 0, code3bHelper, 0xC0, 4);
        Array.Copy(EncodeBL(code3bHelperVa + 0xD4u, codeSetArgDupVa), 0, code3bHelper, 0xD4, 4);
        Array.Copy(EncodeBL(code3bHelperVa + 0xF2u, codeSetArgDupVa), 0, code3bHelper, 0xF2, 4);
        Array.Copy(EncodeBL(code3bHelperVa + 0x102u, attachProbeVa), 0, code3bHelper, 0x102, 4);
        plan.Code3BHelper = code3bHelper;

        byte[] codeProbe = (byte[])Trampoline.CodeProbe.Clone();
        Array.Copy(EncodeBL(codeProbeVa + 0xE8u, codeSetArgDupVa), 0, codeProbe, 0xE8, 4);
        Array.Copy(EncodeBL(codeProbeVa + 0xFEu, codeSetArgDupVa), 0, codeProbe, 0xFE, 4);
        Array.Copy(EncodeBL(codeProbeVa + 0x10Eu, codeSetArgDupVa), 0, codeProbe, 0x10E, 4);
        Array.Copy(EncodeBL(codeProbeVa + 0x12Au, codeSetArgDupVa), 0, codeProbe, 0x12A, 4);
        plan.CodeProbe = codeProbe;

        byte[] codeAutoplug = (byte[])Trampoline.CodeAutoplugAc3.Clone();
        Array.Copy(EncodeBLX(codeAutoplugVa + 0x0Au, pltStrstr), 0, codeAutoplug, 0x0A, 4);
        Array.Copy(EncodeBLX(codeAutoplugVa + 0x1Eu, pltStrstr), 0, codeAutoplug, 0x1E, 4);
        Array.Copy(EncodeBW(codeAutoplugVa + 0x2Cu, apSkipVa), 0, codeAutoplug, 0x2C, 4);
        Array.Copy(EncodeBW(codeAutoplugVa + 0x30u, apAllowVa), 0, codeAutoplug, 0x30, 4);
        plan.CodeAutoplugAc3 = codeAutoplug;

        uint code3aVa = regionVa + REL_3A_CODE;
        byte[] code3a = (byte[])Trampoline.Code3A.Clone();
        Array.Copy(EncodeBccW(code3aVa + 0x00u, hook3a.EqTargetVa, cond: 0u), 0, code3a, 0x00, 4);
        Array.Copy(EncodeBccW(code3aVa + 0x0Eu, hook3a.Va + 4u, cond: 1u), 0, code3a, 0x0E, 4);
        plan.Code3A = code3a;

        uint codeWaitVa = regionVa + REL_WAIT_MMPCM_CODE;
        byte[] codeWait = (byte[])Trampoline.CodeWaitMmpcm.Clone();
        Array.Copy(EncodeBW(codeWaitVa + 0x22u, hook3a.AfterTargetVa), 0, codeWait, 0x22, 4);
        plan.CodeWaitMmpcm = codeWait;

        // --- 10. Trampoline hook patches (mandatory 3b + 3a; optional ini + paired track_info_cap/track_cap) ---
        hookPatches.Add(new PatchDef("mmf_hook_3b", Trampoline.LIB_MMF, hook3bOff, SliceCopy(elf.Data, (int)hook3bOff, 4), EncodeBL(hook3bVa, code3bVa)));
        hookPatches.Add(new PatchDef("mmf_hook_3a", Trampoline.LIB_MMF, hook3a.Off, SliceCopy(elf.Data, (int)hook3a.Off, 4), EncodeBW(hook3a.Va, code3aVa)));

        if (TryDiscoverHookIni(elf, regionVa + REL_INI_CODE, out PatchDef? iniPatch) && iniPatch != null)
            hookPatches.Add(iniPatch);
        else
            plan.DegradedOptional.Add("mmf_hook_ini");

        if (TryDiscoverTrackCapPair(elf, regionVa + REL_TRACKINFOCAP_CODE, regionVa + REL_TRACKCAP_CODE, out PatchDef? infoCapPatch, out PatchDef? countCapPatch) &&
            infoCapPatch != null && countCapPatch != null)
        {
            // Strict ordering invariant: mmf_hook_track_info_cap MUST precede mmf_hook_track_cap!
            hookPatches.Add(infoCapPatch);
            hookPatches.Add(countCapPatch);
        }
        else
        {
            plan.DegradedOptional.Add("mmf_hook_track_cap_pair");
        }

        corePatches.AddRange(hookPatches);
        return (true, "", corePatches);
    }

    private static bool TryDiscoverSetVolDevvol(Elf32ArmImage elf, out PatchDef? patch)
    {
        patch = null;
        if (!elf.ExportedFuncs.TryGetValue("_mmplayer_set_volume", out uint fnVa) ||
            !elf.TryVAddrToFileOffset(fnVa, out uint fnOff))
            return false;

        byte[] vldrPat = Compat.FromHexString("D4EDB77A"); // vldr s15, [r4, #0x2dc]
        byte[] vmulPat = Compat.FromHexString("67EE877A"); // vmul.f32 s15, s15, s14
        uint endOff = Math.Min(fnOff + 0x400u, elf.TextEnd);
        var rawHits = FindAllOccurrences(elf.Data, vldrPat, (int)fnOff, (int)endOff, step: 2);
        var hits = new List<int>();
        foreach (int h in rawHits)
        {
            if (FindAllOccurrences(elf.Data, vmulPat, h, (int)Math.Min((uint)h + 0x30u, endOff), step: 2).Count == 1)
                hits.Add(h);
        }
        if (hits.Count != 2) return false;

        uint firstOff = (uint)hits[0];
        uint secondOff = (uint)hits[1];
        if (!elf.TryFileOffsetToVAddr(firstOff, out uint firstVa) ||
            !elf.TryFileOffsetToVAddr(secondOff, out uint secondVa))
            return false;

        byte[] b16 = EncodeB16(firstVa, secondVa);
        patch = new PatchDef(
            "mmf_setvol_devvol",
            Trampoline.LIB_MMF,
            firstOff,
            SliceCopy(elf.Data, (int)firstOff, 4),
            new byte[] { b16[0], b16[1], 0x00, 0xBF });
        return true;
    }

    private static bool TryDiscoverHookIni(Elf32ArmImage elf, uint codeIniVa, out PatchDef? patch)
    {
        patch = null;
        if (!elf.ExportedFuncs.TryGetValue("mm_player_ini_load", out uint fnVa) ||
            !elf.TryVAddrToFileOffset(fnVa, out uint fnOff))
            return false;

        uint scanEnd = Math.Min(fnOff + 0x2000u, elf.TextEnd);
        // Verify stock struct offsets used by CodeIni (#0xa28 / #0x2668 / #0x2680) exist in mm_player_ini_load
        // movw r*, #0x2668 -> 42f2686*, movw r*, #0x2680 -> 42f2806*, #0xa28 -> 40f6282* or ldr/add #0xa28
        bool has2668 = false, has2680 = false, hasA28 = false;
        for (uint off = fnOff; off + 4 <= scanEnd; off += 2)
        {
            ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off, 2));
            ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off + 2, 2));
            // Thumb-2 MOVW (Encoding T3): (hw1 & 0xFBF0) == 0xF240 && (hw2 & 0x8000) == 0
            if ((hw1 & 0xFBF0) == 0xF240 && (hw2 & 0x8000) == 0)
            {
                uint imm4 = hw1 & 0xFu;
                uint i = ((uint)hw1 >> 10) & 1u;
                uint imm3 = ((uint)hw2 >> 12) & 7u;
                uint imm8 = hw2 & 0xFFu;
                uint imm16 = (imm4 << 12) | (i << 11) | (imm3 << 8) | imm8;
                if (imm16 == 0x2668u) has2668 = true;
                else if (imm16 == 0x2680u) has2680 = true;
                else if (imm16 == 0x0A28u || imm16 == 0x4A28u) hasA28 = true;
            }
            // Thumb-2 ADDW (Encoding T4): (hw1 & 0xFBF0) == 0xF200 && (hw2 & 0x8000) == 0 (e.g. addw r7, r4, #0xa28)
            if ((hw1 & 0xFBF0) == 0xF200 && (hw2 & 0x8000) == 0)
            {
                uint i = ((uint)hw1 >> 10) & 1u;
                uint imm3 = ((uint)hw2 >> 12) & 7u;
                uint imm8 = hw2 & 0xFFu;
                uint imm12 = (i << 11) | (imm3 << 8) | imm8;
                if (imm12 == 0x0A28u) hasA28 = true;
            }
            // Thumb-2 ADD.W (modified immediate, Encoding T3): (hw1 & 0xFBE0) == 0xF100 && (hw2 & 0x8000) == 0 (e.g. add.w r3, r4, #0x2680)
            if ((hw1 & 0xFBE0) == 0xF100 && (hw2 & 0x8000) == 0)
            {
                uint i = ((uint)hw1 >> 10) & 1u;
                uint imm3 = ((uint)hw2 >> 12) & 7u;
                uint imm8 = hw2 & 0xFFu;
                uint imm12 = (i << 11) | (imm3 << 8) | imm8;
                uint expanded = DecodeThumbExpandImm(imm12);
                if (expanded == 0x2680u) has2680 = true;
                else if (expanded == 0x2668u) has2668 = true;
                else if (expanded == 0x0A28u) hasA28 = true;
            }
            // Also check ldr.w/str.w [r*, #0xa28] (hw2 & 0x0FFF == 0x0A28)
            if ((hw1 & 0xFFF0) == 0xF8D0 || (hw1 & 0xFFF0) == 0xF8C0)
            {
                uint imm12 = hw2 & 0xFFFu;
                if (imm12 == 0x0A28u) hasA28 = true;
            }
        }
        if (!has2668 || !has2680 || !hasA28) return false;

        // Locate unique return epilogue: movs r0, #0; add sp, #imm; vpop {d8}; pop.w {r4-r11, pc}
        var epilogues = new List<uint>();
        for (uint off = fnOff; off + 12 <= scanEnd; off += 2)
        {
            ushort h0 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off, 2));
            ushort h1 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off + 2, 2));
            uint wVpop = BinaryPrimitives.ReadUInt32LittleEndian(elf.Data.AsSpan((int)off + 4, 4));
            uint wPop = BinaryPrimitives.ReadUInt32LittleEndian(elf.Data.AsSpan((int)off + 8, 4));
            if (h0 == 0x2000 && (h1 & 0xFF80) == 0xB000 && wVpop == 0x8B02ECBDu && wPop == 0x8FF0E8BDu)
                epilogues.Add(off + 8u);
        }
        if (epilogues.Count != 1) return false;

        uint popOff = epilogues[0];
        if (!elf.TryFileOffsetToVAddr(popOff, out uint popVa)) return false;
        patch = new PatchDef("mmf_hook_ini", Trampoline.LIB_MMF, popOff, SliceCopy(elf.Data, (int)popOff, 4), EncodeBW(popVa, codeIniVa));
        return true;
    }

    private static bool TryDiscoverTrackCapPair(
        Elf32ArmImage elf,
        uint codeTrackInfoCapVa,
        uint codeTrackCapVa,
        out PatchDef? infoCapPatch,
        out PatchDef? countCapPatch)
    {
        infoCapPatch = null;
        countCapPatch = null;

        if (!elf.ExportedFuncs.TryGetValue("_mmplayer_get_track_info", out uint infoFnVa) ||
            !elf.TryVAddrToFileOffset(infoFnVa, out uint infoFnOff))
            return false;
        if (!elf.ExportedFuncs.TryGetValue("mm_player_get_track_count", out uint cntFnVa) ||
            !elf.TryVAddrToFileOffset(cntFnVa, out uint cntFnOff))
            return false;
        if (!elf.PltByName.TryGetValue("_mmplayer_get_track_count", out uint pltGetTrackCnt))
            return false;

        // _mmplayer_get_track_info: ldr.w r3, [r8, #0xdd0] (d8f8d03d) followed within 16 B by cmp r3, r5 (ab42)
        byte[] infoPat = Compat.FromHexString("D8F8D03D");
        uint infoEnd = Math.Min(infoFnOff + 0x200u, elf.TextEnd);
        var infoHits = FindAllOccurrences(elf.Data, infoPat, (int)infoFnOff, (int)infoEnd, step: 2)
            .Where(h => FindAllOccurrences(elf.Data, new byte[] { 0xAB, 0x42 }, h + 4, (int)Math.Min(h + 16, infoEnd), step: 2).Count > 0)
            .ToList();
        if (infoHits.Count != 1) return false;

        uint infoOff = (uint)infoHits[0];
        if (!elf.TryFileOffsetToVAddr(infoOff, out uint infoVa)) return false;

        // mm_player_get_track_count: blx _mmplayer_get_track_count@plt followed immediately by mov r3, r0; ldr r0, [r4, #0x50] (0346206d)
        var cntHits = new List<uint>();
        uint cntEnd = Math.Min(cntFnOff + 0x60u, elf.TextEnd);
        for (uint off = cntFnOff; off + 8 <= cntEnd; off += 2)
        {
            if (!elf.TryFileOffsetToVAddr(off, out uint va)) continue;
            if (!TryDecodeBLX(elf.Data, off, va, out uint tgt) || tgt != pltGetTrackCnt) continue;
            if (SliceEquals(elf.Data, (int)off + 4, new byte[] { 0x03, 0x46, 0x20, 0x6D }))
                cntHits.Add(off + 4u);
        }
        if (cntHits.Count != 1) return false;

        uint cntOff = cntHits[0];
        if (!elf.TryFileOffsetToVAddr(cntOff, out uint cntVa)) return false;

        infoCapPatch = new PatchDef("mmf_hook_track_info_cap", Trampoline.LIB_MMF, infoOff, SliceCopy(elf.Data, (int)infoOff, 4), EncodeBL(infoVa, codeTrackInfoCapVa));
        countCapPatch = new PatchDef("mmf_hook_track_cap", Trampoline.LIB_MMF, cntOff, SliceCopy(elf.Data, (int)cntOff, 4), EncodeBL(cntVa, codeTrackCapVa));
        return true;
    }

    private static void DiscoverQueue2Patches(Elf32ArmImage elf, List<PatchDef> outPatches, List<string> degraded)
    {
        // All 6 gstqueue2 buffer-limit sites are independently optional degradable
        // 1. mmf_q2_5m_1: mov.w r3, #0x500000 (4ff4a003) -> 4ff08063, preceded within 12 B by vcvt.s32.f64 s15, d16 (fdeee07b)
        {
            byte[] pat = Compat.FromHexString("4FF4A003");
            byte[] prevPat = Compat.FromHexString("FDEEE07BF7EE000B");
            var hits = FindAllOccurrences(elf.Data, pat, (int)elf.TextStart, (int)elf.TextEnd, step: 2)
                .Where(h => h >= 12 && FindAllOccurrences(elf.Data, prevPat, h - 12, h, step: 2).Count > 0)
                .ToList();
            if (hits.Count == 1)
                outPatches.Add(new PatchDef("mmf_q2_5m_1", Trampoline.LIB_MMF, (uint)hits[0], pat, Compat.FromHexString("4FF08063")));
            else
                degraded.Add("mmf_q2_5m_1");
        }

        // 2 & 3. mmf_q2_5m_2 & mmf_q2_5m_3: mov.w r7, #0x500000 (4ff4a007) -> 4ff08067 near "max_buffer_size_bytes = %d"
        //   5m_2: followed immediately by add r2, pc; str r2, [sp, #4]; add r3, pc (7a44 0192 7b44)
        //   5m_3: followed immediately by cmp r3, #0 (002b) + bne (..d1)
        {
            byte[] pat = Compat.FromHexString("4FF4A007");
            byte[] after2 = Compat.FromHexString("7A4401927B44");
            var all5m7 = FindAllOccurrences(elf.Data, pat, (int)elf.TextStart, (int)elf.TextEnd, step: 2);

            var hits2 = all5m7.Where(h => SliceEquals(elf.Data, h + 4, after2)).ToList();
            if (hits2.Count == 1)
                outPatches.Add(new PatchDef("mmf_q2_5m_2", Trampoline.LIB_MMF, (uint)hits2[0], pat, Compat.FromHexString("4FF08067")));
            else
                degraded.Add("mmf_q2_5m_2");

            var hits3 = all5m7.Where(h =>
                h + 8 <= elf.TextEnd &&
                BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan(h + 4, 2)) == 0x2B00 &&
                (BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan(h + 6, 2)) & 0xFF00) == 0xD100).ToList();
            if (hits3.Count == 1)
                outPatches.Add(new PatchDef("mmf_q2_5m_3", Trampoline.LIB_MMF, (uint)hits3[0], pat, Compat.FromHexString("4FF08067")));
            else
                degraded.Add("mmf_q2_5m_3");

            // 4. mmf_q2_5m_4: mov.w r7, #0x500000 preceded by add r7, pc; add r3, pc (7f44 7b44) and followed by strd r3, r7, [sp, #8] (cde90237)
            byte[] prev4 = Compat.FromHexString("7F447B44");
            byte[] after4 = Compat.FromHexString("CDE90237");
            var hits4 = all5m7.Where(h =>
                h >= 12 &&
                FindAllOccurrences(elf.Data, prev4, h - 12, h, step: 2).Count > 0 &&
                FindAllOccurrences(elf.Data, after4, h + 4, (int)Math.Min(h + 24, elf.TextEnd), step: 2).Count > 0).ToList();
            if (hits4.Count == 1)
                outPatches.Add(new PatchDef("mmf_q2_5m_4", Trampoline.LIB_MMF, (uint)hits4[0], pat, Compat.FromHexString("4FF08067")));
            else
                degraded.Add("mmf_q2_5m_4");
        }

        // 5. mmf_q2_cap_2: mov.w r3, #0xf00000 (4ff47003) -> 4ff08063 followed immediately by vcvt.s32.f64; vmov r0, s15; mul r6, r6, r0; cmp r6, r3
        {
            byte[] pat = Compat.FromHexString("4FF47003");
            byte[] afterCap2 = Compat.FromHexString("FDEEE07B17EE900A06FB00F69E42");
            var hits = FindAllOccurrences(elf.Data, pat, (int)elf.TextStart, (int)elf.TextEnd, step: 2)
                .Where(h => SliceEquals(elf.Data, h + 4, afterCap2))
                .ToList();
            if (hits.Count == 1)
                outPatches.Add(new PatchDef("mmf_q2_cap_2", Trampoline.LIB_MMF, (uint)hits[0], pat, Compat.FromHexString("4FF08063")));
            else
                degraded.Add("mmf_q2_cap_2");
        }

        // 6. mmf_q2_cap_3: mov.w r6, #0xf00000 (4ff47006) -> 4ff08066 preceded by umull r3, r0, r0, r2; lsrs r0, r0, #4 (a0fb0230 0009)
        {
            byte[] pat = Compat.FromHexString("4FF47006");
            byte[] prevCap3 = Compat.FromHexString("A0FB02300009");
            var hits = FindAllOccurrences(elf.Data, pat, (int)elf.TextStart, (int)elf.TextEnd, step: 2)
                .Where(h => h >= 12 && FindAllOccurrences(elf.Data, prevCap3, h - 12, h, step: 2).Count > 0)
                .ToList();
            if (hits.Count == 1)
                outPatches.Add(new PatchDef("mmf_q2_cap_3", Trampoline.LIB_MMF, (uint)hits[0], pat, Compat.FromHexString("4FF08066")));
            else
                degraded.Add("mmf_q2_cap_3");
        }
    }

    // =========================================================================
    //  libgstmmpcmsink.so Discovery (6 S24LE align + all max_lateness + 76 B cave)
    // =========================================================================
    private static (bool Ok, string Error, List<PatchDef> Patches) DiscoverMmpcmSink(Elf32ArmImage elf, ResolvedFirmwarePlan plan)
    {
        var patches = new List<PatchDef>(12);

        // Anchor strings & struct offset ABI guards (+0x210 bps, +0x220 ch, +0x224 rate, +0x2e8 monitoring)
        if (!elf.ContainsAscii("gst_mmpcmsink_adjust_buffer_duration") ||
            !elf.ContainsAscii("until 80ms") ||
            !elf.ContainsAscii("gst_mmpcmsink_monitoring_write"))
            return (false, "mmpcm-missing-anchor-strings", patches);

        bool hasOff210 = HasThumb2MemImm12(elf.Data, elf.TextStart, elf.TextEnd, 0xF8D4, 0x210u);
        bool hasOff224 = HasThumb2MemImm12(elf.Data, elf.TextStart, elf.TextEnd, 0xF8D4, 0x224u);
        bool hasOff2e8 = HasThumb2MemImm12(elf.Data, elf.TextStart, elf.TextEnd, 0xF8C4, 0x2E8u);
        if (!hasOff210 || !hasOff224 || !hasOff2e8)
            return (false, $"mmpcm-struct-abi(210={hasOff210},224={hasOff224},2e8={hasOff2e8})", patches);

        if (!elf.PltByName.TryGetValue("gst_base_sink_set_max_lateness", out uint pltMaxLat))
            return (false, "mmpcm-plt-max-lateness-missing", patches);

        // Locate >= 76 B all-zero cave at tail of PT_LOAD[r-xp]
        byte[] caveBytes = (byte[])Trampoline.MmpcmCave.Clone();
        if (!TryFindMmpcmZeroCave(elf, caveBytes.Length, out uint caveOff, out uint caveVa))
            return (false, "mmpcm-zero-cave-too-small", patches);

        plan.MmpcmCaveOffset = caveOff;
        plan.MmpcmCaveBytes = caveBytes;

        uint chunkStubVa = caveVa + Trampoline.MMPCM_CHUNK_STUB_REL;
        uint durStubVa = caveVa + Trampoline.MMPCM_DUR_STUB_REL;
        uint bpmStubVa = caveVa + Trampoline.MMPCM_BPM_STUB_REL;

        // 1. mmpcm_alloc_ringbuf: it lo; lsllo r0, r0, #0xd; blo +6; mov.w r3, #0x5000 (preceded by ldr.w r0, [r4, #0x220])
        byte[] allocPat = Compat.FromHexString("38BF400303D34FF4A043");
        byte[] allocChPat = Compat.FromHexString("D4F82002");
        var allocHits = FindAllOccurrences(elf.Data, allocPat, (int)elf.TextStart, (int)elf.TextEnd, step: 2)
            .Where(h => h >= 16 && FindAllOccurrences(elf.Data, allocChPat, h - 16, h, step: 2).Count > 0)
            .ToList();
        if (allocHits.Count != 1)
            return (false, $"mmpcm-alloc-ringbuf-count={allocHits.Count}", patches);
        patches.Add(new PatchDef("mmpcm_alloc_ringbuf", Trampoline.LIB_MMPCM, (uint)allocHits[0], allocPat, Compat.FromHexString("34BF4FF440534FF4C043")));

        // 2. mmpcm_write_chunk: lsl.w sb, r6, #0xa (4fea8629) preceded within 12 B by ldr.w r6, [r4, #0x220] (d4f82062)
        byte[] chunkPat = Compat.FromHexString("4FEA8629");
        byte[] chunkChPat = Compat.FromHexString("D4F82062");
        var chunkHits = FindAllOccurrences(elf.Data, chunkPat, (int)elf.TextStart, (int)elf.TextEnd, step: 2)
            .Where(h => h >= 12 && FindAllOccurrences(elf.Data, chunkChPat, h - 12, h, step: 2).Count > 0)
            .ToList();
        if (chunkHits.Count != 1)
            return (false, $"mmpcm-write-chunk-count={chunkHits.Count}", patches);
        uint chunkOff = (uint)chunkHits[0];
        if (!elf.TryFileOffsetToVAddr(chunkOff, out uint chunkVa))
            return (false, "mmpcm-write-chunk-va", patches);
        patches.Add(new PatchDef("mmpcm_write_chunk", Trampoline.LIB_MMPCM, chunkOff, chunkPat, EncodeBL(chunkVa, chunkStubVa)));

        // 3 & 4. mmpcm_adj_dur_1 & mmpcm_adj_dur_2: lsls r7, r7, #1; vmov s15, r7 (7f00 07ee907a)
        byte[] durPat = Compat.FromHexString("7F0007EE907A");
        var durHits = FindAllOccurrences(elf.Data, durPat, (int)elf.TextStart, (int)elf.TextEnd, step: 2);
        if (durHits.Count != 2)
            return (false, $"mmpcm-adj-dur-count={durHits.Count}", patches);
        for (int i = 0; i < 2; i++)
        {
            uint dOff = (uint)durHits[i];
            if (!elf.TryFileOffsetToVAddr(dOff, out uint dVa)) return (false, "mmpcm-adj-dur-va", patches);
            byte[] bl = EncodeBL(dVa, durStubVa);
            patches.Add(new PatchDef($"mmpcm_adj_dur_{i + 1}", Trampoline.LIB_MMPCM, dOff, durPat, new byte[] { bl[0], bl[1], bl[2], bl[3], 0x00, 0xBF }));
        }

        // 5 & 6. mmpcm_bpm_1 & mmpcm_bpm_2:
        //   bpm_1: ldr.w r2, [r4, #0x220]; movs r3, #0x60; mul r3, r3, r2 (d4f82022 6023 03fb02f3)
        //   bpm_2: second mul r3, r3, r2; vmov s15, r3; vcvt.f64.u32 d16, s15 (03fb02f3 07ee903a f8ee670b)
        byte[] bpm1Full = Compat.FromHexString("D4F82022602303FB02F3");
        var bpm1Hits = FindAllOccurrences(elf.Data, bpm1Full, (int)elf.TextStart, (int)elf.TextEnd, step: 2);
        if (bpm1Hits.Count != 1)
            return (false, $"mmpcm-bpm-1-count={bpm1Hits.Count}", patches);
        uint bpm1Off = (uint)(bpm1Hits[0] + 4);
        if (!elf.TryFileOffsetToVAddr(bpm1Off, out uint bpm1Va)) return (false, "mmpcm-bpm-1-va", patches);
        byte[] bpm1Bl = EncodeBL(bpm1Va, bpmStubVa);
        patches.Add(new PatchDef("mmpcm_bpm_1", Trampoline.LIB_MMPCM, bpm1Off, Compat.FromHexString("602303FB02F3"), new byte[] { bpm1Bl[0], bpm1Bl[1], bpm1Bl[2], bpm1Bl[3], 0x00, 0xBF }));

        byte[] bpmMulVmov = Compat.FromHexString("03FB02F307EE903AF8EE670B");
        var bpm2Hits = FindAllOccurrences(elf.Data, bpmMulVmov, (int)elf.TextStart, (int)elf.TextEnd, step: 2)
            .Where(h => (uint)h != bpm1Off + 2u)
            .ToList();
        if (bpm2Hits.Count != 1)
            return (false, $"mmpcm-bpm-2-count={bpm2Hits.Count}", patches);
        uint bpm2Off = (uint)bpm2Hits[0];
        if (!elf.TryFileOffsetToVAddr(bpm2Off, out uint bpm2Va)) return (false, "mmpcm-bpm-2-va", patches);
        patches.Add(new PatchDef("mmpcm_bpm_2", Trampoline.LIB_MMPCM, bpm2Off, Compat.FromHexString("03FB02F3"), EncodeBL(bpm2Va, bpmStubVa)));

        // 7+. Scan ENTIRE .text for EVERY blx <gst_base_sink_set_max_lateness@plt> call site!
        var maxLatHits = new List<uint>();
        for (uint off = elf.TextStart; off + 4 <= elf.TextEnd; off += 2)
        {
            if (elf.TryFileOffsetToVAddr(off, out uint va) &&
                TryDecodeBLX(elf.Data, off, va, out uint tgt) && tgt == pltMaxLat)
            {
                maxLatHits.Add(off);
            }
        }
        if (maxLatHits.Count < 3 || maxLatHits.Count > 8)
            return (false, $"mmpcm-maxlat-count={maxLatHits.Count}", patches);

        plan.MmpcmMaxLatenessCount = maxLatHits.Count;
        // Preserve canonical naming: 1, init (when 4 sites), 2, 3 (or 1..N)
        for (int i = 0; i < maxLatHits.Count; i++)
        {
            string label = maxLatHits.Count == 4
                ? (i switch { 0 => "mmpcm_no_maxlat_1", 1 => "mmpcm_no_maxlat_init", 2 => "mmpcm_no_maxlat_2", _ => "mmpcm_no_maxlat_3" })
                : $"mmpcm_no_maxlat_{i + 1}";
            patches.Add(new PatchDef(
                label,
                Trampoline.LIB_MMPCM,
                maxLatHits[i],
                SliceCopy(elf.Data, (int)maxLatHits[i], 4),
                new byte[] { 0x00, 0xBF, 0x00, 0xBF }));
        }

        return (true, "", patches);
    }

    // =========================================================================
    //  Cave & .bss Allocators
    // =========================================================================
    private static bool TryFindSinglePageZeroCave(Elf32ArmImage elf, int neededLen, uint preferredOff, out uint caveStart, out uint caveVa)
    {
        caveStart = 0;
        caveVa = 0;
        var rxSeg = elf.LoadSegments.FirstOrDefault(s => s.IsExec);
        if (rxSeg == null) return false;

        uint segEnd = rxSeg.Offset + rxSeg.FileSz;
        uint mappedSegPageEnd = (segEnd + 0xFFFu) & ~0xFFFu;
        uint nextSegOff = (uint)elf.Data.Length;
        foreach (var s in elf.LoadSegments)
        {
            if (s.Offset > segEnd && s.Offset < nextSegOff)
                nextSegOff = s.Offset;
        }
        uint caveLimit = Math.Min(nextSegOff, mappedSegPageEnd);
        if (caveLimit <= segEnd) return false;

        bool IsZeroRegion(uint off)
        {
            if (off < segEnd || off + (uint)neededLen > caveLimit) return false;
            if ((off >> 12) != ((off + (uint)neededLen - 1u) >> 12)) return false;
            for (int i = 0; i < neededLen; i++)
                if (elf.Data[off + (uint)i] != 0) return false;
            return true;
        }

        if (preferredOff != 0 && (preferredOff & 0xFu) == 0 && IsZeroRegion(preferredOff))
        {
            caveStart = preferredOff;
            caveVa = rxSeg.VAddr + (preferredOff - rxSeg.Offset);
            return true;
        }

        // Prefer 16-byte alignment first, then fall back to 4-byte alignment (all PC-relative ADR/ADDW in Code3B/Code3A/CodeIni/CodeAutoplugAc3 are exact at any 4-byte aligned VA)
        foreach (uint alignStep in new uint[] { 16u, 4u })
        {
            uint cand = (segEnd + (alignStep - 1u)) & ~(alignStep - 1u);
            while (cand + (uint)neededLen <= caveLimit)
            {
                if ((cand >> 12) != ((cand + (uint)neededLen - 1u) >> 12))
                {
                    cand = (cand + 0x1000u) & ~0xFFFu;
                    continue;
                }
                if (IsZeroRegion(cand))
                {
                    caveStart = cand;
                    caveVa = rxSeg.VAddr + (cand - rxSeg.Offset);
                    return true;
                }
                cand += alignStep;
            }
        }
        return false;
    }

    private static bool TryFindMmpcmZeroCave(Elf32ArmImage elf, int neededLen, out uint caveOff, out uint caveVa)
    {
        caveOff = 0;
        caveVa = 0;
        var rxSeg = elf.LoadSegments.FirstOrDefault(s => s.IsExec);
        if (rxSeg == null) return false;

        uint segEnd = rxSeg.Offset + rxSeg.FileSz;
        uint mappedSegPageEnd = (segEnd + 0xFFFu) & ~0xFFFu;
        uint nextSegOff = (uint)elf.Data.Length;
        foreach (var s in elf.LoadSegments)
        {
            if (s.Offset > segEnd && s.Offset < nextSegOff)
                nextSegOff = s.Offset;
        }
        uint caveLimit = Math.Min(nextSegOff, mappedSegPageEnd);
        uint cand = (segEnd + 3u) & ~3u;
        while (cand + (uint)neededLen <= caveLimit)
        {
            bool allZero = true;
            for (int i = 0; i < neededLen; i++)
            {
                if (elf.Data[cand + (uint)i] != 0) { allZero = false; break; }
            }
            if (allZero)
            {
                caveOff = cand;
                caveVa = rxSeg.VAddr + (cand - rxSeg.Offset);
                return true;
            }
            cand += 4u;
        }
        return false;
    }

    private static bool TryFindSwChannelsCell(Elf32ArmImage elf, out uint swChVa, out uint swChDiskOff, out byte[] stockBytes)
    {
        swChVa = 0;
        swChDiskOff = 0;
        stockBytes = Array.Empty<byte>();
        var rwSeg = elf.LoadSegments.LastOrDefault(s => s.IsWrite);
        if (rwSeg == null) return false;

        uint rawEndVa = rwSeg.VAddr + rwSeg.MemSz;
        uint bssEndVa = (rawEndVa + 3u) & ~3u;
        uint mappedEndVa = (rawEndVa + 0xFFFu) & ~0xFFFu;
        // Require >= 64 bytes headroom inside the trailing rw-p page (glibc dl-minimal-malloc sits near end of page)
        if (bssEndVa >= mappedEndVa || mappedEndVa - bssEndVa < 64u) return false;

        swChVa = bssEndVa;
        swChDiskOff = rwSeg.Offset + (bssEndVa - rwSeg.VAddr);
        uint filePageEndVa = (rwSeg.VAddr + rwSeg.FileSz + 0xFFFu) & ~0xFFFu;
        bool inFileBackedPage = bssEndVa + 4u <= filePageEndVa;
        if (inFileBackedPage && (ulong)swChDiskOff + 4UL <= (ulong)elf.Data.Length)
            stockBytes = SliceCopy(elf.Data, (int)swChDiskOff, 4);
        else
            stockBytes = new byte[4];
        return true;
    }

    // =========================================================================
    //  Anchor Helpers
    // =========================================================================
    private static bool TryFindCheckCapsBlockStart(Elf32ArmImage elf, uint msgLdrVa, out uint blockStartVa)
    {
        blockStartVa = 0;
        if (!elf.TryVAddrToFileOffset(msgLdrVa, out uint msgOff)) return false;
        // Walk backwards up to 0x28 bytes to find the first 16-bit `ldr r3, [pc, #imm]` (0x4bxx) loading "mm_player_priv.cpp"
        uint startScan = msgOff > 0x28u ? Math.Max(elf.TextStart, msgOff - 0x28u) : elf.TextStart;
        for (uint off = startScan; off < msgOff; off += 2)
        {
            ushort hw = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off, 2));
            if ((hw & 0xFF00) != 0x4B00) continue;
            if (TryDecodePcRelStringAt(elf, off, out uint strVa, out _))
            {
                string? s = elf.ReadAsciiCStringAtVa(strVa);
                if (s != null && s.EndsWith(".cpp", StringComparison.Ordinal))
                {
                    if (elf.TryFileOffsetToVAddr(off, out blockStartVa))
                        return true;
                }
            }
        }
        return false;
    }

    private static bool TryFindFunctionBounds(Elf32ArmImage elf, uint innerVa, out uint startVa, out uint endVa, uint maxBack, uint maxFwd)
    {
        startVa = 0;
        endVa = 0;
        if (!elf.TryVAddrToFileOffset(innerVa, out uint innerOff)) return false;

        uint backLimit = innerOff > maxBack ? Math.Max(elf.TextStart, innerOff - maxBack) : elf.TextStart;
        uint foundStart = 0;
        for (uint off = innerOff; off >= backLimit + 4u; off -= 2)
        {
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(elf.Data.AsSpan((int)off, 4));
            // push.w {r4-r11, lr} = 2de9 f04f -> LE 0x4FF0E92D
            if (w == 0x4FF0E92Du)
            {
                foundStart = off;
                break;
            }
        }
        if (foundStart == 0) return false;

        uint fwdLimit = Math.Min(innerOff + maxFwd, elf.TextEnd);
        uint foundEnd = 0;
        for (uint off = foundStart + 8u; off + 4 <= fwdLimit; off += 2)
        {
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(elf.Data.AsSpan((int)off, 4));
            if (w == 0x4FF0E92Du) break; // next function started
            if (w == 0x8FF0E8BDu) // pop.w {r4-r11, pc}
                foundEnd = off + 4u;
        }
        if (foundEnd == 0) foundEnd = fwdLimit;
        return elf.TryFileOffsetToVAddr(foundStart, out startVa) && elf.TryFileOffsetToVAddr(foundEnd, out endVa);
    }

    private static bool TryDecodePcRelStringAt(Elf32ArmImage elf, uint ldrOff, out uint strVa, out uint addOff)
    {
        strVa = 0;
        addOff = 0;
        if (!TryDecodeLdrPc(elf, ldrOff, out uint rt, out int val, out uint insLen))
            return false;
        ushort wantAdd = (ushort)(0x4478u | ((rt & 8u) << 4) | (rt & 7u));
        uint maxScan = Math.Min(ldrOff + insLen + 20u, elf.TextEnd);
        for (uint a = ldrOff + insLen; a + 2 <= maxScan; a += 2)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)a, 2)) == wantAdd)
            {
                if (!elf.TryFileOffsetToVAddr(a, out uint aVa)) return false;
                strVa = unchecked((uint)(aVa + 4u + val));
                addOff = a;
                return true;
            }
        }
        return false;
    }

    // =========================================================================
    //  ARMv7 Thumb-2 Instruction Encoders & Decoders
    // =========================================================================
    public static byte[] EncodeB16(uint pc, uint target)
    {
        int delta = unchecked((int)target - (int)(pc + 4u));
        if (delta < -2048 || delta > 2046 || (delta & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(target), $"Thumb B16 out of range: pc=0x{pc:x} target=0x{target:x} delta={delta}");
        ushort hw = (ushort)(0xE000u | (((uint)delta >> 1) & 0x7FFu));
        return new byte[] { (byte)(hw & 0xFF), (byte)(hw >> 8) };
    }

    public static byte[] EncodeBW(uint pc, uint target) =>
        MusePatcher.EncodeThumb2Branch(pc, target, isLink: false);

    public static byte[] EncodeBL(uint pc, uint target) =>
        MusePatcher.EncodeThumb2Branch(pc, target, isLink: true);

    public static byte[] EncodeBLX(uint pc, uint armTarget)
    {
        if ((armTarget & 3u) != 0)
            throw new ArgumentOutOfRangeException(nameof(armTarget), $"BLX ARM target must be 4-byte aligned: 0x{armTarget:x}");
        uint basePc = (pc + 4u) & ~3u;
        int delta = unchecked((int)armTarget - (int)basePc);
        if (delta < -16777216 || delta > 16777212 || (delta & 3) != 0)
            throw new ArgumentOutOfRangeException(nameof(armTarget), $"Thumb-2 BLX out of range: pc=0x{pc:x} target=0x{armTarget:x} delta={delta}");
        uint imm = (uint)(delta >> 1);
        uint s = (imm >> 23) & 1u;
        uint i1 = (imm >> 22) & 1u;
        uint i2 = (imm >> 21) & 1u;
        uint j1 = (~(i1 ^ s)) & 1u;
        uint j2 = (~(i2 ^ s)) & 1u;
        uint imm10H = (imm >> 11) & 0x3FFu;
        uint imm10L = (imm >> 1) & 0x3FFu;
        ushort hw1 = (ushort)(0xF000u | (s << 10) | imm10H);
        ushort hw2 = (ushort)(0xC000u | (j1 << 13) | (j2 << 11) | (imm10L << 1));
        return new byte[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
    }

    public static byte[] EncodeBccW(uint pc, uint target, uint cond)
    {
        if (cond > 13u)
            throw new ArgumentOutOfRangeException(nameof(cond), $"Invalid Thumb-2 Bcc.W condition: {cond}");
        int delta = unchecked((int)target - (int)(pc + 4u));
        if (delta < -1048576 || delta > 1048574 || (delta & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(target), $"Thumb-2 Bcc.W out of ±1 MiB range: pc=0x{pc:x} target=0x{target:x} delta={delta}");
        uint imm = (uint)(delta >> 1);
        uint s = (imm >> 19) & 1u;
        uint j2 = (imm >> 18) & 1u;
        uint j1 = (imm >> 17) & 1u;
        uint imm6 = (imm >> 11) & 0x3Fu;
        uint imm11 = imm & 0x7FFu;
        ushort hw1 = (ushort)(0xF000u | (s << 10) | (cond << 6) | imm6);
        ushort hw2 = (ushort)(0x8000u | (j1 << 13) | (j2 << 11) | imm11);
        return new byte[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
    }

    public static byte[] EncodeLdrSp16(uint rt, uint byteOffset)
    {
        if (rt > 7u || (byteOffset & 3u) != 0 || byteOffset > 1020u)
            throw new ArgumentOutOfRangeException(nameof(byteOffset), $"LDR Rt, [SP, #imm] out of range: rt={rt} off=0x{byteOffset:x}");
        ushort hw = (ushort)(0x9800u | (rt << 8) | (byteOffset >> 2));
        return new byte[] { (byte)(hw & 0xFF), (byte)(hw >> 8) };
    }

    // Thumb-2 Encoding T4: ADDW Rd, Rn, #imm12 (0..4095)
    public static byte[] EncodeThumb2AddWImm12(uint rd, uint rn, uint imm12)
    {
        if (rd == 13u || rd > 14u || rn > 15u || imm12 > 0xFFFu)
            throw new ArgumentOutOfRangeException(nameof(imm12), $"ADDW Rd, Rn, #imm12 out of range: rd={rd} rn={rn} imm12=0x{imm12:x}");
        uint i = (imm12 >> 11) & 1u;
        uint imm3 = (imm12 >> 8) & 7u;
        uint imm8 = imm12 & 0xFFu;
        ushort hw1 = (ushort)(0xF200u | (i << 10) | rn);
        ushort hw2 = (ushort)((imm3 << 12) | (rd << 8) | imm8);
        return new byte[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
    }

    // [M5]: Thumb-2 T2 MOV.W Rd, #imm32 modified-immediate encoder/decoder (for dynamic mmf_q2_5m_* & mmf_q2_cap_* sizing)
    public static bool TryEncodeThumb2MovWImm(uint rd, uint imm32, out byte[] insn)
    {
        insn = Array.Empty<byte>();
        if (rd > 12u) return false;
        uint imm12;
        if (imm32 <= 0xFFu)
        {
            imm12 = imm32;
        }
        else
        {
            bool found = false;
            imm12 = 0u;
            for (int rot = 8; rot < 32; rot++)
            {
                uint val = (imm32 << rot) | (imm32 >> (32 - rot));
                if (val >= 0x80u && val <= 0xFFu)
                {
                    imm12 = ((uint)rot << 7) | (val & 0x7Fu);
                    found = true;
                    break;
                }
            }
            if (!found) return false;
        }
        uint i = (imm12 >> 11) & 1u;
        uint imm3 = (imm12 >> 8) & 7u;
        uint imm8 = imm12 & 0xFFu;
        ushort hw1 = (ushort)(0xF04Fu | (i << 10));
        ushort hw2 = (ushort)((imm3 << 12) | (rd << 8) | imm8);
        insn = new byte[] { (byte)(hw1 & 0xFF), (byte)(hw1 >> 8), (byte)(hw2 & 0xFF), (byte)(hw2 >> 8) };
        return true;
    }

    public static bool TryDecodeThumb2MovWImm(ReadOnlySpan<byte> insn, out uint rd, out uint imm32)
    {
        rd = 0;
        imm32 = 0;
        if (insn.Length < 4) return false;
        ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(insn.Slice(0, 2));
        ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(insn.Slice(2, 2));
        if ((hw1 & 0xFBFFu) != 0xF04Fu || (hw2 & 0x8000u) != 0u) return false;
        rd = ((uint)hw2 >> 8) & 0xFu;
        if (rd > 12u) return false;
        uint i = ((uint)hw1 >> 10) & 1u;
        uint imm3 = ((uint)hw2 >> 12) & 7u;
        uint imm8 = (uint)hw2 & 0xFFu;
        uint imm12 = (i << 11) | (imm3 << 8) | imm8;
        if ((imm12 & 0xC00u) == 0u)
        {
            uint mode = (imm12 >> 8) & 3u;
            imm32 = mode switch
            {
                0u => imm8,
                1u => (imm8 << 16) | imm8,
                2u => (imm8 << 24) | (imm8 << 8),
                _ => (imm8 << 24) | (imm8 << 16) | (imm8 << 8) | imm8
            };
            return true;
        }
        int rot = (int)((imm12 >> 7) & 0x1Fu);
        uint val = 0x80u | (imm12 & 0x7Fu);
        imm32 = (val >> rot) | (val << (32 - rot));
        return true;
    }

    public static bool IsQueue2PatchLabel(string label) =>
        label.StartsWith("mmf_q2_", StringComparison.Ordinal);

    // [M5]: Pick effective Thumb-2-encodable queue2 target bytes (0 = disabled -> stock 5/15 MiB).
    public static uint SelectQueue2TargetBytes(uint requestedBytes, bool vodTuningEnabled)
    {
        if (!vodTuningEnabled) return 0u;
        uint clamped = Math.Clamp(requestedBytes, 5u * 1024u * 1024u, 128u * 1024u * 1024u);
        uint mib = clamped >> 20;
        while (mib >= 5u)
        {
            uint candidate = mib << 20;
            if (TryEncodeThumb2MovWImm(0u, candidate, out _))
                return candidate;
            mib--;
        }
        return 5u * 1024u * 1024u;
    }

    // [M5]: Compute the exact 4-byte instruction to write for an mmf_q2_* site (stock Expected when VodBufferTuning=false
    // or when target matches/falls below 5 MiB for 5m_*; dynamic mov.w Rd, #targetBytes otherwise).
    public static byte[] ResolveQueue2PatchBytes(PatchDef patch, bool vodTuningEnabled, uint targetBytes)
    {
        if (!IsQueue2PatchLabel(patch.Label)) return patch.Replacement;
        if (!vodTuningEnabled || targetBytes == 0u) return patch.Expected;
        if (!TryDecodeThumb2MovWImm(patch.Expected, out uint rd, out uint stockImm))
            return patch.Replacement;
        if (patch.Label.StartsWith("mmf_q2_5m_", StringComparison.Ordinal) && targetBytes <= stockImm)
            return patch.Expected;
        if (targetBytes == stockImm)
            return patch.Expected;
        return TryEncodeThumb2MovWImm(rd, targetBytes, out byte[] encoded) ? encoded : patch.Replacement;
    }

    public static bool TryDecodeB16(byte[] data, uint off, uint va, out uint targetVa)
    {
        targetVa = 0;
        if (off + 2 > data.Length) return false;
        ushort hw = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off, 2));
        if ((hw & 0xF800) != 0xE000) return false;
        int imm = (hw & 0x7FF) << 1;
        if ((imm & 0x800) != 0) imm -= 0x1000;
        targetVa = unchecked((uint)(va + 4u + imm));
        return true;
    }

    public static bool TryDecodeBcc16(byte[] data, uint off, uint va, out uint cond, out uint targetVa)
    {
        cond = 0;
        targetVa = 0;
        if (off + 2 > data.Length) return false;
        ushort hw = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off, 2));
        if ((hw & 0xF000) != 0xD000) return false;
        cond = ((uint)hw >> 8) & 0xFu;
        if (cond >= 14u) return false;
        int imm = (sbyte)(hw & 0xFF) << 1;
        targetVa = unchecked((uint)(va + 4u + imm));
        return true;
    }

    public static bool TryDecodeCbzCbnz(byte[] data, uint off, uint va, out uint rt, out bool isCbnz, out uint targetVa)
    {
        rt = 0;
        isCbnz = false;
        targetVa = 0;
        if (off + 2 > data.Length) return false;
        ushort hw = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off, 2));
        if ((hw & 0xF500) != 0xB100) return false;
        isCbnz = ((hw >> 11) & 1) != 0;
        uint i = ((uint)hw >> 9) & 1u;
        uint imm5 = ((uint)hw >> 3) & 0x1Fu;
        rt = hw & 7u;
        uint offset = (i << 6) | (imm5 << 1);
        targetVa = va + 4u + offset;
        return true;
    }

    public static bool TryDecodeBW(byte[] data, uint off, uint va, out uint targetVa)
    {
        targetVa = 0;
        if (off + 4 > data.Length) return false;
        ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off, 2));
        ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off + 2, 2));
        if ((hw1 & 0xF800) != 0xF000 || (hw2 & 0xD000) != 0x9000) return false;
        targetVa = DecodeWideBranchTarget(hw1, hw2, va, isBlx: false);
        return true;
    }

    public static bool TryDecodeBL(byte[] data, uint off, uint va, out uint targetVa)
    {
        targetVa = 0;
        if (off + 4 > data.Length) return false;
        ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off, 2));
        ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off + 2, 2));
        if ((hw1 & 0xF800) != 0xF000 || (hw2 & 0xD000) != 0xD000) return false;
        targetVa = DecodeWideBranchTarget(hw1, hw2, va, isBlx: false);
        return true;
    }

    public static bool TryDecodeBLX(byte[] data, uint off, uint va, out uint targetVa)
    {
        targetVa = 0;
        if (off + 4 > data.Length) return false;
        ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off, 2));
        ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off + 2, 2));
        if ((hw1 & 0xF800) != 0xF000 || (hw2 & 0xD001) != 0xC000) return false;
        targetVa = DecodeWideBranchTarget(hw1, hw2, va, isBlx: true);
        return true;
    }

    public static bool TryDecodeBccW(byte[] data, uint off, uint va, out uint cond, out uint targetVa)
    {
        cond = 0;
        targetVa = 0;
        if (off + 4 > data.Length) return false;
        ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off, 2));
        ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off + 2, 2));
        if ((hw1 & 0xF800) != 0xF000 || (hw2 & 0xD000) != 0x8000) return false;
        cond = ((uint)hw1 >> 6) & 0xFu;
        if (cond >= 14u) return false;
        uint s = ((uint)hw1 >> 10) & 1u;
        uint j1 = ((uint)hw2 >> 13) & 1u;
        uint j2 = ((uint)hw2 >> 11) & 1u;
        uint imm6 = hw1 & 0x3Fu;
        uint imm11 = hw2 & 0x7FFu;
        int imm = (int)((s << 20) | (j2 << 19) | (j1 << 18) | (imm6 << 12) | (imm11 << 1));
        if (s != 0) imm -= (1 << 21);
        targetVa = unchecked((uint)(va + 4u + imm));
        return true;
    }

    private static uint DecodeThumbExpandImm(uint imm12)
    {
        if ((imm12 & 0xC00u) == 0u)
        {
            uint b = imm12 & 0xFFu;
            return ((imm12 >> 8) & 3u) switch
            {
                0u => b,
                1u => (b << 16) | b,
                2u => (b << 24) | (b << 8),
                _ => (b << 24) | (b << 16) | (b << 8) | b,
            };
        }
        uint unrotated = 0x80u | (imm12 & 0x7Fu);
        int rot = (int)((imm12 >> 7) & 0x1Fu);
        return (unrotated >> rot) | (unrotated << (32 - rot));
    }

    private static uint DecodeWideBranchTarget(ushort hw1, ushort hw2, uint va, bool isBlx)
    {
        uint s = ((uint)hw1 >> 10) & 1u;
        uint j1 = ((uint)hw2 >> 13) & 1u;
        uint j2 = ((uint)hw2 >> 11) & 1u;
        uint i1 = (~(j1 ^ s)) & 1u;
        uint i2 = (~(j2 ^ s)) & 1u;
        uint immLow = isBlx ? (hw2 & 0x7FEu) : (hw2 & 0x7FFu);
        int imm = (int)((s << 24) | (i1 << 23) | (i2 << 22) | ((hw1 & 0x3FFu) << 12) | (immLow << 1));
        if (s != 0) imm -= (1 << 25);
        uint basePc = isBlx ? ((va + 4u) & ~3u) : (va + 4u);
        return unchecked((uint)(basePc + imm));
    }

    private static bool TryDecodeLdrPc(Elf32ArmImage elf, uint off, out uint rt, out int val, out uint insLen)
    {
        rt = 0;
        val = 0;
        insLen = 0;
        if (off + 2 > elf.Data.Length) return false;
        if (!elf.TryFileOffsetToVAddr(off, out uint va)) return false;

        ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off, 2));
        if ((hw1 & 0xF800) == 0x4800)
        {
            rt = ((uint)hw1 >> 8) & 7u;
            uint imm = (uint)(hw1 & 0xFF) * 4u;
            uint poolVa = ((va + 4u) & ~3u) + imm;
            if (!elf.TryVAddrToFileOffset(poolVa, out uint poolOff) || poolOff + 4 > elf.Data.Length) return false;
            val = BinaryPrimitives.ReadInt32LittleEndian(elf.Data.AsSpan((int)poolOff, 4));
            insLen = 2u;
            return true;
        }
        if (off + 4 <= elf.Data.Length && (hw1 & 0xFF7F) == 0xF85F)
        {
            ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(elf.Data.AsSpan((int)off + 2, 2));
            bool add = (hw1 & 0x0080) != 0;
            rt = ((uint)hw2 >> 12) & 0xFu;
            uint imm12 = hw2 & 0xFFFu;
            uint basePc = (va + 4u) & ~3u;
            uint poolVa = add ? (basePc + imm12) : (basePc - imm12);
            if (!elf.TryVAddrToFileOffset(poolVa, out uint poolOff) || poolOff + 4 > elf.Data.Length) return false;
            val = BinaryPrimitives.ReadInt32LittleEndian(elf.Data.AsSpan((int)poolOff, 4));
            insLen = 4u;
            return true;
        }
        return false;
    }

    // =========================================================================
    //  PT_LOAD Runtime Address Mapping Helper (#56 / Tizen 10 -z separate-code)
    // =========================================================================
    internal static bool TryMapFileOffsetToRuntimeAddr(
        IReadOnlyList<ProcVma> maps,
        string libPrefix,
        IReadOnlyList<ElfSegmentInfo> segments,
        uint fileOffset,
        out uint runtimeAddr,
        uint length = 1u)
    {
        runtimeAddr = 0;
        if (length == 0u) length = 1u;
        foreach (var seg in segments)
        {
            if (fileOffset >= seg.Offset && (ulong)fileOffset + length <= (ulong)seg.Offset + seg.FileSz)
            {
                ulong pageOff = seg.Offset & ~0xFFFUL;
                var vma = ElfInspector.FindVmaForSegment(maps, libPrefix, pageOff, seg.IsExec, seg.IsWrite);
                if (vma != null && fileOffset >= vma.FileOffset)
                {
                    ulong addr = vma.Start + (fileOffset - vma.FileOffset);
                    if (addr + length <= vma.EffectiveEnd)
                    {
                        runtimeAddr = unchecked((uint)addr);
                        return true;
                    }
                }
            }
        }
        // Fallback: strictly scoped to the tail zero-padding of PT_LOAD[r-xp] (immediately past p_offset + p_filesz, inside same mapped page)
        var rxSeg = segments.FirstOrDefault(s => s.IsExec);
        if (rxSeg != null)
        {
            ulong rxEnd = (ulong)rxSeg.Offset + rxSeg.FileSz;
            ulong rxPageEnd = (rxEnd + 0xFFFUL) & ~0xFFFUL;
            if ((ulong)fileOffset >= rxEnd && (ulong)fileOffset + length <= rxPageEnd)
            {
                ulong pageOff = rxSeg.Offset & ~0xFFFUL;
                var vma = ElfInspector.FindVmaForSegment(maps, libPrefix, pageOff, wantExec: true, wantWrite: false);
                if (vma != null && fileOffset >= vma.FileOffset)
                {
                    ulong addr = vma.Start + (fileOffset - vma.FileOffset);
                    if (addr + length <= vma.End)
                    {
                        runtimeAddr = unchecked((uint)addr);
                        return true;
                    }
                }
            }
        }
        return false;
    }

    internal static bool TryMapRwVAddrToRuntimeAddr(
        IReadOnlyList<ProcVma> maps,
        string libPrefix,
        IReadOnlyList<ElfSegmentInfo> segments,
        uint vaddr,
        uint length,
        out uint runtimeAddr)
    {
        runtimeAddr = 0;
        var rwSeg = segments.LastOrDefault(s => s.IsWrite);
        if (rwSeg == null || vaddr < rwSeg.VAddr) return false;

        // Compute the file-backed offset corresponding to vaddr inside PT_LOAD[rw].
        // Under Full RELRO (e.g. Samsung S90C/S95H libmmfplayer.so.0.0.0), ld.so splits PT_LOAD[rw]
        // (p_offset=0x139da8, pageOff=0x139000) into an r--p RELRO prefix (@0x139000) followed by
        // the writable rw-p data/.bss VMA (@0x13c000), so matching rw-p against rwSeg.Offset & ~0xFFF
        // fails! Instead match any rw-p VMA for libPrefix whose file-offset span (including coalesced
        // anonymous .bss tail pages via EffectiveEnd) covers [fileOff .. fileOff + length).
        ulong fileOff = (ulong)rwSeg.Offset + (ulong)(vaddr - rwSeg.VAddr);
        foreach (var vma in maps)
        {
            if (!vma.IsWrite || vma.IsExec) continue;
            if (!ElfInspector.MatchesLibPrefix(vma.Path, libPrefix)) continue;
            if (fileOff < vma.FileOffset) continue;
            ulong delta = fileOff - vma.FileOffset;
            ulong addr = vma.Start + delta;
            if (addr >= vma.Start && addr + length <= vma.EffectiveEnd)
            {
                runtimeAddr = unchecked((uint)addr);
                return true;
            }
        }
        return false;
    }

    // =========================================================================
    //  Small Byte-Slice Helpers
    // =========================================================================
    private static bool HasThumb2MemImm12(byte[] data, uint start, uint end, ushort hw1Want, uint imm12Want)
    {
        uint limit = (uint)Math.Min((ulong)end, (ulong)data.Length);
        for (uint off = start; off + 4u <= limit; off += 2u)
        {
            ushort hw1 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off, 2));
            if (hw1 != hw1Want) continue;
            ushort hw2 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)off + 2, 2));
            if ((hw2 & 0x0FFFu) == imm12Want) return true;
        }
        return false;
    }

    private static List<int> FindAllOccurrences(byte[] data, byte[] needle, int start, int end, int step)
    {
        var hits = new List<int>();
        if (needle.Length == 0 || start < 0) return hits;
        int limit = Math.Min(end, data.Length) - needle.Length;
        for (int i = start; i <= limit; i += step)
        {
            if (data[i] != needle[0]) continue;
            bool match = true;
            for (int j = 1; j < needle.Length; j++)
            {
                if (data[i + j] != needle[j]) { match = false; break; }
            }
            if (match) hits.Add(i);
        }
        return hits;
    }

    private static bool SliceEquals(byte[] data, int offset, byte[] expected)
    {
        if (offset < 0 || offset + expected.Length > data.Length) return false;
        for (int i = 0; i < expected.Length; i++)
            if (data[offset + i] != expected[i]) return false;
        return true;
    }

    private static byte[] SliceCopy(byte[] data, int offset, int length)
    {
        byte[] buf = new byte[length];
        Buffer.BlockCopy(data, offset, buf, 0, length);
        return buf;
    }

    // =========================================================================
    //  Internal ELF32 ARM Parser + PLT Resolver + Single-Pass Xref Collector
    // =========================================================================
    private readonly struct StringXref
    {
        public readonly uint LdrAddr;
        public readonly uint AddAddr;
        public readonly uint TargetVa;
        public readonly uint Reg;
        public StringXref(uint ldrAddr, uint addAddr, uint targetVa, uint reg)
        {
            LdrAddr = ldrAddr; AddAddr = addAddr; TargetVa = targetVa; Reg = reg;
        }
    }

    private sealed class Elf32ArmImage
    {
        public byte[] Data { get; }
        public List<ElfSegmentInfo> LoadSegments { get; } = new();
        public Dictionary<string, uint> ExportedFuncs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, uint> PltByName { get; } = new(StringComparer.Ordinal);
        public uint TextStart { get; private set; }
        public uint TextEnd { get; private set; }

        private Elf32ArmImage(byte[] data) => Data = data;

        public static Elf32ArmImage? TryParse(byte[] data, out string err)
        {
            err = "";
            if (data.Length < 52) { err = "too-small"; return null; }
            if (data[0] != 0x7F || data[1] != (byte)'E' || data[2] != (byte)'L' || data[3] != (byte)'F') { err = "bad-magic"; return null; }
            if (data[4] != 1 || data[5] != 1) { err = "not-elf32-le"; return null; }
            ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(18, 2));
            if (machine != (ushort)ElfMachine.Arm) { err = $"not-em-arm:{machine}"; return null; }

            var img = new Elf32ArmImage(data);
            uint phOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28, 4));
            uint shOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(32, 4));
            ushort phEnt = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(42, 2));
            ushort phNum = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(44, 2));
            ushort shEnt = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(46, 2));
            ushort shNum = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(48, 2));
            ushort shStrNdx = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(50, 2));

            if (phNum == 0 || phEnt < 32 || (ulong)phOff + (ulong)phNum * phEnt > (ulong)data.Length)
            {
                err = "invalid-phdr"; return null;
            }
            for (int i = 0; i < phNum; i++)
            {
                int o = (int)(phOff + (uint)(i * phEnt));
                uint type = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4));
                if (type != 1u) continue; // PT_LOAD
                img.LoadSegments.Add(new ElfSegmentInfo
                {
                    Offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 4, 4)),
                    VAddr = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 8, 4)),
                    FileSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 16, 4)),
                    MemSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 20, 4)),
                    Flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 24, 4))
                });
            }
            var rxSeg = img.LoadSegments.FirstOrDefault(s => s.IsExec);
            if (rxSeg == null) { err = "no-rxp-segment"; return null; }
            img.TextStart = rxSeg.Offset;
            img.TextEnd = rxSeg.Offset + rxSeg.FileSz;

            if (shOff == 0 || shNum == 0 || shEnt < 40 || (ulong)shOff + (ulong)shNum * shEnt > (ulong)data.Length || shStrNdx >= shNum)
            {
                err = "missing-shdr"; return null;
            }

            int shStrSecOff = (int)(shOff + (uint)(shStrNdx * shEnt));
            uint shStrOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(shStrSecOff + 16, 4));
            uint shStrSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(shStrSecOff + 20, 4));
            if ((ulong)shStrOff + shStrSz > (ulong)data.Length)
            {
                err = "invalid-shstrtab"; return null;
            }

            uint dynsymOff = 0, dynsymSz = 0, dynsymEnt = 0, dynstrOff = 0, dynstrSz = 0;
            uint pltOff = 0, pltVa = 0, pltSz = 0;
            uint relPltOff = 0, relPltSz = 0, relPltEnt = 8;

            for (int i = 0; i < shNum; i++)
            {
                int o = (int)(shOff + (uint)(i * shEnt));
                uint nameIdx = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4));
                uint shType = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 4, 4));
                uint shAddr = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 12, 4));
                uint sOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 16, 4));
                uint sSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 20, 4));
                uint sLink = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 24, 4));
                uint sEnt = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 36, 4));
                string sname = nameIdx < shStrSz ? (ReadCString(data, shStrOff + nameIdx, shStrOff + shStrSz) ?? "") : "";

                if (sname == ".text" && sSz > 0 && (ulong)sOff + sSz <= (ulong)data.Length)
                {
                    img.TextStart = sOff;
                    img.TextEnd = sOff + sSz;
                }
                else if (sname == ".plt" && sSz > 0 && (ulong)sOff + sSz <= (ulong)data.Length)
                {
                    pltOff = sOff; pltVa = shAddr; pltSz = sSz;
                }
                else if (sname == ".rel.plt" && sSz > 0 && (ulong)sOff + sSz <= (ulong)data.Length)
                {
                    relPltOff = sOff; relPltSz = sSz; relPltEnt = sEnt >= 8 ? sEnt : 8u;
                }
                else if (shType == 11u && sSz > 0 && sLink < shNum) // SHT_DYNSYM
                {
                    dynsymOff = sOff; dynsymSz = sSz; dynsymEnt = sEnt >= 16 ? sEnt : 16u;
                    int lo = (int)(shOff + sLink * shEnt);
                    dynstrOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(lo + 16, 4));
                    dynstrSz = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(lo + 20, 4));
                }
            }

            if (dynsymSz == 0 || dynstrSz == 0 || (ulong)dynsymOff + dynsymSz > (ulong)data.Length || (ulong)dynstrOff + dynstrSz > (ulong)data.Length)
            {
                err = "missing-dynsym"; return null;
            }

            // [D5]: Only materialize strings for exported functions & .rel.plt stubs (avoid string[symCount] for all undefined .dynsym).
            uint symCount = dynsymSz / dynsymEnt;
            for (uint i = 0; i < symCount; i++)
            {
                int o = (int)(dynsymOff + i * dynsymEnt);
                ushort stShndx = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(o + 14, 2));
                if (stShndx == 0) continue;
                uint stValue = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 4, 4));
                if (stValue == 0) continue;
                uint stName = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4));
                string? name = ReadCString(data, dynstrOff + stName, dynstrOff + dynstrSz);
                if (!string.IsNullOrEmpty(name) && !img.ExportedFuncs.ContainsKey(name))
                    img.ExportedFuncs[name] = stValue & ~1u;
            }

            // Decode ARM PLT stubs -> GOT address, then map via .rel.plt
            if (pltSz >= 12 && relPltSz >= 8)
            {
                var gotToPltVa = new Dictionary<uint, uint>();
                uint off = pltOff;
                uint end = pltOff + pltSz;
                while (off + 12u <= end)
                {
                    uint w0 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)off, 4));
                    uint w1 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)off + 4, 4));
                    uint w2 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan((int)off + 8, 4));
                    if ((w0 & 0xFFFFF000u) == 0xE28FC000u &&
                        (w1 & 0xFFFFF000u) == 0xE28CC000u &&
                        (w2 & 0xFFFFF000u) == 0xE5BCF000u)
                    {
                        uint entryVa = pltVa + (off - pltOff);
                        uint gotVa = (entryVa + 8u) + DecodeArmModImm(w0) + DecodeArmModImm(w1) + (w2 & 0xFFFu);
                        gotToPltVa[gotVa] = entryVa;
                        off += 12u;
                    }
                    else
                    {
                        off += 4u;
                    }
                }

                uint relCount = relPltSz / relPltEnt;
                for (uint i = 0; i < relCount; i++)
                {
                    int o = (int)(relPltOff + i * relPltEnt);
                    uint rOffset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4));
                    uint rInfo = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 4, 4));
                    uint symIdx = rInfo >> 8;
                    if (symIdx < symCount && gotToPltVa.TryGetValue(rOffset, out uint stubVa))
                    {
                        int symOff = (int)(dynsymOff + symIdx * dynsymEnt);
                        uint stName = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(symOff, 4));
                        string? name = ReadCString(data, dynstrOff + stName, dynstrOff + dynstrSz);
                        if (!string.IsNullOrEmpty(name) && !img.PltByName.ContainsKey(name))
                            img.PltByName[name] = stubVa;
                    }
                }
            }

            return img;
        }

        private static uint DecodeArmModImm(uint word)
        {
            int rot = (int)((word >> 8) & 0xFu) * 2;
            uint imm8 = word & 0xFFu;
            return rot == 0 ? imm8 : ((imm8 >> rot) | (imm8 << (32 - rot)));
        }

        public bool TryVAddrToFileOffset(uint vaddr, out uint fileOffset)
        {
            foreach (var s in LoadSegments)
            {
                if (vaddr >= s.VAddr && (ulong)vaddr < (ulong)s.VAddr + s.FileSz)
                {
                    ulong off = (ulong)(vaddr - s.VAddr) + s.Offset;
                    if (off < (ulong)Data.Length)
                    {
                        fileOffset = (uint)off;
                        return true;
                    }
                }
            }
            fileOffset = 0;
            return false;
        }

        public bool TryFileOffsetToVAddr(uint fileOffset, out uint vaddr)
        {
            foreach (var s in LoadSegments)
            {
                if (fileOffset >= s.Offset && (ulong)fileOffset < (ulong)s.Offset + s.FileSz)
                {
                    ulong va = (ulong)(fileOffset - s.Offset) + s.VAddr;
                    if (va <= uint.MaxValue)
                    {
                        vaddr = (uint)va;
                        return true;
                    }
                }
            }
            vaddr = 0;
            return false;
        }

        public bool ContainsAscii(string needle)
        {
            byte[] b = Encoding.ASCII.GetBytes(needle);
            return Data.AsSpan().IndexOf(b) >= 0;
        }

        public string? ReadAsciiCStringAtVa(uint va)
        {
            if (!TryVAddrToFileOffset(va, out uint off)) return null;
            return ReadCString(Data, off, Math.Min((uint)Data.Length, off + 256u));
        }

        public HashSet<uint> FindStringVAs(string needle)
        {
            var vas = new HashSet<uint>();
            byte[] b = Encoding.ASCII.GetBytes(needle);
            int idx = 0;
            while (idx <= Data.Length - b.Length)
            {
                int found = Data.AsSpan(idx).IndexOf(b);
                if (found < 0) break;
                int abs = idx + found;
                // Walk backwards to the start of the enclosing NUL-terminated C string so substring anchors resolve to the exact C-string VA!
                int strStart = abs;
                while (strStart > 0 && Data[strStart - 1] >= 0x20 && Data[strStart - 1] < 0x7F && abs - strStart < 128)
                    strStart--;
                if (TryFileOffsetToVAddr((uint)strStart, out uint va))
                    vas.Add(va);
                if (strStart != abs && TryFileOffsetToVAddr((uint)abs, out uint exactVa))
                    vas.Add(exactVa);
                idx = abs + 1;
            }
            return vas;
        }

        public Dictionary<uint, List<StringXref>> CollectStringXrefs(HashSet<uint> targetVas)
        {
            var map = new Dictionary<uint, List<StringXref>>();
            if (targetVas.Count == 0) return map;

            for (uint off = TextStart; off + 2 <= TextEnd; off += 2)
            {
                if (!TryDecodeLdrPc(this, off, out uint rt, out int val, out uint insLen))
                    continue;
                if (!TryFileOffsetToVAddr(off, out uint ldrVa)) continue;

                ushort wantAdd = (ushort)(0x4478u | ((rt & 8u) << 4) | (rt & 7u));
                uint scanMax = Math.Min(off + insLen + 20u, TextEnd);
                for (uint a = off + insLen; a + 2 <= scanMax; a += 2)
                {
                    ushort hw = BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan((int)a, 2));
                    if (hw != wantAdd) continue;
                    if (!TryFileOffsetToVAddr(a, out uint addVa)) break;
                    uint targetVa = unchecked((uint)(addVa + 4u + val));
                    if (targetVas.Contains(targetVa))
                    {
                        if (!map.TryGetValue(targetVa, out var list))
                        {
                            list = new List<StringXref>();
                            map[targetVa] = list;
                        }
                        list.Add(new StringXref(ldrVa, addVa, targetVa, rt));
                    }
                    break;
                }
            }
            return map;
        }

        private static string? ReadCString(byte[] data, uint offset, uint limit)
        {
            if (offset >= limit || offset >= (uint)data.Length) return null;
            int start = (int)offset;
            int max = (int)Math.Min(limit, (uint)data.Length);
            int end = start;
            while (end < max && data[end] != 0) end++;
            if (end == start) return null;
            return Encoding.ASCII.GetString(data, start, end - start);
        }
    }
}
