using System.Text;

namespace AudioBridge;

internal static partial class KoHollower
{
    public const uint VabCmdMagic    = 0x56414243u; // "VABC"
    public const uint VabStatusMagic = 0x56414253u; // "VABS"
    public const int  VabStatusBytes = 48;
    public const int  VabCmdHdrBytes = 16;

    public const uint VabOpStartV2b      = 1u;
    public const uint VabOpPushMat       = 2u;
    public const uint VabOpStartV14      = 3u;
    public const uint VabOpPushPcm       = 4u;
    public const uint VabOpStop          = 5u;
    public const uint VabOpPauseResume   = 6u;
    public const uint VabOpLoopbackTest  = 7u;
    public const uint VabOpSetCa         = 8u;

    // vab_state offsets inside .data (total 320 B)
    private const int ST_FOPS            = 0x000; // 132 B struct file_operations
    private const int ST_NAME            = 0x084; // 12 B "vab_spatial\0"
    private const int ST_DENTRY          = 0x090;
    private const int ST_VBUF            = 0x094;
    private const int ST_SDP_BASE        = 0x098;
    private const int ST_DDR_VA          = 0x09C;
    private const int ST_SWREG_VA        = 0x0A0;
    private const int ST_DDR_PA          = 0x0A4;
    private const int ST_SPDIF_PTR       = 0x0A8;
    private const int ST_HRX_PTR         = 0x0AC;
    private const int ST_HDMI_REGS       = 0x0B0;
    private const int ST_OCL_SUBF2       = 0x0B4; // byte0=is_ocl, byte1=subf2
    private const int ST_OPEN_FLAG       = 0x0B8;
    private const int ST_MODE            = 0x0BC;
    private const int ST_FLAGS           = 0x0C0;
    private const int ST_DEC0_HNDL       = 0x0C4;
    private const int ST_PP_HNDL         = 0x0C8;
    private const int ST_RING_WP         = 0x0CC;
    private const int ST_FRAMES          = 0x0D0;
    private const int ST_LAST_RC         = 0x0D4;
    private const int ST_ORIG_SPDIF      = 0x0D8;
    private const int ST_ORIG_CS4020     = 0x0DC;
    private const int ST_ORIG_CS3910     = 0x0E0;
    private const int ST_ORIG_HDMI18     = 0x0E4;
    private const int ST_ORIG_HDMI28     = 0x0E8;
    private const int ST_ORIG_MCHCH      = 0x0EC;
    private const int ST_MMIO_A21018     = 0x0F0;
    private const int ST_PREV_SPDIF_PTR  = 0x0F4;
    private const int ST_FMT_LB          = 0x0F8; // "[VAB-LB] m=%u ptr=%08x nz=%u w=%08x %08x %08x %08x\n" (52 B)
    private const int ST_FMT_TDSP        = 0x130; // "[TDSP0] %.120s\n" (16 B)
    private const int ST_TOTAL_DATA_SIZE = 0x150; // 336 B

    // State flag bits in ST_FLAGS
    private const byte FLAG_DEC0_OPEN       = 0x01;
    private const byte FLAG_I2S_TX4_ACTIVE  = 0x02;
    private const byte FLAG_SPDIF_LOCKED    = 0x04;
    private const byte FLAG_CA_PATCHED      = 0x08;
    private const byte FLAG_LOOPBACK_ON     = 0x10;
    private const byte FLAG_PORT_ATTACHED   = 0x20;
    private const byte FLAG_TX4_DMA_STARTED = 0x40;
    private const byte FLAG_DEC_USE_ACQ     = 0x80;

    /// <summary>
    /// Stage 0 100% READ-ONLY diagnostic probe (vab_sp_ro.ko).
    /// Verifies runtime prologues, resolves sdp_alsa audio_reg / VirRegs / spdif_bypass_mode and sdp_hdmi hrx / OCL / subf2 / CS registers,
    /// prints a single-pass summary to dmesg, and returns -125 (-ECANCELED) for atomic auto-unload with ZERO writes.
    /// </summary>
    public static byte[] BuildSpatialStep0RoModule(AlsaDiscoveryPlan plan)
    {
        if (!plan.Ok)
            throw new InvalidOperationException("Cannot build vab_sp_ro from failed ALSA discovery plan: " + plan.FailClosedReason);

        var data = new List<byte>(256);
        uint AddStr(string s)
        {
            uint off = (uint)data.Count;
            data.AddRange(Encoding.ASCII.GetBytes(s));
            data.Add(0);
            return off;
        }

        uint fmt1 = AddStr("[VAB-SP-RO] sdp=0x%08x va0=0x%08x swreg=0x%08x pa70=0x%08x\n");
        uint fmt2 = AddStr("[VAB-SP-RO] VR 17e0=%x 17f8=%x 2438=%08x 243c=%08x 215c=%x codec=%d\n");
        uint fmt3 = AddStr("[VAB-SP-RO] spdif_ptr=0x%08x spdif=%d prev=%d\n");
        uint fmt4 = AddStr("[VAB-SP-RO] hrx=0x%08x is_ocl=%u subf2=%u hdmi_regs=0x%08x earc=%u cs4020=%08x cs3910=%08x\n");
        uint fmtFail = AddStr("[VAB-SP-RO] FAIL_GUARD stage=%u got=0x%08x\n");
        while ((data.Count & 3) != 0) data.Add(0);

        var e = new ArmEmitter();
        uint initOff = e.CurrentOffset;
        e.Label("init_module");
        // Push 10 regs {r4..r11, ip, lr} (40 B) + 32 B stack = 72 B (strictly 8-byte AAPCS aligned)
        e.Push(0x5FF0u);
        e.SubImm(13, 13, 32);

        // r4 = &sdp_audio_compr_init -> verify prologue, then r4 = sdp_base (.text runtime base)
        e.LdrLitSym(4, "sdp_audio_compr_init");
        e.LdrImm(0, 4, 0);
        e.LdrLitU32(1, plan.ExpectedPrologueInsn);
        e.CmpReg(0, 1);
        e.B("ro_p1_ok", EQ);
        e.MovImm(1, 1); e.MovReg(2, 0); e.LdrLitSym(0, ".data", fmtFail); e.BlExternal("printk"); e.B("ro_exit");

        e.Label("ro_p1_ok");
        e.LdrLitU32(1, plan.AnchorSymOff);
        e.SubReg(4, 4, 1); // r4 = sdp_base

        // Verify key function prologues (ae_open, ae_start, ae_stop, ae_close, aio_start_i2s, spdif_out_format_get, SetLoopBack)
        uint[] checkOffs =
        {
            plan.AudioRegAddrGetOff, plan.AeOpenOff, plan.AeStartOff, plan.AeStopOff,
            plan.AeCloseOff, plan.AioStartI2sOff, plan.SpdifOutFormatGetOff, plan.LldAioSetLoopBackOff
        };
        for (int i = 0; i < checkOffs.Length; i++)
        {
            e.LdrLitU32(1, checkOffs[i]);
            e.AddReg(2, 4, 1);
            e.LdrImm(0, 2, 0);
            e.LdrLitU32(1, plan.ExpectedPrologueInsn);
            e.CmpReg(0, 1);
            e.B($"ro_chk_ok_{i}", EQ);
            e.MovImm(1, (byte)(i + 2)); e.MovReg(2, 0); e.LdrLitSym(0, ".data", fmtFail); e.BlExternal("printk"); e.B("ro_exit");
            e.Label($"ro_chk_ok_{i}");
        }

        // Call audio_reg_addr_get() -> r5=va0, r6=swreg, r7=pa70
        e.LdrLitU32(0, plan.AudioRegAddrGetOff);
        e.AddReg(0, 4, 0);
        e.BlxReg(0);
        e.CmpImm(0, 0);
        e.B("ro_exit", EQ);
        e.LdrImm(5, 0, 0);    // va0
        e.LdrImm(6, 0, 4);    // swreg
        e.LdrImm(7, 0, 0x70); // pa70

        e.StrImm(7, 13, 0);
        e.MovReg(1, 4); e.MovReg(2, 5); e.MovReg(3, 6);
        e.LdrLitSym(0, ".data", fmt1);
        e.BlExternal("printk");

        // Read VirRegs: 0x17e0, 0x17f8, 0x2438, 0x243c, 0x215c, ae_getcodec(0)
        e.MovImm(0, 0); e.BlExternal("ae_getcodec"); e.MovReg(8, 0); // r8 = codec
        e.LdrLitU32(0, 0x17E0u); e.LdrReg(1, 6, 0);
        e.LdrLitU32(0, 0x17F8u); e.LdrReg(2, 6, 0);
        e.LdrLitU32(0, 0x2438u); e.LdrReg(3, 6, 0);
        e.LdrLitU32(0, 0x243Cu); e.LdrReg(9, 6, 0); e.StrImm(9, 13, 0);
        e.LdrLitU32(0, 0x215Cu); e.LdrReg(9, 6, 0); e.StrImm(9, 13, 4);
        e.StrImm(8, 13, 8);
        e.LdrLitSym(0, ".data", fmt2);
        e.BlExternal("printk");

        // Decode .LANCHOR1 from spdif_out_format_get -> spdif_bypass_mode & prev_spdif_bypass_mode
        e.LdrLitU32(0, plan.SpdifOutFormatGetOff);
        e.AddReg(8, 4, 0); // r8 = &spdif_out_format_get
        EmitDecodeMovwMovtGuarded(e, 8, plan.SpdifMovwRelOff, plan.SpdifMovtRelOff,
            plan.SpdifMovwMaskPattern, plan.SpdifMovtMaskPattern, dstReg: 9, failLabel: "ro_skip_spdif");
        e.AddImm(1, 9, (byte)plan.SpdifBypassRelOff); // &spdif_bypass_mode
        e.LdrImm(2, 1, 0);                            // spdif_bypass_mode
        e.LdrImm(3, 9, (int)plan.PrevSpdifBypassRelOff);
        e.LdrLitSym(0, ".data", fmt3);
        e.BlExternal("printk");

        e.Label("ro_skip_spdif");
        // Decode sdp_hdmi hrx via tztv_hdmi_soc_alsa_set_earc_audio_info -> is_ocl, subf2, hdmi_regs, earc_state, cs4020, cs3910
        e.LdrLitSym(8, "tztv_hdmi_soc_alsa_set_earc_audio_info");
        EmitDecodeMovwMovtGuarded(e, 8, plan.EarcInfoMovwRelOff, plan.EarcInfoMovtRelOff,
            plan.EarcInfoMovwMaskPattern, plan.EarcInfoMovtMaskPattern, dstReg: 9, failLabel: "ro_exit");
        e.CmpImm(9, 0); e.B("ro_exit", EQ);
        e.LdrImm(9, 9, 0); // gst_drv_handle_p
        e.CmpImm(9, 0); e.B("ro_exit", EQ);
        e.LdrImm(9, 9, (int)plan.DrvHrxOffset); // r9 = hrx
        e.CmpImm(9, 0); e.B("ro_exit", EQ);

        e.LdrbImm(2, 9, (int)plan.HrxIsOclOffset); // r2 = is_ocl
        EmitAddOffsetU32(e, 10, 9, plan.HrxSubf2Offset, 0);
        e.LdrbImm(3, 10, 0);                       // r3 = subf2
        EmitAddOffsetU32(e, 10, 9, plan.HrxHdmiRegsOffset, 0);
        e.LdrImm(10, 10, 0);                       // r10 = hdmi_regs
        e.StrImm(10, 13, 0);
        EmitAddOffsetU32(e, 11, 9, plan.HrxEarcStateOffset, 0);
        e.LdrImm(11, 11, 0);                       // r11 = earc_state
        e.StrImm(11, 13, 4);
        e.MovImm(0, 0); e.StrImm(0, 13, 8); e.StrImm(0, 13, 12);
        e.CmpImm(10, 0); e.B("ro_print_hdmi", EQ);
        e.LdrLitU32(0, plan.HdmiCsSubf1RegOff); e.LdrReg(11, 10, 0); e.StrImm(11, 13, 8);
        e.LdrLitU32(0, plan.HdmiCsSubf2RegOff); e.LdrReg(11, 10, 0); e.StrImm(11, 13, 12);

        e.Label("ro_print_hdmi");
        e.MovReg(1, 9);
        e.LdrLitSym(0, ".data", fmt4);
        e.BlExternal("printk");

        e.Label("ro_exit");
        e.AddImm(13, 13, 32);
        e.MvnImm(0, 124); // -125 (-ECANCELED) -> atomic auto-unload, ZERO writes!
        e.Pop(0x9FF0u);   // {r4..r11, ip, pc}
        e.FlushLiteralPool();
        uint initEnd = e.CurrentOffset;
        e.FunctionSymbols.Add(("init_module", initOff, initEnd - initOff));

        return AssembleRelocatableKo(
            plan: plan.ToDonorModulePlan(),
            modName: ModNameSpatialRo,
            textBytes: e.FinalizeBytes(),
            dataBytes: data.ToArray(),
            textRelocs: e.Relocs,
            funcSyms: e.FunctionSymbols,
            includeExit: false);
    }

    /// <summary>
    /// Resident RAM-only spatial ring &amp; eARC HBR/PCM driver (vab_spatial.ko, ~4.5 KB, ZERO .text patching!).
    /// Exposes /sys/kernel/debug/vab_spatial with full Linux VFS file_operations (open/read/write/release)
    /// so even SIGKILL of the userspace helper automatically runs vab_release() -> 1:1 hardware teardown!
    /// </summary>
    public static byte[] BuildSpatialRingModule(AlsaDiscoveryPlan plan)
    {
        if (!plan.Ok)
            throw new InvalidOperationException("Cannot build vab_spatial from failed ALSA discovery plan: " + plan.FailClosedReason);

        byte[] data = new byte[ST_TOTAL_DATA_SIZE];
        Encoding.ASCII.GetBytes("vab_spatial").CopyTo(data, ST_NAME);
        Encoding.ASCII.GetBytes("[VAB-LB] m=%u ptr=%08x nz=%u w=%08x %08x %08x %08x\n").CopyTo(data, ST_FMT_LB);
        Encoding.ASCII.GetBytes("[TDSP0] %.120s\n").CopyTo(data, ST_FMT_TDSP);

        var e = new ArmEmitter();
        EmitVabStopInternal(e, plan);
        uint openOff  = EmitVabOpen(e);
        uint relOff   = EmitVabRelease(e);
        uint readOff  = EmitVabRead(e, plan);
        uint writeOff = EmitVabWrite(e, plan);
        EmitVabInit(e, plan, openOff, relOff, readOff, writeOff);
        EmitVabCleanup(e);

        return AssembleRelocatableKo(
            plan: plan.ToDonorModulePlan(),
            modName: ModNameSpatial,
            textBytes: e.FinalizeBytes(),
            dataBytes: data,
            textRelocs: e.Relocs,
            funcSyms: e.FunctionSymbols,
            includeExit: true);
    }

    private static uint EmitVabStopInternal(ArmEmitter e, AlsaDiscoveryPlan plan)
    {
        uint off = e.CurrentOffset;
        e.Label("vab_stop_internal");
        e.Push(0x47F0u); // {r4..r10, lr} (32 B)
        e.SubImm(13, 13, 16);

        e.LdrLitSym(4, ".data", 0);
        e.LdrImm(5, 4, ST_SDP_BASE);
        e.LdrImm(6, 4, ST_FLAGS);
        e.CmpImm(6, 0);
        e.B("stop_done", EQ);

        // 1a. Restore V3 CA registers if patched
        e.TstImm(6, FLAG_CA_PATCHED);
        e.B("stop_chk_lb", EQ);
        e.LdrImm(7, 4, ST_HDMI_REGS);
        e.CmpImm(7, 0);
        e.B("stop_chk_lb", EQ);
        e.LdrImm(8, 4, ST_ORIG_CS4020);
        e.LdrLitU32(9, plan.HdmiCsSubf1RegOff);
        e.DsbSy();
        e.StrReg(8, 7, 9);
        e.LdrbImm(0, 4, ST_OCL_SUBF2 + 1);
        e.CmpImm(0, 0);
        e.B("stop_ca_sync", EQ);
        e.LdrImm(8, 4, ST_ORIG_CS3910);
        e.LdrLitU32(9, plan.HdmiCsSubf2RegOff);
        e.StrReg(8, 7, 9);
        e.Label("stop_ca_sync");
        e.DsbSy();

        // 1b. Disable loopback if active
        e.Label("stop_chk_lb");
        e.TstImm(6, FLAG_LOOPBACK_ON);
        e.B("stop_chk_tx4", EQ);
        e.MovImm(0, 0);
        e.LdrLitU32(1, plan.LldAioSetLoopBackOff);
        e.AddReg(1, 5, 1);
        e.BlxReg(1);

        // 1c. Stop I2S TX 4 if active
        e.Label("stop_chk_tx4");
        e.TstImm(6, FLAG_I2S_TX4_ACTIVE);
        e.B("stop_chk_spdif", EQ);
        e.MovImm(0, 0);
        e.StrImm(0, 13, 0);
        e.MovReg(1, 13);
        e.LdrLitU32(2, plan.AioOpenOff);
        e.AddReg(2, 5, 2);
        e.BlxReg(2);
        e.CmpImm(0, 0);
        e.B("stop_restore_hdmi_in", NE);
        e.LdrImm(7, 13, 0);
        e.MovReg(0, 7); e.MovImm(1, 4);
        e.LdrLitU32(2, plan.AioStopI2sOutOff); e.AddReg(2, 5, 2); e.BlxReg(2);
        e.MovReg(0, 7);
        e.LdrLitU32(2, plan.AioCloseOff); e.AddReg(2, 5, 2); e.BlxReg(2);

        e.Label("stop_restore_hdmi_in");
        e.LdrImm(0, 4, ST_ORIG_MCHCH);
        e.CmpImm(0, 0);
        e.B("stop_chk_spdif", EQ);
        e.LdrLitU32(2, plan.SetMchPcmChNumOff); e.AddReg(2, 5, 2); e.BlxReg(2);
        e.MovImm(0, 0);
        e.LdrLitU32(2, plan.HdmiInInfoOff); e.AddReg(2, 5, 2); e.BlxReg(2);
        e.CmpImm(0, 0);
        e.B("stop_clear_mch", EQ);
        e.LdrImm(1, 4, ST_ORIG_HDMI18); e.StrImm(1, 0, 0x18);
        e.LdrImm(1, 4, ST_ORIG_HDMI28); e.StrImm(1, 0, 0x28);
        e.Label("stop_clear_mch");
        e.MovImm(0, 0);
        e.StrImm(0, 4, ST_ORIG_MCHCH);

        // 1d. Restore spdif_bypass_mode
        e.Label("stop_chk_spdif");
        e.TstImm(6, FLAG_SPDIF_LOCKED);
        e.B("stop_chk_dec0", EQ);
        e.LdrImm(7, 4, ST_SPDIF_PTR);
        e.CmpImm(7, 0);
        e.B("stop_chk_dec0", EQ);
        e.LdrImm(8, 4, ST_ORIG_SPDIF);
        e.StrImm(8, 7, 0);
        e.DsbSy();
        e.LdrLitU32(2, plan.DigitalOutRestartOff); e.AddReg(2, 5, 2); e.BlxReg(2);

        // 1e. Stop & close DEC0 / PP
        e.Label("stop_chk_dec0");
        e.TstImm(6, FLAG_DEC0_OPEN);
        e.B("stop_clear_state", EQ);
        e.LdrImm(7, 4, ST_DEC0_HNDL);
        e.LdrImm(8, 4, ST_PP_HNDL);
        e.CmpImm(7, 0);
        e.B("stop_dec0_port", EQ);
        e.MovReg(0, 7);
        e.LdrLitU32(2, plan.AeStopOff); e.AddReg(2, 5, 2); e.BlxReg(2);

        e.Label("stop_dec0_port");
        e.TstImm(6, FLAG_PORT_ATTACHED);
        e.B("stop_close_handles", EQ);
        e.CmpImm(8, 0);
        e.B("stop_close_handles", EQ);
        e.MovReg(0, 8); e.MovImm(1, 0); e.MovImm(2, 2); e.MovImm(3, 0);
        e.LdrLitU32(9, plan.AeSetPortOff); e.AddReg(9, 5, 9); e.BlxReg(9);

        e.Label("stop_close_handles");
        e.CmpImm(8, 0);
        e.B("stop_close_dec0", EQ);
        e.MovReg(0, 8);
        e.LdrLitU32(2, plan.AeCloseOff); e.AddReg(2, 5, 2); e.BlxReg(2);

        e.Label("stop_close_dec0");
        e.CmpImm(7, 0);
        e.B("stop_reset_vr", EQ);
        e.MovReg(0, 7);
        e.LdrLitU32(2, plan.AeCloseOff); e.AddReg(2, 5, 2); e.BlxReg(2);

        e.Label("stop_reset_vr");
        e.LdrImm(7, 4, ST_SWREG_VA);
        e.LdrImm(8, 4, ST_DDR_PA);
        e.LdrLitU32(9, plan.RingDec0HbrOffset);
        e.AddReg(8, 8, 9);
        e.LdrLitU32(9, 0x2438u); e.StrReg(8, 7, 9);
        e.LdrLitU32(9, 0x243Cu); e.StrReg(8, 7, 9);
        e.LdrLitU32(9, 0x2400u); e.AddReg(9, 7, 9);
        e.MovImm(0, 0); e.StrhImm(0, 9, 0); e.StrhImm(0, 9, 2);
        e.DsbSy();

        e.TstImm(6, FLAG_DEC_USE_ACQ);
        e.B("stop_chk_rx2pwr", EQ);
        e.MovImm(0, 0);
        e.LdrLitU32(2, plan.ReleaseDecUseOff); e.AddReg(2, 5, 2); e.BlxReg(2);

        // 1f. Power off I2S RX 2 if enabled for V2b SysDevGetI2sRxPwrStatus(2)
        e.Label("stop_chk_rx2pwr");
        e.TstImm(6, 1, 12); // bit 8 = 0x100 (FLAG_RX2_PWR_ON)
        e.B("stop_chk_dspdbg", EQ);
        e.MovImm(0, 1); e.MovImm(1, 2); e.MovImm(2, 2); e.MovImm(3, 0);
        e.LdrLitU32(12, plan.LldAioI2sSetOff); e.AddReg(12, 5, 12); e.BlxReg(12);

        // 1g. If diagnostic TDSP0 debug log was enabled (bit 9 = 0x200), disable VR 0x1130 and dump recent 256B log slots from +0x2209000
        e.Label("stop_chk_dspdbg");
        e.TstImm(6, 2, 12); // bit 9 = 0x200
        e.B("stop_clear_state", EQ);
        e.LdrImm(7, 4, ST_SWREG_VA);
        e.LdrLitU32(8, 0x1130u); e.MovImm(0, 0); e.StrReg(0, 7, 8);
        e.LdrLitU32(8, 0x1134u); e.MovImm(0, 0); e.StrReg(0, 7, 8); e.DsbSy();
        e.LdrImm(8, 4, ST_DDR_VA);
        e.LdrLitU32(9, 0x02209000u); e.AddReg(8, 8, 9); // r8 = log ring VA (32 KiB = 128 * 256B slots)
        e.MovImm(9, 0);  // slot offset 0..0x7f00
        e.MovImm(10, 0); // printed count (cap at 24 lines)
        e.Label("stop_dbg_loop");
        e.LdrLitU32(0, 0x8000u); e.CmpReg(9, 0); e.B("stop_clear_state", HS);
        e.CmpImm(10, 24); e.B("stop_clear_state", HS);
        e.AddReg(1, 8, 9);
        e.LdrbImm(0, 1, 0);
        e.CmpImm(0, 0); e.B("stop_dbg_next", EQ);
        e.LdrLitSym(0, ".data", (uint)ST_FMT_TDSP);
        e.BlExternal("printk");
        e.AddImm(10, 10, 1);
        e.Label("stop_dbg_next");
        e.AddImm(9, 9, 1, 12); // += 256
        e.B("stop_dbg_loop");

        e.Label("stop_clear_state");
        e.MovImm(0, 0);
        e.StrImm(0, 4, ST_MODE);
        e.StrImm(0, 4, ST_FLAGS);
        e.StrImm(0, 4, ST_DEC0_HNDL);
        e.StrImm(0, 4, ST_PP_HNDL);
        e.StrImm(0, 4, ST_RING_WP);

        e.Label("stop_done");
        e.AddImm(13, 13, 16);
        e.Pop(0x87F0u);
        e.FlushLiteralPool();
        e.FunctionSymbols.Add(("vab_stop_internal", off, e.CurrentOffset - off));
        return off;
    }

    private static uint EmitVabOpen(ArmEmitter e)
    {
        uint off = e.CurrentOffset;
        e.Label("vab_open");
        e.LdrLitSym(3, ".data", (uint)ST_OPEN_FLAG);
        e.Label("open_retry");
        e.Ldrex(0, 3);
        e.CmpImm(0, 0);
        e.B("open_busy", NE);
        e.MovImm(1, 1);
        e.Strex(2, 1, 3);
        e.CmpImm(2, 0);
        e.B("open_retry", NE);
        e.DmbIsh();
        e.MovImm(0, 0);
        e.BxLr();
        e.Label("open_busy");
        e.Clrex();
        e.MvnImm(0, 15); // -16 (-EBUSY)
        e.BxLr();
        e.FlushLiteralPool();
        e.FunctionSymbols.Add(("vab_open", off, e.CurrentOffset - off));
        return off;
    }

    private static uint EmitVabRelease(ArmEmitter e)
    {
        uint off = e.CurrentOffset;
        e.Label("vab_release");
        e.Push(0x4010u); // {r4, lr} (8 B)
        e.Bl("vab_stop_internal");
        e.DmbIsh();
        e.LdrLitSym(4, ".data", (uint)ST_OPEN_FLAG);
        e.MovImm(0, 0);
        e.StrImm(0, 4, 0);
        e.DmbIsh();
        e.Pop(0x8010u);
        e.FlushLiteralPool();
        e.FunctionSymbols.Add(("vab_release", off, e.CurrentOffset - off));
        return off;
    }

    private static uint EmitVabRead(ArmEmitter e, AlsaDiscoveryPlan plan)
    {
        uint off = e.CurrentOffset;
        e.Label("vab_read");
        e.Push(0x47F0u); // {r4..r10, lr} (32 B)
        e.SubImm(13, 13, 56);
        e.MovReg(4, 1);
        e.MovReg(5, 2);
        e.CmpImm(5, VabStatusBytes);
        e.MovImm(5, VabStatusBytes, HI);
        e.LdrLitSym(6, ".data", 0);
        e.LdrImm(7, 6, ST_SWREG_VA);

        e.LdrLitU32(0, VabStatusMagic); e.StrImm(0, 13, 0);
        e.MovImm(0, 1);                 e.StrImm(0, 13, 4);
        e.LdrImm(0, 6, ST_MODE);        e.StrImm(0, 13, 8);
        e.LdrImm(0, 6, ST_FLAGS);
        // Live earc_state telemetry from sdp_hdmi hrx (if resolved):
        //   bits[19:16] = earc_state & 0xF, bit 12 (0x1000) = 1 iff earc_state == 7 (eARC active/locked!)
        e.LdrImm(1, 6, ST_HRX_PTR);
        e.CmpImm(1, 0);
        e.B("read_store_flags", EQ);
        e.LdrLitU32(2, plan.HrxEarcStateOffset);
        e.LdrReg(1, 1, 2);
        e.AndImm(2, 1, 0x0F);
        e.OrrReg(0, 0, 2, 16, 0);
        e.CmpImm(1, 7);
        e.B("read_store_flags", NE);
        e.LdrLitU32(2, 0x1000u);
        e.OrrReg(0, 0, 2);
        e.Label("read_store_flags");
        e.StrImm(0, 13, 12);
        e.LdrLitU32(1, 0x2438u); e.LdrReg(0, 7, 1); e.StrImm(0, 13, 16);
        e.LdrLitU32(1, 0x243Cu); e.LdrReg(0, 7, 1); e.StrImm(0, 13, 20);
        e.LdrLitU32(1, 0x215Cu); e.LdrReg(0, 7, 1); e.StrImm(0, 13, 24);
        e.MovImm(0, 0); e.BlExternal("ae_getcodec"); e.StrImm(0, 13, 28);

        e.MovImm(0, 0); e.StrImm(0, 13, 48);
        e.LdrImm(0, 6, ST_FLAGS);
        e.TstImm(0, FLAG_I2S_TX4_ACTIVE);
        e.B("read_chk_v2b_pcm", EQ);
        e.MovImm(0, 0); e.MovImm(1, 4); e.MovImm(2, 0x22); e.AddImm(3, 13, 48);
        e.LdrImm(8, 6, ST_SDP_BASE);
        e.LdrLitU32(9, plan.LldAioDmaGetOff);
        e.AddReg(9, 8, 9);
        e.BlxReg(9);
        e.B("read_skip_tx4");

        // When V2b is active (ST_MODE == 1), pack (midMainNz & 0xFFFF) | ((priMainNz & 0xFFFF) << 16)
        e.Label("read_chk_v2b_pcm");
        e.LdrImm(0, 6, ST_MODE);
        e.CmpImm(0, 1);
        e.B("read_skip_tx4", NE);
        e.LdrImm(8, 6, ST_DDR_VA);
        e.LdrLitU32(9, plan.RingMidMainOffset);
        e.AddReg(8, 8, 9);          // r8 = Mid Main VA
        e.MovImm(9, 0);             // r9 = byte offset
        e.MovImm(10, 0);            // r10 = Mid Main non-zero PCM words
        e.LdrLitU32(2, 0x8000u);    // 32 KiB scan (8192 words)
        e.Label("read_pcm_loop");
        e.CmpReg(9, 2); e.B("read_pcm_pri", HS);
        e.LdrReg(3, 8, 9);
        e.CmpImm(3, 0);
        e.AddImm(10, 10, 1, 0, NE);
        e.AddImm(9, 9, 4);
        e.B("read_pcm_loop");
        e.Label("read_pcm_pri");
        e.LdrImm(8, 6, ST_DDR_VA);
        e.LdrLitU32(9, plan.RingPriMainOffset);
        e.AddReg(8, 8, 9);          // r8 = Pri Main VA (+0x221A000)
        e.MovImm(9, 0);
        e.MovImm(1, 0);             // r1 = Pri Main non-zero PCM words
        e.Label("read_pri_loop");
        e.CmpReg(9, 2); e.B("read_pcm_done", HS);
        e.LdrReg(3, 8, 9);
        e.CmpImm(3, 0);
        e.AddImm(1, 1, 1, 0, NE);
        e.AddImm(9, 9, 4);
        e.B("read_pri_loop");
        e.Label("read_pcm_done");
        e.OrrReg(10, 10, 1, 16, 0); // low16 = midMainNz (<=8192), high16 = priMainNz (<=8192)
        e.StrImm(10, 13, 48);

        e.Label("read_skip_tx4");
        e.LdrImm(0, 13, 48);            e.StrImm(0, 13, 32);
        e.LdrImm(0, 6, ST_RING_WP);     e.StrImm(0, 13, 36);
        e.LdrImm(0, 6, ST_FRAMES);      e.StrImm(0, 13, 40);
        e.LdrImm(0, 6, ST_LAST_RC);
        e.LdrImm(2, 6, ST_MODE);
        e.CmpImm(2, 1);
        e.B("read_store_lastrc", NE);
        e.LdrLitU32(1, 0x2460u); e.LdrReg(0, 7, 1); // VR 0x2460 live HBR parser state during V2b
        e.Label("read_store_lastrc");
        e.StrImm(0, 13, 44);

        e.MovReg(0, 4); e.MovReg(1, 13); e.MovReg(2, 5);
        e.BlExternal("arm_copy_to_user");
        e.CmpImm(0, 0);
        e.B("read_ok", EQ);
        e.MvnImm(0, 13); // -14 (-EFAULT)
        e.B("read_ret");
        e.Label("read_ok");
        e.MovReg(0, 5);
        e.Label("read_ret");
        e.AddImm(13, 13, 56);
        e.Pop(0x87F0u);
        e.FlushLiteralPool();
        e.FunctionSymbols.Add(("vab_read", off, e.CurrentOffset - off));
        return off;
    }

    private static uint EmitVabWrite(ArmEmitter e, AlsaDiscoveryPlan plan)
    {
        uint off = e.CurrentOffset;
        e.Label("vab_write");
        // Push 10 regs {r4..r11, ip, lr} (40 B) + 320 B stack = 360 B (strictly 8-byte aligned)
        // [sp+0x00..0x0F]: VabCmdHdr {magic, op, arg0, arg1}
        // [sp+0x10..0x17]: out handles / irq scratch
        // [sp+0x18..0x117]: 256 B scratch (cfg[0xfc] OR txp[0x68]+rxp[0x30])
        e.Push(0x5FF0u);
        e.SubImm(13, 13, 1, 12); // -256 (0x01 ROR 24 = 0x100)
        e.SubImm(13, 13, 64);    // -64  -> total -320 B

        e.MovReg(4, 1); // r4 = ubuf
        e.MovReg(5, 2); // r5 = count
        e.CmpImm(5, VabCmdHdrBytes);
        e.B("wr_einval", LO);

        // Copy 16-byte VabCmdHdr from user
        e.MovReg(0, 13); e.MovReg(1, 4); e.MovImm(2, VabCmdHdrBytes);
        e.BlExternal("arm_copy_from_user");
        e.CmpImm(0, 0);
        e.B("wr_efault", NE);

        e.LdrImm(0, 13, 0); // magic
        e.LdrLitU32(1, VabCmdMagic);
        e.CmpReg(0, 1);
        e.B("wr_einval", NE);

        e.LdrLitSym(6, ".data", 0);  // r6 = &vab_state
        e.LdrImm(7, 6, ST_SDP_BASE); // r7 = sdp_base
        e.LdrImm(8, 13, 4);          // r8 = op
        e.LdrImm(9, 13, 8);          // r9 = arg0
        e.LdrImm(10, 13, 12);        // r10 = arg1

        e.CmpImm(8, (byte)VabOpPushMat);      e.B("op_push", EQ);
        e.CmpImm(8, (byte)VabOpPushPcm);      e.B("op_push", EQ);
        e.CmpImm(8, (byte)VabOpStartV2b);     e.B("op_start_v2b", EQ);
        e.CmpImm(8, (byte)VabOpStartV14);     e.B("op_start_v14", EQ);
        e.CmpImm(8, (byte)VabOpStop);         e.B("op_stop", EQ);
        e.CmpImm(8, (byte)VabOpPauseResume);  e.B("op_pause", EQ);
        e.CmpImm(8, (byte)VabOpLoopbackTest); e.B("op_loopback", EQ);
        e.CmpImm(8, (byte)VabOpSetCa);        e.B("op_set_ca", EQ);
        e.B("wr_einval");

        // --- OP_PUSH_MAT (2) / OP_PUSH_PCM (4): hot path ---
        e.Label("op_push");
        e.CmpImm(10, 0); e.B("wr_einval", EQ);
        e.LdrLitU32(0, 65536u); e.CmpReg(10, 0); e.B("wr_einval", HI);
        e.TstImm(10, 3); e.B("wr_einval", NE); // must be 4-byte aligned
        e.AddImm(0, 10, VabCmdHdrBytes);
        e.CmpReg(5, 0); e.B("wr_einval", LO);

        e.LdrImm(11, 6, ST_VBUF);
        e.CmpImm(11, 0); e.B("wr_enodev", EQ);
        e.MovReg(0, 11);
        e.AddImm(1, 4, VabCmdHdrBytes);
        e.MovReg(2, 10);
        e.BlExternal("arm_copy_from_user");
        e.CmpImm(0, 0); e.B("wr_efault", NE);

        // 32-bit wrap-safe copy vbuf -> ddr_va + 0x22e3000 + wp_off (mod 0x1c2000)
        e.LdrImm(0, 6, ST_DDR_VA);
        e.LdrLitU32(1, plan.RingDec0HbrOffset);
        e.AddReg(0, 0, 1);                  // r0 = ring_va
        e.LdrImm(1, 6, ST_RING_WP);         // r1 = pos
        e.LdrLitU32(2, plan.RingDec0HbrSize); // r2 = 0x1c2000
        e.MovImm(3, 0);                     // r3 = i
        e.Label("push_loop");
        e.CmpReg(3, 10); e.B("push_done", HS);
        e.LdrReg(12, 11, 3);
        e.StrReg(12, 0, 1);
        e.AddImm(3, 3, 4);
        e.AddImm(1, 1, 4);
        e.CmpReg(1, 2);
        e.MovImm(1, 0, HS);
        e.B("push_loop");
        e.Label("push_done");
        e.DsbSy();
        e.StrImm(1, 6, ST_RING_WP);
        e.LdrImm(3, 6, ST_FRAMES);
        e.AddImm(3, 3, 1);
        e.StrImm(3, 6, ST_FRAMES);

        // If mode == 1 (V2b): update VR 0x243c = ddr_pa + 0x22e3000 + new_wp
        e.LdrImm(0, 6, ST_MODE);
        e.CmpImm(0, 1);
        e.B("push_chk_v14", NE);
        e.LdrImm(2, 6, ST_DDR_PA);
        e.LdrLitU32(3, plan.RingDec0HbrOffset);
        e.AddReg(2, 2, 3);
        e.AddReg(2, 2, 1); // new physical WP
        e.LdrImm(0, 6, ST_SWREG_VA);
        e.LdrLitU32(3, 0x243Cu);
        e.StrReg(2, 0, 3);
        e.DsbSy();
        e.B("wr_ok");

        // If mode == 2|3 (V14) and TX4 DMA not yet kicked and frames >= 2: kick lldAioDmaSet(0, 4, 3, 0)
        e.Label("push_chk_v14");
        e.CmpImm(0, 2); e.B("push_try_kick", EQ);
        e.CmpImm(0, 3); e.B("wr_ok", NE);
        e.Label("push_try_kick");
        e.LdrImm(2, 6, ST_FLAGS);
        e.TstImm(2, FLAG_TX4_DMA_STARTED);
        e.B("wr_ok", NE);
        e.LdrImm(3, 6, ST_FRAMES);
        e.CmpImm(3, 2);
        e.B("wr_ok", LO);
        e.MovImm(0, 0); e.MovImm(1, 4); e.MovImm(2, 3); e.MovImm(3, 0);
        e.LdrLitU32(12, plan.LldAioDmaSetOff); e.AddReg(12, 7, 12); e.BlxReg(12);
        e.LdrImm(2, 6, ST_FLAGS);
        e.OrrImm(2, 2, FLAG_TX4_DMA_STARTED);
        e.StrImm(2, 6, ST_FLAGS);
        e.B("wr_ok");

        // --- OP_START_V2B (1): arg0 bit0=silentV11, bit1=skipDecUse ---
        e.Label("op_start_v2b");
        e.Bl("vab_stop_internal");
        e.MovImm(11, 0); // r11 = new flags
        e.TstImm(9, 2);  // skipDecUse?
        e.B("v2b_open_ae", NE);
        e.MovImm(0, 0);
        e.LdrLitU32(1, plan.TrySetDecUseOff); e.AddReg(1, 7, 1); e.BlxReg(1);
        e.CmpImm(0, 0); e.B("wr_ebusy", NE);
        e.OrrImm(11, 11, FLAG_DEC_USE_ACQ);

        e.Label("v2b_open_ae");
        e.MovImm(0, 0); e.StrImm(0, 13, 0x10); e.StrImm(0, 13, 0x14);
        e.MovImm(0, 0); e.AddImm(1, 13, 0x10); // dev_audio_ae_open(0, &dec0)
        e.LdrLitU32(2, plan.AeOpenOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.CmpImm(0, 0); e.B("v2b_fail_decuse", NE);
        e.MovImm(0, 3); e.AddImm(1, 13, 0x14); // dev_audio_ae_open(3, &pp)
        e.LdrLitU32(2, plan.AeOpenOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.CmpImm(0, 0); e.B("v2b_fail_dec0", NE);

        e.LdrImm(0, 13, 0x10); e.StrImm(0, 6, ST_DEC0_HNDL);
        e.LdrImm(1, 13, 0x14); e.StrImm(1, 6, ST_PP_HNDL);
        e.OrrImm(11, 11, FLAG_DEC0_OPEN);
        e.StrImm(11, 6, ST_FLAGS);

        // Zero first 4 frames (0x3c000 B) of ioremap DRAM ring + 32 KiB Mid Main PCM buffer via 32-bit aligned str loop
        e.LdrImm(0, 6, ST_DDR_VA);
        e.LdrLitU32(1, plan.RingDec0HbrOffset);
        e.AddReg(0, 0, 1);
        EmitZeroIoWords(e, baseReg: 0, byteLen: 0x3C000u, labelPrefix: "v2b_z");
        e.LdrImm(0, 6, ST_DDR_VA);
        e.LdrLitU32(1, plan.RingMidMainOffset);
        e.AddReg(0, 0, 1);
        EmitZeroIoWords(e, baseReg: 0, byteLen: 0x8000u, labelPrefix: "v2b_zm");
        e.LdrImm(0, 6, ST_DDR_VA);
        e.LdrLitU32(1, plan.RingPriMainOffset);
        e.AddReg(0, 0, 1);
        EmitZeroIoWords(e, baseReg: 0, byteLen: 0x8000u, labelPrefix: "v2b_zp");
        e.DsbSy();

        // CRITICAL (TDSP0.bin HBR_Parser_GetFrame @ 0x190180): SysDevGetI2sRxPwrStatus(2) checks *(u32*)0xa20908 & 1!
        // Keep I2S RX 2 DMA stopped (lldAioDmaSet(1,2,0,0)) so HW never overwrites +0x22e3000, then assert 0xa20908|=1 via lldAioI2sSet(1,2,1,0).
        e.MovImm(0, 1); e.MovImm(1, 2); e.MovImm(2, 0); e.MovImm(3, 0);
        e.LdrLitU32(12, plan.LldAioDmaSetOff); e.AddReg(12, 7, 12); e.BlxReg(12);
        e.MovImm(0, 1); e.MovImm(1, 2); e.MovImm(2, 1); e.MovImm(3, 0);
        e.LdrLitU32(12, plan.LldAioI2sSetOff); e.AddReg(12, 7, 12); e.BlxReg(12);
        e.OrrImm(11, 11, 1, 12); // bit 8 = FLAG_RX2_PWR_ON
        e.StrImm(11, 6, ST_FLAGS);

        e.LdrImm(0, 6, ST_SWREG_VA);
        e.LdrImm(1, 6, ST_DDR_PA);
        e.LdrLitU32(2, plan.RingDec0HbrOffset);
        e.AddReg(1, 1, 2);
        e.LdrLitU32(2, 0x2438u); e.StrReg(1, 0, 2);
        e.LdrLitU32(2, 0x243Cu); e.StrReg(1, 0, 2);
        e.LdrLitU32(2, 0x2400u); e.AddReg(2, 0, 2);
        e.Movw(3, 48000); e.StrhImm(3, 2, 0); // VR 0x2400 = 48000 Hz
        e.MovImm(3, 1);   e.StrhImm(3, 2, 2); // VR 0x2402 = 1 (HBR active)
        e.LdrLitU32(2, 0x2460u); e.MovImm(3, 0); e.StrReg(3, 0, 2);
        // Optional diagnostic TDSP0 printf capture (arg0 & 4): zero 32 KiB log ring +0x2209000, set VR 0x1120 = pa+0x2209000, VR 0x1130 = 0xFFFFFFFF
        e.TstImm(9, 4);
        e.B("v2b_after_dbg", EQ);
        e.LdrImm(0, 6, ST_DDR_VA); e.LdrLitU32(1, 0x02209000u); e.AddReg(0, 0, 1);
        EmitZeroIoWords(e, baseReg: 0, byteLen: 0x8000u, labelPrefix: "v2b_zd");
        e.LdrImm(0, 6, ST_SWREG_VA);
        e.LdrImm(1, 6, ST_DDR_PA); e.LdrLitU32(2, 0x02209000u); e.AddReg(1, 1, 2);
        e.LdrLitU32(2, 0x1120u); e.StrReg(1, 0, 2);
        e.LdrLitU32(2, 0x1130u); e.MvnImm(3, 0); e.StrReg(3, 0, 2);
        e.LdrLitU32(2, 0x1134u); e.StrReg(3, 0, 2);
        e.OrrImm(11, 11, 2, 12); // bit 9 = 0x200 (diag DSP log enabled)
        e.StrImm(11, 6, ST_FLAGS);
        e.Label("v2b_after_dbg");
        e.DsbSy();

        // dev_audio_ae_stop(dec0) -> dev_audio_ae_start(dec0, cfg={6, 0x37})
        e.LdrImm(0, 6, ST_DEC0_HNDL);
        e.LdrLitU32(2, plan.AeStopOff); e.AddReg(2, 7, 2); e.BlxReg(2);

        e.AddImm(0, 13, 0x18); e.MovImm(1, 0); e.MovImm(2, 0xFC);
        e.BlExternal("memset");
        e.MovImm(0, 6);    e.StrImm(0, 13, 0x18); // cfg[0] = 6 (HBR)
        e.MovImm(0, 0x37); e.StrImm(0, 13, 0x1C); // cfg[1] = 0x37 (MS12_MAT)
        e.LdrImm(0, 6, ST_DEC0_HNDL);
        e.AddImm(1, 13, 0x18);
        e.LdrLitU32(2, plan.AeStartOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.StrImm(0, 6, ST_LAST_RC);
        e.CmpImm(0, 0);
        e.B("v2b_start_ok", EQ);
        e.Bl("vab_stop_internal");
        e.B("wr_eio");

        e.Label("v2b_start_ok");
        // Unless silentV11 (arg0 & 1), route MAIN_OUT (0) <- DEC0 (2)
        e.TstImm(9, 1);
        e.B("v2b_finish", NE);
        e.LdrImm(0, 6, ST_PP_HNDL);
        e.MovImm(1, 0); e.MovImm(2, 2); e.MovImm(3, 1);
        e.LdrLitU32(12, plan.AeSetPortOff); e.AddReg(12, 7, 12); e.BlxReg(12);
        e.OrrImm(11, 11, FLAG_PORT_ATTACHED);
        e.StrImm(11, 6, ST_FLAGS);

        e.Label("v2b_finish");
        // Write VR 0x2400=48000, VR 0x2402=1, VR 0x2460=0 AFTER dev_audio_ae_start + setport (exact dev_aio_hbrin_callback order!)
        e.LdrImm(0, 6, ST_SWREG_VA);
        e.LdrLitU32(2, 0x2400u); e.AddReg(2, 0, 2);
        e.Movw(3, 48000); e.StrhImm(3, 2, 0);
        e.MovImm(3, 1);   e.StrhImm(3, 2, 2);
        e.LdrLitU32(2, 0x2460u); e.MovImm(3, 0); e.StrReg(3, 0, 2);
        e.DsbSy();
        e.MovImm(0, 1); e.StrImm(0, 6, ST_MODE);
        e.MovImm(0, 0); e.StrImm(0, 6, ST_RING_WP); e.StrImm(0, 6, ST_FRAMES);
        e.B("wr_ok");

        e.Label("v2b_fail_dec0");
        e.LdrImm(0, 13, 0x10);
        e.LdrLitU32(2, plan.AeCloseOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.Label("v2b_fail_decuse");
        e.TstImm(11, FLAG_DEC_USE_ACQ);
        e.B("wr_ebusy", EQ);
        e.MovImm(0, 0);
        e.LdrLitU32(2, plan.ReleaseDecUseOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.B("wr_ebusy");

        // Flush literal pool mid-function (jump over pool) so all literals stay well within +/-4095 B!
        e.B("wr_pool_skip_1");
        e.FlushLiteralPool();
        e.Label("wr_pool_skip_1");

        // --- OP_START_V14 (3): arg0 = 10 (PS MAT HBR) or 7 (PS MCH PCM) [| 0x100 diag bypass], arg1 = optional CA byte ---
        e.Label("op_start_v14");
        e.AndImm(0, 9, 0xFF);
        e.CmpImm(0, 10); e.B("v14_chk_earc", EQ);
        e.CmpImm(0, 7);  e.B("wr_einval", NE);
        e.Label("v14_chk_earc");
        // Fail-closed eARC guard: require live earc_state == 7 unless diagnostic bit 0x100 is explicitly passed
        e.TstImm(9, 1, 12); // bit 8 (0x100)
        e.B("v14_earc_ok", NE);
        e.LdrImm(0, 6, ST_HRX_PTR);
        e.CmpImm(0, 0); e.B("wr_ebusy", EQ);
        e.LdrLitU32(1, plan.HrxEarcStateOffset);
        e.LdrReg(0, 0, 1);
        e.CmpImm(0, 7); e.B("wr_ebusy", NE);
        e.Label("v14_earc_ok");
        e.AndImm(9, 9, 0xFF); // normalize r9 to 10 or 7
        e.Bl("vab_stop_internal");
        e.MovImm(11, 0);

        // Lock spdif_bypass_mode = 8 so avocd cannot restart I2S TX 4
        e.LdrImm(0, 6, ST_SPDIF_PTR);
        e.CmpImm(0, 0); e.B("v14_after_spdif", EQ);
        e.LdrImm(1, 0, 0);
        e.StrImm(1, 6, ST_ORIG_SPDIF);
        e.MovImm(1, 8);
        e.StrImm(1, 0, 0);
        e.DsbSy();
        e.OrrImm(11, 11, FLAG_SPDIF_LOCKED);

        e.Label("v14_after_spdif");
        // For mode=7 (PS MCH PCM): set Hdmi_In_info(0)+0x18=24, +0x28=2 and earc_mch_pcm_ch_num=8
        e.CmpImm(9, 7); e.B("v14_clear_ring", NE);
        e.LdrLitU32(2, plan.GetMchPcmChNumOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.CmpImm(0, 0); e.MovImm(0, 2, EQ);
        e.StrImm(0, 6, ST_ORIG_MCHCH);
        e.MovImm(0, 8);
        e.LdrLitU32(2, plan.SetMchPcmChNumOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.MovImm(0, 0);
        e.LdrLitU32(2, plan.HdmiInInfoOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.CmpImm(0, 0); e.B("v14_clear_ring", EQ);
        e.LdrImm(1, 0, 0x18); e.StrImm(1, 6, ST_ORIG_HDMI18);
        e.LdrImm(1, 0, 0x28); e.StrImm(1, 6, ST_ORIG_HDMI28);
        e.MovImm(1, 24); e.StrImm(1, 0, 0x18);
        e.MovImm(1, 2);  e.StrImm(1, 0, 0x28);

        e.Label("v14_clear_ring");
        e.LdrImm(0, 6, ST_DDR_VA);
        e.LdrLitU32(1, plan.RingDec0HbrOffset);
        e.AddReg(0, 0, 1);
        EmitZeroIoWords(e, baseReg: 0, byteLen: 0x3C000u, labelPrefix: "v14_z");
        e.DsbSy();

        // dev_audio_aio_start_i2s(mode=r9, clk_src=0)
        e.MovReg(0, 9); e.MovImm(1, 0);
        e.LdrLitU32(2, plan.AioStartI2sOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.OrrImm(11, 11, FLAG_I2S_TX4_ACTIVE);
        e.StrImm(11, 6, ST_FLAGS);

        // Disable RX2 IRQ enabled by devAio_DmaPlayI2s
        e.MovImm(0, 2); e.AddImm(1, 13, 0x10);
        e.LdrLitU32(2, plan.LldAioI2sRxDmaIntOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.LdrImm(0, 13, 0x10);
        e.LdrLitU32(2, plan.LldAioIsrDisableOff); e.AddReg(2, 7, 2); e.BlxReg(2);

        // Notify eARC TX: dev_audio_info_update_to_earc_tx(mode=r9, 1, 1)
        e.MovReg(0, 9); e.MovImm(1, 1); e.MovImm(2, 1);
        e.LdrLitU32(3, plan.InfoUpdateToEarcTxOff); e.AddReg(3, 7, 3); e.BlxReg(3);

        // Optional V3 CA=arg1 (only when arg1 != 0, is_ocl == 0, hdmi_regs != 0, earc_state == 7)
        e.CmpImm(10, 0); e.B("v14_finish", EQ);
        e.LdrbImm(0, 6, ST_OCL_SUBF2); e.CmpImm(0, 0); e.B("v14_finish", NE);
        e.LdrImm(0, 6, ST_HRX_PTR); e.CmpImm(0, 0); e.B("v14_finish", EQ);
        e.LdrLitU32(1, plan.HrxEarcStateOffset); e.LdrReg(0, 0, 1);
        e.CmpImm(0, 7); e.B("v14_finish", NE);
        e.LdrImm(0, 6, ST_HDMI_REGS); e.CmpImm(0, 0); e.B("v14_finish", EQ);
        EmitWriteV3Ca(e, plan, hdmiRegsReg: 0, stateReg: 6, caByteReg: 10, saveOrig: true);
        e.OrrImm(11, 11, FLAG_CA_PATCHED);
        e.StrImm(11, 6, ST_FLAGS);

        e.Label("v14_finish");
        e.MovImm(0, 2);
        e.CmpImm(9, 7);
        e.MovImm(0, 3, EQ);
        e.StrImm(0, 6, ST_MODE);
        e.MovImm(0, 0); e.StrImm(0, 6, ST_RING_WP); e.StrImm(0, 6, ST_FRAMES); e.StrImm(0, 6, ST_LAST_RC);
        e.B("wr_ok");

        // --- OP_STOP (5) ---
        e.Label("op_stop");
        e.Bl("vab_stop_internal");
        e.MovImm(0, 0); e.StrImm(0, 6, ST_LAST_RC);
        e.B("wr_ok");

        // --- OP_PAUSE_RESUME (6): arg0=1 pause, 0 resume; arg1=1 flush ---
        e.Label("op_pause");
        e.LdrImm(0, 6, ST_DEC0_HNDL);
        e.CmpImm(0, 0); e.B("wr_enodev", EQ);
        e.CmpImm(9, 0); e.B("op_do_resume", EQ);
        e.LdrLitU32(2, plan.AePauseOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.CmpImm(10, 0); e.B("wr_ok", EQ);
        // Flush: equalize VR 0x243c = VR 0x2438 AND resync ST_RING_WP = (VR 0x2438 - ring_pa)
        // so the very next OP_PUSH_MAT writes directly at the DSP read pointer (0 stale pre-seek audio!).
        e.LdrImm(0, 6, ST_SWREG_VA);
        e.LdrLitU32(1, 0x2438u); e.LdrReg(2, 0, 1); // r2 = current physical RP
        e.LdrImm(3, 6, ST_DDR_PA);
        e.LdrLitU32(1, plan.RingDec0HbrOffset);
        e.AddReg(3, 3, 1);                          // r3 = ring_pa
        e.SubReg(1, 2, 3);                          // r1 = rp_off = RP - ring_pa
        e.LdrLitU32(12, plan.RingDec0HbrSize);
        e.CmpReg(1, 12);
        e.MovImm(1, 0, HS);                         // fail-safe clamp if RP outside ring
        e.BicImm(1, 1, 3);                          // 4-byte align
        e.StrImm(1, 6, ST_RING_WP);                 // sync ST_RING_WP to RP offset!
        e.AddReg(2, 3, 1);                          // ring_pa + aligned_rp_off
        e.LdrLitU32(1, 0x243Cu); e.StrReg(2, 0, 1); // VR 0x243C = ring_pa + aligned_rp_off
        e.DsbSy();
        e.B("wr_ok");
        e.Label("op_do_resume");
        e.LdrLitU32(2, plan.AeResumeOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.B("wr_ok");

        // --- OP_SET_CA (8): arg0=caByte (0=restore), arg1=forceDiag (1 skips earc_state==7 check) ---
        e.Label("op_set_ca");
        e.LdrbImm(0, 6, ST_OCL_SUBF2); e.CmpImm(0, 0); e.B("wr_enodev", NE);
        e.LdrImm(0, 6, ST_HDMI_REGS); e.CmpImm(0, 0); e.B("wr_enodev", EQ);
        e.CmpImm(9, 0); e.B("ca_do_restore", EQ);
        e.CmpImm(10, 0); e.B("ca_apply", NE);
        e.LdrImm(1, 6, ST_HRX_PTR); e.CmpImm(1, 0); e.B("wr_enodev", EQ);
        e.LdrLitU32(2, plan.HrxEarcStateOffset); e.LdrReg(1, 1, 2);
        e.CmpImm(1, 7); e.B("wr_ebusy", NE);
        e.Label("ca_apply");
        e.LdrImm(1, 6, ST_FLAGS);
        e.TstImm(1, FLAG_CA_PATCHED);
        e.B("ca_apply_nosave", NE);
        EmitWriteV3Ca(e, plan, hdmiRegsReg: 0, stateReg: 6, caByteReg: 9, saveOrig: true);
        e.LdrImm(1, 6, ST_FLAGS); e.OrrImm(1, 1, FLAG_CA_PATCHED); e.StrImm(1, 6, ST_FLAGS);
        e.B("ca_readback");
        e.Label("ca_apply_nosave");
        EmitWriteV3Ca(e, plan, hdmiRegsReg: 0, stateReg: 6, caByteReg: 9, saveOrig: false);
        e.B("ca_readback");
        e.Label("ca_do_restore");
        e.LdrImm(1, 6, ST_FLAGS); e.TstImm(1, FLAG_CA_PATCHED); e.B("ca_readback", EQ);
        e.LdrImm(2, 6, ST_ORIG_CS4020); e.LdrLitU32(3, plan.HdmiCsSubf1RegOff); e.DsbSy(); e.StrReg(2, 0, 3);
        e.LdrbImm(2, 6, ST_OCL_SUBF2 + 1); e.CmpImm(2, 0); e.B("ca_rest_sync", EQ);
        e.LdrImm(2, 6, ST_ORIG_CS3910); e.LdrLitU32(3, plan.HdmiCsSubf2RegOff); e.StrReg(2, 0, 3);
        e.Label("ca_rest_sync");
        e.DsbSy();
        e.BicImm(1, 1, FLAG_CA_PATCHED); e.StrImm(1, 6, ST_FLAGS);
        e.Label("ca_readback");
        // Pack readback: low16 = cs4020[15:0], high16 = cs3910[15:0]
        e.LdrLitU32(2, plan.HdmiCsSubf1RegOff); e.LdrReg(1, 0, 2);
        e.LdrLitU32(2, 0xFFFFu); e.AndReg(1, 1, 2);
        e.LdrLitU32(3, plan.HdmiCsSubf2RegOff); e.LdrReg(3, 0, 3);
        e.AndReg(3, 3, 2);
        e.OrrReg(1, 1, 3, 16, 0);
        e.StrImm(1, 6, ST_LAST_RC);
        e.B("wr_ok");

        e.B("wr_pool_skip_2");
        e.FlushLiteralPool();
        e.Label("wr_pool_skip_2");

        // --- OP_LOOPBACK_TEST (7): V12 Silicon Loopback TX4 (+0x28b0000) -> 0xa210b0 -> RX2 (+0x22e3000) ---
        // arg0 = (waitMs & 0xFFFF) | (pcmMode << 16); pcmMode=0: HBR case 0x14 -> RX2 case 10; pcmMode=1: 8ch PCM case 0x17 -> RX2 case 12
        // arg1 = payloadLen (e.g. 61440 B, <= 65536 B, multiple of 4)
        e.Label("op_loopback");
        e.CmpImm(10, 8); e.B("wr_einval", LO);
        e.LdrLitU32(0, 65536u); e.CmpReg(10, 0); e.B("wr_einval", HI);
        e.TstImm(10, 3); e.B("wr_einval", NE);
        e.AddImm(0, 10, VabCmdHdrBytes);
        e.CmpReg(5, 0); e.B("wr_einval", LO);
        // Save pcmMode flag (bit 16 of arg0) in [sp+0x10] temporarily? No, [sp+0x10] used for aio_hndl -> save in [sp+0x0C] (arg1 already in r10!)
        e.LsrImm(0, 9, 16);
        e.AndImm(0, 0, 1);
        e.StrImm(0, 13, 0x0C); // [sp+0x0C] = pcmMode (0 or 1)
        e.LdrLitU32(0, 0xFFFFu);
        e.AndReg(9, 9, 0);     // r9 = waitMs
        e.CmpImm(9, 10); e.MovImm(9, 40, LO);
        e.CmpImm(9, 200); e.MovImm(9, 200, HI);

        e.Bl("vab_stop_internal");
        e.LdrImm(11, 6, ST_VBUF); e.CmpImm(11, 0); e.B("wr_enodev", EQ);
        e.MovReg(0, 11); e.AddImm(1, 4, VabCmdHdrBytes); e.MovReg(2, 10);
        e.BlExternal("arm_copy_from_user");
        e.CmpImm(0, 0); e.B("wr_efault", NE);

        // Fill TX4 case 0x14 buffer (+0x28b0000, size 0x78000 = 8 * 61440 B) with repeated test frame
        e.LdrImm(0, 6, ST_DDR_VA);
        e.LdrLitU32(1, plan.RingOutEncMatOffset);
        e.AddReg(0, 0, 1);                      // r0 = tx_va (+0x28b0000)
        e.LdrLitU32(1, plan.RingOutEncMatSize); // r1 = 0x78000
        e.MovImm(2, 0);                         // r2 = dst_off
        e.MovImm(3, 0);                         // r3 = src_off
        e.Label("lb_fill_tx");
        e.CmpReg(2, 1); e.B("lb_fill_done", HS);
        e.LdrReg(12, 11, 3);
        e.StrReg(12, 0, 2);
        e.AddImm(2, 2, 4);
        e.AddImm(3, 3, 4);
        e.CmpReg(3, 10);
        e.MovImm(3, 0, HS);
        e.B("lb_fill_tx");
        e.Label("lb_fill_done");

        // Zero RX2 buffer (+0x22e3000, 0x3C000 B = 240 KiB) via 32-bit aligned str loop (NEVER kernel memset on ioremap!)
        e.LdrImm(0, 6, ST_DDR_VA);
        e.LdrLitU32(1, plan.RingDec0HbrOffset);
        e.AddReg(0, 0, 1);
        EmitZeroIoWords(e, baseReg: 0, byteLen: 0x3C000u, labelPrefix: "lb_z");
        // Disable DSP1 MAT enc VirRegs (0x17e0=0, 0x17f8=0)
        e.LdrImm(0, 6, ST_SWREG_VA);
        e.MovImm(1, 0);
        e.LdrLitU32(2, 0x17E0u); e.StrReg(1, 0, 2);
        e.LdrLitU32(2, 0x17F8u); e.StrReg(1, 0, 2);
        e.DsbSy();

        // Lock spdif_bypass_mode = 8
        e.LdrImm(0, 6, ST_SPDIF_PTR);
        e.CmpImm(0, 0); e.B("lb_open_aio", EQ);
        e.LdrImm(1, 0, 0); e.StrImm(1, 6, ST_ORIG_SPDIF);
        e.MovImm(1, 8);    e.StrImm(1, 0, 0);
        e.DsbSy();

        e.Label("lb_open_aio");
        e.MovImm(0, 0); e.StrImm(0, 13, 0x10);
        e.MovImm(0, 0); e.AddImm(1, 13, 0x10);
        e.LdrLitU32(2, plan.AioOpenOff); e.AddReg(2, 7, 2); e.BlxReg(2);
        e.CmpImm(0, 0); e.B("lb_restore_spdif_err", NE);
        e.LdrImm(8, 13, 0x10); // r8 = aio_hndl

        // Populate txp @ [sp+0x18] (0x68 B) and rxp @ [sp+0x88] (0x30 B)
        e.MovReg(0, 8); e.MovImm(1, 4); e.AddImm(2, 13, 0x18);
        e.LdrLitU32(3, plan.AioGetI2sOutParamOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.MovReg(0, 8); e.MovImm(1, 2); e.AddImm(2, 13, 0x88);
        e.LdrLitU32(3, plan.AioGetI2sInParamOff); e.AddReg(3, 7, 3); e.BlxReg(3);

        // Stop TX4 & RX2 before reconfiguring
        e.MovReg(0, 8); e.MovImm(1, 4);
        e.LdrLitU32(3, plan.AioStopI2sOutOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.MovReg(0, 8); e.MovImm(1, 2);
        e.LdrLitU32(3, plan.AioStopI2sInOff); e.AddReg(3, 7, 3); e.BlxReg(3);

        // Configure TX4 & RX2 params based on [sp+0x0C] (0 = HBR 0x14->10, 1 = 8ch PCM 0x17->12, both on disjoint +0x28b0000 -> +0x22e3000!)
        e.LdrImm(1, 13, 0x0C);
        e.CmpImm(1, 0);
        e.B("lb_cfg_pcm", NE);

        // HBR mode: TX4 case 0x14 (+0x28b0000, 192 kHz 8ch HBR 16-bit 32FS) -> 0xa210b0 -> RX2 case 10 (+0x22e3000, HBR ES IN, BS_mode=0)
        e.MovImm(0, 0);
        e.LdrLitU32(3, plan.HdmiInInfoOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.CmpImm(0, 0); e.B("lb_hbr_after_flag", EQ);
        e.LdrbImm(1, 0, 0x10); e.StrImm(1, 13, 0x14); // save orig is_hbr
        e.MovImm(1, 1); e.StrbImm(1, 0, 0x10);        // is_hbr = 1 so devAio_DmaGetEsInConfig(10) is used!
        e.Label("lb_hbr_after_flag");
        e.MovImm(0, 2); e.MovImm(1, 0); // BS_mode=0 (HBR bitstream mode, matching dev_audio_hbr_in_start!)
        e.LdrLitU32(3, plan.LldAioI2sRxBsModeSetOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x18 + 0x04); // clk_src = 0
        e.MovImm(0, 3);    e.StrImm(0, 13, 0x18 + 0x08); // 128FS (192 kHz)
        e.MovImm(0, 0x0C); e.StrImm(0, 13, 0x18 + 0x0C); // 192 kHz
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x18 + 0x10); // HBR 16-bit
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x18 + 0x14);
        e.MovImm(0, 0x14); e.StrImm(0, 13, 0x18 + 0x48); // case 0x14 (+0x28b0000)
        e.MovImm(0, 1);    e.StrImm(0, 13, 0x18 + 0x5C);
        e.MovImm(0, 6);    e.StrImm(0, 13, 0x18 + 0x64);

        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x00);
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x04);
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x08); // matches dev_audio_hbr_in_start
        e.MovImm(0, 8);    e.StrImm(0, 13, 0x88 + 0x0C); // matches dev_audio_hbr_in_start
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x10); // 16-bit
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x14);
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x18);
        e.MovImm(0, 10);   e.StrImm(0, 13, 0x88 + 0x1C); // case 10 -> +0x22e3000 (devAio_DmaGetEsInConfig!)
        e.MovImm(0, 1);    e.StrImm(0, 13, 0x88 + 0x28); // FillDir = 1 (dev_audio_hbr_in_start)
        e.MovImm(0, 1);    e.StrImm(0, 13, 0x88 + 0x2C); // AddrMode = 1 (dev_audio_hbr_in_start)
        e.B("lb_start_io");

        e.Label("lb_cfg_pcm");
        // 8ch 24-bit PCM mode on STRICTLY DISJOINT buffers: TX4 case 0x16 (+0x28b0000) -> 0xa210b0 -> RX2 case 12 (+0x22e3000)
        e.MovImm(0, 8);
        e.LdrLitU32(3, plan.SetMchPcmChNumOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.MovImm(0, 2); e.MovImm(1, 1); // PCM mode: lldAio_I2SRX_BS_mode_set(2, 1)
        e.LdrLitU32(3, plan.LldAioI2sRxBsModeSetOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x18 + 0x04); // clk_src = 0
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x18 + 0x08); // ch = 0 (asb_test(4)!)
        e.MovImm(0, 8);    e.StrImm(0, 13, 0x18 + 0x0C); // 48 kHz
        e.MovImm(0, 8);    e.StrImm(0, 13, 0x18 + 0x10); // 24-bit
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x18 + 0x14);
        e.MovImm(0, 0x16); e.StrImm(0, 13, 0x18 + 0x48); // case 0x16 (+0x28b0000, disjoint from RX2 +0x22e3000!)
        e.MovImm(0, 3);    e.StrImm(0, 13, 0x18 + 0x5C);
        e.MovImm(0, 7);    e.StrImm(0, 13, 0x18 + 0x64);

        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x00);
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x04);
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x08); // ch = 0
        e.MovImm(0, 8);    e.StrImm(0, 13, 0x88 + 0x0C); // 48 kHz
        e.MovImm(0, 8);    e.StrImm(0, 13, 0x88 + 0x10); // 24-bit
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x14);
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x18);
        e.MovImm(0, 12);   e.StrImm(0, 13, 0x88 + 0x1C); // case 12 -> +0x22e3000 (devAio_DmaGetPcmInConfig!)
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x28); // FillDir = 0 (matches sdp_audio_asb_test(4): 24-bit in [23:0]!)
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x88 + 0x2C); // AddrMode = 0
        e.MovImm(0, 0);    e.StrImm(0, 13, 0x14);        // is_hbr = 0

        e.Label("lb_start_io");
        // Start TX4 (preserving 0xa210a8 bit 13 = 1 in HBR mode & 0 in PCM mode!), enable TX4 serializer, then start RX2!
        e.MovReg(0, 8); e.MovImm(1, 4); e.AddImm(2, 13, 0x18);
        e.LdrLitU32(3, plan.AioStartI2sOutOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.MovImm(0, 0); e.MovImm(1, 4); e.MovImm(2, 1); e.MovImm(3, 0);
        e.LdrLitU32(12, plan.LldAioI2sSetOff); e.AddReg(12, 7, 12); e.BlxReg(12);
        e.MovReg(0, 8); e.MovImm(1, 2); e.AddImm(2, 13, 0x88);
        e.LdrLitU32(3, plan.AioStartI2sInOff); e.AddReg(3, 7, 3); e.BlxReg(3);

        // In HBR mode ([sp+0x0C]==0), TX4 case 0x14 runs at 32FS while devAio_I2sRxInit hardcodes RX2 to 64FS (0xa2090c[3:2]=2)!
        // Clear 0xa2090c bits [3:2] to 0 (32FS) so RX2 matches TX4 32FS BCLK/LRCK framing!
        e.LdrImm(1, 13, 0x0C);
        e.CmpImm(1, 0); e.B("lb_after_rx2_fs", NE);
        e.LdrLitU32(0, 0x00A2090Cu);
        e.LdrLitU32(12, plan.SndHwReadlOff); e.AddReg(12, 7, 12); e.BlxReg(12);
        e.BicImm(1, 0, 0x0C);
        e.LdrLitU32(0, 0x00A2090Cu);
        e.LdrLitU32(12, plan.SndHwWritelOff); e.AddReg(12, 7, 12); e.BlxReg(12);
        e.Label("lb_after_rx2_fs");

        // Immediately restore Hdmi_In_info(0)+0x10 (is_hbr) now that RX2 DMA config is programmed!
        e.MovImm(0, 0);
        e.LdrLitU32(3, plan.HdmiInInfoOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.CmpImm(0, 0); e.B("lb_enable_mux", EQ);
        e.LdrImm(1, 13, 0x14); e.StrbImm(1, 0, 0x10);

        e.Label("lb_enable_mux");

        e.MovImm(0, 1);
        e.LdrLitU32(3, plan.LldAioSetLoopBackOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.LdrImm(0, 6, ST_MMIO_A21018);
        e.CmpImm(0, 0); e.B("lb_sleep", EQ);
        e.MovImm(1, 0); e.DsbSy(); e.StrImm(1, 0, 0); e.DsbSy();

        e.Label("lb_sleep");
        e.MovReg(0, 9); // waitMs
        e.BlExternal("msleep");

        // Sample RX2 hardware DMA current pointer (lldAioDmaGet(1, 2, 0x22, &sp[0x10])) BEFORE stopping RX2!
        e.MovImm(0, 0); e.StrImm(0, 13, 0x10);
        e.MovImm(0, 1); e.MovImm(1, 2); e.MovImm(2, 0x22); e.AddImm(3, 13, 0x10);
        e.LdrLitU32(12, plan.LldAioDmaGetOff); e.AddReg(12, 7, 12); e.BlxReg(12);

        // Atomic teardown of silicon loopback BEFORE scanning captured buffer!
        e.MovImm(0, 0);
        e.LdrLitU32(3, plan.LldAioSetLoopBackOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.MovImm(0, 2); e.MovImm(1, 0);
        e.LdrLitU32(3, plan.LldAioI2sRxBsModeSetOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.MovReg(0, 8); e.MovImm(1, 2);
        e.LdrLitU32(3, plan.AioStopI2sInOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.MovReg(0, 8); e.MovImm(1, 4);
        e.LdrLitU32(3, plan.AioStopI2sOutOff); e.AddReg(3, 7, 3); e.BlxReg(3);
        e.MovReg(0, 8);
        e.LdrLitU32(3, plan.AioCloseOff); e.AddReg(3, 7, 3); e.BlxReg(3);

        // Restore spdif_bypass_mode
        e.LdrImm(0, 6, ST_SPDIF_PTR);
        e.CmpImm(0, 0); e.B("lb_scan_rx", EQ);
        e.LdrImm(1, 6, ST_ORIG_SPDIF); e.StrImm(1, 0, 0); e.DsbSy();
        e.LdrLitU32(3, plan.DigitalOutRestartOff); e.AddReg(3, 7, 3); e.BlxReg(3);

        // Scan RX2 buffer (+0x22e3000, [0 .. 0x3C000 - arg1]) for 8-byte sync header vbuf[0..8], then count matching bytes!
        e.Label("lb_scan_rx");
        e.LdrImm(0, 6, ST_DDR_VA);
        e.LdrLitU32(1, plan.RingDec0HbrOffset);
        e.AddReg(0, 0, 1);         // r0 = rx_va
        e.LdrImm(1, 11, 0);        // r1 = expected word0 (Pa/Pb)
        e.LdrImm(2, 11, 4);        // r2 = expected word1 (Pc/Pd)
        e.LdrLitU32(3, 0x3C000u);
        e.SubReg(3, 3, 10);        // r3 = max_scan_off
        e.MovImm(8, 0);            // r8 = scan_off
        e.MovImm(9, 0);            // r9 = rx_nonzero_words
        e.StrImm(9, 6, ST_LAST_RC);
        e.StrImm(9, 6, ST_RING_WP);

        e.Label("lb_find_sync");
        e.CmpReg(8, 3); e.B("lb_no_sync", HI);
        e.LdrReg(12, 0, 8);
        e.CmpImm(12, 0); e.AddImm(9, 9, 1, 0, NE);
        e.CmpReg(12, 1); e.B("lb_next_word", NE);
        e.AddImm(12, 8, 4);
        e.LdrReg(12, 0, 12);
        e.CmpReg(12, 2); e.B("lb_sync_found", EQ);
        e.Label("lb_next_word");
        e.AddImm(8, 8, 4);
        e.B("lb_find_sync");

        e.Label("lb_sync_found");
        e.StrImm(8, 6, ST_RING_WP); // report sync byte offset in ring_wp_off
        e.AddReg(0, 0, 8);          // r0 = rx_va + sync_off
        e.MovImm(1, 0);             // r1 = i (0..arg1)
        e.MovImm(2, 0);             // r2 = matched_bytes
        e.Label("lb_cmp_loop");
        e.CmpReg(1, 10); e.B("lb_cmp_done", HS);
        e.LdrReg(3, 0, 1);
        e.LdrReg(12, 11, 1);
        e.CmpReg(3, 12);
        e.AddImm(2, 2, 4, 0, EQ);
        e.AddImm(1, 1, 4);
        e.B("lb_cmp_loop");
        e.Label("lb_cmp_done");
        e.StrImm(2, 6, ST_LAST_RC);  // matched_bytes (== 61440 for 100% bit-exact!)
        e.StrImm(9, 6, ST_FRAMES);   // rx_nonzero_words
        e.B("wr_ok");

        e.Label("lb_no_sync");
        // Find first non-zero word in rx_va[0..0x20000) so diagnostic log shows actual captured HBR words!
        e.MovImm(8, 0);
        e.LdrLitU32(3, 0x20000u);
        e.Label("lb_nz_find");
        e.CmpReg(8, 3); e.B("lb_nz_done", HS);
        e.LdrReg(12, 0, 8);
        e.CmpImm(12, 0); e.B("lb_nz_found", NE);
        e.AddImm(8, 8, 4);
        e.B("lb_nz_find");
        e.Label("lb_nz_done");
        e.MovImm(8, 0);
        e.Label("lb_nz_found");
        e.AddReg(0, 0, 8);
        e.LdrImm(1, 13, 0x0C);       // pcmMode
        e.LdrImm(2, 13, 0x10);       // rx_ptr
        e.StrImm(2, 6, ST_RING_WP);
        e.StrImm(9, 6, ST_FRAMES);
        e.LdrImm(12, 0, 0);  e.StrImm(12, 13, 0x00);
        e.LdrImm(12, 0, 4);  e.StrImm(12, 13, 0x04);
        e.LdrImm(12, 0, 8);  e.StrImm(12, 13, 0x08);
        e.LdrImm(12, 0, 12); e.StrImm(12, 13, 0x0C);
        e.MovReg(3, 9);              // nz
        e.LdrLitSym(0, ".data", (uint)ST_FMT_LB);
        e.BlExternal("printk");
        e.B("wr_ok");

        e.Label("lb_restore_spdif_err");
        e.LdrImm(0, 6, ST_SPDIF_PTR);
        e.CmpImm(0, 0); e.B("wr_eio", EQ);
        e.LdrImm(1, 6, ST_ORIG_SPDIF); e.StrImm(1, 0, 0); e.DsbSy();
        e.B("wr_eio");

        // Common return paths
        e.Label("wr_ok");     e.MovReg(0, 5);    e.B("wr_ret");
        e.Label("wr_einval"); e.MvnImm(0, 21);   e.B("wr_ret"); // -22
        e.Label("wr_efault"); e.MvnImm(0, 13);   e.B("wr_ret"); // -14
        e.Label("wr_ebusy");  e.MvnImm(0, 15);   e.B("wr_ret"); // -16
        e.Label("wr_enodev"); e.MvnImm(0, 18);   e.B("wr_ret"); // -19
        e.Label("wr_eio");    e.MvnImm(0, 4);    // -5
        e.Label("wr_ret");
        e.AddImm(13, 13, 64);
        e.AddImm(13, 13, 1, 12); // +320 B
        e.Pop(0x9FF0u);
        e.FlushLiteralPool();
        e.FunctionSymbols.Add(("vab_write", off, e.CurrentOffset - off));
        return off;
    }

    private static void EmitZeroIoWords(ArmEmitter e, int baseReg, uint byteLen, string labelPrefix)
    {
        // Strict 32-bit aligned zero loop safe for ARMv7 ioremap_nocache / MT_DEVICE memory (clobbers r1, r2, r3)
        e.MovImm(1, 0);
        e.MovImm(2, 0);
        e.LdrLitU32(3, byteLen);
        e.Label(labelPrefix + "_loop");
        e.CmpReg(2, 3);
        e.B(labelPrefix + "_done", HS);
        e.StrReg(1, baseReg, 2);
        e.AddImm(2, 2, 4);
        e.B(labelPrefix + "_loop");
        e.Label(labelPrefix + "_done");
    }

    private static void EmitWriteV3Ca(ArmEmitter e, AlsaDiscoveryPlan plan, int hdmiRegsReg, int stateReg, int caByteReg, bool saveOrig)
    {
        // Write CA byte into bits [15:8] of *(hdmi_regs + 0x4020) and (if subf2 != 0) *(hdmi_regs + 0x3910)
        // Clobbers r1, r2, r3, r12
        e.LdrLitU32(2, plan.HdmiCsSubf1RegOff);
        e.LdrReg(3, hdmiRegsReg, 2);
        e.DsbSy();
        if (saveOrig) e.StrImm(3, stateReg, ST_ORIG_CS4020);
        e.BicImm(3, 3, 0xFF, 12); // clear bits [15:8] (0xFF ROR 24 = 0xFF00)
        e.OrrReg(3, 3, caByteReg, 8, 0);
        e.DsbSy();
        e.StrReg(3, hdmiRegsReg, 2);

        e.LdrbImm(1, stateReg, ST_OCL_SUBF2 + 1); // subf2
        e.CmpImm(1, 0);
        string doneLbl = $"v3_ca_done_{e.CurrentOffset:x}";
        e.B(doneLbl, EQ);
        e.LdrLitU32(2, plan.HdmiCsSubf2RegOff);
        e.LdrReg(3, hdmiRegsReg, 2);
        e.DsbSy();
        if (saveOrig) e.StrImm(3, stateReg, ST_ORIG_CS3910);
        e.BicImm(3, 3, 0xFF, 12);
        e.OrrReg(3, 3, caByteReg, 8, 0);
        e.DsbSy();
        e.StrReg(3, hdmiRegsReg, 2);
        e.Label(doneLbl);
        e.DsbSy();
    }

    private static uint EmitVabInit(ArmEmitter e, AlsaDiscoveryPlan plan, uint openOff, uint relOff, uint readOff, uint writeOff)
    {
        uint off = e.CurrentOffset;
        e.Label("init_module");
        e.Push(0x47F0u); // {r4..r10, lr} (32 B)
        e.SubImm(13, 13, 16); // [sp+0] = 5th arg for debugfs_create_file (48 B total, 8-byte aligned)

        e.LdrLitSym(4, ".data", 0); // r4 = &vab_state
        // 1. Resolve sdp_base & verify sdp_audio_compr_init + audio_reg_addr_get + dev_audio_ae_open prologues
        e.LdrLitSym(5, "sdp_audio_compr_init");
        e.LdrImm(0, 5, 0);
        e.LdrLitU32(1, plan.ExpectedPrologueInsn);
        e.CmpReg(0, 1); e.B("init_einval", NE);

        e.LdrLitU32(2, plan.AnchorSymOff);
        e.SubReg(5, 5, 2); // r5 = sdp_base
        e.StrImm(5, 4, ST_SDP_BASE);

        uint[] guardOffs = { plan.AudioRegAddrGetOff, plan.AeOpenOff, plan.AeStartOff, plan.AeStopOff, plan.AioStartI2sOff, plan.SpdifOutFormatGetOff };
        for (int i = 0; i < guardOffs.Length; i++)
        {
            e.LdrLitU32(2, guardOffs[i]);
            e.AddReg(3, 5, 2);
            e.LdrImm(0, 3, 0);
            e.CmpReg(0, 1); e.B("init_einval", NE);
        }

        // 2. Call audio_reg_addr_get() -> store ddr_va, swreg_va, ddr_pa, and resolve 0xa21018 MMIO VA
        e.LdrLitU32(2, plan.AudioRegAddrGetOff);
        e.AddReg(2, 5, 2);
        e.BlxReg(2);
        e.CmpImm(0, 0); e.B("init_enodev", EQ);
        e.MovReg(6, 0); // r6 = audio_reg_addr
        e.LdrImm(1, 6, 0);    e.StrImm(1, 4, ST_DDR_VA);
        e.LdrImm(1, 6, 4);    e.StrImm(1, 4, ST_SWREG_VA);
        e.LdrImm(1, 6, 0x70); e.StrImm(1, 4, ST_DDR_PA);

        // Resolve 0xa21018 VA (identical 5-branch table as sdp_audio_asb_test)
        e.MovImm(7, 0);
        e.LdrImm(0, 6, 0x2C); e.CmpImm(0, 0); e.B("a2_b2", NE);
        e.LdrImm(0, 6, 0x28); e.LdrLitU32(1, 0x00A20000u); e.CmpReg(0, 1); e.B("a2_b2", NE);
        e.LdrImm(7, 6, 0x0C); e.LdrLitU32(1, 0x1018u); e.AddReg(7, 7, 1); e.B("a2_done");
        e.Label("a2_b2");
        e.LdrImm(0, 6, 0x54); e.CmpImm(0, 0); e.B("a2_b3", NE);
        e.LdrImm(0, 6, 0x50); e.LdrLitU32(1, 0x00A20000u); e.CmpReg(0, 1); e.B("a2_b3", NE);
        e.LdrImm(7, 6, 0x14); e.LdrLitU32(1, 0x1018u); e.AddReg(7, 7, 1); e.B("a2_done");
        e.Label("a2_b3");
        e.LdrImm(0, 6, 0x5C); e.CmpImm(0, 0); e.B("a2_b4", NE);
        e.LdrImm(0, 6, 0x58); e.LdrLitU32(1, 0x00A21000u); e.CmpReg(0, 1); e.B("a2_b4", NE);
        e.LdrImm(7, 6, 0x18); e.AddImm(7, 7, 0x18); e.B("a2_done");
        e.Label("a2_b4");
        e.LdrImm(0, 6, 0x64); e.CmpImm(0, 0); e.B("a2_b5", NE);
        e.LdrImm(0, 6, 0x60); e.LdrLitU32(1, 0x00A21000u); e.CmpReg(0, 1); e.B("a2_b5", NE);
        e.LdrImm(7, 6, 0x1C); e.AddImm(7, 7, 0x18); e.B("a2_done");
        e.Label("a2_b5");
        e.LdrImm(0, 6, 0x08); e.CmpImm(0, 0); e.B("a2_done", EQ);
        e.LdrLitU32(1, 0x00A21018u); e.LdrImm(2, 6, 0x20); e.SubReg(1, 1, 2); e.AddReg(7, 0, 1);
        e.Label("a2_done");
        e.StrImm(7, 4, ST_MMIO_A21018);

        // 3. Decode &spdif_bypass_mode from spdif_out_format_get
        e.LdrLitU32(2, plan.SpdifOutFormatGetOff);
        e.AddReg(6, 5, 2);
        EmitDecodeMovwMovtGuarded(e, 6, plan.SpdifMovwRelOff, plan.SpdifMovtRelOff,
            plan.SpdifMovwMaskPattern, plan.SpdifMovtMaskPattern, dstReg: 7, failLabel: "init_einval");
        EmitAddOffsetU32(e, 0, 7, plan.SpdifBypassRelOff, 1);     e.StrImm(0, 4, ST_SPDIF_PTR);
        EmitAddOffsetU32(e, 0, 7, plan.PrevSpdifBypassRelOff, 1); e.StrImm(0, 4, ST_PREV_SPDIF_PTR);

        // 4. Decode sdp_hdmi hrx, reject One Connect (is_ocl != 0) fail-closed!
        e.LdrLitSym(6, "tztv_hdmi_soc_alsa_set_earc_audio_info");
        EmitDecodeMovwMovtGuarded(e, 6, plan.EarcInfoMovwRelOff, plan.EarcInfoMovtRelOff,
            plan.EarcInfoMovwMaskPattern, plan.EarcInfoMovtMaskPattern, dstReg: 7, failLabel: "init_after_hdmi");
        e.CmpImm(7, 0); e.B("init_after_hdmi", EQ);
        e.LdrImm(7, 7, 0); e.CmpImm(7, 0); e.B("init_after_hdmi", EQ);
        e.LdrImm(7, 7, (int)plan.DrvHrxOffset); e.CmpImm(7, 0); e.B("init_after_hdmi", EQ);
        e.LdrbImm(0, 7, (int)plan.HrxIsOclOffset);
        e.StrbImm(0, 4, ST_OCL_SUBF2);
        e.CmpImm(0, 0); e.B("init_enodev", NE); // Fail-closed on One Connect!
        e.StrImm(7, 4, ST_HRX_PTR);
        EmitAddOffsetU32(e, 1, 7, plan.HrxSubf2Offset, 0);
        e.LdrbImm(0, 1, 0); e.StrbImm(0, 4, ST_OCL_SUBF2 + 1);
        EmitAddOffsetU32(e, 1, 7, plan.HrxHdmiRegsOffset, 0);
        e.LdrImm(0, 1, 0); e.StrImm(0, 4, ST_HDMI_REGS);

        e.Label("init_after_hdmi");
        // 5. Allocate 64 KiB staging buffer via vmalloc(65536)
        e.LdrLitU32(0, 65536u);
        e.BlExternal("vmalloc");
        e.CmpImm(0, 0); e.B("init_enomem", EQ);
        e.StrImm(0, 4, ST_VBUF);

        // 6. Populate 132-byte struct file_operations @ ST_FOPS (owner@0x00, read@0x08, write@0x0c, open@0x38, release@0x40)
        e.LdrLitSym(0, "__this_module", 0); e.StrImm(0, 4, ST_FOPS + 0x00);
        e.LdrLitSym(0, ".text", readOff);   e.StrImm(0, 4, ST_FOPS + 0x08);
        e.LdrLitSym(0, ".text", writeOff);  e.StrImm(0, 4, ST_FOPS + 0x0C);
        e.LdrLitSym(0, ".text", openOff);   e.StrImm(0, 4, ST_FOPS + 0x38);
        e.LdrLitSym(0, ".text", relOff);    e.StrImm(0, 4, ST_FOPS + 0x40);

        // 7. Register /sys/kernel/debug/vab_spatial (mode 0600 = 0x180)
        e.StrImm(4, 13, 0);            // 5th arg: &vab_fops (at .data+0)
        e.AddImm(0, 4, ST_NAME);       // name = "vab_spatial"
        e.Movw(1, 0x0180);             // 0600
        e.MovImm(2, 0);                // parent = NULL (debugfs root)
        e.MovImm(3, 0);                // data = NULL
        e.BlExternal("debugfs_create_file");
        e.CmpImm(0, 0); e.B("init_free_enodev", EQ);
        e.LdrLitU32(1, 0xFFFFF000u);
        e.CmpReg(0, 1); e.B("init_free_enodev", HS); // IS_ERR(dentry)
        e.StrImm(0, 4, ST_DENTRY);
        e.MovImm(0, 0); // stay resident!
        e.B("init_ret");

        e.Label("init_free_enodev");
        e.LdrImm(0, 4, ST_VBUF);
        e.BlExternal("vfree");
        e.MovImm(0, 0); e.StrImm(0, 4, ST_VBUF);
        e.Label("init_enodev"); e.MvnImm(0, 18); e.B("init_ret"); // -19
        e.Label("init_einval"); e.MvnImm(0, 21); e.B("init_ret"); // -22
        e.Label("init_enomem"); e.MvnImm(0, 11);                  // -12
        e.Label("init_ret");
        e.AddImm(13, 13, 16);
        e.Pop(0x87F0u);
        e.FlushLiteralPool();
        e.FunctionSymbols.Add(("init_module", off, e.CurrentOffset - off));
        return off;
    }

    private static uint EmitVabCleanup(ArmEmitter e)
    {
        uint off = e.CurrentOffset;
        e.Label("cleanup_module");
        e.Push(0x4010u); // {r4, lr} (8 B)
        e.LdrLitSym(4, ".data", 0);
        e.LdrImm(0, 4, ST_DENTRY);
        e.CmpImm(0, 0); e.B("clean_stop", EQ);
        e.BlExternal("debugfs_remove");
        e.MovImm(0, 0); e.StrImm(0, 4, ST_DENTRY);
        e.Label("clean_stop");
        e.Bl("vab_stop_internal");
        e.LdrImm(0, 4, ST_VBUF);
        e.CmpImm(0, 0); e.B("clean_done", EQ);
        e.BlExternal("vfree");
        e.MovImm(0, 0); e.StrImm(0, 4, ST_VBUF);
        e.Label("clean_done");
        e.Pop(0x8010u);
        e.FlushLiteralPool();
        e.FunctionSymbols.Add(("cleanup_module", off, e.CurrentOffset - off));
        return off;
    }

    // Validates movw/movt mask patterns at [baseReg+movwOff]/[baseReg+movtOff] and decodes 32-bit immediate into dstReg.
    // Clobbers r0, r1, r2, r3, r12, dstReg.
    private static void EmitDecodeMovwMovtGuarded(
        ArmEmitter e,
        int baseReg,
        uint movwOff,
        uint movtOff,
        uint movwMask,
        uint movtMask,
        int dstReg,
        string failLabel)
    {
        e.LdrImm(0, baseReg, (int)movwOff);
        e.LdrImm(1, baseReg, (int)movtOff);
        e.LdrLitU32(2, 0xFFF0F000u);
        e.AndReg(3, 0, 2);
        e.LdrLitU32(12, movwMask);
        e.CmpReg(3, 12);
        e.B(failLabel, NE);
        e.AndReg(3, 1, 2);
        e.LdrLitU32(12, movtMask);
        e.CmpReg(3, 12);
        e.B(failLabel, NE);

        e.LdrLitU32(2, 0x00000FFFu);
        e.LdrLitU32(3, 0x0000F000u);
        e.AndReg(dstReg, 0, 2);
        e.LsrImm(0, 0, 4);
        e.AndReg(0, 0, 3);
        e.OrrReg(dstReg, dstReg, 0);   // lo16
        e.AndReg(12, 1, 2);
        e.LsrImm(1, 1, 4);
        e.AndReg(1, 1, 3);
        e.OrrReg(12, 12, 1);           // hi16
        e.OrrReg(dstReg, dstReg, 12, 16, 0);
    }
}
