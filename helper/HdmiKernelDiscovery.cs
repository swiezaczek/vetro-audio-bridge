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

    // sdp_hdmi.ko loopback + DMAC re-acq + semaphore + HPD discovery (PontusM / RheaL / RheaM)
    public string SocTopology { get; set; } = "";    // "pontusm-hrx" | "rheal-direct" | "rheam-hsi-hrx"
    public uint SdpLoopbackSymOff { get; set; }      // tztv_hdmi_stc_earc_arc_loopback_ctrl
    public uint LoopbackMovwRelOff { get; set; }     // relative to SdpLoopbackSymOff
    public uint LoopbackMovtRelOff { get; set; }     // relative to SdpLoopbackSymOff
    public uint LoopbackMovwMaskPattern { get; set; } // e.g. 0xE3003000 (movw r3, #0)
    public uint LoopbackMovtMaskPattern { get; set; } // e.g. 0xE3403000 (movt r3, #0)
    public uint AnchorFieldOffset { get; set; }      // offset within .LANCHOR0 to drv handle (e.g. 0)
    public uint[] LoopbackHops { get; set; } = Array.Empty<uint>(); // 0=RheaL, 1=PontusM([0xb0c]), 2=RheaM([p_hsi, p_hrx])
    public int CtxHopCount { get; set; }             // hops from drv to ctx passed to hmon/set_state/sm/swi (0=RheaL, 1=PontusM/RheaM)
    public uint DrvHrxOffset { get; set; }           // legacy alias for LoopbackHops[0] (0 when 0 hops)
    public uint EarcLoopbackFlagTotalOff { get; set; } // e.g. 0x22c24 (relative to earcOwner)
    public uint SdpHmonSymOff { get; set; }          // hrx_set_enable_arc_or_earc_hmon
    public uint ExpectedHmonInsn { get; set; }
    public uint SdpSetStateSymOff { get; set; }      // sdp_hdmi_earctx_set_state
    public uint ExpectedSetStateInsn { get; set; }
    public uint HrxEarcStateTotalOff { get; set; }   // e.g. 0x229b0 (relative to earcOwner)
    public uint HrxEarcPortTotalOff { get; set; }    // e.g. 0x229a8 (earc_port_on_board, relative to earcOwner)
    public bool HasEarcPortGuard { get; set; }
    public uint HrxHaltSmTotalOff { get; set; }      // e.g. 0x22c1c (relative to earcOwner)
    public bool HasRhealAlsaSwDepFlag { get; set; }  // RheaL: g_dbg_is_earc_with_alsa_sw_dependency (inverted: 0=loopback, 1=stock ALSA)
    public uint RhealAlsaSwDepTotalOff { get; set; } // e.g. HrxHaltSmTotalOff + 1 on RheaL
    public bool HasStateMachineSem { get; set; }     // state_machine_thread_sem synchronization in vab_lp
    public int SemPtrHopOff { get; set; } = -1;      // -1 = direct ctx + SemTotalOff (PontusM), >=0 = *(ctx + SemPtrHopOff) + SemTotalOff (RheaL/RheaM)
    public uint SemTotalOff { get; set; }            // e.g. 0x22078 on PontusM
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

        var sdpRelMap = new Dictionary<uint, KoRelocation>(sdpTextRels.Count);
        foreach (var r in sdpTextRels)
            sdpRelMap[r.Offset] = r;

        if (!sdp.HasExportedSymbol("tztv_hdmi_stc_earc_arc_loopback_ctrl"))
            return Fail("no-loopback-symbol");
        var lpSym = sdp.FindDefinedSymbol("tztv_hdmi_stc_earc_arc_loopback_ctrl", sdpTextSec.Index);
        if (lpSym == null || lpSym.Size < 0x20 || lpSym.Value + lpSym.Size > (uint)sdpText.Length)
            return Fail("no-loopback-symbol");
        plan.SdpLoopbackSymOff = lpSym.Value;
        plan.HasHpdToggleSym = sdp.HasExportedSymbol("tztv_hdmi_soc_switch_request_hpd_toggle_w_time");

        // 4a. Symbolic ARMv7 register dataflow on tztv_hdmi_stc_earc_arc_loopback_ctrl:
        // Supports PontusM (1 hop: drv->p_hrx_core), RheaL (0 hops: gsthrx_handle_p), and RheaM (2 hops: drv->p_hsi->p_hrx),
        // including interleaved rpm_dev loads + bl tryuse calls and non-zero .LANCHOR0 field offsets.
        if (!TryAnalyzeLoopbackCtrl(sdpText, lpSym.Value, lpSym.Size, sdpRelMap,
                out uint movwOff, out uint movtOff, out uint movwMask, out uint movtMask,
                out uint anchorFieldOff, out uint[] lpHops, out uint lpFlagOff))
            return Fail("sdp-loopback-pattern-mismatch");

        plan.LoopbackMovwRelOff = movwOff;
        plan.LoopbackMovtRelOff = movtOff;
        plan.LoopbackMovwMaskPattern = movwMask;
        plan.LoopbackMovtMaskPattern = movtMask;
        plan.AnchorFieldOffset = anchorFieldOff;
        plan.LoopbackHops = lpHops;
        plan.DrvHrxOffset = lpHops.Length > 0 ? lpHops[0] : 0u;
        plan.EarcLoopbackFlagTotalOff = lpFlagOff;

        // 4b. Discover hrx_set_enable_arc_or_earc_hmon
        var hmonSym = sdp.FindDefinedSymbol("hrx_set_enable_arc_or_earc_hmon", sdpTextSec.Index);
        if (hmonSym == null || hmonSym.Value + 4 > (uint)sdpText.Length)
            return Fail("sdp-hmon-missing");
        plan.SdpHmonSymOff = hmonSym.Value;
        plan.ExpectedHmonInsn = BinaryPrimitives.ReadUInt32LittleEndian(sdpText.Slice((int)hmonSym.Value, 4));

        // 4c. Discover sdp_hdmi_earctx_set_state + earc_state + earc_port_on_board (and cross-validate ctx vs earcOwner topology)
        var setStateSym = sdp.FindDefinedSymbol("sdp_hdmi_earctx_set_state", sdpTextSec.Index);
        if (setStateSym == null || setStateSym.Size < 0x24 || setStateSym.Value + setStateSym.Size > (uint)sdpText.Length)
            return Fail("sdp-earctx-set-state-missing");
        plan.SdpSetStateSymOff = setStateSym.Value;
        plan.ExpectedSetStateInsn = BinaryPrimitives.ReadUInt32LittleEndian(sdpText.Slice((int)setStateSym.Value, 4));

        if (!TryAnalyzeSetState(sdpText, setStateSym.Value, Math.Min(setStateSym.Size, 0x100u), sdpRelMap,
                out int earcStateDerefOff, out uint earcStateTotalOff, out bool hasEarcPortGuard, out uint earcPortTotalOff))
            return Fail("sdp-earc-state-offset-mismatch");

        // Strict cross-validation between loopback hop chain and earctx_set_state arg0 (ctx) deref depth:
        // - RheaL:   0 hops, earcStateDerefOff < 0  => ctx == earcOwner == drv
        // - PontusM: 1 hop,  earcStateDerefOff < 0  => ctx == earcOwner == *(drv + hop0)
        // - RheaM:   2 hops, earcStateDerefOff == hop1 => ctx == *(drv + hop0) (p_hsi), earcOwner == *(ctx + hop1) (p_hrx)
        if (earcStateDerefOff < 0)
        {
            if (lpHops.Length > 1) return Fail("sdp-ctx-topology-mismatch");
            plan.CtxHopCount = lpHops.Length;
            plan.SocTopology = lpHops.Length == 0 ? "rheal-direct" : "pontusm-hrx";
        }
        else
        {
            if (lpHops.Length != 2 || lpHops[1] != (uint)earcStateDerefOff)
                return Fail("sdp-ctx-topology-mismatch");
            plan.CtxHopCount = 1;
            plan.SocTopology = "rheam-hsi-hrx";
        }
        plan.HrxEarcStateTotalOff = earcStateTotalOff;
        plan.HasEarcPortGuard = hasEarcPortGuard;
        plan.HrxEarcPortTotalOff = earcPortTotalOff;

        // 4d. Discover sdp_hdmi_earctx_state_machine + is_halt_earc_state_machine (must match earcStateDerefOff)
        //     On RheaL, also verify g_dbg_is_earc_with_alsa_sw_dependency (halt_sm + 1) because RheaL's eARC FSM gates
        //     HDMI-RX vs ALSA DMAC config on g_dbg_is_earc_with_alsa_sw_dependency instead of g_dbg_is_enable_earc_loopback!
        var smSym = sdp.FindDefinedSymbol("sdp_hdmi_earctx_state_machine", sdpTextSec.Index);
        if (smSym == null || smSym.Size < 0x20 || smSym.Value + smSym.Size > (uint)sdpText.Length)
            return Fail("sdp-earctx-sm-missing");
        bool isRhealDirect = plan.SocTopology == "rheal-direct";
        uint smScanBytes = isRhealDirect ? Math.Min(smSym.Size, 0x400u) : Math.Min(smSym.Size, 0x60u);
        if (!TryAnalyzeStateMachineFlags(sdpText, smSym.Value, smScanBytes, sdpRelMap, earcStateDerefOff,
                isRhealDirect, plan.EarcLoopbackFlagTotalOff,
                out uint haltSmTotalOff, out bool hasRhealAlsaSwDep, out uint rhealAlsaSwDepOff, out bool rhealUsesLpFlag))
            return Fail("sdp-halt-sm-offset-mismatch");
        if (isRhealDirect && !hasRhealAlsaSwDep && !rhealUsesLpFlag)
            return Fail("sdp-rheal-alsa-dep-mismatch");
        plan.HrxHaltSmTotalOff = haltSmTotalOff;
        plan.HasRhealAlsaSwDepFlag = hasRhealAlsaSwDep;
        plan.RhealAlsaSwDepTotalOff = rhealAlsaSwDepOff;

        // 4e. Discover state_machine_thread_sem + str_platform_type.is_ocl from sdp_swi_toggle_port_hpd_w_time
        // (with fallback to sta_hrx_processing_task / sdp_hdmi_rx_processing_task for state_machine_thread_sem).
        var hpdSwiSym = sdp.FindDefinedSymbol("sdp_swi_toggle_port_hpd_w_time", sdpTextSec.Index);
        bool semFound = false;
        int semPtrHopOff = -1;
        uint semTotalOff = 0;
        if (hpdSwiSym != null && hpdSwiSym.Size >= 0x28 && hpdSwiSym.Value + hpdSwiSym.Size <= (uint)sdpText.Length)
        {
            semFound = TryAnalyzeSwiSemAndOcl(sdpText, hpdSwiSym.Value, Math.Min(hpdSwiSym.Size, 0x180u), sdpRelMap,
                detectOcl: true, out semPtrHopOff, out semTotalOff, out bool hasOcl, out uint oclOff);
            if (hasOcl)
            {
                plan.HasIsOclGuard = true;
                plan.HrxIsOclOffset = oclOff;
            }
        }
        if (!semFound)
        {
            foreach (string taskSymName in new[] { "sta_hrx_processing_task", "sdp_hdmi_rx_processing_task" })
            {
                var taskSym = sdp.FindDefinedSymbol(taskSymName, sdpTextSec.Index);
                if (taskSym != null && taskSym.Size >= 0x30 && taskSym.Value + taskSym.Size <= (uint)sdpText.Length)
                {
                    if (TryAnalyzeSwiSemAndOcl(sdpText, taskSym.Value, Math.Min(taskSym.Size, 0x180u), sdpRelMap,
                            detectOcl: false, out semPtrHopOff, out semTotalOff, out _, out _))
                    {
                        semFound = true;
                        break;
                    }
                }
            }
        }
        if (!semFound)
            return Fail("sdp-sem-offset-mismatch");
        // Strict per-topology semaphore hop cross-check:
        // - PontusM: direct on sdp_hrx (semPtrHopOff < 0)
        // - RheaL:   indirect via hdmi_param->p_hrx (semPtrHopOff >= 0)
        // - RheaM:   indirect via p_hsi->p_hrx matching earcStateDerefOff (semPtrHopOff == earcStateDerefOff)
        if ((plan.SocTopology == "pontusm-hrx" && semPtrHopOff >= 0) ||
            (plan.SocTopology == "rheal-direct" && semPtrHopOff < 0) ||
            (earcStateDerefOff >= 0 && semPtrHopOff != earcStateDerefOff))
            return Fail("sdp-sem-topology-mismatch");
        plan.HasStateMachineSem = true;
        plan.SemPtrHopOff = semPtrHopOff;
        plan.SemTotalOff = semTotalOff;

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

    private sealed class LpRegTrack
    {
        public int Stage; // 1=AnchorMovw, 2=AnchorFull, 3=DerefChain
        public uint MovwOff, MovtOff, MovwMask, MovtMask;
        public string AnchorSym = "";
        public uint AnchorFieldOff;
        public readonly List<uint> Hops = new();
        public uint AddOff;

        public LpRegTrack Clone()
        {
            var c = new LpRegTrack
            {
                Stage = Stage, MovwOff = MovwOff, MovtOff = MovtOff, MovwMask = MovwMask, MovtMask = MovtMask,
                AnchorSym = AnchorSym, AnchorFieldOff = AnchorFieldOff, AddOff = AddOff
            };
            c.Hops.AddRange(Hops);
            return c;
        }
    }

    private static bool TryAnalyzeLoopbackCtrl(
        ReadOnlySpan<byte> text,
        uint funcOff,
        uint funcSize,
        Dictionary<uint, KoRelocation> relMap,
        out uint movwOff,
        out uint movtOff,
        out uint movwMask,
        out uint movtMask,
        out uint anchorFieldOff,
        out uint[] hops,
        out uint flagTotalOff)
    {
        movwOff = movtOff = movwMask = movtMask = anchorFieldOff = flagTotalOff = 0;
        hops = Array.Empty<uint>();

        var regs = new LpRegTrack?[13];
        var isEarcVal = new bool[13];
        var isEnableVal = new bool[13];
        isEarcVal[0] = true;   // arg0 = is_earc
        isEnableVal[1] = true; // arg1 = is_loopback_enable

        // Track `cmp is_earc, #0` + optional forward `beq`/`bne` branch polarity so both predicated
        // (`strbne`/`strbeq`) and branched (`bne .Learc; strb [arc]; b .Lout; .Learc: strb [earc]`) GCC layouts work.
        bool flagsHoldIsEarc = false;
        uint earcOnlyFrom = 0; // when non-zero, offsets < earcOnlyFrom after bne are the ARC-else path
        uint arcOnlyFrom = 0;  // when non-zero, offsets >= arcOnlyFrom after beq are the ARC-else path

        LpRegTrack? bestTarget = null;
        uint bestFlagOff = uint.MaxValue;
        bool bestWasNe = false;

        uint end = Math.Min(funcOff + funcSize, (uint)text.Length);
        for (uint off = funcOff; off + 4 <= end; off += 4)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)off, 4));
            uint cond = (insn >> 28) & 0xFu;
            relMap.TryGetValue(off, out var rel);

            if (rel != null && rel.RelType == KoElfImage.R_ARM_CALL)
            {
                for (int i = 0; i <= 3; i++) { regs[i] = null; isEarcVal[i] = false; isEnableVal[i] = false; }
                regs[12] = null; isEarcVal[12] = false; isEnableVal[12] = false;
                flagsHoldIsEarc = false;
                continue;
            }
            if (rel != null && rel.RelType == KoElfImage.R_ARM_MOVW_ABS_NC && cond == 0xEu && (insn & 0x0FF00000u) == 0x03000000u)
            {
                int rd = (int)((insn >> 12) & 0xF);
                if (rd < 13)
                {
                    regs[rd] = new LpRegTrack
                    {
                        Stage = 1,
                        MovwOff = off - funcOff,
                        MovwMask = insn & 0xFFF0F000u,
                        AnchorSym = rel.SymName
                    };
                    isEarcVal[rd] = false;
                    isEnableVal[rd] = false;
                }
                continue;
            }
            if (rel != null && rel.RelType == KoElfImage.R_ARM_MOVT_ABS && cond == 0xEu && (insn & 0x0FF00000u) == 0x03400000u)
            {
                int rd = (int)((insn >> 12) & 0xF);
                if (rd < 13 && regs[rd] != null && regs[rd]!.Stage == 1 &&
                    string.Equals(regs[rd]!.AnchorSym, rel.SymName, StringComparison.Ordinal))
                {
                    regs[rd]!.Stage = 2;
                    regs[rd]!.MovtOff = off - funcOff;
                    regs[rd]!.MovtMask = insn & 0xFFF0F000u;
                }
                continue;
            }
            if (rel != null) continue;

            // Detect conditional forward branch immediately reflecting `cmp is_earc, #0`
            if (flagsHoldIsEarc && (cond == 0x0u || cond == 0x1u) && (insn & 0x0F000000u) == 0x0A000000u)
            {
                int imm24 = (int)(insn & 0x00FFFFFFu);
                if ((imm24 & 0x00800000) != 0) imm24 |= unchecked((int)0xFF000000);
                long target = (long)off + 8L + (long)imm24 * 4L;
                if (target > off && target < end)
                {
                    if (cond == 0x0u && arcOnlyFrom == 0) arcOnlyFrom = (uint)target;       // beq .Larc
                    else if (cond == 0x1u && earcOnlyFrom == 0) earcOnlyFrom = (uint)target; // bne .Learc
                }
                continue;
            }

            if (TryDecodeArmStrbImmPos(insn, out int stRt, out int stRn, out uint stImm))
            {
                // Accept strbne (is_earc != 0) or unconditional strb in the eARC branch; reject strbeq and ARC-else branch
                bool inArcElseBranch = (earcOnlyFrom != 0 && off < earcOnlyFrom) || (arcOnlyFrom != 0 && off >= arcOnlyFrom);
                if ((cond == 0x1u || (cond == 0xEu && !inArcElseBranch)) && stRn < 13 && stRt < 13 &&
                    regs[stRn] != null && regs[stRn]!.Stage == 3 && isEnableVal[stRt] &&
                    regs[stRn]!.Hops.Count <= 2)
                {
                    bool isNe = cond == 0x1u;
                    if (bestTarget == null || (isNe && !bestWasNe))
                    {
                        bestTarget = regs[stRn]!.Clone();
                        bestFlagOff = regs[stRn]!.AddOff + stImm;
                        bestWasNe = isNe;
                    }
                }
                continue;
            }

            if (cond != 0xEu) continue;

            // Track `cmp rX, #0` (0xE35X0000) or `tst rX, #imm` (0xE31X00XX) on is_earc
            if ((insn & 0xFFF0FFFFu) == 0xE3500000u || (insn & 0xFFF0FF00u) == 0xE3100000u)
            {
                int rn = (int)((insn >> 16) & 0xF);
                flagsHoldIsEarc = rn < 13 && isEarcVal[rn];
                continue;
            }
            if ((insn & 0x0C100000u) == 0x00100000u)
                flagsHoldIsEarc = false; // any other S=1 data-processing instruction clobbers CPSR flags

            if (TryDecodeArmMovReg(insn, out int movRd, out int movRm))
            {
                if (movRd < 13)
                {
                    regs[movRd] = movRm < 13 ? regs[movRm]?.Clone() : null;
                    isEarcVal[movRd] = movRm < 13 && isEarcVal[movRm];
                    isEnableVal[movRd] = movRm < 13 && isEnableVal[movRm];
                }
            }
            else if (TryDecodeArmLdrImmPos(insn, out int ldrRd, out int ldrRn, out uint ldrImm))
            {
                if (ldrRd < 13)
                {
                    var src = ldrRn < 13 ? regs[ldrRn] : null;
                    if (src != null && src.Stage == 2 && ldrImm < 0x1000u)
                    {
                        var nxt = src.Clone();
                        nxt.Stage = 3;
                        nxt.AnchorFieldOff = ldrImm;
                        regs[ldrRd] = nxt;
                    }
                    else if (src != null && src.Stage == 3 && src.AddOff == 0 && src.Hops.Count < 2 && ldrImm < 0x1000u)
                    {
                        var nxt = src.Clone();
                        nxt.Hops.Add(ldrImm);
                        regs[ldrRd] = nxt;
                    }
                    else
                    {
                        regs[ldrRd] = null;
                    }
                    isEarcVal[ldrRd] = false;
                    isEnableVal[ldrRd] = false;
                }
            }
            else if (TryDecodeArmAddImm(insn, out int addRd, out int addRn, out uint addImm))
            {
                if (addRd < 13)
                {
                    var src = addRn < 13 ? regs[addRn] : null;
                    if (src != null && src.Stage == 3)
                    {
                        var nxt = src.Clone();
                        nxt.AddOff += addImm;
                        regs[addRd] = nxt;
                    }
                    else
                    {
                        regs[addRd] = null;
                    }
                    isEarcVal[addRd] = false;
                    isEnableVal[addRd] = false;
                }
            }
            else if (TryGetArmDestRegToInvalidate(insn, out int clobRd) && clobRd < 13)
            {
                regs[clobRd] = null;
                isEarcVal[clobRd] = false;
                isEnableVal[clobRd] = false;
            }
        }

        if (bestTarget == null || bestFlagOff == uint.MaxValue ||
            bestTarget.MovwOff >= 0x1000u || bestTarget.MovtOff >= 0x1000u || bestTarget.AnchorFieldOff >= 0x1000u)
            return false;

        movwOff = bestTarget.MovwOff;
        movtOff = bestTarget.MovtOff;
        movwMask = bestTarget.MovwMask;
        movtMask = bestTarget.MovtMask;
        anchorFieldOff = bestTarget.AnchorFieldOff;
        hops = bestTarget.Hops.ToArray();
        flagTotalOff = bestFlagOff;
        return true;
    }

    private struct CtxReg
    {
        public bool Valid;
        public bool IsLoadedVal; // true if produced by ldr from CtxPtr (could be scalar field OR 1st pointer hop p_hrx)
        public int DerefOff;     // -1 = direct from r0 (ctx), >=0 = *(r0 + DerefOff)
        public uint AddOff;      // accumulated byte offset from base (or loaded field offset when IsLoadedVal)
    }

    private static bool TryGetArmDestRegToInvalidate(uint insn, out int rd)
    {
        rd = -1;
        // MUL / MLA: Rd is in bits [19:16]
        if ((insn & 0x0FE000F0u) == 0x00000090u || (insn & 0x0FE000F0u) == 0x00200090u)
        {
            rd = (int)((insn >> 16) & 0xF);
            return true;
        }
        // Halfword/signed loads (ldrh/ldrsb/ldrsh): L=1, bits[27:25]=000, bit7=1, bit4=1
        if ((insn & 0x0E100090u) == 0x00100090u)
        {
            rd = (int)((insn >> 12) & 0xF);
            return true;
        }
        // Data-processing / MOVW / MOVT / MRS: bits[27:26]=00
        if ((insn & 0x0C000000u) == 0x00000000u)
        {
            uint op = (insn >> 21) & 0xFu;
            bool sBit = ((insn >> 20) & 1u) != 0;
            // Exclude TST/TEQ/CMP/CMN (op 8..11 with S=1); MOVW (op=8, S=0) and MOVT (op=10, S=0) MUST invalidate Rd!
            if (op >= 8u && op <= 11u && sBit)
                return false;
            // Exclude BX/BLX/MSR (non-register-writing op 8..11 with I=0 and bits[7:4]!=0 or MSR bit21=1)
            if (op >= 8u && op <= 11u && ((insn >> 25) & 1u) == 0 && (op == 9u || op == 11u))
                return false;
            rd = (int)((insn >> 12) & 0xF);
            return true;
        }
        // Single-data-transfer loads (LDR/LDRB, imm or reg, + or - offset): bits[27:26]=01, L=1
        if ((insn & 0x0C100000u) == 0x04100000u)
        {
            rd = (int)((insn >> 12) & 0xF);
            return true;
        }
        return false;
    }

    private static void StepCtxTracker(uint insn, CtxReg[] regs, bool[]? trackRegArg = null)
    {
        if ((insn >> 28) != 0xEu) return;

        if (TryDecodeArmMovReg(insn, out int movRd, out int movRm))
        {
            if (movRd < 13)
            {
                regs[movRd] = movRm < 13 ? regs[movRm] : default;
                if (trackRegArg != null) trackRegArg[movRd] = movRm < 13 && trackRegArg[movRm];
            }
            return;
        }
        if (TryDecodeArmAddImm(insn, out int addRd, out int addRn, out uint addImm))
        {
            if (addRd < 13)
            {
                var s = addRn < 13 ? regs[addRn] : default;
                if (s.Valid && !s.IsLoadedVal)
                    regs[addRd] = new CtxReg { Valid = true, IsLoadedVal = false, DerefOff = s.DerefOff, AddOff = s.AddOff + addImm };
                else if (s.Valid && s.IsLoadedVal && s.DerefOff < 0 && s.AddOff < 0x1000u)
                    regs[addRd] = new CtxReg { Valid = true, IsLoadedVal = false, DerefOff = (int)s.AddOff, AddOff = addImm };
                else
                    regs[addRd] = default;
                if (trackRegArg != null) trackRegArg[addRd] = false;
            }
            return;
        }
        if (TryDecodeArmLdrImmPos(insn, out int ldrRd, out int ldrRn, out uint ldrImm))
        {
            if (ldrRd < 13)
            {
                var s = ldrRn < 13 ? regs[ldrRn] : default;
                if (s.Valid && !s.IsLoadedVal)
                    regs[ldrRd] = new CtxReg { Valid = true, IsLoadedVal = true, DerefOff = s.DerefOff, AddOff = s.AddOff + ldrImm };
                else if (s.Valid && s.IsLoadedVal && s.DerefOff < 0 && s.AddOff < 0x1000u)
                    regs[ldrRd] = new CtxReg { Valid = true, IsLoadedVal = true, DerefOff = (int)s.AddOff, AddOff = ldrImm };
                else
                    regs[ldrRd] = default;
                if (trackRegArg != null) trackRegArg[ldrRd] = false;
            }
            return;
        }
        if (TryGetArmDestRegToInvalidate(insn, out int clobRd) && clobRd < 13)
        {
            regs[clobRd] = default;
            if (trackRegArg != null) trackRegArg[clobRd] = false;
        }
    }

    private static bool TryAnalyzeSetState(
        ReadOnlySpan<byte> text,
        uint funcOff,
        uint scanBytes,
        Dictionary<uint, KoRelocation> relMap,
        out int earcStateDerefOff,
        out uint earcStateTotalOff,
        out bool hasEarcPortGuard,
        out uint earcPortTotalOff)
    {
        earcStateDerefOff = -1;
        earcStateTotalOff = 0;
        hasEarcPortGuard = false;
        earcPortTotalOff = 0;

        var regs = new CtxReg[13];
        regs[0] = new CtxReg { Valid = true, IsLoadedVal = false, DerefOff = -1, AddOff = 0 };
        var isStateArg = new bool[13];
        isStateArg[1] = true;

        bool foundState = false;
        uint end = Math.Min(funcOff + scanBytes, (uint)text.Length);
        for (uint off = funcOff; off + 4 <= end; off += 4)
        {
            if (relMap.TryGetValue(off, out var rel))
            {
                if (rel.RelType == KoElfImage.R_ARM_CALL)
                {
                    for (int i = 0; i <= 3; i++) { regs[i] = default; isStateArg[i] = false; }
                    regs[12] = default; isStateArg[12] = false;
                }
                else if (rel.RelType == KoElfImage.R_ARM_MOVW_ABS_NC || rel.RelType == KoElfImage.R_ARM_MOVT_ABS)
                {
                    uint rwInsn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)off, 4));
                    int rd = (int)((rwInsn >> 12) & 0xF);
                    if (rd < 13) { regs[rd] = default; isStateArg[rd] = false; }
                }
                continue; // skips jump-table R_ARM_ABS32 words and movw/movt
            }
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)off, 4));
            uint cond = (insn >> 28) & 0xFu;
            if (cond == 0xFu) continue;

            // Verify earc_port_on_board load (earc_state_off - 8) — allow conditional ldr (e.g. ldreq in RheaL's else arm)
            if (foundState && !hasEarcPortGuard && earcStateTotalOff >= 8 &&
                TryDecodeArmLdrImmPos(insn, out _, out int pRn, out uint pImm) && pRn < 13)
            {
                var s = regs[pRn];
                int candDeref = -2;
                uint candOff = 0;
                if (s.Valid && !s.IsLoadedVal)
                {
                    candDeref = s.DerefOff;
                    candOff = s.AddOff + pImm;
                }
                else if (s.Valid && s.IsLoadedVal && s.DerefOff < 0 && s.AddOff < 0x1000u)
                {
                    candDeref = (int)s.AddOff;
                    candOff = pImm;
                }
                if (candDeref == earcStateDerefOff && candOff == earcStateTotalOff - 8)
                {
                    hasEarcPortGuard = true;
                    earcPortTotalOff = candOff;
                }
            }

            if (cond != 0xEu) continue;

            // Check `cmp rn, rm` matching loaded earc_state against arg1 (state)
            if (!foundState && (insn & 0xFFF0FFF0u) == 0xE1500000u)
            {
                int rn = (int)((insn >> 16) & 0xF);
                int rm = (int)(insn & 0xF);
                if (rn < 13 && rm < 13)
                {
                    if (regs[rn].Valid && regs[rn].IsLoadedVal && isStateArg[rm])
                    {
                        foundState = true;
                        earcStateDerefOff = regs[rn].DerefOff;
                        earcStateTotalOff = regs[rn].AddOff;
                    }
                    else if (regs[rm].Valid && regs[rm].IsLoadedVal && isStateArg[rn])
                    {
                        foundState = true;
                        earcStateDerefOff = regs[rm].DerefOff;
                        earcStateTotalOff = regs[rm].AddOff;
                    }
                }
                continue;
            }

            StepCtxTracker(insn, regs, isStateArg);
        }
        return foundState;
    }

    private static bool TryAnalyzeStateMachineFlags(
        ReadOnlySpan<byte> text,
        uint funcOff,
        uint scanBytes,
        Dictionary<uint, KoRelocation> relMap,
        int expectedDerefOff,
        bool checkRhealAlsaSwDep,
        uint earcLoopbackFlagOff,
        out uint haltTotalOff,
        out bool hasRhealAlsaSwDep,
        out uint rhealAlsaSwDepOff,
        out bool rhealUsesLpFlag)
    {
        haltTotalOff = 0;
        hasRhealAlsaSwDep = false;
        rhealAlsaSwDepOff = 0;
        rhealUsesLpFlag = false;

        bool foundHalt = false;
        var regs = new CtxReg[13];
        regs[0] = new CtxReg { Valid = true, IsLoadedVal = false, DerefOff = -1, AddOff = 0 };

        uint end = Math.Min(funcOff + scanBytes, (uint)text.Length);
        for (uint off = funcOff; off + 4 <= end; off += 4)
        {
            if (relMap.TryGetValue(off, out var rel))
            {
                if (rel.RelType == KoElfImage.R_ARM_CALL)
                {
                    for (int i = 0; i <= 3; i++) regs[i] = default;
                    regs[12] = default;
                }
                else if (rel.RelType == KoElfImage.R_ARM_MOVW_ABS_NC || rel.RelType == KoElfImage.R_ARM_MOVT_ABS)
                {
                    uint rwInsn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)off, 4));
                    int rd = (int)((rwInsn >> 12) & 0xF);
                    if (rd < 13) regs[rd] = default;
                }
                continue;
            }
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)off, 4));
            uint cond = (insn >> 28) & 0xFu;
            if (cond == 0xFu) continue;

            if (TryDecodeArmLdrbImmPos(insn, out _, out int rn, out uint imm12) && rn < 13)
            {
                var s = regs[rn];
                uint? candOff = null;
                if (s.Valid && !s.IsLoadedVal && s.DerefOff == expectedDerefOff)
                    candOff = s.AddOff + imm12;
                else if (s.Valid && s.IsLoadedVal && s.DerefOff < 0 && (int)s.AddOff == expectedDerefOff)
                    candOff = imm12;

                if (candOff.HasValue)
                {
                    if (!foundHalt && cond == 0xEu)
                    {
                        foundHalt = true;
                        haltTotalOff = candOff.Value;
                        if (!checkRhealAlsaSwDep) return true;
                    }
                    else if (foundHalt && checkRhealAlsaSwDep)
                    {
                        if (candOff.Value == haltTotalOff + 1)
                        {
                            hasRhealAlsaSwDep = true;
                            rhealAlsaSwDepOff = candOff.Value;
                            return true;
                        }
                        if (candOff.Value == earcLoopbackFlagOff)
                        {
                            rhealUsesLpFlag = true;
                        }
                    }
                }
            }
            StepCtxTracker(insn, regs);
        }
        return foundHalt;
    }

    private static bool TryAnalyzeSwiSemAndOcl(
        ReadOnlySpan<byte> text,
        uint funcOff,
        uint scanBytes,
        Dictionary<uint, KoRelocation> relMap,
        bool detectOcl,
        out int semPtrHopOff,
        out uint semTotalOff,
        out bool hasOcl,
        out uint oclOff)
    {
        semPtrHopOff = -1;
        semTotalOff = 0;
        hasOcl = false;
        oclOff = 0;

        var regs = new CtxReg[13];
        regs[0] = new CtxReg { Valid = true, IsLoadedVal = false, DerefOff = -1, AddOff = 0 };

        uint end = Math.Min(funcOff + scanBytes, (uint)text.Length);
        for (uint off = funcOff; off + 4 <= end; off += 4)
        {
            if (relMap.TryGetValue(off, out var rel))
            {
                if (rel.RelType == KoElfImage.R_ARM_CALL)
                {
                    if (string.Equals(rel.SymName, "down_interruptible", StringComparison.Ordinal) ||
                        string.Equals(rel.SymName, "down", StringComparison.Ordinal))
                    {
                        var r0 = regs[0];
                        if (r0.Valid && !r0.IsLoadedVal)
                        {
                            semPtrHopOff = r0.DerefOff;
                            semTotalOff = r0.AddOff;
                            return true;
                        }
                        if (r0.Valid && r0.IsLoadedVal && r0.DerefOff < 0 && r0.AddOff < 0x1000u)
                        {
                            semPtrHopOff = (int)r0.AddOff;
                            semTotalOff = 0;
                            return true;
                        }
                        return false;
                    }
                    for (int i = 0; i <= 3; i++) regs[i] = default;
                    regs[12] = default;
                }
                else if (rel.RelType == KoElfImage.R_ARM_MOVW_ABS_NC || rel.RelType == KoElfImage.R_ARM_MOVT_ABS)
                {
                    uint rwInsn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)off, 4));
                    int rd = (int)((rwInsn >> 12) & 0xF);
                    if (rd < 13) regs[rd] = default;
                }
                continue;
            }
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)off, 4));
            if ((insn >> 28) != 0xEu) continue;

            if (detectOcl && !hasOcl && TryDecodeArmLdrbImmPos(insn, out _, out int rn, out uint imm12) &&
                rn < 13 && regs[rn].Valid && !regs[rn].IsLoadedVal && regs[rn].DerefOff < 0 && regs[rn].AddOff == 0 && imm12 < 0x200u)
            {
                hasOcl = true;
                oclOff = imm12;
            }
            StepCtxTracker(insn, regs);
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
