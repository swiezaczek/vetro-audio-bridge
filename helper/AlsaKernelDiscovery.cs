using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace AudioBridge;

internal sealed class AlsaDiscoveryPlan
{
    public bool Ok { get; set; }
    public string FailClosedReason { get; set; } = "";
    public string FirmwareKey { get; set; } = "";
    public string Vermagic { get; set; } = "";
    public string CmacSha256 { get; set; } = "";
    public string SdpAlsaSha256 { get; set; } = "";
    public string SdpHdmiSha256 { get; set; } = "";

    // Donor cmac.ko struct module layout
    public uint ThisModuleSize { get; set; }
    public uint ThisModuleNameOffset { get; set; }
    public uint ThisModuleInitOffset { get; set; }
    public uint ThisModuleExitOffset { get; set; }

    // sdp_alsa.ko .text anchor & function offsets (all verified 0xe1a0c00d prologue)
    public uint AnchorSymOff { get; set; }               // sdp_audio_compr_init (exported)
    public uint ExpectedPrologueInsn { get; set; } = 0xE1A0C00Du;
    public bool HasAeGetCodecExport { get; set; }

    public uint AudioRegAddrGetOff { get; set; }
    public uint AeOpenOff { get; set; }
    public uint AeStartOff { get; set; }
    public uint AeStopOff { get; set; }
    public uint AePauseOff { get; set; }
    public uint AeResumeOff { get; set; }
    public uint AeCloseOff { get; set; }
    public uint AeSetPortOff { get; set; }
    public uint TrySetDecUseOff { get; set; }
    public uint ReleaseDecUseOff { get; set; }

    public uint AioOpenOff { get; set; }
    public uint AioCloseOff { get; set; }
    public uint AioStartI2sOff { get; set; }
    public uint AioStopI2sOutOff { get; set; }
    public uint AioStartI2sOutOff { get; set; }
    public uint AioGetI2sOutParamOff { get; set; }
    public uint AioStartI2sInOff { get; set; }
    public uint AioStopI2sInOff { get; set; }
    public uint AioGetI2sInParamOff { get; set; }

    public uint InfoUpdateToEarcTxOff { get; set; }
    public uint DigitalOutTypeUpdateOff { get; set; }
    public uint DigitalOutRestartOff { get; set; }
    public uint LldAioDmaSetOff { get; set; }
    public uint LldAioDmaGetOff { get; set; }
    public uint LldAioI2sSetOff { get; set; }
    public uint LldAioI2sRxBsModeSetOff { get; set; }
    public uint SndHwReadlOff { get; set; }
    public uint SndHwWritelOff { get; set; }
    public uint LldAioI2sRxDmaIntOff { get; set; }
    public uint LldAioIsrDisableOff { get; set; }
    public uint LldAioSetLoopBackOff { get; set; }
    public uint HdmiInInfoOff { get; set; }
    public uint SetMchPcmChNumOff { get; set; }
    public uint GetMchPcmChNumOff { get; set; }

    // spdif_out_format_get (.text) -> movw/movt to .data .LANCHOR1 -> spdif_bypass_mode & prev_spdif_bypass_mode
    public uint SpdifOutFormatGetOff { get; set; }
    public uint SpdifMovwRelOff { get; set; }
    public uint SpdifMovtRelOff { get; set; }
    public uint SpdifMovwMaskPattern { get; set; }
    public uint SpdifMovtMaskPattern { get; set; }
    public uint SpdifBypassRelOff { get; set; }          // e.g. 0x94 from .LANCHOR1
    public uint PrevSpdifBypassRelOff { get; set; }      // e.g. 0x28 from .LANCHOR1

    // sdp_hdmi.ko runtime hrx / OCL / V3 Channel Status (0x4020 & 0x3910) discovery
    public bool HasHdmiV3Info { get; set; }
    public uint EarcInfoMovwRelOff { get; set; }         // relative to tztv_hdmi_soc_alsa_set_earc_audio_info
    public uint EarcInfoMovtRelOff { get; set; }
    public uint EarcInfoMovwMaskPattern { get; set; }
    public uint EarcInfoMovtMaskPattern { get; set; }
    public uint DrvHrxOffset { get; set; } = 0xB0Cu;
    public uint HrxIsOclOffset { get; set; } = 0xAu;
    public uint HrxEarcStateOffset { get; set; } = 0x229B0u;
    public uint HrxSubf2Offset { get; set; } = 0x22C26u;
    public uint HrxHdmiRegsOffset { get; set; } = 0x22E04u;
    public uint HdmiCsSubf1RegOff { get; set; } = 0x4020u;
    public uint HdmiCsSubf2RegOff { get; set; } = 0x3910u;

    // PontusM audio DRAM ring & VirReg layout (verified in Ghidra & live Step 0)
    public uint RingDec0HbrOffset { get; set; } = 0x22E3000u;
    public uint RingDec0HbrSize { get; set; } = 0x1C2000u; // 30 * 61440 B = 1.8 MiB
    public uint RingOutEncMatOffset { get; set; } = 0x28B0000u;
    public uint RingOutEncMatSize { get; set; } = 0x78000u; // 8 * 61440 B
    public uint RingMidMainOffset { get; set; } = 0x2812000u;
    public uint RingPriMainOffset { get; set; } = 0x221A000u;

    public bool HasDebugfsExports { get; set; }
    public bool HasCopyUserExports { get; set; }

    public HdmiDiscoveryPlan ToDonorModulePlan() => new()
    {
        Ok = Ok,
        FailClosedReason = FailClosedReason,
        Vermagic = Vermagic,
        ThisModuleSize = ThisModuleSize,
        ThisModuleNameOffset = ThisModuleNameOffset,
        ThisModuleInitOffset = ThisModuleInitOffset,
        ThisModuleExitOffset = ThisModuleExitOffset,
        HasIsOclGuard = HasHdmiV3Info,
        HrxIsOclOffset = HrxIsOclOffset
    };
}

internal sealed class PersistedAlsaPlanDto
{
    public string OsRelease { get; set; } = "";
    public long CmacLen { get; set; }
    public long CmacMtimeTicks { get; set; }
    public long AlsaLen { get; set; }
    public long AlsaMtimeTicks { get; set; }
    public long HdmiLen { get; set; }
    public long HdmiMtimeTicks { get; set; }
    public AlsaDiscoveryPlan? Plan { get; set; }
}

internal static class AlsaKernelDiscovery
{
    public const string PlanCachePath = "/tmp/vetro-audio-bridge/alsa-plan.json";
    public const uint ExpectedArmPrologue = 0xE1A0C00Du; // mov ip, sp

    private static readonly byte[] SymOcmPrefix = Encoding.ASCII.GetBytes("ocm_hdmi_");
    private static readonly byte[] SymAnchorExport = Encoding.ASCII.GetBytes("__ksymtab_sdp_audio_compr_init");
    private static readonly byte[] SymAeGetCodecExport = Encoding.ASCII.GetBytes("__ksymtab_ae_getcodec");
    private static readonly byte[] SymEarcInfoExport = Encoding.ASCII.GetBytes("__ksymtab_tztv_hdmi_soc_alsa_set_earc_audio_info");
    private static readonly byte[] SymEarcInfoFn = Encoding.ASCII.GetBytes("tztv_hdmi_soc_alsa_set_earc_audio_info");
    private static readonly byte[] SymSetChStsFn = Encoding.ASCII.GetBytes("sdp_hdmi_earctx_dmac_set_chstatus_data_related_to_audio_infoframe");
    private static readonly byte[] SymDebugfsCreate = Encoding.ASCII.GetBytes("debugfs_create_file");
    private static readonly byte[] SymDebugfsRemove = Encoding.ASCII.GetBytes("debugfs_remove");
    private static readonly byte[] SymCopyFromUser = Encoding.ASCII.GetBytes("arm_copy_from_user");
    private static readonly byte[] SymCopyToUser = Encoding.ASCII.GetBytes("arm_copy_to_user");
    private static readonly byte[] SymSpdifBypass = Encoding.ASCII.GetBytes("spdif_bypass_mode");
    private static readonly byte[] SymPrevSpdifBypass = Encoding.ASCII.GetBytes("prev_spdif_bypass_mode");

    private static readonly string[] RequiredTextFuncNames =
    {
        "sdp_audio_compr_init",
        "audio_reg_addr_get",
        "dev_audio_ae_open",
        "dev_audio_ae_start",
        "dev_audio_ae_stop",
        "dev_audio_ae_pause",
        "dev_audio_ae_resume",
        "dev_audio_ae_close",
        "dev_audio_ae_setport",
        "dev_try_to_set_dec_use",
        "dev_release_dec_use",
        "dev_audio_aio_open",
        "dev_audio_aio_close",
        "dev_audio_aio_start_i2s",
        "dev_audio_aio_stopi2sout",
        "dev_audio_aio_starti2sout",
        "dev_audio_aio_geti2soutparam",
        "dev_audio_aio_starti2sin",
        "dev_audio_aio_stopi2sin",
        "dev_audio_aio_geti2sinparam",
        "dev_audio_info_update_to_earc_tx",
        "dev_audio_digital_out_type_update",
        "dev_audio_digital_out_restart",
        "lldAioDmaSet",
        "lldAioDmaGet",
        "lldAioI2sSet",
        "lldAio_I2SRX_BS_mode_set",
        "snd_hw_readl",
        "snd_hw_writel",
        "lldAio_I2sRxDmaInt",
        "lldAioISRDisable",
        "lldAio_SetLoopBack",
        "Hdmi_In_info",
        "set_mch_pcm_ch_num_4_earc",
        "get_mch_pcm_ch_num_4_earc",
        "spdif_out_format_get"
    };

    private static readonly Dictionary<string, byte[]> RequiredFuncBytes = BuildFuncBytesMap();

    private static Dictionary<string, byte[]> BuildFuncBytesMap()
    {
        var map = new Dictionary<string, byte[]>(RequiredTextFuncNames.Length, StringComparer.Ordinal);
        foreach (string n in RequiredTextFuncNames)
            map[n] = Encoding.ASCII.GetBytes(n);
        return map;
    }

    private delegate KoElfStreamReader? OpenReaderFn(out string error);

    public static (string CmacPath, string SdpAlsaPath, string SdpHdmiPath) ResolveKernelPaths()
    {
        string rel = LinuxHdmiSysOps.ReadKernelRelease();
        if (string.IsNullOrEmpty(rel))
            return ("", "", "");
        string kbase = $"/lib/modules/{rel}/kernel";
        string cmac = Path.Combine(kbase, "crypto", "cmac.ko");
        string alsa = Path.Combine(kbase, "soc", "sdp_alsa.ko");
        string hdmi = Path.Combine(kbase, "soc", "sdp_hdmi.ko");
        if (!File.Exists(cmac)) cmac = $"/usr/lib/modules/{rel}/kernel/crypto/cmac.ko";
        if (!File.Exists(alsa)) alsa = $"/usr/lib/modules/{rel}/kernel/soc/sdp_alsa.ko";
        if (!File.Exists(hdmi)) hdmi = $"/usr/lib/modules/{rel}/kernel/soc/sdp_hdmi.ko";
        return (cmac, alsa, hdmi);
    }

    public static AlsaDiscoveryPlan DiscoverFromFiles(
        string cmacPath,
        string sdpAlsaPath,
        string sdpHdmiPath,
        bool computeSha256 = false)
    {
        if (string.IsNullOrEmpty(cmacPath) || !File.Exists(cmacPath))
            return Fail("cmac-missing:file-not-found");
        if (string.IsNullOrEmpty(sdpAlsaPath) || !File.Exists(sdpAlsaPath))
            return Fail("sdp-alsa-missing:file-not-found");
        if (string.IsNullOrEmpty(sdpHdmiPath) || !File.Exists(sdpHdmiPath))
            return Fail("sdp-hdmi-missing:file-not-found");

        return DiscoverCore(
            (out string err) => KoElfStreamReader.Open(cmacPath, computeSha256, out err),
            (out string err) => KoElfStreamReader.Open(sdpAlsaPath, computeSha256, out err),
            (out string err) => KoElfStreamReader.Open(sdpHdmiPath, computeSha256, out err));
    }

    public static AlsaDiscoveryPlan DiscoverFromBytes(
        byte[] cmacBytes,
        byte[] sdpAlsaBytes,
        byte[] sdpHdmiBytes,
        bool computeSha256 = false)
    {
        return DiscoverCore(
            (out string err) => KoElfStreamReader.OpenBytes(cmacBytes, computeSha256, out err),
            (out string err) => KoElfStreamReader.OpenBytes(sdpAlsaBytes, computeSha256, out err),
            (out string err) => KoElfStreamReader.OpenBytes(sdpHdmiBytes, computeSha256, out err));
    }

    private static AlsaDiscoveryPlan DiscoverCore(
        OpenReaderFn openCmac,
        OpenReaderFn openAlsa,
        OpenReaderFn openHdmi)
    {
        var plan = new AlsaDiscoveryPlan();

        // 1. Donor cmac.ko struct module layout & vermagic
        using (var cmac = openCmac(out string cmacErr))
        {
            if (cmac == null) return Fail(MapOpenError("cmac-missing:", cmacErr));
            plan.CmacSha256 = cmac.Sha256;

            var modInfo = cmac.ParseModInfo();
            string? vermagic = GetModInfoValue(modInfo, "vermagic");
            if (string.IsNullOrWhiteSpace(vermagic))
                return Fail("cmac-no-vermagic");
            plan.Vermagic = vermagic;

            var thisModSec = cmac.FindSection(".gnu.linkonce.this_module");
            if (thisModSec == null || thisModSec.Size < 0x100 || thisModSec.Size > 0x1000)
                return Fail("cmac-no-this-module");
            plan.ThisModuleSize = thisModSec.Size;

            byte[] thisModBytes = cmac.ReadSectionBytes(thisModSec);
            string donorName = GetModInfoValue(modInfo, "name") ?? "cmac";
            int nameOff = FindAsciiString(thisModBytes, donorName);
            if (nameOff < 0)
                return Fail("cmac-this-module-name-not-found");
            plan.ThisModuleNameOffset = (uint)nameOff;

            uint initOff = uint.MaxValue;
            uint exitOff = uint.MaxValue;
            cmac.ScanRelocations(thisModSec.Index, (rOff, symIdx, relType) =>
            {
                if (relType != KoElfConst.R_ARM_ABS32) return;
                if (!cmac.ReadSymbolInfo(symIdx, out string sName, out _, out _)) return;
                if (string.Equals(sName, "init_module", StringComparison.Ordinal))
                    initOff = rOff;
                else if (string.Equals(sName, "cleanup_module", StringComparison.Ordinal))
                    exitOff = rOff;
            });
            if (initOff == uint.MaxValue || exitOff == uint.MaxValue ||
                initOff + 4 > thisModSec.Size || exitOff + 4 > thisModSec.Size)
                return Fail("cmac-this-module-relocs-missing");
            plan.ThisModuleInitOffset = initOff;
            plan.ThisModuleExitOffset = exitOff;
        }

        bool hasCopyFrom = false;
        bool hasCopyTo = false;
        bool hasDebugfsCreate = false;
        bool hasDebugfsRemove = false;

        // 2. sdp_alsa.ko streaming symbol, prologue, and .data global offset discovery
        using (var alsa = openAlsa(out string alsaErr))
        {
            if (alsa == null) return Fail(MapOpenError("sdp-alsa-missing:", alsaErr));
            plan.SdpAlsaSha256 = alsa.Sha256;

            var textSec = alsa.FindSection(".text");
            if (textSec == null) return Fail("sdp-alsa-no-text");
            var dataSec = alsa.FindSection(".data");
            if (dataSec == null) return Fail("sdp-alsa-no-data");
            int textIdx = textSec.Index;
            int dataIdx = dataSec.Index;

            bool hasAnchorExport = false;
            bool hasAeCodecExport = false;
            uint spdifBypassDataOff = uint.MaxValue;
            uint prevSpdifBypassDataOff = uint.MaxValue;
            var foundFuncs = new Dictionary<string, (uint Off, uint Size)>(RequiredTextFuncNames.Length, StringComparer.Ordinal);

            alsa.ScanSymbols((idx, nameBytes, val, sz, _, shndx) =>
            {
                if (nameBytes.IsEmpty) return;
                if (nameBytes.SequenceEqual(SymAnchorExport)) { hasAnchorExport = true; return; }
                if (nameBytes.SequenceEqual(SymAeGetCodecExport)) { hasAeCodecExport = true; return; }
                if (shndx == 0)
                {
                    if (nameBytes.SequenceEqual(SymCopyFromUser)) hasCopyFrom = true;
                    else if (nameBytes.SequenceEqual(SymCopyToUser)) hasCopyTo = true;
                    else if (nameBytes.SequenceEqual(SymDebugfsCreate)) hasDebugfsCreate = true;
                    else if (nameBytes.SequenceEqual(SymDebugfsRemove)) hasDebugfsRemove = true;
                    return;
                }
                if (shndx == dataIdx)
                {
                    if (nameBytes.SequenceEqual(SymSpdifBypass)) spdifBypassDataOff = val;
                    else if (nameBytes.SequenceEqual(SymPrevSpdifBypass)) prevSpdifBypassDataOff = val;
                    return;
                }
                if (shndx != textIdx) return;

                foreach (var kv in RequiredFuncBytes)
                {
                    if (foundFuncs.ContainsKey(kv.Key)) continue;
                    if (nameBytes.SequenceEqual(kv.Value))
                    {
                        foundFuncs[kv.Key] = (val, sz);
                        break;
                    }
                }
            });

            if (!hasAnchorExport)
                return Fail("sdp-alsa-anchor-not-exported");
            if (!hasAeCodecExport)
                return Fail("sdp-alsa-ae-getcodec-not-exported");
            if (spdifBypassDataOff == uint.MaxValue || prevSpdifBypassDataOff == uint.MaxValue)
                return Fail("sdp-alsa-spdif-bypass-globals-missing");

            // Fail-closed check: every required function must exist and start with 0xE1A0C00D (mov ip, sp)
            foreach (string fn in RequiredTextFuncNames)
            {
                if (!foundFuncs.TryGetValue(fn, out var span) || (long)span.Off + 4 > textSec.Size)
                    return Fail($"sdp-alsa-func-missing:{fn}");
                byte[] w0Bytes = alsa.ReadSlice(textSec, span.Off, 4);
                if (w0Bytes.Length != 4)
                    return Fail($"sdp-alsa-func-read-failed:{fn}");
                uint w0 = BinaryPrimitives.ReadUInt32LittleEndian(w0Bytes);
                if (w0 != ExpectedArmPrologue)
                    return Fail($"sdp-alsa-prologue-mismatch:{fn}:0x{w0:x8}");
            }

            plan.HasAeGetCodecExport = true;
            plan.AnchorSymOff            = foundFuncs["sdp_audio_compr_init"].Off;
            plan.AudioRegAddrGetOff      = foundFuncs["audio_reg_addr_get"].Off;
            plan.AeOpenOff               = foundFuncs["dev_audio_ae_open"].Off;
            plan.AeStartOff              = foundFuncs["dev_audio_ae_start"].Off;
            plan.AeStopOff               = foundFuncs["dev_audio_ae_stop"].Off;
            plan.AePauseOff              = foundFuncs["dev_audio_ae_pause"].Off;
            plan.AeResumeOff             = foundFuncs["dev_audio_ae_resume"].Off;
            plan.AeCloseOff              = foundFuncs["dev_audio_ae_close"].Off;
            plan.AeSetPortOff            = foundFuncs["dev_audio_ae_setport"].Off;
            plan.TrySetDecUseOff         = foundFuncs["dev_try_to_set_dec_use"].Off;
            plan.ReleaseDecUseOff        = foundFuncs["dev_release_dec_use"].Off;

            plan.AioOpenOff              = foundFuncs["dev_audio_aio_open"].Off;
            plan.AioCloseOff             = foundFuncs["dev_audio_aio_close"].Off;
            plan.AioStartI2sOff          = foundFuncs["dev_audio_aio_start_i2s"].Off;
            plan.AioStopI2sOutOff        = foundFuncs["dev_audio_aio_stopi2sout"].Off;
            plan.AioStartI2sOutOff       = foundFuncs["dev_audio_aio_starti2sout"].Off;
            plan.AioGetI2sOutParamOff    = foundFuncs["dev_audio_aio_geti2soutparam"].Off;
            plan.AioStartI2sInOff        = foundFuncs["dev_audio_aio_starti2sin"].Off;
            plan.AioStopI2sInOff         = foundFuncs["dev_audio_aio_stopi2sin"].Off;
            plan.AioGetI2sInParamOff     = foundFuncs["dev_audio_aio_geti2sinparam"].Off;

            plan.InfoUpdateToEarcTxOff   = foundFuncs["dev_audio_info_update_to_earc_tx"].Off;
            plan.DigitalOutTypeUpdateOff = foundFuncs["dev_audio_digital_out_type_update"].Off;
            plan.DigitalOutRestartOff    = foundFuncs["dev_audio_digital_out_restart"].Off;
            plan.LldAioDmaSetOff         = foundFuncs["lldAioDmaSet"].Off;
            plan.LldAioDmaGetOff         = foundFuncs["lldAioDmaGet"].Off;
            plan.LldAioI2sSetOff         = foundFuncs["lldAioI2sSet"].Off;
            plan.LldAioI2sRxBsModeSetOff = foundFuncs["lldAio_I2SRX_BS_mode_set"].Off;
            plan.SndHwReadlOff           = foundFuncs["snd_hw_readl"].Off;
            plan.SndHwWritelOff          = foundFuncs["snd_hw_writel"].Off;
            plan.LldAioI2sRxDmaIntOff    = foundFuncs["lldAio_I2sRxDmaInt"].Off;
            plan.LldAioIsrDisableOff     = foundFuncs["lldAioISRDisable"].Off;
            plan.LldAioSetLoopBackOff    = foundFuncs["lldAio_SetLoopBack"].Off;
            plan.HdmiInInfoOff           = foundFuncs["Hdmi_In_info"].Off;
            plan.SetMchPcmChNumOff       = foundFuncs["set_mch_pcm_ch_num_4_earc"].Off;
            plan.GetMchPcmChNumOff       = foundFuncs["get_mch_pcm_ch_num_4_earc"].Off;

            // Analyze spdif_out_format_get movw/movt to .data .LANCHOR1 so runtime VA of spdif_bypass_mode is resolved
            // dynamically regardless of .text vs .data kernel module placement!
            var spdifGetSpan = foundFuncs["spdif_out_format_get"];
            uint sgStart = spdifGetSpan.Off;
            uint sgLen = Math.Max(spdifGetSpan.Size, 0x28u);
            if ((long)sgStart + sgLen > textSec.Size)
                return Fail("sdp-alsa-spdif-get-oob");

            uint movwOff = uint.MaxValue;
            uint movtOff = uint.MaxValue;
            uint anchorDataOff = uint.MaxValue;
            int movwSymIdx = -1;

            alsa.ScanRelocations(textIdx, (rOff, symIdx, relType) =>
            {
                if (rOff < sgStart || rOff >= sgStart + sgLen) return;
                if (relType == KoElfConst.R_ARM_MOVW_ABS_NC && movwOff == uint.MaxValue)
                {
                    if (alsa.ReadSymbolInfo(symIdx, out _, out ushort sh, out uint sv) && sh == dataIdx)
                    {
                        movwOff = rOff - sgStart;
                        movwSymIdx = symIdx;
                        anchorDataOff = sv;
                    }
                }
                else if (relType == KoElfConst.R_ARM_MOVT_ABS && movtOff == uint.MaxValue && symIdx == movwSymIdx)
                {
                    movtOff = rOff - sgStart;
                }
            });

            if (movwOff == uint.MaxValue || movtOff == uint.MaxValue || anchorDataOff == uint.MaxValue ||
                spdifBypassDataOff < anchorDataOff || prevSpdifBypassDataOff < anchorDataOff)
                return Fail("sdp-alsa-spdif-anchor-mismatch");

            uint spdifRel = spdifBypassDataOff - anchorDataOff;
            uint prevRel = prevSpdifBypassDataOff - anchorDataOff;
            if (spdifRel > 0xFFCu || prevRel > 0xFFCu)
                return Fail("sdp-alsa-spdif-rel-range");

            byte[] sgBytes = alsa.ReadSlice(textSec, sgStart, sgLen);
            if (movwOff + 4 > sgBytes.Length || movtOff + 4 > sgBytes.Length)
                return Fail("sdp-alsa-spdif-read-oob");
            uint movwInsn = BinaryPrimitives.ReadUInt32LittleEndian(sgBytes.AsSpan((int)movwOff, 4));
            uint movtInsn = BinaryPrimitives.ReadUInt32LittleEndian(sgBytes.AsSpan((int)movtOff, 4));
            if ((movwInsn & 0x0FF00000u) != 0x03000000u || (movtInsn & 0x0FF00000u) != 0x03400000u)
                return Fail("sdp-alsa-spdif-movw-movt-opcode");

            plan.SpdifOutFormatGetOff = sgStart;
            plan.SpdifMovwRelOff = movwOff;
            plan.SpdifMovtRelOff = movtOff;
            plan.SpdifMovwMaskPattern = movwInsn & 0xFFF0F000u;
            plan.SpdifMovtMaskPattern = movtInsn & 0xFFF0F000u;
            plan.SpdifBypassRelOff = spdifRel;
            plan.PrevSpdifBypassRelOff = prevRel;
        }

        // 3. sdp_hdmi.ko OCL guard, debugfs/copy_user export confirmation, and V3 MMIO handle discovery
        using (var hdmi = openHdmi(out string hdmiErr))
        {
            if (hdmi == null) return Fail(MapOpenError("sdp-hdmi-missing:", hdmiErr));
            plan.SdpHdmiSha256 = hdmi.Sha256;

            var hText = hdmi.FindSection(".text");
            if (hText == null) return Fail("sdp-hdmi-no-text");
            int hTextIdx = hText.Index;

            bool hasOcmPrefix = false;
            bool hasEarcInfoExport = false;
            uint earcInfoOff = uint.MaxValue;
            uint earcInfoSz = 0;
            uint setChStsOff = uint.MaxValue;
            uint setChStsSz = 0;

            hdmi.ScanSymbols((idx, nameBytes, val, sz, _, shndx) =>
            {
                if (nameBytes.IsEmpty) return;
                if (!hasOcmPrefix && nameBytes.StartsWith(SymOcmPrefix)) { hasOcmPrefix = true; return; }
                if (nameBytes.SequenceEqual(SymEarcInfoExport)) { hasEarcInfoExport = true; return; }
                if (shndx == 0)
                {
                    if (nameBytes.SequenceEqual(SymDebugfsCreate)) hasDebugfsCreate = true;
                    else if (nameBytes.SequenceEqual(SymDebugfsRemove)) hasDebugfsRemove = true;
                    else if (nameBytes.SequenceEqual(SymCopyFromUser)) hasCopyFrom = true;
                    else if (nameBytes.SequenceEqual(SymCopyToUser)) hasCopyTo = true;
                    return;
                }
                if (shndx != hTextIdx) return;
                if (earcInfoOff == uint.MaxValue && nameBytes.SequenceEqual(SymEarcInfoFn))
                {
                    earcInfoOff = val;
                    earcInfoSz = sz;
                }
                else if (setChStsOff == uint.MaxValue && nameBytes.SequenceEqual(SymSetChStsFn))
                {
                    setChStsOff = val;
                    setChStsSz = sz;
                }
            });

            if (hasOcmPrefix)
                return Fail("one-connect-unsupported");
            if (!hasEarcInfoExport || earcInfoOff == uint.MaxValue || earcInfoSz < 0x30)
                return Fail("sdp-hdmi-earc-info-missing");

            // Discover movw/movt to gst_drv_handle_p inside tztv_hdmi_soc_alsa_set_earc_audio_info
            uint scanLen = Math.Min(earcInfoSz, 0x40u);
            uint hMovw = uint.MaxValue, hMovt = uint.MaxValue;
            int hSym = -1;
            hdmi.ScanRelocations(hTextIdx, (rOff, symIdx, relType) =>
            {
                if (rOff < earcInfoOff || rOff >= earcInfoOff + scanLen) return;
                if (relType == KoElfConst.R_ARM_MOVW_ABS_NC && hMovw == uint.MaxValue)
                {
                    hMovw = rOff - earcInfoOff;
                    hSym = symIdx;
                }
                else if (relType == KoElfConst.R_ARM_MOVT_ABS && hMovt == uint.MaxValue && symIdx == hSym)
                {
                    hMovt = rOff - earcInfoOff;
                }
            });

            if (hMovw == uint.MaxValue || hMovt == uint.MaxValue)
                return Fail("sdp-hdmi-drv-handle-movw-missing");

            byte[] eiBytes = hdmi.ReadSlice(hText, earcInfoOff, scanLen);
            if (hMovw + 4 > eiBytes.Length || hMovt + 4 > eiBytes.Length)
                return Fail("sdp-hdmi-earc-info-read-oob");
            uint wInsn = BinaryPrimitives.ReadUInt32LittleEndian(eiBytes.AsSpan((int)hMovw, 4));
            uint tInsn = BinaryPrimitives.ReadUInt32LittleEndian(eiBytes.AsSpan((int)hMovt, 4));
            if ((wInsn & 0x0FF00000u) != 0x03000000u || (tInsn & 0x0FF00000u) != 0x03400000u)
                return Fail("sdp-hdmi-earc-info-opcode-mismatch");

            // Verify drv->p_hrx_core offset (ldr r7, [r3, #0xb0c] in tztv_hdmi_soc_alsa_set_earc_audio_info)
            uint drvHrxOff = 0xB0Cu;
            for (uint off = Math.Max(hMovw, hMovt) + 4; off + 4 <= eiBytes.Length; off += 4)
            {
                uint insn = BinaryPrimitives.ReadUInt32LittleEndian(eiBytes.AsSpan((int)off, 4));
                if ((insn & 0x0F700000u) == 0x05100000u) // ldr rt, [rn, #imm12]
                {
                    uint imm12 = insn & 0xFFFu;
                    if (imm12 >= 0x800u && imm12 <= 0xF00u)
                    {
                        drvHrxOff = imm12;
                        break;
                    }
                }
            }

            plan.HasHdmiV3Info = setChStsOff != uint.MaxValue;
            plan.EarcInfoMovwRelOff = hMovw;
            plan.EarcInfoMovtRelOff = hMovt;
            plan.EarcInfoMovwMaskPattern = wInsn & 0xFFF0F000u;
            plan.EarcInfoMovtMaskPattern = tInsn & 0xFFF0F000u;
            plan.DrvHrxOffset = drvHrxOff;
        }

        plan.HasDebugfsExports = hasDebugfsCreate || hasDebugfsRemove;
        plan.HasCopyUserExports = hasCopyFrom && hasCopyTo;
        if (!plan.HasDebugfsExports)
            return Fail("kernel-debugfs-exports-unverified");
        if (!plan.HasCopyUserExports)
            return Fail("kernel-copy-user-exports-unverified");

        string verShort = plan.Vermagic.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "unknown";
        plan.FirmwareKey = (plan.SdpAlsaSha256.Length >= 8 && plan.SdpHdmiSha256.Length >= 8)
            ? $"{verShort}:{plan.SdpAlsaSha256.Substring(0, 8)}:{plan.SdpHdmiSha256.Substring(0, 8)}"
            : $"{verShort}:live";
        plan.Ok = true;
        return plan;
    }

    public static AlsaDiscoveryPlan DiscoverCached(string cmacPath, string sdpAlsaPath, string sdpHdmiPath)
    {
        var cached = TryLoadPersistedPlan();
        if (cached != null && cached.Ok) return cached;
        var plan = DiscoverFromFiles(cmacPath, sdpAlsaPath, sdpHdmiPath, computeSha256: false);
        if (plan.Ok) PersistPlan(plan);
        return plan;
    }

    public static void PersistPlan(AlsaDiscoveryPlan plan, string? cachePath = null)
    {
        if (plan == null || !plan.Ok || (!Compat.IsLinux() && cachePath == null)) return;
        try
        {
            string rel = LinuxHdmiSysOps.ReadKernelRelease();
            var paths = ResolveKernelPaths();
            if (cachePath == null && (string.IsNullOrEmpty(rel) ||
                !TryGetFileStamp(paths.CmacPath, out long cmacLen, out long cmacMt) ||
                !TryGetFileStamp(paths.SdpAlsaPath, out long alsaLen, out long alsaMt) ||
                !TryGetFileStamp(paths.SdpHdmiPath, out long hdmiLen, out long hdmiMt)))
                return;

            var dto = new PersistedAlsaPlanDto
            {
                OsRelease = rel,
                CmacLen = TryGetFileStamp(paths.CmacPath, out long cl, out long cm) ? cl : 0,
                CmacMtimeTicks = cm,
                AlsaLen = TryGetFileStamp(paths.SdpAlsaPath, out long al, out long am) ? al : 0,
                AlsaMtimeTicks = am,
                HdmiLen = TryGetFileStamp(paths.SdpHdmiPath, out long hl, out long hm) ? hl : 0,
                HdmiMtimeTicks = hm,
                Plan = plan
            };
            string target = cachePath ?? PlanCachePath;
            string? dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = target + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(dto));
            File.Move(tmp, target, true);
        }
        catch { }
    }

    public static AlsaDiscoveryPlan? TryLoadPersistedPlan(string? cachePath = null)
    {
        string target = cachePath ?? PlanCachePath;
        if ((cachePath == null && !Compat.IsLinux()) || !File.Exists(target)) return null;
        try
        {
            var dto = JsonSerializer.Deserialize<PersistedAlsaPlanDto>(File.ReadAllText(target));
            if (dto?.Plan == null || !dto.Plan.Ok) return null;
            if (cachePath == null)
            {
                string rel = LinuxHdmiSysOps.ReadKernelRelease();
                if (!string.Equals(dto.OsRelease, rel, StringComparison.Ordinal)) return null;
                var paths = ResolveKernelPaths();
                if (!TryGetFileStamp(paths.CmacPath, out long cl, out long cm) ||
                    !TryGetFileStamp(paths.SdpAlsaPath, out long al, out long am) ||
                    !TryGetFileStamp(paths.SdpHdmiPath, out long hl, out long hm))
                    return null;
                if (dto.CmacLen != cl || dto.CmacMtimeTicks != cm ||
                    dto.AlsaLen != al || dto.AlsaMtimeTicks != am ||
                    dto.HdmiLen != hl || dto.HdmiMtimeTicks != hm)
                    return null;
            }
            return dto.Plan;
        }
        catch { return null; }
    }

    private static bool TryGetFileStamp(string path, out long len, out long mtimeTicks)
    {
        len = 0; mtimeTicks = 0;
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return false;
            len = fi.Length;
            mtimeTicks = fi.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch { return false; }
    }

    private static string MapOpenError(string prefix, string err)
    {
        if (err == "unsupported-arch-aarch64" ||
            err.StartsWith("not-et-rel(", StringComparison.Ordinal) ||
            err.StartsWith("unsupported-arch(", StringComparison.Ordinal))
            return err;
        return prefix + err;
    }

    private static string? GetModInfoValue(List<KeyValuePair<string, string>> modInfo, string key)
    {
        for (int i = 0; i < modInfo.Count; i++)
            if (string.Equals(modInfo[i].Key, key, StringComparison.Ordinal))
                return modInfo[i].Value;
        return null;
    }

    private static int FindAsciiString(ReadOnlySpan<byte> haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle)) return -1;
        byte[] pat = Encoding.ASCII.GetBytes(needle + "\0");
        for (int i = 0; i <= haystack.Length - pat.Length; i++)
            if (haystack.Slice(i, pat.Length).SequenceEqual(pat))
                return i;
        return -1;
    }

    private static AlsaDiscoveryPlan Fail(string reason) =>
        new AlsaDiscoveryPlan { Ok = false, FailClosedReason = reason };
}
