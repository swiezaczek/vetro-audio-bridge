using System.Buffers.Binary;
using System.Text;

namespace AudioBridge;

internal static partial class KoHollower
{
    public const string ModNameEdid      = "vab_edid";
    public const string ModNameLp        = "vab_lp";
    public const string ModNameHpd       = "vab_hpd";
    public const string ModNameSpatialRo = "vab_sp_ro";
    public const string ModNameSpatial   = "vab_spatial";

    private const uint AL = 0xE;
    private const uint EQ = 0x0;
    private const uint NE = 0x1;
    private const uint HS = 0x2;
    private const uint LO = 0x3;
    private const uint HI = 0x8;
    private const uint GE = 0xA;
    private const uint LT = 0xB;
    private const uint GT = 0xC;
    private const uint LE = 0xD;

    private sealed class TextReloc
    {
        public uint Offset;
        public byte RelType;
        public string SymName = "";
    }

    private sealed class LitEntry
    {
        public int InsnIndex;
        public int Rd;
        public uint Value;
        public string? SymName;
    }

    private sealed class BranchFixup
    {
        public int InsnIndex;
        public string Label = "";
        public uint Cond;
        public bool IsLink;
    }

    private sealed class ArmEmitter
    {
        private readonly List<uint> _words = new();
        private readonly Dictionary<string, int> _labels = new(StringComparer.Ordinal);
        private readonly List<BranchFixup> _fixups = new();
        private readonly List<LitEntry> _pendingLits = new();
        public List<TextReloc> Relocs { get; } = new();
        public List<(string Name, uint Offset, uint Size)> FunctionSymbols { get; } = new();

        public uint CurrentOffset => (uint)(_words.Count * 4);

        public void Label(string name) => _labels[name] = _words.Count;

        public void EmitWord(uint w) => _words.Add(w);

        public void Push(uint regMask) => EmitWord(0xE92D0000u | (regMask & 0xFFFFu));
        public void Pop(uint regMask, uint cond = AL) => EmitWord((cond << 28) | 0x08BD0000u | (regMask & 0xFFFFu));
        public void MovReg(int rd, int rm, uint cond = AL) => EmitWord((cond << 28) | 0x01A00000u | ((uint)rd << 12) | (uint)rm);
        public void MovImm(int rd, byte imm8, uint cond = AL) => EmitWord((cond << 28) | 0x03A00000u | ((uint)rd << 12) | imm8);
        public void MvnImm(int rd, byte imm8, uint cond = AL) => EmitWord((cond << 28) | 0x03E00000u | ((uint)rd << 12) | imm8);
        public void Movw(int rd, ushort imm16, uint cond = AL) =>
            EmitWord((cond << 28) | 0x03000000u | (((uint)imm16 & 0xF000u) << 4) | ((uint)rd << 12) | ((uint)imm16 & 0xFFFu));
        public void AddImm(int rd, int rn, byte imm8, int rotHalf = 0, uint cond = AL) =>
            EmitWord((cond << 28) | 0x02800000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)rotHalf & 0xFu) << 8) | imm8);
        public void SubImm(int rd, int rn, byte imm8, int rotHalf = 0, uint cond = AL) =>
            EmitWord((cond << 28) | 0x02400000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)rotHalf & 0xFu) << 8) | imm8);
        public void AddReg(int rd, int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x00800000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void SubReg(int rd, int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x00400000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void AndImm(int rd, int rn, byte imm8, uint cond = AL) =>
            EmitWord((cond << 28) | 0x02000000u | ((uint)rn << 16) | ((uint)rd << 12) | imm8);
        public void AndReg(int rd, int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x00000000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void OrrImm(int rd, int rn, byte imm8, int rotHalf = 0, uint cond = AL) =>
            EmitWord((cond << 28) | 0x03800000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)rotHalf & 0xFu) << 8) | imm8);
        public void OrrReg(int rd, int rn, int rm, int shiftImm = 0, int shiftType = 0, uint cond = AL) =>
            EmitWord((cond << 28) | 0x01800000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)shiftImm & 31u) << 7) | (((uint)shiftType & 3u) << 5) | (uint)rm);
        public void BicReg(int rd, int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x01C00000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void BicImm(int rd, int rn, byte imm8, int rotHalf = 0, uint cond = AL) =>
            EmitWord((cond << 28) | 0x03C00000u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)rotHalf & 0xFu) << 8) | imm8);
        public void RsbImm(int rd, int rn, byte imm8, uint cond = AL) =>
            EmitWord((cond << 28) | 0x02600000u | ((uint)rn << 16) | ((uint)rd << 12) | imm8);
        public void CmpImm(int rn, byte imm8, uint cond = AL) =>
            EmitWord((cond << 28) | 0x03500000u | ((uint)rn << 16) | imm8);
        public void CmpReg(int rn, int rm, uint cond = AL) =>
            EmitWord((cond << 28) | 0x01500000u | ((uint)rn << 16) | (uint)rm);
        public void TstImm(int rn, byte imm8, int rotHalf = 0, uint cond = AL) =>
            EmitWord((cond << 28) | 0x03100000u | ((uint)rn << 16) | (((uint)rotHalf & 0xFu) << 8) | imm8);
        public void LslImm(int rd, int rm, int shift) =>
            EmitWord(0xE1A00000u | ((uint)rd << 12) | (((uint)shift & 31u) << 7) | (uint)rm);
        public void LsrImm(int rd, int rm, int shift) =>
            EmitWord(0xE1A00020u | ((uint)rd << 12) | (((uint)shift & 31u) << 7) | (uint)rm);
        public void AsrImm(int rd, int rm, int shift) =>
            EmitWord(0xE1A00040u | ((uint)rd << 12) | (((uint)shift & 31u) << 7) | (uint)rm);
        public void LdrImm(int rd, int rn, int imm12) =>
            EmitWord(0xE5900000u | ((uint)rn << 16) | ((uint)rd << 12) | ((uint)imm12 & 0xFFFu));
        public void StrImm(int rd, int rn, int imm12) =>
            EmitWord(0xE5800000u | ((uint)rn << 16) | ((uint)rd << 12) | ((uint)imm12 & 0xFFFu));
        public void LdrReg(int rd, int rn, int rm) =>
            EmitWord(0xE7900000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void StrReg(int rd, int rn, int rm) =>
            EmitWord(0xE7800000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void LdrhImm(int rd, int rn, int imm8) =>
            EmitWord(0xE1D000B0u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)imm8 & 0xF0u) << 4) | ((uint)imm8 & 0xFu));
        public void StrhImm(int rd, int rn, int imm8) =>
            EmitWord(0xE1C000B0u | ((uint)rn << 16) | ((uint)rd << 12) | (((uint)imm8 & 0xF0u) << 4) | ((uint)imm8 & 0xFu));
        public void LdrbImm(int rd, int rn, int imm12) =>
            EmitWord(0xE5D00000u | ((uint)rn << 16) | ((uint)rd << 12) | ((uint)imm12 & 0xFFFu));
        public void StrbImm(int rd, int rn, int imm12) =>
            EmitWord(0xE5C00000u | ((uint)rn << 16) | ((uint)rd << 12) | ((uint)imm12 & 0xFFFu));
        public void LdrbReg(int rd, int rn, int rm) =>
            EmitWord(0xE7D00000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void StrbReg(int rd, int rn, int rm) =>
            EmitWord(0xE7C00000u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rm);
        public void DsbSy() => EmitWord(0xF57FF04Fu);
        public void DmbIsh() => EmitWord(0xF57FF05Bu);
        public void Ldrex(int rt, int rn) => EmitWord(0xE1900F9Fu | ((uint)rn << 16) | ((uint)rt << 12));
        public void Strex(int rd, int rt, int rn) => EmitWord(0xE1800F90u | ((uint)rn << 16) | ((uint)rd << 12) | (uint)rt);
        public void Clrex() => EmitWord(0xF57FF01Fu);
        public void BlxReg(int rm) => EmitWord(0xE12FFF30u | (uint)rm);
        public void BxLr() => EmitWord(0xE12FFF1Eu);

        public void B(string label, uint cond = AL)
        {
            _fixups.Add(new BranchFixup { InsnIndex = _words.Count, Label = label, Cond = cond, IsLink = false });
            EmitWord(0);
        }

        public void Bl(string label)
        {
            _fixups.Add(new BranchFixup { InsnIndex = _words.Count, Label = label, Cond = AL, IsLink = true });
            EmitWord(0);
        }

        public void BlExternal(string symName)
        {
            Relocs.Add(new TextReloc { Offset = CurrentOffset, RelType = KoElfConst.R_ARM_CALL, SymName = symName });
            EmitWord(0xEBFFFFFEu); // ARM BL with -2 word addend for R_ARM_CALL
        }

        public void LdrLitU32(int rd, uint value)
        {
            _pendingLits.Add(new LitEntry { InsnIndex = _words.Count, Rd = rd, Value = value });
            EmitWord(0);
        }

        public void LdrLitSym(int rd, string symName, uint addend = 0)
        {
            _pendingLits.Add(new LitEntry { InsnIndex = _words.Count, Rd = rd, Value = addend, SymName = symName });
            EmitWord(0);
        }

        public void FlushLiteralPool()
        {
            foreach (var lit in _pendingLits)
            {
                int poolWordIdx = _words.Count;
                int byteDelta = (poolWordIdx - (lit.InsnIndex + 2)) * 4;
                if (byteDelta < 0 || byteDelta > 4095)
                    throw new InvalidOperationException($"ARM literal pool out of range: {byteDelta}");
                _words[lit.InsnIndex] = 0xE59F0000u | ((uint)lit.Rd << 12) | (uint)byteDelta;
                if (lit.SymName != null)
                {
                    Relocs.Add(new TextReloc
                    {
                        Offset = (uint)(poolWordIdx * 4),
                        RelType = KoElfConst.R_ARM_ABS32,
                        SymName = lit.SymName
                    });
                }
                EmitWord(lit.Value);
            }
            _pendingLits.Clear();
        }

        public byte[] FinalizeBytes()
        {
            if (_pendingLits.Count > 0) FlushLiteralPool();
            foreach (var fx in _fixups)
            {
                if (!_labels.TryGetValue(fx.Label, out int targetIdx))
                    throw new InvalidOperationException("Unresolved ARM label: " + fx.Label);
                int wordDelta = targetIdx - (fx.InsnIndex + 2);
                if (wordDelta < -0x800000 || wordDelta > 0x7FFFFF)
                    throw new InvalidOperationException($"ARM branch out of range: {fx.Label}");
                uint op = fx.IsLink ? 0x0B000000u : 0x0A000000u;
                _words[fx.InsnIndex] = (fx.Cond << 28) | op | ((uint)wordDelta & 0x00FFFFFFu);
            }
            var bytes = new byte[_words.Count * 4];
            for (int i = 0; i < _words.Count; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), _words[i]);
            return bytes;
        }
    }

    // Build resident vab_edid.ko (init_module installs guarded BL hook, cleanup_module restores exact orig insn + I-cache flush)
    public static byte[] BuildEdidModule(HdmiDiscoveryPlan plan)
    {
        if (!plan.Ok) throw new InvalidOperationException("Cannot build vab_edid from failed discovery plan: " + plan.FailClosedReason);

        var e = new ArmEmitter();

        // 1. vab_edid_rewrite_cta(u8 *edid in r0, u32 numBlocks in r1) — pure leaf-style ARMv7 CTA-861 2.0 + 2.1FS rewriter
        uint rewriteOff = e.CurrentOffset;
        EmitCtaEdidRewriter(e);
        uint rewriteEnd = e.CurrentOffset;
        e.FunctionSymbols.Add(("vab_edid_rewrite_cta", rewriteOff, rewriteEnd - rewriteOff));

        // 2. vab_edid_handler — trampoline invoked via BL from WriteEDID hook site
        uint handlerOff = e.CurrentOffset;
        e.Label("vab_edid_handler");
        e.Push(0x5FFFu); // r0..r11, ip, lr (56 B, 8-byte AAPCS aligned)
        e.MovReg(0, plan.EdidPtrReg);
        if (plan.EdidBlockCountReg >= 4 && plan.EdidBlockCountReg <= 11)
            e.MovReg(1, plan.EdidBlockCountReg);
        else
            e.MovImm(1, 2);
        e.Bl("vab_edid_rewrite_cta");
        e.Pop(0x5FFFu);  // r0..r11, ip, lr
        e.EmitWord(plan.WriteEdidExpectedInsn); // displaced original reg-to-reg mov (e.g. mov r2, r4)
        e.BxLr();
        uint handlerEnd = e.CurrentOffset;
        e.FunctionSymbols.Add(("vab_edid_handler", handlerOff, handlerEnd - handlerOff));

        // 3. init_module (vab_edid_init)
        uint initOff = e.CurrentOffset;
        e.Label("init_module");
        e.Push(0x41F0u); // r4..r8, lr (24 B, 8-byte AAPCS aligned)
        if (plan.HasIsOclGuard)
        {
            // Runtime One Connect guard via ctx->str_platform_type.is_ocl (hrx on PontusM, p_hsi on RheaM)
            EmitResolveCtxAndEarcOwner(e, plan, dstCtxReg: 4, dstEarcOwnerReg: 5, failEinvalLabel: "edid_fail_einval", failEnodevLabel: "edid_fail_enodev", lpSymOutReg: 8);
            e.LdrbImm(0, 4, (int)plan.HrxIsOclOffset);
            e.CmpImm(0, 0);
            e.B("edid_fail_enodev", NE);
        }
        e.LdrLitSym(4, "tztv_hdmi_switch_get_audio_cap");
        int hookDelta = unchecked((int)(plan.WriteEdidHookOff - plan.ApiAnchorSymOff));
        e.LdrLitU32(1, unchecked((uint)hookDelta));
        e.AddReg(4, 4, 1); // r4 = hook_addr
        e.LdrLitU32(5, plan.WriteEdidExpectedInsn);
        e.LdrImm(0, 4, 0); // r0 = *(u32*)hook_addr
        e.CmpReg(0, 5);
        e.B("edid_guard_ok", EQ);
        e.Label("edid_fail_einval");
        e.MvnImm(0, 21);   // -22 (-EINVAL) — zero writes!
        e.Pop(0x81F0u);

        e.Label("edid_fail_enodev");
        e.MvnImm(0, 18);   // -19 (-ENODEV) — One Connect or uninitialized hrx
        e.Pop(0x81F0u);

        e.Label("edid_guard_ok");
        e.LdrLitSym(6, ".text", handlerOff); // r6 = &vab_edid_handler
        e.AddImm(0, 4, 8);
        e.SubReg(0, 6, 0);   // r0 = handler - (hook_addr + 8)
        e.AsrImm(1, 0, 2);   // r1 = delta >> 2
        e.LslImm(2, 1, 8);
        e.AsrImm(2, 2, 8);
        e.CmpReg(1, 2);
        e.B("edid_bl_ok", EQ);
        e.MvnImm(0, 33);     // -34 (-ERANGE)
        e.Pop(0x81F0u);

        e.Label("edid_bl_ok");
        e.BicImm(1, 1, 0xFF, 4);        // r1 &= 0x00FFFFFF (0xFF ROR 8 = 0xFF000000)
        e.OrrImm(6, 1, 0xEB, 4);        // r6 = 0xEB000000 | imm24 (ARM BL)
        e.LdrLitSym(7, ".data", 0);     // r7 = &vab_state
        e.StrImm(4, 7, 0);              // vab_state.hooked_addr
        e.StrImm(5, 7, 4);              // vab_state.orig_insn
        e.StrImm(6, 7, 8);              // vab_state.patched_insn
        e.MovReg(0, 4);
        e.AddImm(1, 7, 8);
        e.MovImm(2, 4);
        e.BlExternal("probe_kernel_write");
        e.CmpImm(0, 0);
        e.B("edid_write_ok", EQ);
        e.MovImm(1, 0);
        e.StrImm(1, 7, 0);              // clear hooked_addr on write failure
        e.Pop(0x81F0u);

        e.Label("edid_write_ok");
        e.BlExternal("v7_flush_kern_cache_all");
        e.MovImm(0, 0);                 // return 0 -> stay resident!
        e.Pop(0x81F0u);
        e.FlushLiteralPool();
        uint initEnd = e.CurrentOffset;
        e.FunctionSymbols.Add(("init_module", initOff, initEnd - initOff));

        // 4. cleanup_module (vab_edid_exit — called by rmmod vab_edid)
        uint exitOff = e.CurrentOffset;
        e.Label("cleanup_module");
        e.Push(0x4070u); // r4, r5, r6, lr (16 B, 8-byte AAPCS aligned)
        e.LdrLitSym(4, ".data", 0);
        e.LdrImm(5, 4, 0); // r5 = hooked_addr
        e.CmpImm(5, 0);
        e.Pop(0x8070u, EQ);
        e.LdrImm(0, 5, 0); // current insn at hooked_addr
        e.LdrImm(1, 4, 8); // expected patched_insn
        e.CmpReg(0, 1);
        e.Pop(0x8070u, NE); // do not touch if externally modified
        e.MovReg(0, 5);
        e.AddImm(1, 4, 4); // &orig_insn
        e.MovImm(2, 4);
        e.BlExternal("probe_kernel_write");
        e.BlExternal("v7_flush_kern_cache_all");
        e.MovImm(0, 0);
        e.StrImm(0, 4, 0); // clear hooked_addr
        e.MovImm(0, 20);
        e.BlExternal("msleep"); // 20 ms drain barrier before module_free
        e.Pop(0x8070u);
        e.FlushLiteralPool();
        uint exitEnd = e.CurrentOffset;
        e.FunctionSymbols.Add(("cleanup_module", exitOff, exitEnd - exitOff));

        byte[] textBytes = e.FinalizeBytes();
        byte[] dataBytes = new byte[16]; // { hooked_addr, orig_insn, patched_insn, reserved }

        return AssembleRelocatableKo(
            plan: plan,
            modName: ModNameEdid,
            textBytes: textBytes,
            dataBytes: dataBytes,
            textRelocs: e.Relocs,
            funcSyms: e.FunctionSymbols,
            includeExit: true);
    }

    // Build one-shot vab_lp.ko (enable=true/false) synchronized under state_machine_thread_sem
    // with runtime instruction guards + DMAC re-acq fix across states 4..7; returns -ENOENT (-2) on success.
    // When ramOnly=true (only valid with enable=false, used during standby pm!=1), clears kernel RAM flags
    // (is_enable_earc_loopback=0, RheaL alsa_sw_dep=1) under state_machine_thread_sem with ZERO MMIO calls!
    public static byte[] BuildLoopbackModule(HdmiDiscoveryPlan plan, bool enable, bool ramOnly = false)
    {
        if (!plan.Ok) throw new InvalidOperationException("Cannot build vab_lp from failed discovery plan: " + plan.FailClosedReason);
        if (!plan.HasStateMachineSem) throw new InvalidOperationException("Cannot build synchronized vab_lp without state_machine_thread_sem offset");
        if (ramOnly && enable) throw new ArgumentException("ramOnly is only valid when disabling loopback", nameof(ramOnly));

        var e = new ArmEmitter();
        uint initOff = e.CurrentOffset;
        e.Label("init_module");
        e.Push(0x47F0u); // r4, r5, r6, r7, r8, r9, r10, lr (32 B, 8-byte AAPCS aligned)

        // Resolve r4 = &tztv_hdmi_stc_earc_arc_loopback_ctrl, r5 = ctx, r10 = earcOwner (with runtime movw/movt opcode guards)
        EmitResolveCtxAndEarcOwner(e, plan, dstCtxReg: 5, dstEarcOwnerReg: 10, failEinvalLabel: "lp_fail_einval", failEnodevLabel: "lp_fail_enodev", lpSymOutReg: 4);

        // Runtime One Connect guard: reject if ctx->str_platform_type.is_ocl != 0 (before acquiring any lock)
        if (plan.HasIsOclGuard)
        {
            e.LdrbImm(0, 5, (int)plan.HrxIsOclOffset);
            e.CmpImm(0, 0);
            e.B("lp_fail_enodev", NE);
        }

        if (!ramOnly)
        {
            // Compute sdp_base = r4 - SdpLoopbackSymOff, then fn_hmon (r7) & fn_set_state (r8) with entry-instruction guards (before locking)
            e.LdrLitU32(0, plan.SdpLoopbackSymOff);
            e.SubReg(4, 4, 0); // r4 = sdp_base

            e.LdrLitU32(0, plan.SdpHmonSymOff);
            e.AddReg(7, 4, 0); // r7 = fn_hmon
            e.LdrImm(0, 7, 0);
            e.LdrLitU32(1, plan.ExpectedHmonInsn);
            e.CmpReg(0, 1);
            e.B("lp_fail_einval", NE);

            e.LdrLitU32(0, plan.SdpSetStateSymOff);
            e.AddReg(8, 4, 0); // r8 = fn_set_state
            e.LdrImm(0, 8, 0);
            e.LdrLitU32(1, plan.ExpectedSetStateInsn);
            e.CmpReg(0, 1);
            e.B("lp_fail_einval", NE);
        }

        // Compute r6 = &state_machine_thread_sem (PontusM: ctx + off; RheaL/RheaM: *(ctx + hopOff) + off)
        if (plan.SemPtrHopOff < 0)
        {
            EmitAddOffsetU32(e, dstReg: 6, baseReg: 5, offset: plan.SemTotalOff, scratchReg: 0);
        }
        else
        {
            e.LdrImm(6, 5, plan.SemPtrHopOff);
            e.CmpImm(6, 0);
            e.B("lp_fail_enodev", EQ);
            EmitAddOffsetU32(e, dstReg: 6, baseReg: 6, offset: plan.SemTotalOff, scratchReg: 0);
        }

        // Acquire state_machine_thread_sem via down_interruptible(sem) for strict mutual exclusion with sdp_hdmi_earctx_state_machine
        e.MovReg(0, 6);
        e.BlExternal("down_interruptible");
        e.CmpImm(0, 0);
        e.B("lp_fail_ebusy", NE);

        // === CRITICAL SECTION (holding state_machine_thread_sem) ===
        if (!ramOnly)
        {
            // Check is_halt_earc_state_machine == 0 (only required when invoking MMIO HMON / state-machine)
            EmitAddOffsetU32(e, dstReg: 0, baseReg: 10, offset: plan.HrxHaltSmTotalOff, scratchReg: 1);
            e.LdrbImm(0, 0, 0);
            e.CmpImm(0, 0);
            e.B("lp_unlock_ebusy", NE);

            // Read earc_state into callee-saved r9 before touching HMON/loopback
            EmitAddOffsetU32(e, dstReg: 0, baseReg: 10, offset: plan.HrxEarcStateTotalOff, scratchReg: 1);
            e.LdrImm(9, 0, 0);
        }

        // 1. Atomically update earc_tx_info.dbg_opt.is_enable_earc_loopback (pure kernel RAM write;
        //    userspace holds sdp-hdmi/get across finit_module when !ramOnly).
        EmitAddOffsetU32(e, dstReg: 0, baseReg: 10, offset: plan.EarcLoopbackFlagTotalOff, scratchReg: 1);
        e.MovImm(1, (byte)(enable ? 1 : 0));
        e.StrbImm(1, 0, 0);

        if (plan.HasRhealAlsaSwDepFlag)
        {
            // RheaL eARC FSM gates DMAC config & audio infoframe source on g_dbg_is_earc_with_alsa_sw_dependency
            // (inverted polarity: 0 = HDMI-RX loopback, 1 = restore stock ALSA dependency).
            EmitAddOffsetU32(e, dstReg: 0, baseReg: 10, offset: plan.RhealAlsaSwDepTotalOff, scratchReg: 1);
            e.MovImm(1, (byte)(enable ? 0 : 1));
            e.StrbImm(1, 0, 0);
        }

        if (!ramOnly)
        {
            // 2. hrx_set_enable_arc_or_earc_hmon(ctx, is_arc=0, is_earc_en=1)
            // CRITICAL: Passing is_earc_en=1 (NOT 0!) after clearing is_enable_earc_loopback=0 is REQUIRED
            // so sdp_hdmi.ko writes HMON_ARC_SPDIF=0x0 (unmute ALSA) AND switches CLKMUX back from HDMI-RX to TV ALSA!
            e.MovReg(0, 5);
            e.MovImm(1, 0);
            e.MovImm(2, 1);
            e.BlxReg(7);

            if (!enable)
            {
                // If eARC was already disconnected/INIT(0) (e.g. switched to TV Speakers), re-mute HMON cleanly now that CLKMUX=0
                e.CmpImm(9, 0);
                e.B("lp_chk_reacq", NE);
                e.MovReg(0, 5);
                e.MovImm(1, 0);
                e.MovImm(2, 0);
                e.BlxReg(7);
                e.B("lp_unlock_ok");
            }

            // 3. Stale DMAC prevention: if earc_state is in [CONFIG_DMAC(4) .. NORMAL(7)], kick AUD_CHG_REACQ_STATE(1)
            //    atomically while still holding state_machine_thread_sem so thread_hdmi_rx cannot race or clobber earc_state!
            e.Label("lp_chk_reacq");
            e.CmpImm(9, 4); // HDMI_EARC_CONFIG_DMAC_STATE
            e.B("lp_unlock_ok", LO);
            e.CmpImm(9, 7); // HDMI_EARC_NORMAL_STATE
            e.B("lp_unlock_ok", HI);

            e.MovReg(0, 5);
            e.MovImm(1, 1); // HDMI_EARC_AUD_CHG_REACQ_STATE
            e.BlxReg(8);
        }

        e.Label("lp_unlock_ok");
        e.MovReg(0, 6);
        e.BlExternal("up");
        e.MvnImm(0, 1);  // -2 (-ENOENT) -> expected one-shot success!
        e.Pop(0x87F0u);

        if (!ramOnly)
        {
            e.Label("lp_unlock_ebusy");
            e.MovReg(0, 6);
            e.BlExternal("up");
        }
        e.Label("lp_fail_ebusy");
        e.MvnImm(0, 15); // -16 (-EBUSY)
        e.Pop(0x87F0u);

        e.Label("lp_fail_einval");
        e.MvnImm(0, 21); // -22 (-EINVAL)
        e.Pop(0x87F0u);

        e.Label("lp_fail_enodev");
        e.MvnImm(0, 18); // -19 (-ENODEV)
        e.Pop(0x87F0u);

        e.FlushLiteralPool();
        uint initEnd = e.CurrentOffset;
        e.FunctionSymbols.Add(("init_module", initOff, initEnd - initOff));

        return AssembleRelocatableKo(
            plan: plan,
            modName: ModNameLp,
            textBytes: e.FinalizeBytes(),
            dataBytes: Array.Empty<byte>(),
            textRelocs: e.Relocs,
            funcSyms: e.FunctionSymbols,
            includeExit: false);
    }

    // Build one-shot vab_hpd.ko(logical portIndex 0..3, pulseMs 100..5000).
    // Maps logical portIndex -> physical SoC port via Util_GetInputPort(portIndex) in tztv_hdmi_switch_api.ko
    // before comparing against physical earc_tx_info.earc_port_on_board and calling tztv_hdmi_soc_switch_request_hpd_toggle_w_time!
    // Returns -ENOENT (-2) on success, -EACCES (-13) if physPort == earc_port_on_board, -EINVAL (-22) on guard mismatch.
    public static byte[] BuildHpdModule(HdmiDiscoveryPlan plan, int portIndex, int pulseMs)
    {
        if (!plan.Ok) throw new InvalidOperationException("Cannot build vab_hpd from failed discovery plan: " + plan.FailClosedReason);
        if (!plan.HasHpdToggleSym) throw new InvalidOperationException("HPD toggle symbol not exported");
        if (!plan.HasEarcPortGuard) throw new InvalidOperationException("Cannot build vab_hpd without earc_port_on_board guard");
        if (!plan.HasUtilGetInputPort) throw new InvalidOperationException("Cannot build vab_hpd without Util_GetInputPort physical port mapper");
        if (portIndex < 0 || portIndex > 3) throw new ArgumentOutOfRangeException(nameof(portIndex));
        ushort clampedMs = (ushort)Math.Clamp(pulseMs, 100, 5000);

        var e = new ArmEmitter();
        uint initOff = e.CurrentOffset;
        e.Label("init_module");
        e.Push(0x41F0u); // r4..r8, lr (24 B, 8-byte AAPCS aligned)

        // 1. Resolve r4 = ctx, r5 = earcOwner + runtime One Connect guard
        EmitResolveCtxAndEarcOwner(e, plan, dstCtxReg: 4, dstEarcOwnerReg: 5, failEinvalLabel: "hpd_fail_einval", failEnodevLabel: "hpd_fail_enodev", lpSymOutReg: 8);
        if (plan.HasIsOclGuard)
        {
            e.LdrbImm(0, 4, (int)plan.HrxIsOclOffset);
            e.CmpImm(0, 0);
            e.B("hpd_fail_enodev", NE);
        }

        // 2. Resolve fn_util = &tztv_hdmi_switch_get_audio_cap + (UtilGetInputPortOff - ApiAnchorSymOff), verify entry insn,
        //    and translate logical portIndex (0..3 -> HDMI 1..4) to physical SoC port (0..3) in callee-saved r6!
        e.LdrLitSym(7, "tztv_hdmi_switch_get_audio_cap");
        int utilDelta = unchecked((int)(plan.UtilGetInputPortOff - plan.ApiAnchorSymOff));
        e.LdrLitU32(1, unchecked((uint)utilDelta));
        e.AddReg(7, 7, 1); // r7 = fn_util
        e.LdrImm(0, 7, 0);
        e.LdrLitU32(1, plan.ExpectedUtilGetInputPortInsn);
        e.CmpReg(0, 1);
        e.B("hpd_fail_einval", NE);

        e.MovImm(0, (byte)portIndex);
        e.BlxReg(7);       // r0 = Util_GetInputPort(portIndex)
        e.MovReg(6, 0);    // r6 = physPort
        e.CmpImm(6, 3);
        e.B("hpd_fail_einval", HI); // reject < 0 or > 3 (unsigned HI)

        // 3. Dynamically read live physical earc_tx_info.earc_port_on_board: NEVER drop HPD on the eARC port!
        EmitAddOffsetU32(e, dstReg: 0, baseReg: 5, offset: plan.HrxEarcPortTotalOff, scratchReg: 1);
        e.LdrImm(0, 0, 0);
        e.CmpReg(0, 6);
        e.B("hpd_fail_eacces", EQ);

        // 4. Pulse HPD on the verified physical SoC port
        e.MovReg(0, 6);
        e.Movw(1, clampedMs);
        e.BlExternal("tztv_hdmi_soc_switch_request_hpd_toggle_w_time");
        e.MvnImm(0, 1); // -2 (-ENOENT) one-shot success
        e.Pop(0x81F0u);

        e.Label("hpd_fail_einval");
        e.MvnImm(0, 21); // -22 (-EINVAL)
        e.Pop(0x81F0u);

        e.Label("hpd_fail_enodev");
        e.MvnImm(0, 18); // -19 (-ENODEV)
        e.Pop(0x81F0u);

        e.Label("hpd_fail_eacces");
        e.MvnImm(0, 12); // -13 (-EACCES) — physPort is live earc_port_on_board, HPD skipped safely
        e.Pop(0x81F0u);

        e.FlushLiteralPool();
        uint initEnd = e.CurrentOffset;
        e.FunctionSymbols.Add(("init_module", initOff, initEnd - initOff));

        return AssembleRelocatableKo(
            plan: plan,
            modName: ModNameHpd,
            textBytes: e.FinalizeBytes(),
            dataBytes: Array.Empty<byte>(),
            textRelocs: e.Relocs,
            funcSyms: e.FunctionSymbols,
            includeExit: false);
    }

    private static void EmitAddOffsetU32(ArmEmitter e, int dstReg, int baseReg, uint offset, int scratchReg)
    {
        if (offset == 0)
        {
            if (dstReg != baseReg) e.MovReg(dstReg, baseReg);
            return;
        }
        if (offset <= 0xFFu)
        {
            e.AddImm(dstReg, baseReg, (byte)offset);
            return;
        }
        e.LdrLitU32(scratchReg, offset);
        e.AddReg(dstReg, baseReg, scratchReg);
    }

    // Shared ARMv7 helper: validates movw/movt in tztv_hdmi_stc_earc_arc_loopback_ctrl, decodes .LANCHOR0 -> drv -> hops.
    // Supports PontusM (1 hop), RheaL (0 hops), and RheaM (2 hops: ctx=p_hsi, earcOwner=p_hrx).
    // Clobbers r0..r3, r6, r7, lpSymOutReg, dstCtxReg, dstEarcOwnerReg.
    private static void EmitResolveCtxAndEarcOwner(
        ArmEmitter e,
        HdmiDiscoveryPlan plan,
        int dstCtxReg,
        int dstEarcOwnerReg,
        string failEinvalLabel,
        string failEnodevLabel,
        int lpSymOutReg)
    {
        e.LdrLitSym(lpSymOutReg, "tztv_hdmi_stc_earc_arc_loopback_ctrl");
        e.LdrImm(0, lpSymOutReg, (int)plan.LoopbackMovwRelOff);
        e.LdrImm(1, lpSymOutReg, (int)plan.LoopbackMovtRelOff);
        e.LdrLitU32(2, 0xFFF0F000u);
        e.AndReg(3, 0, 2);
        e.LdrLitU32(6, plan.LoopbackMovwMaskPattern);
        e.CmpReg(3, 6);
        e.B(failEinvalLabel, NE);
        e.AndReg(3, 1, 2);
        e.LdrLitU32(6, plan.LoopbackMovtMaskPattern);
        e.CmpReg(3, 6);
        e.B(failEinvalLabel, NE);

        e.LdrLitU32(2, 0x00000FFFu);
        e.LdrLitU32(3, 0x0000F000u);
        e.AndReg(7, 0, 2);
        e.LsrImm(0, 0, 4);
        e.AndReg(0, 0, 3);
        e.OrrReg(7, 7, 0);          // r7 = lo16
        e.AndReg(6, 1, 2);
        e.LsrImm(1, 1, 4);
        e.AndReg(1, 1, 3);
        e.OrrReg(6, 6, 1);          // r6 = hi16
        e.OrrReg(7, 7, 6, 16, 0);   // r7 = lanchor0

        e.CmpImm(7, 0);
        e.B(failEnodevLabel, EQ);
        e.LdrImm(7, 7, (int)plan.AnchorFieldOffset); // drv = *(lanchor0 + AnchorFieldOffset)
        e.CmpImm(7, 0);
        e.B(failEnodevLabel, EQ);

        uint[] hops = plan.LoopbackHops ?? Array.Empty<uint>();
        if (hops.Length == 0 && plan.DrvHrxOffset > 0)
            hops = new[] { plan.DrvHrxOffset }; // backward-compatible fallback for synthetic plans

        int ctxHop = Math.Clamp(plan.CtxHopCount, 0, hops.Length);
        if (ctxHop == 0)
            e.MovReg(dstCtxReg, 7);

        for (int i = 0; i < hops.Length; i++)
        {
            e.LdrImm(7, 7, (int)hops[i]);
            e.CmpImm(7, 0);
            e.B(failEnodevLabel, EQ);
            if (i + 1 == ctxHop)
                e.MovReg(dstCtxReg, 7);
        }

        if (dstEarcOwnerReg != 7)
            e.MovReg(dstEarcOwnerReg, 7);
    }

    // Emit pure ARMv7 CTA-861 Block 1 EDID rewriter (identical algorithm to CtaEdidRewriter.RewriteBlock1InPlace)
    // Calling convention: void vab_edid_rewrite_cta(u8 *edid in r0, u32 numBlocks in r1)
    private static void EmitCtaEdidRewriter(ArmEmitter e)
    {
        // Stack slots (32 bytes):
        //   [sp+0..8]  add_buf[9]
        //   [sp+12]    need_bytes
        //   [sp+16]    vsdb_off
        //   [sp+20]    vsdb_len
        //   [sp+24]    lpcm2_off
        //   [sp+28]    flags (bit0=has_dts, bit1=has_dtshd, bit2=has_lpcm_mch, bit3=use_overwrite)
        e.Label("vab_edid_rewrite_cta");
        e.Push(0x4FF8u); // r3..r11, lr (40 B, 8-byte AAPCS aligned)
        e.SubImm(13, 13, 32);

        e.CmpImm(0, 0);
        e.B("cta_ret", EQ);
        e.CmpImm(1, 2);
        e.B("cta_ret", LO); // guard: require at least 2 EDID blocks (256 B) before touching edid+128

        // r4 = b1 = edid + 128
        e.AddImm(4, 0, 128);
        e.LdrbImm(0, 4, 0);
        e.CmpImm(0, 0x02);
        e.B("cta_ret", NE);
        e.LdrbImm(0, 4, 1);
        e.CmpImm(0, 0x03);
        e.B("cta_ret", NE);
        e.LdrbImm(5, 4, 2); // r5 = dtd_off
        e.CmpImm(5, 4);
        e.B("cta_ret", LO);
        e.CmpImm(5, 127);
        e.B("cta_ret", GT);

        // Zero stack locals [sp+12..28]
        e.MovImm(0, 0);
        e.StrImm(0, 13, 12);
        e.StrImm(0, 13, 16);
        e.StrImm(0, 13, 20);
        e.StrImm(0, 13, 24);
        e.StrImm(0, 13, 28);

        // Walk CTA Data Block Collection: r11 = pos = 4; r6 = adb_off = 0; r7 = adb_len = 0
        e.MovImm(6, 0);
        e.MovImm(7, 0);
        e.MovImm(11, 4);

        e.Label("cta_dbc_loop");
        e.CmpReg(11, 5);
        e.B("cta_dbc_done", GE);
        e.LdrbReg(0, 4, 11);      // r0 = hdr = b1[pos]
        e.LsrImm(1, 0, 5);        // r1 = tag (0..7)
        e.AndImm(2, 0, 0x1F);     // r2 = blen (0..31)
        e.AddImm(3, 11, 1);       // r3 = pos + 1
        e.AddReg(12, 3, 2);       // r12 = next_pos = pos + 1 + blen
        e.CmpReg(12, 5);
        e.B("cta_ret", GT);       // corrupt block extends past dtd_off

        // Check tag == 1 (ADB) && adb_off == 0
        e.CmpImm(1, 1);
        e.B("cta_chk_vsdb", NE);
        e.CmpImm(6, 0);
        e.B("cta_dbc_next", NE);
        // Verify blen % 3 == 0 (simple subtraction-free loop r0 = 0; while r0 < blen: r0 += 3)
        e.MovImm(0, 0);
        e.Label("cta_mod3");
        e.CmpReg(0, 2);
        e.B("cta_mod3_done", GE);
        e.AddImm(0, 0, 3);
        e.B("cta_mod3");
        e.Label("cta_mod3_done");
        e.CmpReg(0, 2);
        e.B("cta_ret", NE);
        e.MovReg(6, 11);          // adb_off = pos
        e.MovReg(7, 2);           // adb_len = blen
        e.B("cta_dbc_next");

        // Check tag == 3 (VSDB) && vsdb_off == 0 && blen >= 10 && OUI == 03 0C 00
        e.Label("cta_chk_vsdb");
        e.CmpImm(1, 3);
        e.B("cta_dbc_next", NE);
        e.LdrImm(0, 13, 16);
        e.CmpImm(0, 0);
        e.B("cta_dbc_next", NE);
        e.CmpImm(2, 10);
        e.B("cta_dbc_next", LO);
        e.LdrbReg(0, 4, 3);       // b1[pos+1]
        e.CmpImm(0, 0x03);
        e.B("cta_dbc_next", NE);
        e.AddImm(0, 3, 1);
        e.LdrbReg(0, 4, 0);       // b1[pos+2]
        e.CmpImm(0, 0x0C);
        e.B("cta_dbc_next", NE);
        e.AddImm(0, 3, 2);
        e.LdrbReg(0, 4, 0);       // b1[pos+3]
        e.CmpImm(0, 0x00);
        e.B("cta_dbc_next", NE);
        e.StrImm(11, 13, 16);     // vsdb_off = pos
        e.StrImm(2, 13, 20);      // vsdb_len = blen

        e.Label("cta_dbc_next");
        e.MovReg(11, 12);         // pos = next_pos
        e.B("cta_dbc_loop");

        e.Label("cta_dbc_done");
        e.CmpReg(11, 5);
        e.B("cta_ret", NE);       // misaligned DBC
        e.CmpImm(6, 0);
        e.B("cta_ret", EQ);       // no ADB

        // Scan existing SADs inside ADB: r11 = i = 0 .. adb_len-1 step 3; r10 = flags
        e.MovImm(10, 0);
        e.MovImm(11, 0);
        e.Label("cta_sad_loop");
        e.CmpReg(11, 7);
        e.B("cta_sad_done", GE);
        e.AddImm(0, 6, 1);
        e.AddReg(0, 0, 11);       // r0 = adb_off + 1 + i
        e.LdrbReg(1, 4, 0);       // r1 = s0
        e.LsrImm(2, 1, 3);
        e.AndImm(2, 2, 0x0F);     // r2 = fmt
        e.AndImm(3, 1, 0x07);     // r3 = ch_m1
        e.CmpImm(2, 7);
        e.OrrImm(10, 10, 1, 0, EQ); // has_dts
        e.CmpImm(2, 11);
        e.OrrImm(10, 10, 2, 0, EQ); // has_dtshd
        e.CmpImm(2, 1);
        e.B("cta_sad_next", NE);
        e.CmpImm(3, 5);
        e.OrrImm(10, 10, 4, 0, HS); // has_lpcm_mch
        e.B("cta_sad_next", HS);
        e.CmpImm(3, 1);
        e.B("cta_sad_next", GT);
        e.LdrImm(1, 13, 24);      // lpcm2_off
        e.CmpImm(1, 0);
        e.B("cta_sad_next", NE);
        e.StrImm(0, 13, 24);      // lpcm2_off = adb_off + 1 + i

        e.Label("cta_sad_next");
        e.AddImm(11, 11, 3);
        e.B("cta_sad_loop");

        e.Label("cta_sad_done");
        e.StrImm(10, 13, 28);     // save flags
        e.AndImm(0, 10, 3);
        e.CmpImm(0, 3);
        e.B("cta_ret", EQ);       // already has both DTS and DTS-HD -> idempotent no-op!

        // Walk 18-byte DTDs from dtd_off -> r8 = end_of_dtds
        e.MovReg(8, 5);
        e.Label("cta_dtd_loop");
        e.AddImm(0, 8, 18);
        e.CmpImm(0, 127);
        e.B("cta_dtd_done", GT);
        e.LdrbReg(1, 4, 8);
        e.AddImm(2, 8, 1);
        e.LdrbReg(2, 4, 2);
        e.OrrReg(1, 1, 2);
        e.CmpImm(1, 0);
        e.B("cta_dtd_done", EQ);
        e.MovReg(8, 0);
        e.B("cta_dtd_loop");

        e.Label("cta_dtd_done");
        // Verify trailing bytes b1[end_of_dtds..126] are all zero
        e.MovReg(11, 8);
        e.Label("cta_zero_chk");
        e.CmpImm(11, 127);
        e.B("cta_zero_ok", GE);
        e.LdrbReg(0, 4, 11);
        e.CmpImm(0, 0);
        e.B("cta_ret", NE);
        e.AddImm(11, 11, 1);
        e.B("cta_zero_chk");

        e.Label("cta_zero_ok");
        // r9 = free_pad = 127 - end_of_dtds
        e.MovImm(9, 127);
        e.SubReg(9, 9, 8);

        // Populate add_buf[0..need_bytes-1] at [sp+0..8]; r11 = need_bytes
        e.MovImm(11, 0);
        e.TstImm(10, 1); // has_dts?
        e.B("cta_add_dtshd", NE);
        e.MovImm(0, 0x3D); e.StrbReg(0, 13, 11); e.AddImm(11, 11, 1);
        e.MovImm(0, 0x07); e.StrbReg(0, 13, 11); e.AddImm(11, 11, 1);
        e.MovImm(0, 0xC0); e.StrbReg(0, 13, 11); e.AddImm(11, 11, 1);

        e.Label("cta_add_dtshd");
        e.TstImm(10, 2); // has_dtshd?
        e.B("cta_add_done", NE);
        e.MovImm(0, 0x5F); e.StrbReg(0, 13, 11); e.AddImm(11, 11, 1);
        e.MovImm(0, 0x7E); e.StrbReg(0, 13, 11); e.AddImm(11, 11, 1);
        e.MovImm(0, 0x03); e.StrbReg(0, 13, 11); e.AddImm(11, 11, 1);
        e.MovImm(0, 0x5F); e.StrbReg(0, 13, 11); e.AddImm(11, 11, 1);
        e.MovImm(0, 0x7E); e.StrbReg(0, 13, 11); e.AddImm(11, 11, 1);
        e.MovImm(0, 0x01); e.StrbReg(0, 13, 11); e.AddImm(11, 11, 1);

        e.Label("cta_add_done");
        e.StrImm(11, 13, 12); // need_bytes
        e.MovReg(10, 11);     // r10 = extra_bytes = need_bytes

        // Path A check: free_pad >= need_bytes && adb_len + need_bytes <= 31
        e.CmpReg(9, 11);
        e.B("cta_path_b", LT);
        e.AddReg(0, 7, 11);
        e.CmpImm(0, 31);
        e.B("cta_path_b", GT);
        e.B("cta_apply_insert");

        // Path B: overwrite redundant LPCM 2ch if available, then trim VSDB HDMI_VIC if free_pad < extra_bytes
        e.Label("cta_path_b");
        e.LdrImm(0, 13, 28);  // flags
        e.TstImm(0, 4);       // has_lpcm_mch?
        e.B("cta_b_chk_adb", EQ);
        e.LdrImm(1, 13, 24);  // lpcm2_off
        e.CmpImm(1, 0);
        e.B("cta_b_chk_adb", EQ);
        e.CmpImm(11, 3);
        e.B("cta_b_chk_adb", LT);
        e.OrrImm(0, 0, 8);    // flags |= use_overwrite
        e.StrImm(0, 13, 28);
        e.SubImm(10, 11, 3);  // extra_bytes = need_bytes - 3

        e.Label("cta_b_chk_adb");
        e.AddReg(0, 7, 10);
        e.CmpImm(0, 31);
        e.B("cta_ret", GT);   // ADB length overflow (>31) -> fail-safe no-op

        e.CmpReg(9, 10);
        e.B("cta_apply_insert", GE); // enough free_pad without VSDB trim!

        // Need VSDB trim: r11 = deficit = extra_bytes - free_pad
        e.SubReg(11, 10, 9);
        e.LdrImm(0, 13, 16);  // r0 = vsdb_off
        e.CmpImm(0, 0);
        e.B("cta_ret", EQ);
        e.LdrImm(1, 13, 20);  // r1 = vsdb_len
        e.CmpImm(1, 10);
        e.B("cta_ret", LT);
        e.AddImm(2, 0, 8);
        e.LdrbReg(2, 4, 2);   // r2 = flags7 = b1[vsdb_off + 8]
        e.TstImm(2, 0x20);    // HDMI_Video_present?
        e.B("cta_ret", EQ);
        e.MovImm(3, 10);      // r3 = vic_hdr_rel = 10
        e.TstImm(2, 0x80);
        e.AddImm(3, 3, 2, 0, NE);
        e.TstImm(2, 0x40);
        e.AddImm(3, 3, 2, 0, NE);
        e.CmpReg(3, 1);
        e.B("cta_ret", GT);   // vic_hdr_rel > vsdb_len
        e.AddReg(12, 0, 3);   // r12 = vsdb_off + vic_hdr_rel
        e.LdrbReg(2, 4, 12);  // r2 = vic_hdr
        e.LsrImm(2, 2, 5);    // r2 = vic_len (0..7)
        e.CmpReg(2, 11);
        e.B("cta_ret", LT);   // vic_len < deficit
        e.AddReg(12, 3, 2);
        e.CmpReg(12, 1);
        e.B("cta_ret", GT);   // vic_hdr_rel + vic_len > vsdb_len

        // Compute trim_start = vsdb_off + vic_hdr_rel + 1 + (vic_len - deficit) -> r12
        e.AddReg(12, 0, 3);
        e.AddImm(12, 12, 1);
        e.SubReg(1, 2, 11);   // r1 = new_vic_len = vic_len - deficit
        e.AddReg(12, 12, 1);  // r12 = trim_start

        // Shift left b1[trim_start + deficit .. end_of_dtds) by deficit
        // Use r2 as loop index i = trim_start + deficit
        e.AddReg(2, 12, 11);
        e.Label("cta_vsdb_shl");
        e.CmpReg(2, 8);
        e.B("cta_vsdb_shl_done", GE);
        e.LdrbReg(3, 4, 2);
        e.SubReg(0, 2, 11);
        e.StrbReg(3, 4, 0);
        e.AddImm(2, 2, 1);
        e.B("cta_vsdb_shl");

        e.Label("cta_vsdb_shl_done");
        // Zero vacated tail [end_of_dtds - deficit .. end_of_dtds)
        e.SubReg(2, 8, 11);
        e.MovImm(3, 0);
        e.Label("cta_vsdb_zero");
        e.CmpReg(2, 8);
        e.B("cta_vsdb_zero_done", GE);
        e.StrbReg(3, 4, 2);
        e.AddImm(2, 2, 1);
        e.B("cta_vsdb_zero");

        e.Label("cta_vsdb_zero_done");
        // Update b1[vsdb_off] = (3 << 5) | (vsdb_len - deficit)
        e.LdrImm(0, 13, 16);  // vsdb_off
        e.LdrImm(2, 13, 20);  // vsdb_len
        e.SubReg(2, 2, 11);
        e.OrrImm(2, 2, 0x60);
        e.StrbReg(2, 4, 0);

        // Update b1[vsdb_off + vic_hdr_rel]: recompute vic_hdr_rel from flags7
        e.AddImm(2, 0, 8);
        e.LdrbReg(2, 4, 2);
        e.MovImm(3, 10);
        e.TstImm(2, 0x80);
        e.AddImm(3, 3, 2, 0, NE);
        e.TstImm(2, 0x40);
        e.AddImm(3, 3, 2, 0, NE);
        e.AddReg(3, 0, 3);    // r3 = vsdb_off + vic_hdr_rel
        e.LdrbReg(2, 4, 3);   // old vic_hdr
        e.AndImm(2, 2, 0x1F); // preserve HDMI_3D_LEN
        e.OrrReg(2, 2, 1, 5, 0); // (new_vic_len << 5) | (old & 0x1F)
        e.StrbReg(2, 4, 3);

        // Update dtd_off, end_of_dtds, free_pad; adjust adb_off/lpcm2_off if vsdb_off < adb_off
        e.SubReg(5, 5, 11);
        e.SubReg(8, 8, 11);
        e.AddReg(9, 9, 11);
        e.CmpReg(0, 6);
        e.B("cta_apply_insert", GE);
        e.SubReg(6, 6, 11);
        e.LdrImm(2, 13, 24);
        e.CmpReg(2, 12);
        e.B("cta_apply_insert", LE);
        e.SubReg(2, 2, 11);
        e.StrImm(2, 13, 24);

        // Apply overwrite (if use_overwrite) and insertion (if extra_bytes > 0)
        e.Label("cta_apply_insert");
        e.MovImm(11, 0);      // r11 = srcStart = 0
        e.LdrImm(0, 13, 28);  // flags
        e.TstImm(0, 8);       // use_overwrite?
        e.B("cta_do_insert", EQ);
        e.LdrImm(1, 13, 24);  // lpcm2_off
        e.LdrbImm(2, 13, 0); e.StrbReg(2, 4, 1);
        e.AddImm(1, 1, 1);
        e.LdrbImm(2, 13, 1); e.StrbReg(2, 4, 1);
        e.AddImm(1, 1, 1);
        e.LdrbImm(2, 13, 2); e.StrbReg(2, 4, 1);
        e.MovImm(11, 3);      // srcStart = 3

        e.Label("cta_do_insert");
        e.CmpImm(10, 0);      // extra_bytes > 0?
        e.B("cta_rechecksum", LE);
        e.AddImm(0, 6, 1);
        e.AddReg(0, 0, 7);    // r0 = adb_end = adb_off + 1 + adb_len
        // Shift right backwards: r1 = end_of_dtds - 1 down to adb_end
        e.SubImm(1, 8, 1);
        e.Label("cta_shr_loop");
        e.CmpReg(1, 0);
        e.B("cta_shr_done", LT);
        e.LdrbReg(2, 4, 1);
        e.AddReg(3, 1, 10);
        e.StrbReg(2, 4, 3);
        e.SubImm(1, 1, 1);
        e.B("cta_shr_loop");

        e.Label("cta_shr_done");
        // Copy extra_bytes from [sp + srcStart ..] to b1[adb_end ..]
        e.MovImm(1, 0);
        e.Label("cta_copy_sad");
        e.CmpReg(1, 10);
        e.B("cta_copy_done", GE);
        e.AddReg(2, 11, 1);
        e.LdrbReg(2, 13, 2);
        e.AddReg(3, 0, 1);
        e.StrbReg(2, 4, 3);
        e.AddImm(1, 1, 1);
        e.B("cta_copy_sad");

        e.Label("cta_copy_done");
        e.AddReg(7, 7, 10);
        e.OrrImm(0, 7, 0x20); // (1 << 5) | new_adb_len
        e.StrbReg(0, 4, 6);
        e.AddReg(5, 5, 10);   // dtd_off += extra_bytes

        // Store b1[2] = dtd_off and recompute CTA-861 Block 1 checksum b1[127]
        e.Label("cta_rechecksum");
        e.StrbImm(5, 4, 2);
        e.MovImm(0, 0);       // sum = 0
        e.MovImm(1, 0);       // i = 0
        e.Label("cta_sum_loop");
        e.CmpImm(1, 127);
        e.B("cta_sum_done", GE);
        e.LdrbReg(2, 4, 1);
        e.AddReg(0, 0, 2);
        e.AddImm(1, 1, 1);
        e.B("cta_sum_loop");

        e.Label("cta_sum_done");
        e.RsbImm(0, 0, 0);    // r0 = -sum
        e.AndImm(0, 0, 0xFF);
        e.StrbImm(0, 4, 127);

        e.Label("cta_ret");
        e.AddImm(13, 13, 32);
        e.Pop(0x8FF8u); // r3..r11, pc
    }

    // Minimal valid Linux ARMv7 ET_REL (.ko) builder with .plt/.init.plt, .modinfo (exact vermagic + license=GPL),
    // .gnu.linkonce.this_module (exact donor size + name/init/exit relocs), and local-before-global .symtab
    private static byte[] AssembleRelocatableKo(
        HdmiDiscoveryPlan plan,
        string modName,
        byte[] textBytes,
        byte[] dataBytes,
        List<TextReloc> textRelocs,
        List<(string Name, uint Offset, uint Size)> funcSyms,
        bool includeExit)
    {
        // Section indices (fixed compact layout):
        //  0: SHT_NULL
        //  1: .text                     (PROGBITS, AX)
        //  2: .rel.text                 (REL, link=symtab(10), info=1)
        //  3: .data                     (PROGBITS, WA)
        //  4: .modinfo                  (PROGBITS, A)
        //  5: .gnu.linkonce.this_module (PROGBITS, WA, align=64, size=plan.ThisModuleSize)
        //  6: .rel.gnu.linkonce.this_module (REL, link=symtab(10), info=5)
        //  7: .plt                      (PROGBITS, WA, 1 byte for CONFIG_ARM_MODULE_PLTS)
        //  8: .init.plt                 (PROGBITS, WA, 1 byte for CONFIG_ARM_MODULE_PLTS)
        //  9: .shstrtab                 (STRTAB)
        // 10: .symtab                   (SYMTAB, link=strtab(11), info=firstGlobal)
        // 11: .strtab                   (STRTAB)
        const int SH_TEXT = 1;
        const int SH_DATA = 3;
        const int SH_THIS_MOD = 5;
        const int SH_SHSTRTAB = 9;
        const int SH_SYMTAB = 10;
        const int SH_STRTAB = 11;
        const int SH_COUNT = 12;

        // 1. Build .modinfo (exact donor vermagic + license=GPL + name=<modName>)
        byte[] modInfoBytes = Encoding.ASCII.GetBytes(
            $"license=GPL\0depends=\0intree=Y\0name={modName}\0vermagic={plan.Vermagic}\0");

        // 2. Build .gnu.linkonce.this_module (exact donor size, name at donor offset)
        byte[] thisModBytes = new byte[plan.ThisModuleSize];
        byte[] nameAscii = Encoding.ASCII.GetBytes(modName);
        int maxName = Math.Min(nameAscii.Length, (int)(plan.ThisModuleSize - plan.ThisModuleNameOffset - 1));
        Array.Copy(nameAscii, 0, thisModBytes, (int)plan.ThisModuleNameOffset, maxName);

        // 3. Build .symtab & .strtab (STRICTLY STB_LOCAL first, then STB_GLOBAL!)
        var strTab = new List<byte> { 0 };
        uint AddStr(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            uint off = (uint)strTab.Count;
            strTab.AddRange(Encoding.ASCII.GetBytes(s));
            strTab.Add(0);
            return off;
        }

        var symEntries = new List<(uint NameOff, uint Val, uint Size, byte Info, byte Other, ushort Shndx)>();
        var symIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);

        // [0] STN_UNDEF
        symEntries.Add((0, 0, 0, 0, 0, 0));
        // [1] STT_SECTION for .text (STB_LOCAL)
        symIndexByName[".text"] = symEntries.Count;
        symEntries.Add((0, 0, 0, 0x03, 0, SH_TEXT));
        // [2] STT_SECTION for .data (STB_LOCAL)
        symIndexByName[".data"] = symEntries.Count;
        symEntries.Add((0, 0, 0, 0x03, 0, SH_DATA));

        // Local helper function symbols (non-init/cleanup)
        foreach (var fs in funcSyms)
        {
            if (fs.Name == "init_module" || fs.Name == "cleanup_module") continue;
            symIndexByName[fs.Name] = symEntries.Count;
            symEntries.Add((AddStr(fs.Name), fs.Offset, fs.Size, 0x02 /* STB_LOCAL | STT_FUNC */, 0, SH_TEXT));
        }

        uint firstGlobal = (uint)symEntries.Count;

        // Global __this_module
        symIndexByName["__this_module"] = symEntries.Count;
        symEntries.Add((AddStr("__this_module"), 0, plan.ThisModuleSize, 0x11 /* STB_GLOBAL | STT_OBJECT */, 0, SH_THIS_MOD));

        // Global init_module (and cleanup_module if resident)
        foreach (var fs in funcSyms)
        {
            if (fs.Name != "init_module" && fs.Name != "cleanup_module") continue;
            symIndexByName[fs.Name] = symEntries.Count;
            symEntries.Add((AddStr(fs.Name), fs.Offset, fs.Size, 0x12 /* STB_GLOBAL | STT_FUNC */, 0, SH_TEXT));
        }

        // External SHN_UNDEF symbols referenced by textRelocs
        foreach (var r in textRelocs)
        {
            if (symIndexByName.ContainsKey(r.SymName)) continue;
            symIndexByName[r.SymName] = symEntries.Count;
            symEntries.Add((AddStr(r.SymName), 0, 0, 0x10 /* STB_GLOBAL | STT_NOTYPE */, 0, 0 /* SHN_UNDEF */));
        }

        // 4. Serialize .rel.text
        byte[] relTextBytes = new byte[textRelocs.Count * 8];
        for (int i = 0; i < textRelocs.Count; i++)
        {
            var r = textRelocs[i];
            int sIdx = symIndexByName[r.SymName];
            BinaryPrimitives.WriteUInt32LittleEndian(relTextBytes.AsSpan(i * 8, 4), r.Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(relTextBytes.AsSpan(i * 8 + 4, 4), ((uint)sIdx << 8) | r.RelType);
        }

        // 5. Serialize .rel.gnu.linkonce.this_module
        var tmRels = new List<(uint Off, int SymIdx)>
        {
            (plan.ThisModuleInitOffset, symIndexByName["init_module"])
        };
        if (includeExit && symIndexByName.TryGetValue("cleanup_module", out int exitSymIdx))
        {
            tmRels.Add((plan.ThisModuleExitOffset, exitSymIdx));
        }
        byte[] relThisModBytes = new byte[tmRels.Count * 8];
        for (int i = 0; i < tmRels.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(relThisModBytes.AsSpan(i * 8, 4), tmRels[i].Off);
            BinaryPrimitives.WriteUInt32LittleEndian(relThisModBytes.AsSpan(i * 8 + 4, 4), ((uint)tmRels[i].SymIdx << 8) | KoElfConst.R_ARM_ABS32);
        }

        // 6. Serialize .symtab & .strtab
        byte[] symTabBytes = new byte[symEntries.Count * 16];
        for (int i = 0; i < symEntries.Count; i++)
        {
            var s = symEntries[i];
            int o = i * 16;
            BinaryPrimitives.WriteUInt32LittleEndian(symTabBytes.AsSpan(o, 4), s.NameOff);
            BinaryPrimitives.WriteUInt32LittleEndian(symTabBytes.AsSpan(o + 4, 4), s.Val);
            BinaryPrimitives.WriteUInt32LittleEndian(symTabBytes.AsSpan(o + 8, 4), s.Size);
            symTabBytes[o + 12] = s.Info;
            symTabBytes[o + 13] = s.Other;
            BinaryPrimitives.WriteUInt16LittleEndian(symTabBytes.AsSpan(o + 14, 2), s.Shndx);
        }
        byte[] strTabBytes = strTab.ToArray();

        // 7. Build .shstrtab
        string[] secNames =
        {
            "",
            ".text",
            ".rel.text",
            ".data",
            ".modinfo",
            ".gnu.linkonce.this_module",
            ".rel.gnu.linkonce.this_module",
            ".plt",
            ".init.plt",
            ".shstrtab",
            ".symtab",
            ".strtab"
        };
        var shStrTab = new List<byte> { 0 };
        uint[] secNameOffs = new uint[SH_COUNT];
        for (int i = 1; i < SH_COUNT; i++)
        {
            secNameOffs[i] = (uint)shStrTab.Count;
            shStrTab.AddRange(Encoding.ASCII.GetBytes(secNames[i]));
            shStrTab.Add(0);
        }
        byte[] shStrTabBytes = shStrTab.ToArray();

        // 8. Lay out file bytes cleanly with alignment
        byte[] pltBytes = { 0 };
        byte[] initPltBytes = { 0 };
        byte[][] payloads =
        {
            Array.Empty<byte>(),
            textBytes,
            relTextBytes,
            dataBytes,
            modInfoBytes,
            thisModBytes,
            relThisModBytes,
            pltBytes,
            initPltBytes,
            shStrTabBytes,
            symTabBytes,
            strTabBytes
        };
        uint[] aligns = { 0, 4, 4, 4, 1, 64, 4, 1, 1, 1, 4, 1 };

        var fileBuf = new List<byte>(4096);
        // Reserve 52 bytes for Elf32_Ehdr
        for (int i = 0; i < 52; i++) fileBuf.Add(0);

        uint[] secOffsets = new uint[SH_COUNT];
        for (int i = 1; i < SH_COUNT; i++)
        {
            uint al = Math.Max(1u, aligns[i]);
            while (((uint)fileBuf.Count % al) != 0) fileBuf.Add(0);
            secOffsets[i] = (uint)fileBuf.Count;
            fileBuf.AddRange(payloads[i]);
        }

        while ((fileBuf.Count % 4) != 0) fileBuf.Add(0);
        uint shOff = (uint)fileBuf.Count;

        // Append 12 Elf32_Shdr entries (40 bytes each)
        uint[] types =
        {
            KoElfConst.SHT_NULL,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_REL,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_REL,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_PROGBITS,
            KoElfConst.SHT_STRTAB,
            KoElfConst.SHT_SYMTAB,
            KoElfConst.SHT_STRTAB
        };
        uint[] flags = { 0, 0x6, 0x40, 0x3, 0x2, 0x3, 0x40, 0x3, 0x3, 0, 0, 0 };
        uint[] links = { 0, 0, SH_SYMTAB, 0, 0, 0, SH_SYMTAB, 0, 0, 0, SH_STRTAB, 0 };
        uint[] infos = { 0, 0, SH_TEXT, 0, 0, 0, SH_THIS_MOD, 0, 0, 0, firstGlobal, 0 };
        uint[] entSizes = { 0, 0, 8, 0, 0, 0, 8, 0, 0, 0, 16, 0 };

        byte[] shdr = new byte[40];
        for (int i = 0; i < SH_COUNT; i++)
        {
            Array.Clear(shdr, 0, 40);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(0, 4), secNameOffs[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(4, 4), types[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(8, 4), flags[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(12, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(16, 4), secOffsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(20, 4), (uint)payloads[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(24, 4), links[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(28, 4), infos[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(32, 4), aligns[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(36, 4), entSizes[i]);
            fileBuf.AddRange(shdr);
        }

        // Write Elf32_Ehdr at offset 0
        byte[] result = fileBuf.ToArray();
        result[0] = 0x7F; result[1] = (byte)'E'; result[2] = (byte)'L'; result[3] = (byte)'F';
        result[4] = 1; // ELFCLASS32
        result[5] = 1; // ELFDATA2LSB
        result[6] = 1; // EV_CURRENT
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(16, 2), KoElfConst.ET_REL);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(18, 2), KoElfConst.EM_ARM);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20, 4), 1); // EV_CURRENT
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32, 4), shOff);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(36, 4), 0x05000000u); // EF_ARM_EABI_VER5
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(40, 2), 52);          // e_ehsize
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(46, 2), 40);          // e_shentsize
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(48, 2), SH_COUNT);    // e_shnum
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(50, 2), SH_SHSTRTAB); // e_shstrndx
        return result;
    }
}
