using System.Buffers.Binary;
using System.Text;

namespace AudioBridge;

internal sealed class EdidRewriteResult
{
    public bool Modified { get; set; }
    public bool Valid { get; set; }
    public string PathUsed { get; set; } = ""; // "lossless-2.1" | "compact-2.0" | "already-patched" | "noop-*"
    public ushort ProductId { get; set; }
    public byte OrigDtdOff { get; set; }
    public byte NewDtdOff { get; set; }
    public int OrigFreePad { get; set; }
    public int NewFreePad { get; set; }
    public int AdbOffset { get; set; }
    public int OrigAdbLen { get; set; }
    public int NewAdbLen { get; set; }
    public int VsdbTrimBytes { get; set; }
    public bool OverwroteLpcm2Ch { get; set; }
    public byte ChecksumSumAfter { get; set; }
}

internal sealed class EdidTemplateCheck
{
    public string RelativePath { get; set; } = "";
    public bool Ok { get; set; }
    public string PathUsed { get; set; } = "";
    public string ProductIdHex { get; set; } = "";
    public int OrigFreePad { get; set; }
    public int NewFreePad { get; set; }
    public int VsdbTrimBytes { get; set; }
    public bool OverwroteLpcm2Ch { get; set; }
    public bool IdempotentOk { get; set; }
}

internal sealed class HdmiDiscoveryPlan
{
    public bool Ok { get; set; }
    public string FailClosedReason { get; set; } = "";
    public string FirmwareKey { get; set; } = "";
    public string Vermagic { get; set; } = "";
    public string CmacSha256 { get; set; } = "";
    public string SdpHdmiSha256 { get; set; } = "";
    public string SwitchApiSha256 { get; set; } = "";

    // Donor cmac.ko struct module layout
    public uint ThisModuleSize { get; set; }
    public uint ThisModuleNameOffset { get; set; }
    public uint ThisModuleInitOffset { get; set; }
    public uint ThisModuleExitOffset { get; set; }

    // tztv_hdmi_switch_api.ko EDID hook discovery
    public uint ApiAnchorSymOff { get; set; }        // tztv_hdmi_switch_get_audio_cap
    public uint WriteEdidFuncOff { get; set; }
    public uint WriteEdidHookOff { get; set; }
    public uint WriteEdidExpectedInsn { get; set; }  // e.g. 0xE1A02004 (mov r2, r4)
    public int EdidPtrReg { get; set; }              // e.g. 7 (r7)
    public int EdidBlockCountReg { get; set; } = -1; // e.g. 4 (r4)
    public uint HrxIsOclOffset { get; set; }         // hrx->str_platform_type.is_ocl (e.g. 0xa on PontusM)
    public bool HasIsOclGuard { get; set; }

    // sdp_hdmi.ko loopback + DMAC re-acq + HPD discovery
    public uint SdpLoopbackSymOff { get; set; }      // tztv_hdmi_stc_earc_arc_loopback_ctrl
    public uint LoopbackMovwRelOff { get; set; }     // relative to SdpLoopbackSymOff
    public uint LoopbackMovtRelOff { get; set; }     // relative to SdpLoopbackSymOff
    public uint LoopbackMovwMaskPattern { get; set; } // e.g. 0xE3003000 (movw r3, #0)
    public uint LoopbackMovtMaskPattern { get; set; } // e.g. 0xE3403000 (movt r3, #0)
    public uint DrvHrxOffset { get; set; }           // e.g. 0xb0c
    public uint EarcLoopbackFlagTotalOff { get; set; } // e.g. 0x22c24
    public uint SdpHmonSymOff { get; set; }          // hrx_set_enable_arc_or_earc_hmon
    public uint ExpectedHmonInsn { get; set; }
    public uint SdpSetStateSymOff { get; set; }      // sdp_hdmi_earctx_set_state
    public uint ExpectedSetStateInsn { get; set; }
    public uint HrxEarcStateBaseImm { get; set; }    // e.g. 0x22000
    public uint HrxEarcStateOff { get; set; }        // e.g. 0x9b0
    public uint HrxHaltSmBaseImm { get; set; }       // e.g. 0x22000
    public uint HrxHaltSmOff { get; set; }           // e.g. 0xc1c
    public bool HasHpdToggleSym { get; set; }        // __ksymtab_tztv_hdmi_soc_switch_request_hpd_toggle_w_time

    public List<EdidTemplateCheck> EdidChecks { get; set; } = new();
}

internal static class CtaEdidRewriter
{
    // Target SADs: DTS 6ch (3D 07 C0), DTS-HD MA 8ch (5F 7E 03), DTS:X 8ch (5F 7E 01)
    public static readonly byte[] SadDts   = { 0x3D, 0x07, 0xC0 };
    public static readonly byte[] SadDtsHd = { 0x5F, 0x7E, 0x03 };
    public static readonly byte[] SadDtsX  = { 0x5F, 0x7E, 0x01 };

    public static byte[]? LoadEdidFile(string path)
    {
        if (!File.Exists(path)) return null;
        byte[] raw = File.ReadAllBytes(path);
        if (raw.Length >= 256 && raw[0] == 0x00 && raw[1] == 0xFF && raw[2] == 0xFF)
            return raw;
        // Samsung /lib/firmware/hdmiedid/4K_1/* stores uppercase ASCII hex (e.g. 1024 chars = 512 bytes)
        string txt = Encoding.ASCII.GetString(raw).Trim();
        var hex = new StringBuilder(txt.Length);
        for (int i = 0; i < txt.Length; i++)
        {
            char c = txt[i];
            if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))
                hex.Append(c);
        }
        if (hex.Length < 512 || (hex.Length & 1) != 0) return null;
        return Compat.FromHexString(hex.ToString());
    }

    // Pure managed reference implementation mirroring the exact ARMv7 vab_edid_rewrite_cta algorithm.
    public static EdidRewriteResult RewriteBlock1InPlace(byte[] edid)
    {
        var res = new EdidRewriteResult();
        if (edid == null || edid.Length < 256)
        {
            res.PathUsed = "noop-short-buffer";
            return res;
        }

        res.ProductId = BinaryPrimitives.ReadUInt16LittleEndian(edid.AsSpan(10, 2));
        Span<byte> b1 = edid.AsSpan(128, 128);
        if (b1[0] != 0x02 || b1[1] != 0x03)
        {
            res.PathUsed = "noop-not-cta861";
            return res;
        }
        byte dtdOff = b1[2];
        res.OrigDtdOff = dtdOff;
        res.NewDtdOff = dtdOff;
        if (dtdOff < 4 || dtdOff > 127)
        {
            res.PathUsed = "noop-bad-dtd-off";
            return res;
        }

        int adbOff = 0;
        int adbLen = 0;
        int vsdbOff = 0;
        int vsdbLen = 0;

        int pos = 4;
        while (pos < dtdOff)
        {
            byte hdr = b1[pos];
            int tag = (hdr >> 5) & 7;
            int blen = hdr & 0x1F;
            if (pos + 1 + blen > dtdOff)
            {
                res.PathUsed = "noop-corrupt-dbc";
                return res;
            }
            if (tag == 1 && adbOff == 0)
            {
                if (blen % 3 != 0)
                {
                    res.PathUsed = "noop-bad-adb-len";
                    return res;
                }
                adbOff = pos;
                adbLen = blen;
            }
            else if (tag == 3 && vsdbOff == 0 && blen >= 10 &&
                     b1[pos + 1] == 0x03 && b1[pos + 2] == 0x0C && b1[pos + 3] == 0x00)
            {
                vsdbOff = pos;
                vsdbLen = blen;
            }
            pos += 1 + blen;
        }
        if (pos != dtdOff)
        {
            res.PathUsed = "noop-dbc-misaligned";
            return res;
        }
        if (adbOff == 0)
        {
            res.PathUsed = "noop-no-adb";
            return res;
        }

        res.AdbOffset = adbOff;
        res.OrigAdbLen = adbLen;
        res.NewAdbLen = adbLen;

        bool hasDts = false;
        bool hasDtsHd = false;
        bool hasLpcmMch = false;
        int lpcm2Off = 0;

        for (int i = 0; i < adbLen; i += 3)
        {
            byte s0 = b1[adbOff + 1 + i];
            int fmt = (s0 >> 3) & 0x0F;
            int chM1 = s0 & 0x07;
            if (fmt == 7) hasDts = true;
            else if (fmt == 11) hasDtsHd = true;
            else if (fmt == 1)
            {
                if (chM1 >= 5) hasLpcmMch = true;
                else if (chM1 <= 1 && lpcm2Off == 0) lpcm2Off = adbOff + 1 + i;
            }
        }

        if (hasDts && hasDtsHd)
        {
            res.Valid = ComputeChecksumSum(b1) == 0;
            res.PathUsed = "already-patched";
            res.ChecksumSumAfter = ComputeChecksumSum(b1);
            return res;
        }

        // Walk 18-byte DTDs from dtdOff
        int endOfDtds = dtdOff;
        while (endOfDtds + 18 <= 127)
        {
            if (b1[endOfDtds] == 0 && b1[endOfDtds + 1] == 0) break;
            endOfDtds += 18;
        }
        for (int z = endOfDtds; z < 127; z++)
        {
            if (b1[z] != 0)
            {
                res.PathUsed = "noop-nonzero-tail";
                return res;
            }
        }
        int freePad = 127 - endOfDtds;
        res.OrigFreePad = freePad;
        res.NewFreePad = freePad;

        Span<byte> addBuf = stackalloc byte[9];
        int needBytes = 0;
        if (!hasDts)
        {
            SadDts.CopyTo(addBuf.Slice(needBytes, 3));
            needBytes += 3;
        }
        if (!hasDtsHd)
        {
            SadDtsHd.CopyTo(addBuf.Slice(needBytes, 3));
            needBytes += 3;
            SadDtsX.CopyTo(addBuf.Slice(needBytes, 3));
            needBytes += 3;
        }

        bool useOverwrite = false;
        int extraBytes = needBytes;

        if (freePad >= needBytes && adbLen + needBytes <= 31)
        {
            // Path A: Lossless insertion (e.g. HDMI 2.1FS with 10 free bytes)
            res.PathUsed = "lossless-2.1";
        }
        else
        {
            // Path B: Overwrite redundant 2ch LPCM if multi-channel LPCM is present, then trim VSDB HDMI_VIC if still short
            if (hasLpcmMch && lpcm2Off != 0 && needBytes >= 3)
            {
                useOverwrite = true;
                extraBytes = needBytes - 3;
            }
            if (adbLen + extraBytes > 31)
            {
                res.PathUsed = "noop-adb-overflow";
                return res;
            }
            if (freePad < extraBytes)
            {
                int deficit = extraBytes - freePad;
                if (vsdbOff == 0 || vsdbLen < 10)
                {
                    res.PathUsed = "noop-no-space-no-vsdb";
                    return res;
                }
                byte flags7 = b1[vsdbOff + 8];
                if ((flags7 & 0x20) == 0)
                {
                    res.PathUsed = "noop-vsdb-no-video";
                    return res;
                }
                int vicHdrRel = 10;
                if ((flags7 & 0x80) != 0) vicHdrRel += 2;
                if ((flags7 & 0x40) != 0) vicHdrRel += 2;
                if (vicHdrRel > vsdbLen)
                {
                    res.PathUsed = "noop-vsdb-truncated";
                    return res;
                }
                byte vicHdr = b1[vsdbOff + vicHdrRel];
                int vicLen = (vicHdr >> 5) & 7;
                if (vicLen < deficit || vicHdrRel + vicLen > vsdbLen)
                {
                    res.PathUsed = "noop-vsdb-short-vic";
                    return res;
                }

                int trimStart = vsdbOff + vicHdrRel + 1 + (vicLen - deficit);
                int trimEnd = trimStart + deficit;
                for (int i = trimEnd; i < endOfDtds; i++)
                    b1[i - deficit] = b1[i];
                for (int i = endOfDtds - deficit; i < endOfDtds; i++)
                    b1[i] = 0;

                b1[vsdbOff] = (byte)((3 << 5) | (vsdbLen - deficit));
                b1[vsdbOff + vicHdrRel] = (byte)(((vicLen - deficit) << 5) | (vicHdr & 0x1F));

                dtdOff = (byte)(dtdOff - deficit);
                endOfDtds -= deficit;
                freePad += deficit;
                if (vsdbOff < adbOff)
                {
                    adbOff -= deficit;
                    if (lpcm2Off > trimStart) lpcm2Off -= deficit;
                }
                res.VsdbTrimBytes = deficit;
            }
            res.PathUsed = "compact-2.0";
        }

        if (useOverwrite)
        {
            b1[lpcm2Off]     = addBuf[0];
            b1[lpcm2Off + 1] = addBuf[1];
            b1[lpcm2Off + 2] = addBuf[2];
            res.OverwroteLpcm2Ch = true;
        }

        int srcStart = useOverwrite ? 3 : 0;
        if (extraBytes > 0)
        {
            int adbEnd = adbOff + 1 + adbLen;
            for (int i = endOfDtds - 1; i >= adbEnd; i--)
                b1[i + extraBytes] = b1[i];
            for (int i = 0; i < extraBytes; i++)
                b1[adbEnd + i] = addBuf[srcStart + i];
            adbLen += extraBytes;
            b1[adbOff] = (byte)((1 << 5) | adbLen);
            dtdOff = (byte)(dtdOff + extraBytes);
            endOfDtds += extraBytes;
            freePad -= extraBytes;
        }

        b1[2] = dtdOff;
        int sum = 0;
        for (int i = 0; i < 127; i++) sum += b1[i];
        b1[127] = (byte)((-sum) & 0xFF);

        res.Modified = true;
        res.Valid = ComputeChecksumSum(b1) == 0;
        res.NewDtdOff = dtdOff;
        res.NewFreePad = freePad;
        res.NewAdbLen = adbLen;
        res.ChecksumSumAfter = ComputeChecksumSum(b1);
        return res;
    }

    public static byte ComputeChecksumSum(ReadOnlySpan<byte> block128)
    {
        int sum = 0;
        for (int i = 0; i < 128; i++) sum += block128[i];
        return (byte)(sum & 0xFF);
    }
}

internal static class HdmiKernelDiscovery
{
    public static HdmiDiscoveryPlan DiscoverFromFiles(
        string cmacPath,
        string sdpHdmiPath,
        string switchApiPath,
        string? edidDir = null)
    {
        var cmac = KoElfParser.ParseFile(cmacPath, out string cmacErr);
        if (cmac == null) return Fail("cmac-missing:" + cmacErr);
        if (!string.IsNullOrEmpty(cmacErr)) return Fail(cmacErr);

        var sdp = KoElfParser.ParseFile(sdpHdmiPath, out string sdpErr);
        if (sdp == null) return Fail("sdp-hdmi-missing:" + sdpErr);
        if (!string.IsNullOrEmpty(sdpErr)) return Fail(sdpErr);

        var api = KoElfParser.ParseFile(switchApiPath, out string apiErr);
        if (api == null) return Fail("switch-api-missing:" + apiErr);
        if (!string.IsNullOrEmpty(apiErr)) return Fail(apiErr);

        return DiscoverFromImages(cmac, sdp, api, edidDir);
    }

    public static HdmiDiscoveryPlan DiscoverFromImages(
        KoElfImage cmac,
        KoElfImage sdp,
        KoElfImage api,
        string? edidDir = null)
    {
        if (cmac.Is64Bit || cmac.Machine == KoElfImage.EM_AARCH64 ||
            sdp.Is64Bit || sdp.Machine == KoElfImage.EM_AARCH64 ||
            api.Is64Bit || api.Machine == KoElfImage.EM_AARCH64)
        {
            return Fail("unsupported-arch-aarch64");
        }
        if (cmac.Machine != KoElfImage.EM_ARM || sdp.Machine != KoElfImage.EM_ARM || api.Machine != KoElfImage.EM_ARM)
            return Fail("unsupported-arch");

        var plan = new HdmiDiscoveryPlan
        {
            CmacSha256 = cmac.Sha256,
            SdpHdmiSha256 = sdp.Sha256,
            SwitchApiSha256 = api.Sha256
        };

        // 1. Donor cmac.ko metadata & struct module offsets
        string? vermagic = cmac.GetModInfoValue("vermagic");
        if (string.IsNullOrWhiteSpace(vermagic))
            return Fail("cmac-no-vermagic");
        plan.Vermagic = vermagic;

        var thisModSec = cmac.FindSection(".gnu.linkonce.this_module");
        if (thisModSec == null || thisModSec.Size < 0x100 || thisModSec.Size > 0x1000)
            return Fail("cmac-no-this-module");
        plan.ThisModuleSize = thisModSec.Size;

        var thisModBytes = cmac.GetSectionSpan(thisModSec);
        string donorName = cmac.GetModInfoValue("name") ?? "cmac";
        int nameOff = FindAsciiString(thisModBytes, donorName);
        if (nameOff < 0)
            return Fail("cmac-this-module-name-not-found");
        plan.ThisModuleNameOffset = (uint)nameOff;

        var thisModRels = cmac.GetRelocationsForSection(thisModSec.Index);
        uint initOff = uint.MaxValue;
        uint exitOff = uint.MaxValue;
        foreach (var r in thisModRels)
        {
            if (r.RelType != KoElfImage.R_ARM_ABS32) continue;
            if (string.Equals(r.SymName, "init_module", StringComparison.Ordinal))
                initOff = r.Offset;
            else if (string.Equals(r.SymName, "cleanup_module", StringComparison.Ordinal))
                exitOff = r.Offset;
        }
        if (initOff == uint.MaxValue || exitOff == uint.MaxValue || initOff + 4 > thisModSec.Size || exitOff + 4 > thisModSec.Size)
            return Fail("cmac-this-module-relocs-missing");
        plan.ThisModuleInitOffset = initOff;
        plan.ThisModuleExitOffset = exitOff;

        // 2. One Connect static guard check on sdp_hdmi.ko
        if (sdp.HasSymbolPrefix("ocm_hdmi_"))
            return Fail("one-connect-unsupported");

        // 3. tztv_hdmi_switch_api.ko semantic discovery
        var apiTextSec = api.FindSection(".text");
        if (apiTextSec == null)
            return Fail("api-no-text");
        var apiText = api.GetSectionSpan(apiTextSec);
        var apiTextRels = api.GetRelocationsForSection(apiTextSec.Index);

        if (!api.HasExportedSymbol("tztv_hdmi_switch_get_audio_cap"))
            return Fail("api-anchor-not-exported");
        var apiAnchorSym = api.FindDefinedSymbol("tztv_hdmi_switch_get_audio_cap", apiTextSec.Index);
        if (apiAnchorSym == null)
            return Fail("api-anchor-missing");
        plan.ApiAnchorSymOff = apiAnchorSym.Value;

        // Locate primary TV WriteEDID via hdmi_switch_ops in .rel.data (fallback to WriteEDID calling ext_switch_WriteEdid + tztv_hdmi_soc_switch_set_edid)
        var writeEdidSyms = api.FindSymbolsByName("WriteEDID")
            .Where(s => !s.IsUndefined && s.Shndx == apiTextSec.Index && s.Size >= 0x40)
            .ToList();
        if (writeEdidSyms.Count == 0)
            return Fail("api-write-edid-missing");

        KoSymbol? primaryWriteEdid = null;
        var apiDataSec = api.FindSection(".data");
        var switchOpsSym = apiDataSec != null ? api.FindDefinedSymbol("hdmi_switch_ops", apiDataSec.Index) : null;
        if (apiDataSec != null && switchOpsSym != null && switchOpsSym.Size > 0)
        {
            var dataRels = api.GetRelocationsForSection(apiDataSec.Index);
            foreach (var dr in dataRels)
            {
                if (dr.Offset >= switchOpsSym.Value && dr.Offset < switchOpsSym.Value + switchOpsSym.Size &&
                    string.Equals(dr.SymName, "WriteEDID", StringComparison.Ordinal))
                {
                    primaryWriteEdid = writeEdidSyms.FirstOrDefault(s => s.Value == dr.SymValue);
                    if (primaryWriteEdid != null) break;
                }
            }
        }
        if (primaryWriteEdid == null)
        {
            // Fallback: pick WriteEDID containing both ext_switch_WriteEdid and tztv_hdmi_soc_switch_set_edid, else any calling tztv_hdmi_soc_switch_set_edid
            foreach (var cand in writeEdidSyms)
            {
                bool hasSoc = apiTextRels.Any(r => r.Offset >= cand.Value && r.Offset < cand.Value + cand.Size &&
                    r.RelType == KoElfImage.R_ARM_CALL && r.SymName == "tztv_hdmi_soc_switch_set_edid");
                bool hasExt = apiTextRels.Any(r => r.Offset >= cand.Value && r.Offset < cand.Value + cand.Size &&
                    r.RelType == KoElfImage.R_ARM_CALL && r.SymName == "ext_switch_WriteEdid");
                if (hasSoc && hasExt) { primaryWriteEdid = cand; break; }
            }
            primaryWriteEdid ??= writeEdidSyms.FirstOrDefault(cand =>
                apiTextRels.Any(r => r.Offset >= cand.Value && r.Offset < cand.Value + cand.Size &&
                    r.RelType == KoElfImage.R_ARM_CALL && r.SymName == "tztv_hdmi_soc_switch_set_edid"));
        }
        if (primaryWriteEdid == null)
            return Fail("api-soc-write-edid-not-found");

        var socSetEdidRel = apiTextRels.FirstOrDefault(r =>
            r.Offset >= primaryWriteEdid.Value &&
            r.Offset < primaryWriteEdid.Value + primaryWriteEdid.Size &&
            r.RelType == KoElfImage.R_ARM_CALL &&
            r.SymName == "tztv_hdmi_soc_switch_set_edid");
        if (socSetEdidRel == null || socSetEdidRel.Offset < primaryWriteEdid.Value + 16)
            return Fail("api-soc-set-edid-call-not-found");

        // Inspect up to 6 straight-line instructions immediately before `bl tztv_hdmi_soc_switch_set_edid`:
        // Expect reg-to-reg argument moves (e.g. mov r2, r4; mov r3, sb; mov r1, r7; mov r0, r8).
        // Scan backwards from the call site and stop at any branch/call or relocation so we stay strictly inside this basic block.
        int edidPtrReg = -1;
        int edidBlockCountReg = -1;
        uint hookOff = uint.MaxValue;
        uint hookInsn = 0;
        uint scanFloor = socSetEdidRel.Offset >= primaryWriteEdid.Value + 24 ? socSetEdidRel.Offset - 24 : primaryWriteEdid.Value;
        for (uint off = socSetEdidRel.Offset - 4; ; off -= 4)
        {
            if (off + 4 > (uint)apiText.Length) break;
            if (apiTextRels.Any(r => r.Offset == off)) break;
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(apiText.Slice((int)off, 4));
            uint op27_25 = (insn >> 25) & 0x7u;
            if (op27_25 == 0x5u || (insn & 0x0FFFFFF0u) == 0x012FFF10u || (insn & 0x0FFFFFF0u) == 0x012FFF30u)
                break; // branch / bl / bx / blx boundary
            if (TryDecodeArmMovReg(insn, out int rd, out int rm))
            {
                if (rd == 1 && rm >= 4 && rm <= 11 && edidPtrReg < 0)
                    edidPtrReg = rm;
                if (rd == 2 && rm >= 4 && rm <= 11 && edidBlockCountReg < 0)
                    edidBlockCountReg = rm;
                if (rd <= 3 && rm >= 4 && rm <= 11)
                {
                    // Prefer the earliest unconditional arg-move in the block (e.g. 0x10144 mov r2, r4)
                    hookOff = off;
                    hookInsn = insn;
                }
            }
            if (off <= scanFloor) break;
        }
        if (edidPtrReg < 0 || edidBlockCountReg < 0 || hookOff == uint.MaxValue)
            return Fail("api-write-edid-hook-site-mismatch");

        plan.WriteEdidFuncOff = primaryWriteEdid.Value;
        plan.WriteEdidHookOff = hookOff;
        plan.WriteEdidExpectedInsn = hookInsn;
        plan.EdidPtrReg = edidPtrReg;
        plan.EdidBlockCountReg = edidBlockCountReg;

        // 4. sdp_hdmi.ko semantic discovery
        var sdpTextSec = sdp.FindSection(".text");
        if (sdpTextSec == null)
            return Fail("sdp-no-text");
        var sdpText = sdp.GetSectionSpan(sdpTextSec);
        var sdpTextRels = sdp.GetRelocationsForSection(sdpTextSec.Index);

        if (!sdp.HasExportedSymbol("tztv_hdmi_stc_earc_arc_loopback_ctrl"))
            return Fail("no-loopback-symbol");
        var lpSym = sdp.FindDefinedSymbol("tztv_hdmi_stc_earc_arc_loopback_ctrl", sdpTextSec.Index);
        if (lpSym == null || lpSym.Size < 0x20 || lpSym.Value + lpSym.Size > (uint)sdpText.Length)
            return Fail("no-loopback-symbol");
        plan.SdpLoopbackSymOff = lpSym.Value;
        plan.HasHpdToggleSym = sdp.HasExportedSymbol("tztv_hdmi_soc_switch_request_hpd_toggle_w_time");

        // Decode tztv_hdmi_stc_earc_arc_loopback_ctrl to extract .LANCHOR0 movw/movt, drv->hrx offset (+0xb0c), and loopback flag offset (+0x22c24)
        uint movwOff = uint.MaxValue, movtOff = uint.MaxValue;
        uint movwMask = 0, movtMask = 0;
        int anchorReg = -1;
        uint drvHrxOff = uint.MaxValue;
        uint lpBaseImm = 0;
        uint lpFlagOff = uint.MaxValue;
        bool sawDerefAnchor = false;

        for (uint off = lpSym.Value; off + 4 <= lpSym.Value + lpSym.Size; off += 4)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(sdpText.Slice((int)off, 4));
            var rel = sdpTextRels.FirstOrDefault(r => r.Offset == off);
            if (rel != null && rel.RelType == KoElfImage.R_ARM_MOVW_ABS_NC && (insn & 0x0FF00000u) == 0x03000000u)
            {
                movwOff = off - lpSym.Value;
                movwMask = insn & 0xFFF0F000u;
                anchorReg = (int)((insn >> 12) & 0xF);
            }
            else if (rel != null && rel.RelType == KoElfImage.R_ARM_MOVT_ABS && (insn & 0x0FF00000u) == 0x03400000u)
            {
                movtOff = off - lpSym.Value;
                movtMask = insn & 0xFFF0F000u;
            }
            else if (anchorReg >= 0 && TryDecodeArmLdrImmPos(insn, out int ldrRd, out int ldrRn, out uint ldrImm))
            {
                if (!sawDerefAnchor && ldrRn == anchorReg && ldrImm == 0)
                {
                    sawDerefAnchor = true;
                    anchorReg = ldrRd;
                }
                else if (sawDerefAnchor && drvHrxOff == uint.MaxValue && ldrRn == anchorReg && ldrImm > 0)
                {
                    drvHrxOff = ldrImm;
                    anchorReg = ldrRd;
                }
            }
            else if (drvHrxOff != uint.MaxValue && TryDecodeArmAddImm(insn, out int addRd, out int addRn, out uint addImm))
            {
                if (addRn == anchorReg)
                {
                    lpBaseImm += addImm;
                    anchorReg = addRd;
                }
            }
            else if (drvHrxOff != uint.MaxValue && TryDecodeArmStrbImmPos(insn, out _, out int strRn, out uint strImm))
            {
                if (strRn == anchorReg && lpFlagOff == uint.MaxValue)
                    lpFlagOff = lpBaseImm + strImm;
            }
        }
        if (movwOff == uint.MaxValue || movtOff == uint.MaxValue || drvHrxOff == uint.MaxValue || lpFlagOff == uint.MaxValue ||
            movwOff >= 0x1000u || movtOff >= 0x1000u || drvHrxOff >= 0x1000u)
            return Fail("sdp-loopback-pattern-mismatch");

        plan.LoopbackMovwRelOff = movwOff;
        plan.LoopbackMovtRelOff = movtOff;
        plan.LoopbackMovwMaskPattern = movwMask;
        plan.LoopbackMovtMaskPattern = movtMask;
        plan.DrvHrxOffset = drvHrxOff;
        plan.EarcLoopbackFlagTotalOff = lpFlagOff;

        // Discover hrx_set_enable_arc_or_earc_hmon
        var hmonSym = sdp.FindDefinedSymbol("hrx_set_enable_arc_or_earc_hmon", sdpTextSec.Index);
        if (hmonSym == null || hmonSym.Value + 4 > (uint)sdpText.Length)
            return Fail("sdp-hmon-missing");
        plan.SdpHmonSymOff = hmonSym.Value;
        plan.ExpectedHmonInsn = BinaryPrimitives.ReadUInt32LittleEndian(sdpText.Slice((int)hmonSym.Value, 4));

        // Discover sdp_hdmi_earctx_set_state + earc_state field offset inside hrx
        var setStateSym = sdp.FindDefinedSymbol("sdp_hdmi_earctx_set_state", sdpTextSec.Index);
        if (setStateSym == null || setStateSym.Size < 0x28 || setStateSym.Value + setStateSym.Size > (uint)sdpText.Length)
            return Fail("sdp-earctx-set-state-missing");
        plan.SdpSetStateSymOff = setStateSym.Value;
        plan.ExpectedSetStateInsn = BinaryPrimitives.ReadUInt32LittleEndian(sdpText.Slice((int)setStateSym.Value, 4));

        if (!TryExtractHrxAddAndLoad(sdpText, setStateSym.Value, Math.Min(setStateSym.Size, 0x38u), isByteLoad: false,
                out uint stateBaseImm, out uint stateFieldOff))
            return Fail("sdp-earc-state-offset-mismatch");
        plan.HrxEarcStateBaseImm = stateBaseImm;
        plan.HrxEarcStateOff = stateFieldOff;

        // Discover sdp_hdmi_earctx_state_machine + is_halt_earc_state_machine byte offset inside hrx
        var smSym = sdp.FindDefinedSymbol("sdp_hdmi_earctx_state_machine", sdpTextSec.Index);
        if (smSym == null || smSym.Size < 0x28 || smSym.Value + smSym.Size > (uint)sdpText.Length)
            return Fail("sdp-earctx-sm-missing");
        if (!TryExtractHrxAddAndLoad(sdpText, smSym.Value, Math.Min(smSym.Size, 0x38u), isByteLoad: true,
                out uint haltBaseImm, out uint haltFieldOff))
            return Fail("sdp-halt-sm-offset-mismatch");
        plan.HrxHaltSmBaseImm = haltBaseImm;
        plan.HrxHaltSmOff = haltFieldOff;

        // Discover hrx->str_platform_type.is_ocl byte offset from sdp_swi_toggle_port_hpd_w_time prologue
        // (first `ldrb rX, [r0, #imm12]` with imm12 < 0x100; e.g. 0xa on PontusM)
        var hpdSwiSym = sdp.FindDefinedSymbol("sdp_swi_toggle_port_hpd_w_time", sdpTextSec.Index);
        if (hpdSwiSym != null && hpdSwiSym.Size >= 0x30 && hpdSwiSym.Value + hpdSwiSym.Size <= (uint)sdpText.Length)
        {
            uint scanEnd = Math.Min(hpdSwiSym.Value + hpdSwiSym.Size, hpdSwiSym.Value + 0x40u);
            for (uint off = hpdSwiSym.Value; off + 4 <= scanEnd; off += 4)
            {
                uint insn = BinaryPrimitives.ReadUInt32LittleEndian(sdpText.Slice((int)off, 4));
                if (TryDecodeArmLdrbImmPos(insn, out _, out int rn, out uint imm12) && rn == 0 && imm12 < 0x100)
                {
                    plan.HrxIsOclOffset = imm12;
                    plan.HasIsOclGuard = true;
                    break;
                }
            }
        }

        // Optional EDID firmware directory simulation check
        if (!string.IsNullOrEmpty(edidDir) && Directory.Exists(edidDir))
        {
            foreach (string sub in new[] { "2.0", "2.1FS" })
            {
                string subDir = Path.Combine(edidDir, sub);
                if (!Directory.Exists(subDir)) continue;
                for (int p = 1; p <= 4; p++)
                {
                    string f = Path.Combine(subDir, $"hdmi{p}");
                    if (!File.Exists(f)) continue;
                    byte[]? edid = CtaEdidRewriter.LoadEdidFile(f);
                    if (edid == null)
                    {
                        plan.EdidChecks.Add(new EdidTemplateCheck { RelativePath = $"{sub}/hdmi{p}", Ok = false, PathUsed = "load-failed" });
                        continue;
                    }
                    var r1 = CtaEdidRewriter.RewriteBlock1InPlace(edid);
                    byte[] copy = (byte[])edid.Clone();
                    var r2 = CtaEdidRewriter.RewriteBlock1InPlace(copy);
                    bool idem = !r2.Modified && r2.PathUsed == "already-patched" && copy.AsSpan().SequenceEqual(edid);
                    plan.EdidChecks.Add(new EdidTemplateCheck
                    {
                        RelativePath = $"{sub}/hdmi{p}",
                        Ok = r1.Valid && (r1.Modified || r1.PathUsed == "already-patched") && idem,
                        PathUsed = r1.PathUsed,
                        ProductIdHex = $"0x{r1.ProductId:x4}",
                        OrigFreePad = r1.OrigFreePad,
                        NewFreePad = r1.NewFreePad,
                        VsdbTrimBytes = r1.VsdbTrimBytes,
                        OverwroteLpcm2Ch = r1.OverwroteLpcm2Ch,
                        IdempotentOk = idem
                    });
                }
            }
        }

        string verShort = vermagic.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "unknown";
        plan.FirmwareKey = $"{verShort}:{plan.SdpHdmiSha256.Substring(0, 8)}:{plan.SwitchApiSha256.Substring(0, 8)}";
        plan.Ok = true;
        return plan;
    }

    private static HdmiDiscoveryPlan Fail(string reason) =>
        new HdmiDiscoveryPlan { Ok = false, FailClosedReason = reason };

    private static int FindAsciiString(ReadOnlySpan<byte> haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return -1;
        byte[] pat = Encoding.ASCII.GetBytes(needle + "\0");
        for (int i = 0; i <= haystack.Length - pat.Length; i++)
        {
            if (haystack.Slice(i, pat.Length).SequenceEqual(pat))
                return i;
        }
        return -1;
    }

    private static bool TryExtractHrxAddAndLoad(
        ReadOnlySpan<byte> text,
        uint funcOff,
        uint scanBytes,
        bool isByteLoad,
        out uint baseImm,
        out uint fieldOff)
    {
        baseImm = 0;
        fieldOff = 0;
        int baseReg = -1;
        for (uint off = funcOff; off + 4 <= funcOff + scanBytes && off + 4 <= (uint)text.Length; off += 4)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)off, 4));
            if (baseReg < 0 && TryDecodeArmAddImm(insn, out int addRd, out int addRn, out uint imm) && addRn == 0 && imm >= 0x1000)
            {
                baseReg = addRd;
                baseImm = imm;
            }
            else if (baseReg >= 0)
            {
                if (!isByteLoad && TryDecodeArmLdrImmPos(insn, out _, out int rn, out uint lImm) && rn == baseReg)
                {
                    fieldOff = lImm;
                    return true;
                }
                if (isByteLoad && TryDecodeArmLdrbImmPos(insn, out _, out int rnb, out uint lbImm) && rnb == baseReg)
                {
                    fieldOff = lbImm;
                    return true;
                }
            }
        }
        return false;
    }

    public static bool TryDecodeArmMovReg(uint insn, out int rd, out int rm)
    {
        if ((insn & 0xFFFF0FF0u) == 0xE1A00000u)
        {
            rd = (int)((insn >> 12) & 0xF);
            rm = (int)(insn & 0xF);
            return true;
        }
        rd = rm = 0;
        return false;
    }

    public static bool TryDecodeArmAddImm(uint insn, out int rd, out int rn, out uint imm)
    {
        if ((insn & 0x0FE00000u) == 0x02800000u)
        {
            rn = (int)((insn >> 16) & 0xF);
            rd = (int)((insn >> 12) & 0xF);
            uint imm8 = insn & 0xFFu;
            int rot = (int)(((insn >> 8) & 0xFu) * 2u);
            imm = rot == 0 ? imm8 : ((imm8 >> rot) | (imm8 << (32 - rot)));
            return true;
        }
        rd = rn = 0;
        imm = 0;
        return false;
    }

    public static bool TryDecodeArmLdrImmPos(uint insn, out int rd, out int rn, out uint imm12)
    {
        if ((insn & 0x0FF00000u) == 0x05900000u)
        {
            rn = (int)((insn >> 16) & 0xF);
            rd = (int)((insn >> 12) & 0xF);
            imm12 = insn & 0xFFFu;
            return true;
        }
        rd = rn = 0;
        imm12 = 0;
        return false;
    }

    public static bool TryDecodeArmLdrbImmPos(uint insn, out int rd, out int rn, out uint imm12)
    {
        if ((insn & 0x0FF00000u) == 0x05D00000u)
        {
            rn = (int)((insn >> 16) & 0xF);
            rd = (int)((insn >> 12) & 0xF);
            imm12 = insn & 0xFFFu;
            return true;
        }
        rd = rn = 0;
        imm12 = 0;
        return false;
    }

    public static bool TryDecodeArmStrbImmPos(uint insn, out int rd, out int rn, out uint imm12)
    {
        if ((insn & 0x0FF00000u) == 0x05C00000u)
        {
            rn = (int)((insn >> 16) & 0xF);
            rd = (int)((insn >> 12) & 0xF);
            imm12 = insn & 0xFFFu;
            return true;
        }
        rd = rn = 0;
        imm12 = 0;
        return false;
    }
}
