using System.Buffers.Binary;
using System.Text;

namespace AudioBridge;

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
    public bool HasUtilGetInputPort { get; set; }    // Util_GetInputPort(logicalPort) -> physical SoC port
    public uint UtilGetInputPortOff { get; set; }
    public uint ExpectedUtilGetInputPortInsn { get; set; }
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
}

internal static class HdmiKernelDiscovery
{
    // Pre-encoded ASCII symbol names for zero-allocation raw-byte matching during streaming discovery ([H1])
    private static readonly byte[] SymOcmPrefix         = Encoding.ASCII.GetBytes("ocm_hdmi_");
    private static readonly byte[] SymApiAnchorExport   = Encoding.ASCII.GetBytes("__ksymtab_tztv_hdmi_switch_get_audio_cap");
    private static readonly byte[] SymApiAnchor         = Encoding.ASCII.GetBytes("tztv_hdmi_switch_get_audio_cap");
    private static readonly byte[] SymWriteEdid         = Encoding.ASCII.GetBytes("WriteEDID");
    private static readonly byte[] SymUtilGetInputPort  = Encoding.ASCII.GetBytes("Util_GetInputPort");
    private static readonly byte[] SymHdmiSwitchOps     = Encoding.ASCII.GetBytes("hdmi_switch_ops");
    private static readonly byte[] SymSocSetEdid        = Encoding.ASCII.GetBytes("tztv_hdmi_soc_switch_set_edid");
    private static readonly byte[] SymExtWriteEdid      = Encoding.ASCII.GetBytes("ext_switch_WriteEdid");
    private static readonly byte[] SymLpExport          = Encoding.ASCII.GetBytes("__ksymtab_tztv_hdmi_stc_earc_arc_loopback_ctrl");
    private static readonly byte[] SymHpdExport         = Encoding.ASCII.GetBytes("__ksymtab_tztv_hdmi_soc_switch_request_hpd_toggle_w_time");
    private static readonly byte[] SymLpCtrl            = Encoding.ASCII.GetBytes("tztv_hdmi_stc_earc_arc_loopback_ctrl");
    private static readonly byte[] SymHmon              = Encoding.ASCII.GetBytes("hrx_set_enable_arc_or_earc_hmon");
    private static readonly byte[] SymSetState          = Encoding.ASCII.GetBytes("sdp_hdmi_earctx_set_state");
    private static readonly byte[] SymStateMachine      = Encoding.ASCII.GetBytes("sdp_hdmi_earctx_state_machine");
    private static readonly byte[] SymHpdSwi            = Encoding.ASCII.GetBytes("sdp_swi_toggle_port_hpd_w_time");
    private static readonly byte[] SymStaTask           = Encoding.ASCII.GetBytes("sta_hrx_processing_task");
    private static readonly byte[] SymSdpTask           = Encoding.ASCII.GetBytes("sdp_hdmi_rx_processing_task");

    private static string MapOpenError(string prefix, string err)
    {
        if (err == "unsupported-arch-aarch64" ||
            err.StartsWith("not-et-rel(", StringComparison.Ordinal) ||
            err.StartsWith("unsupported-arch(", StringComparison.Ordinal))
            return err;
        return prefix + err;
    }

    private readonly struct SymSpan
    {
        public readonly int Index;
        public readonly uint Value;
        public readonly uint Size;
        public SymSpan(int index, uint value, uint size) { Index = index; Value = value; Size = size; }
    }

    private static bool InWindow(uint off, uint start, uint len) => len > 0 && off >= start && off < start + len;

    private delegate KoElfStreamReader? OpenReaderFn(out string error);

    /// <summary>
    /// Sequential, zero-LOH streaming discovery across cmac.ko -> sdp_hdmi.ko -> tztv_hdmi_switch_api.ko ([H1]/[H4]).
    /// Opens and disposes one .ko file at a time; never loads full .ko files or full .text/.rel.text into memory.
    /// </summary>
    public static HdmiDiscoveryPlan DiscoverFromFiles(
        string cmacPath,
        string sdpHdmiPath,
        string switchApiPath,
        bool computeSha256 = false)
    {
        if (string.IsNullOrEmpty(cmacPath) || !File.Exists(cmacPath))
            return Fail("cmac-missing:file-not-found");
        if (string.IsNullOrEmpty(sdpHdmiPath) || !File.Exists(sdpHdmiPath))
            return Fail("sdp-hdmi-missing:file-not-found");
        if (string.IsNullOrEmpty(switchApiPath) || !File.Exists(switchApiPath))
            return Fail("switch-api-missing:file-not-found");

        return DiscoverCore(
            (out string err) => KoElfStreamReader.Open(cmacPath, computeSha256, out err),
            (out string err) => KoElfStreamReader.Open(sdpHdmiPath, computeSha256, out err),
            (out string err) => KoElfStreamReader.Open(switchApiPath, computeSha256, out err));
    }

    public static HdmiDiscoveryPlan DiscoverFromBytes(
        byte[] cmacBytes,
        byte[] sdpBytes,
        byte[] switchApiBytes,
        bool computeSha256 = false)
    {
        return DiscoverCore(
            (out string err) => KoElfStreamReader.OpenBytes(cmacBytes, computeSha256, out err),
            (out string err) => KoElfStreamReader.OpenBytes(sdpBytes, computeSha256, out err),
            (out string err) => KoElfStreamReader.OpenBytes(switchApiBytes, computeSha256, out err));
    }

    private static HdmiDiscoveryPlan DiscoverCore(
        OpenReaderFn openCmac,
        OpenReaderFn openSdp,
        OpenReaderFn openApi)
    {
        var plan = new HdmiDiscoveryPlan();

        // 1. Donor cmac.ko metadata & struct module offsets (opened & disposed before sdp_hdmi.ko)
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
            if (initOff == uint.MaxValue || exitOff == uint.MaxValue || initOff + 4 > thisModSec.Size || exitOff + 4 > thisModSec.Size)
                return Fail("cmac-this-module-relocs-missing");
            plan.ThisModuleInitOffset = initOff;
            plan.ThisModuleExitOffset = exitOff;
        }

        // 2. sdp_hdmi.ko One Connect guard + semantic discovery (opened & disposed before switch_api.ko)
        using (var sdp = openSdp(out string sdpErr))
        {
            if (sdp == null) return Fail(MapOpenError("sdp-hdmi-missing:", sdpErr));
            plan.SdpHdmiSha256 = sdp.Sha256;

            var sdpTextSec = sdp.FindSection(".text");
            if (sdpTextSec == null)
                return Fail("sdp-no-text");
            int sdpTextIdx = sdpTextSec.Index;

            bool hasOcmPrefix = false;
            bool hasLpExport = false;
            bool hasHpdExport = false;
            SymSpan? lpSym = null;
            SymSpan? hmonSym = null;
            SymSpan? setStateSym = null;
            SymSpan? smSym = null;
            SymSpan? hpdSwiSym = null;
            SymSpan? staTaskSym = null;
            SymSpan? sdpTaskSym = null;

            sdp.ScanSymbols((idx, nameBytes, val, sz, _, shndx) =>
            {
                if (nameBytes.IsEmpty) return;
                if (!hasOcmPrefix && nameBytes.StartsWith(SymOcmPrefix))
                {
                    hasOcmPrefix = true;
                    return;
                }
                if (nameBytes.SequenceEqual(SymLpExport)) { hasLpExport = true; return; }
                if (nameBytes.SequenceEqual(SymHpdExport)) { hasHpdExport = true; return; }
                if (shndx == 0 || shndx != sdpTextIdx) return;
                if (lpSym == null && nameBytes.SequenceEqual(SymLpCtrl)) lpSym = new SymSpan(idx, val, sz);
                else if (hmonSym == null && nameBytes.SequenceEqual(SymHmon)) hmonSym = new SymSpan(idx, val, sz);
                else if (setStateSym == null && nameBytes.SequenceEqual(SymSetState)) setStateSym = new SymSpan(idx, val, sz);
                else if (smSym == null && nameBytes.SequenceEqual(SymStateMachine)) smSym = new SymSpan(idx, val, sz);
                else if (hpdSwiSym == null && nameBytes.SequenceEqual(SymHpdSwi)) hpdSwiSym = new SymSpan(idx, val, sz);
                else if (staTaskSym == null && nameBytes.SequenceEqual(SymStaTask)) staTaskSym = new SymSpan(idx, val, sz);
                else if (sdpTaskSym == null && nameBytes.SequenceEqual(SymSdpTask)) sdpTaskSym = new SymSpan(idx, val, sz);
            });

            if (hasOcmPrefix)
                return Fail("one-connect-unsupported");
            if (!hasLpExport || lpSym == null || lpSym.Value.Size < 0x20 || (long)lpSym.Value.Value + lpSym.Value.Size > sdpTextSec.Size)
                return Fail("no-loopback-symbol");
            if (hmonSym == null || (long)hmonSym.Value.Value + 4 > sdpTextSec.Size)
                return Fail("sdp-hmon-missing");
            if (setStateSym == null || setStateSym.Value.Size < 0x24 || (long)setStateSym.Value.Value + setStateSym.Value.Size > sdpTextSec.Size)
                return Fail("sdp-earctx-set-state-missing");
            if (smSym == null || smSym.Value.Size < 0x20 || (long)smSym.Value.Value + smSym.Value.Size > sdpTextSec.Size)
                return Fail("sdp-earctx-sm-missing");

            uint lpStart = lpSym.Value.Value, lpLen = lpSym.Value.Size;
            uint ssStart = setStateSym.Value.Value, ssLen = Math.Min(setStateSym.Value.Size, 0x100u);
            uint smStart = smSym.Value.Value, smMaxLen = Math.Min(smSym.Value.Size, 0x400u);
            bool hasSwiWin = hpdSwiSym != null && hpdSwiSym.Value.Size >= 0x28 && (long)hpdSwiSym.Value.Value + hpdSwiSym.Value.Size <= sdpTextSec.Size;
            uint swiStart = hasSwiWin ? hpdSwiSym!.Value.Value : 0u;
            uint swiLen = hasSwiWin ? Math.Min(hpdSwiSym!.Value.Size, 0x180u) : 0u;
            bool hasStaWin = staTaskSym != null && staTaskSym.Value.Size >= 0x30 && (long)staTaskSym.Value.Value + staTaskSym.Value.Size <= sdpTextSec.Size;
            uint staStart = hasStaWin ? staTaskSym!.Value.Value : 0u;
            uint staLen = hasStaWin ? Math.Min(staTaskSym!.Value.Size, 0x180u) : 0u;
            bool hasSdpTaskWin = sdpTaskSym != null && sdpTaskSym.Value.Size >= 0x30 && (long)sdpTaskSym.Value.Value + sdpTaskSym.Value.Size <= sdpTextSec.Size;
            uint sdpTStart = hasSdpTaskWin ? sdpTaskSym!.Value.Value : 0u;
            uint sdpTLen = hasSdpTaskWin ? Math.Min(sdpTaskSym!.Value.Size, 0x180u) : 0u;

            // Stream .rel.text keeping ONLY relocations inside the 4..6 tiny target function windows (< 2 KB total code!)
            var scopedRawRels = new List<(uint Off, int SymIdx, byte RelType)>(64);
            sdp.ScanRelocations(sdpTextIdx, (rOff, symIdx, relType) =>
            {
                if (InWindow(rOff, lpStart, lpLen) ||
                    InWindow(rOff, ssStart, ssLen) ||
                    InWindow(rOff, smStart, smMaxLen) ||
                    InWindow(rOff, swiStart, swiLen) ||
                    InWindow(rOff, staStart, staLen) ||
                    InWindow(rOff, sdpTStart, sdpTLen))
                {
                    scopedRawRels.Add((rOff, symIdx, relType));
                }
            });

            var sdpRelMap = new Dictionary<uint, KoRelocation>(scopedRawRels.Count);
            for (int i = 0; i < scopedRawRels.Count; i++)
            {
                var rr = scopedRawRels[i];
                sdp.ReadSymbolInfo(rr.SymIdx, out string sName, out ushort sShndx, out uint sVal);
                sdpRelMap[rr.Off] = new KoRelocation
                {
                    Offset = rr.Off,
                    SymIndex = rr.SymIdx,
                    RelType = rr.RelType,
                    SymName = sName,
                    SymShndx = sShndx,
                    SymValue = sVal
                };
            }

            plan.SdpLoopbackSymOff = lpStart;
            plan.HasHpdToggleSym = hasHpdExport;

            byte[] lpBytes = sdp.ReadSlice(sdpTextSec, lpStart, lpLen);
            if (!TryAnalyzeLoopbackCtrl(lpBytes, lpStart, lpLen, sdpRelMap,
                    out uint movwOff, out uint movtOff, out uint movwMask, out uint movtMask,
                    out uint anchorFieldOff, out uint[] lpHops, out uint lpFlagOff, textBaseOff: lpStart))
                return Fail("sdp-loopback-pattern-mismatch");

            plan.LoopbackMovwRelOff = movwOff;
            plan.LoopbackMovtRelOff = movtOff;
            plan.LoopbackMovwMaskPattern = movwMask;
            plan.LoopbackMovtMaskPattern = movtMask;
            plan.AnchorFieldOffset = anchorFieldOff;
            plan.LoopbackHops = lpHops;
            plan.DrvHrxOffset = lpHops.Length > 0 ? lpHops[0] : 0u;
            plan.EarcLoopbackFlagTotalOff = lpFlagOff;

            plan.SdpHmonSymOff = hmonSym.Value.Value;
            byte[] hmonWord = sdp.ReadSlice(sdpTextSec, hmonSym.Value.Value, 4);
            if (hmonWord.Length < 4) return Fail("sdp-hmon-missing");
            plan.ExpectedHmonInsn = BinaryPrimitives.ReadUInt32LittleEndian(hmonWord);

            plan.SdpSetStateSymOff = ssStart;
            byte[] ssBytes = sdp.ReadSlice(sdpTextSec, ssStart, ssLen);
            if (ssBytes.Length < 4) return Fail("sdp-earctx-set-state-missing");
            plan.ExpectedSetStateInsn = BinaryPrimitives.ReadUInt32LittleEndian(ssBytes);

            if (!TryAnalyzeSetState(ssBytes, ssStart, ssLen, sdpRelMap,
                    out int earcStateDerefOff, out uint earcStateTotalOff, out bool hasEarcPortGuard, out uint earcPortTotalOff,
                    textBaseOff: ssStart))
                return Fail("sdp-earc-state-offset-mismatch");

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

            bool isRhealDirect = plan.SocTopology == "rheal-direct";
            uint smScanBytes = isRhealDirect ? smMaxLen : Math.Min(smSym.Value.Size, 0x60u);
            byte[] smBytes = sdp.ReadSlice(sdpTextSec, smStart, smScanBytes);
            if (!TryAnalyzeStateMachineFlags(smBytes, smStart, smScanBytes, sdpRelMap, earcStateDerefOff,
                    isRhealDirect, plan.EarcLoopbackFlagTotalOff,
                    out uint haltSmTotalOff, out bool hasRhealAlsaSwDep, out uint rhealAlsaSwDepOff, out bool rhealUsesLpFlag,
                    textBaseOff: smStart))
                return Fail("sdp-halt-sm-offset-mismatch");
            if (isRhealDirect && !hasRhealAlsaSwDep && !rhealUsesLpFlag)
                return Fail("sdp-rheal-alsa-dep-mismatch");
            plan.HrxHaltSmTotalOff = haltSmTotalOff;
            plan.HasRhealAlsaSwDepFlag = hasRhealAlsaSwDep;
            plan.RhealAlsaSwDepTotalOff = rhealAlsaSwDepOff;

            bool semFound = false;
            int semPtrHopOff = -1;
            uint semTotalOff = 0;
            if (hasSwiWin)
            {
                byte[] swiBytes = sdp.ReadSlice(sdpTextSec, swiStart, swiLen);
                semFound = TryAnalyzeSwiSemAndOcl(swiBytes, swiStart, swiLen, sdpRelMap,
                    detectOcl: true, out semPtrHopOff, out semTotalOff, out bool hasOcl, out uint oclOff,
                    textBaseOff: swiStart);
                if (hasOcl)
                {
                    plan.HasIsOclGuard = true;
                    plan.HrxIsOclOffset = oclOff;
                }
            }
            if (!semFound && hasStaWin)
            {
                byte[] tBytes = sdp.ReadSlice(sdpTextSec, staStart, staLen);
                semFound = TryAnalyzeSwiSemAndOcl(tBytes, staStart, staLen, sdpRelMap,
                    detectOcl: false, out semPtrHopOff, out semTotalOff, out _, out _,
                    textBaseOff: staStart);
            }
            if (!semFound && hasSdpTaskWin)
            {
                byte[] tBytes = sdp.ReadSlice(sdpTextSec, sdpTStart, sdpTLen);
                semFound = TryAnalyzeSwiSemAndOcl(tBytes, sdpTStart, sdpTLen, sdpRelMap,
                    detectOcl: false, out semPtrHopOff, out semTotalOff, out _, out _,
                    textBaseOff: sdpTStart);
            }
            if (!semFound)
                return Fail("sdp-sem-offset-mismatch");
            if ((plan.SocTopology == "pontusm-hrx" && semPtrHopOff >= 0) ||
                (plan.SocTopology == "rheal-direct" && semPtrHopOff < 0) ||
                (earcStateDerefOff >= 0 && semPtrHopOff != earcStateDerefOff))
                return Fail("sdp-sem-topology-mismatch");
            plan.HasStateMachineSem = true;
            plan.SemPtrHopOff = semPtrHopOff;
            plan.SemTotalOff = semTotalOff;
        }

        // 3. tztv_hdmi_switch_api.ko semantic discovery (opened & disposed independently)
        using (var api = openApi(out string apiErr))
        {
            if (api == null) return Fail(MapOpenError("switch-api-missing:", apiErr));
            plan.SwitchApiSha256 = api.Sha256;

            var apiTextSec = api.FindSection(".text");
            if (apiTextSec == null)
                return Fail("api-no-text");
            int apiTextIdx = apiTextSec.Index;
            var apiDataSec = api.FindSection(".data");
            int apiDataIdx = apiDataSec?.Index ?? -1;

            bool hasApiAnchorExport = false;
            SymSpan? apiAnchorSym = null;
            var writeEdidSyms = new List<SymSpan>(4);
            var utilPortSyms = new List<SymSpan>(2);
            var utilPortSymIds = new HashSet<int>();
            SymSpan? switchOpsSym = null;
            var socSetEdidSymIds = new HashSet<int>();
            var extWriteEdidSymIds = new HashSet<int>();

            api.ScanSymbols((idx, nameBytes, val, sz, _, shndx) =>
            {
                if (nameBytes.IsEmpty) return;
                if (nameBytes.SequenceEqual(SymApiAnchorExport)) { hasApiAnchorExport = true; return; }
                if (nameBytes.SequenceEqual(SymSocSetEdid)) { socSetEdidSymIds.Add(idx); return; }
                if (nameBytes.SequenceEqual(SymExtWriteEdid)) { extWriteEdidSymIds.Add(idx); return; }
                if (shndx == 0) return;
                if (shndx == apiTextIdx)
                {
                    if (apiAnchorSym == null && nameBytes.SequenceEqual(SymApiAnchor))
                        apiAnchorSym = new SymSpan(idx, val, sz);
                    else if (sz >= 0x40 && nameBytes.SequenceEqual(SymWriteEdid))
                        writeEdidSyms.Add(new SymSpan(idx, val, sz));
                    else if (sz >= 8 && nameBytes.SequenceEqual(SymUtilGetInputPort))
                    {
                        utilPortSyms.Add(new SymSpan(idx, val, sz));
                        utilPortSymIds.Add(idx);
                    }
                }
                else if (apiDataIdx >= 0 && shndx == apiDataIdx && sz > 0 && switchOpsSym == null && nameBytes.SequenceEqual(SymHdmiSwitchOps))
                {
                    switchOpsSym = new SymSpan(idx, val, sz);
                }
            });

            if (!hasApiAnchorExport)
                return Fail("api-anchor-not-exported");
            if (apiAnchorSym == null)
                return Fail("api-anchor-missing");
            plan.ApiAnchorSymOff = apiAnchorSym.Value.Value;

            if (writeEdidSyms.Count == 0)
                return Fail("api-write-edid-missing");

            SymSpan? primaryWriteEdid = null;
            if (apiDataSec != null && switchOpsSym != null)
            {
                uint opsStart = switchOpsSym.Value.Value;
                uint opsLen = switchOpsSym.Value.Size;
                api.ScanRelocations(apiDataIdx, (rOff, symIdx, relType) =>
                {
                    if (primaryWriteEdid != null || !InWindow(rOff, opsStart, opsLen)) return;
                    if (!api.ReadSymbolInfo(symIdx, out string sName, out _, out uint sVal)) return;
                    if (!string.Equals(sName, "WriteEDID", StringComparison.Ordinal)) return;
                    for (int i = 0; i < writeEdidSyms.Count; i++)
                    {
                        if (writeEdidSyms[i].Value == sVal)
                        {
                            primaryWriteEdid = writeEdidSyms[i];
                            return;
                        }
                    }
                });
            }

            // Stream .rel.text keeping ONLY relocations inside WriteEDID candidate range(s)
            var writeEdidRelOffsets = new HashSet<uint>();
            var candHasSoc = new bool[writeEdidSyms.Count];
            var candHasExt = new bool[writeEdidSyms.Count];
            var candFirstSocOff = new uint[writeEdidSyms.Count];
            var candUtilSymId = new int[writeEdidSyms.Count];
            for (int i = 0; i < candFirstSocOff.Length; i++)
            {
                candFirstSocOff[i] = uint.MaxValue;
                candUtilSymId[i] = -1;
            }

            api.ScanRelocations(apiTextIdx, (rOff, symIdx, relType) =>
            {
                for (int i = 0; i < writeEdidSyms.Count; i++)
                {
                    var c = writeEdidSyms[i];
                    if (primaryWriteEdid != null && c.Value != primaryWriteEdid.Value.Value) continue;
                    if (!InWindow(rOff, c.Value, c.Size)) continue;
                    writeEdidRelOffsets.Add(rOff);
                    if (relType == KoElfConst.R_ARM_CALL)
                    {
                        if (socSetEdidSymIds.Contains(symIdx))
                        {
                            candHasSoc[i] = true;
                            if (candFirstSocOff[i] == uint.MaxValue) candFirstSocOff[i] = rOff;
                        }
                        if (extWriteEdidSymIds.Contains(symIdx))
                            candHasExt[i] = true;
                        if (candUtilSymId[i] < 0 && utilPortSymIds.Contains(symIdx))
                            candUtilSymId[i] = symIdx;
                    }
                }
            });

            int chosenIdx = -1;
            if (primaryWriteEdid != null)
            {
                for (int i = 0; i < writeEdidSyms.Count; i++)
                {
                    if (writeEdidSyms[i].Value == primaryWriteEdid.Value.Value) { chosenIdx = i; break; }
                }
            }
            else
            {
                for (int i = 0; i < writeEdidSyms.Count; i++)
                {
                    if (candHasSoc[i] && candHasExt[i]) { chosenIdx = i; break; }
                }
                if (chosenIdx < 0)
                {
                    for (int i = 0; i < writeEdidSyms.Count; i++)
                    {
                        if (candHasSoc[i]) { chosenIdx = i; break; }
                    }
                }
            }
            if (chosenIdx < 0)
                return Fail("api-soc-write-edid-not-found");

            var chosen = writeEdidSyms[chosenIdx];
            uint socCallOff = candFirstSocOff[chosenIdx];
            if (socCallOff == uint.MaxValue || socCallOff < chosen.Value + 16)
                return Fail("api-soc-set-edid-call-not-found");

            uint scanFloor = socCallOff >= chosen.Value + 24 ? socCallOff - 24 : chosen.Value;
            uint winLen = socCallOff - scanFloor;
            byte[] hookWin = api.ReadSlice(apiTextSec, scanFloor, winLen);
            if (!TryFindWriteEdidHook(hookWin, scanFloor, socCallOff, writeEdidRelOffsets,
                    out int edidPtrReg, out int edidBlockCountReg, out uint hookOff, out uint hookInsn))
                return Fail("api-write-edid-hook-site-mismatch");

            plan.WriteEdidFuncOff = chosen.Value;
            plan.WriteEdidHookOff = hookOff;
            plan.WriteEdidExpectedInsn = hookInsn;
            plan.EdidPtrReg = edidPtrReg;
            plan.EdidBlockCountReg = edidBlockCountReg;

            // Discover Util_GetInputPort(logicalPort) -> physical SoC port mapper for vab_hpd.ko.
            // Prefer the exact symbol called by WriteEDID; fall back to unique Util_GetInputPort in .text.
            SymSpan? chosenUtil = null;
            if (candUtilSymId[chosenIdx] >= 0)
            {
                for (int i = 0; i < utilPortSyms.Count; i++)
                {
                    if (utilPortSyms[i].Index == candUtilSymId[chosenIdx]) { chosenUtil = utilPortSyms[i]; break; }
                }
            }
            if (chosenUtil == null && utilPortSyms.Count == 1)
                chosenUtil = utilPortSyms[0];
            if (chosenUtil != null && (long)chosenUtil.Value.Value + 4 <= apiTextSec.Size)
            {
                byte[] utilWord = api.ReadSlice(apiTextSec, chosenUtil.Value.Value, 4);
                if (utilWord.Length == 4)
                {
                    uint utilInsn = BinaryPrimitives.ReadUInt32LittleEndian(utilWord);
                    if (utilInsn != 0)
                    {
                        plan.HasUtilGetInputPort = true;
                        plan.UtilGetInputPortOff = chosenUtil.Value.Value;
                        plan.ExpectedUtilGetInputPortInsn = utilInsn;
                    }
                }
            }
        }

        plan.FirmwareKey = BuildFirmwareKey(plan.Vermagic, plan.SdpHdmiSha256, plan.SwitchApiSha256);
        plan.Ok = true;
        return plan;
    }

    private static string? GetModInfoValue(List<KeyValuePair<string, string>> modInfo, string key)
    {
        for (int i = 0; i < modInfo.Count; i++)
        {
            if (string.Equals(modInfo[i].Key, key, StringComparison.Ordinal))
                return modInfo[i].Value;
        }
        return null;
    }

    private static string BuildFirmwareKey(string vermagic, string sdpSha, string apiSha)
    {
        string verShort = vermagic.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "unknown";
        if (sdpSha.Length >= 8 && apiSha.Length >= 8)
            return $"{verShort}:{sdpSha.Substring(0, 8)}:{apiSha.Substring(0, 8)}";
        return $"{verShort}:live";
    }

    private static bool TryFindWriteEdidHook(
        ReadOnlySpan<byte> text,
        uint textBaseOff,
        uint socSetEdidCallOff,
        HashSet<uint> relOffsets,
        out int edidPtrReg,
        out int edidBlockCountReg,
        out uint hookOff,
        out uint hookInsn)
    {
        edidPtrReg = -1;
        edidBlockCountReg = -1;
        hookOff = uint.MaxValue;
        hookInsn = 0;
        if (socSetEdidCallOff < 4) return false;
        uint scanFloor = textBaseOff;
        for (uint off = socSetEdidCallOff - 4; ; off -= 4)
        {
            if (off < textBaseOff || (off - textBaseOff) + 4 > (uint)text.Length) break;
            if (relOffsets.Contains(off)) break;
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)(off - textBaseOff), 4));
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
                    hookOff = off;
                    hookInsn = insn;
                }
            }
            if (off <= scanFloor) break;
        }
        return edidPtrReg >= 0 && edidBlockCountReg >= 0 && hookOff != uint.MaxValue;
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
        out uint flagTotalOff,
        uint textBaseOff = 0)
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

        uint end = Math.Min(funcOff + funcSize, textBaseOff + (uint)text.Length);
        for (uint off = funcOff; off + 4 <= end; off += 4)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)(off - textBaseOff), 4));
            uint cond = (insn >> 28) & 0xFu;
            relMap.TryGetValue(off, out var rel);

            if (rel != null && rel.RelType == KoElfConst.R_ARM_CALL)
            {
                for (int i = 0; i <= 3; i++) { regs[i] = null; isEarcVal[i] = false; isEnableVal[i] = false; }
                regs[12] = null; isEarcVal[12] = false; isEnableVal[12] = false;
                flagsHoldIsEarc = false;
                continue;
            }
            if (rel != null && rel.RelType == KoElfConst.R_ARM_MOVW_ABS_NC && cond == 0xEu && (insn & 0x0FF00000u) == 0x03000000u)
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
            if (rel != null && rel.RelType == KoElfConst.R_ARM_MOVT_ABS && cond == 0xEu && (insn & 0x0FF00000u) == 0x03400000u)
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
        out uint earcPortTotalOff,
        uint textBaseOff = 0)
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
        uint end = Math.Min(funcOff + scanBytes, textBaseOff + (uint)text.Length);
        for (uint off = funcOff; off + 4 <= end; off += 4)
        {
            if (relMap.TryGetValue(off, out var rel))
            {
                if (rel.RelType == KoElfConst.R_ARM_CALL)
                {
                    for (int i = 0; i <= 3; i++) { regs[i] = default; isStateArg[i] = false; }
                    regs[12] = default; isStateArg[12] = false;
                }
                else if (rel.RelType == KoElfConst.R_ARM_MOVW_ABS_NC || rel.RelType == KoElfConst.R_ARM_MOVT_ABS)
                {
                    uint rwInsn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)(off - textBaseOff), 4));
                    int rd = (int)((rwInsn >> 12) & 0xF);
                    if (rd < 13) { regs[rd] = default; isStateArg[rd] = false; }
                }
                continue; // skips jump-table R_ARM_ABS32 words and movw/movt
            }
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)(off - textBaseOff), 4));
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
        out bool rhealUsesLpFlag,
        uint textBaseOff = 0)
    {
        haltTotalOff = 0;
        hasRhealAlsaSwDep = false;
        rhealAlsaSwDepOff = 0;
        rhealUsesLpFlag = false;

        bool foundHalt = false;
        var regs = new CtxReg[13];
        regs[0] = new CtxReg { Valid = true, IsLoadedVal = false, DerefOff = -1, AddOff = 0 };

        uint end = Math.Min(funcOff + scanBytes, textBaseOff + (uint)text.Length);
        for (uint off = funcOff; off + 4 <= end; off += 4)
        {
            if (relMap.TryGetValue(off, out var rel))
            {
                if (rel.RelType == KoElfConst.R_ARM_CALL)
                {
                    for (int i = 0; i <= 3; i++) regs[i] = default;
                    regs[12] = default;
                }
                else if (rel.RelType == KoElfConst.R_ARM_MOVW_ABS_NC || rel.RelType == KoElfConst.R_ARM_MOVT_ABS)
                {
                    uint rwInsn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)(off - textBaseOff), 4));
                    int rd = (int)((rwInsn >> 12) & 0xF);
                    if (rd < 13) regs[rd] = default;
                }
                continue;
            }
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)(off - textBaseOff), 4));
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
        out uint oclOff,
        uint textBaseOff = 0)
    {
        semPtrHopOff = -1;
        semTotalOff = 0;
        hasOcl = false;
        oclOff = 0;

        var regs = new CtxReg[13];
        regs[0] = new CtxReg { Valid = true, IsLoadedVal = false, DerefOff = -1, AddOff = 0 };

        uint end = Math.Min(funcOff + scanBytes, textBaseOff + (uint)text.Length);
        for (uint off = funcOff; off + 4 <= end; off += 4)
        {
            if (relMap.TryGetValue(off, out var rel))
            {
                if (rel.RelType == KoElfConst.R_ARM_CALL)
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
                else if (rel.RelType == KoElfConst.R_ARM_MOVW_ABS_NC || rel.RelType == KoElfConst.R_ARM_MOVT_ABS)
                {
                    uint rwInsn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)(off - textBaseOff), 4));
                    int rd = (int)((rwInsn >> 12) & 0xF);
                    if (rd < 13) regs[rd] = default;
                }
                continue;
            }
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)(off - textBaseOff), 4));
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
