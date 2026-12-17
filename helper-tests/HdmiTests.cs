using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AudioBridge;

namespace AudioBridge.Tests;

public static partial class TestRunner
{

    private sealed class MockHdmiSysOps : IHdmiSysOps
    {
        public HdmiDiscoveryPlan Plan = new()
        {
            Ok = true,
            SocTopology = "pontusm-hrx",
            FirmwareKey = "mock:11111111:22222222",
            Vermagic = "13432690, release SMP preempt mod_unload ARMv7 p2v8 ",
            ThisModuleSize = 0x200,
            ThisModuleNameOffset = 0x0c,
            ThisModuleInitOffset = 0xd8,
            ThisModuleExitOffset = 0x1d8,
            ApiAnchorSymOff = 0x2d5c,
            WriteEdidFuncOff = 0xff84,
            WriteEdidHookOff = 0x10144,
            WriteEdidExpectedInsn = 0xE1A02004u,
            EdidPtrReg = 7,
            EdidBlockCountReg = 4,
            HasUtilGetInputPort = true,
            UtilGetInputPortOff = 0xa204,
            ExpectedUtilGetInputPortInsn = 0xE1A0C00Du,
            HrxIsOclOffset = 0xa,
            HasIsOclGuard = true,
            SdpLoopbackSymOff = 0xe0,
            LoopbackMovwRelOff = 0x0c,
            LoopbackMovtRelOff = 0x14,
            LoopbackMovwMaskPattern = 0xE3003000u,
            LoopbackMovtMaskPattern = 0xE3403000u,
            AnchorFieldOffset = 0,
            LoopbackHops = new[] { 0xb0cu },
            CtxHopCount = 1,
            DrvHrxOffset = 0xb0c,
            EarcLoopbackFlagTotalOff = 0x22c24,
            SdpHmonSymOff = 0x27dd8,
            ExpectedHmonInsn = 0xE1A0C00Du,
            SdpSetStateSymOff = 0x534bc,
            ExpectedSetStateInsn = 0xE1A0C00Du,
            HrxEarcStateTotalOff = 0x229b0,
            HasEarcPortGuard = true,
            HrxEarcPortTotalOff = 0x229a8,
            HrxHaltSmTotalOff = 0x22c1c,
            HasStateMachineSem = true,
            SemPtrHopOff = -1,
            SemTotalOff = 0x22078,
            HasHpdToggleSym = true
        };
        public string? VideoDev = "/dev/video28";
        public bool HasPmPaths = true;
        public int? PmState = 1;
        public int? SourceType = -1;
        public string? FullscreenApp = "org.tizen.tv-viewer";
        public string? PartialApp = "";
        // Real S90C DCBA board mapping: logical HDMI 1..4 (0..3) -> physical SoC port 3,2,1,0; eARC is logical HDMI 3 = physical port 1
        public int[] BoardPortMap = { 3, 2, 1, 0 };
        public int EarcPhysicalPort = 1;
        public bool ThrowOnIoctl;
        public int ForceFinitErrno;
        public int ForceHpdErrno;
        public int FailRmmodTransientCount;
        public int ForceRmmodErrno = 16; // EBUSY
        public int DiscoveryCalls;
        public int FinitCalls;
        public int RamOnlyLpCalls;
        public int DeleteCalls;
        public int GetWrites;
        public int PutWrites;
        public int IoctlCalls;
        public int PersistCalls;
        public int CleanCalls;
        public int SourceTypeCalls;
        public readonly HashSet<string> LoadedModules = new(StringComparer.Ordinal);
        public readonly List<string> Events = new();
        public readonly List<int> HpdRequestedPorts = new();
        public readonly List<int> HpdPulsedPorts = new();
        public readonly List<int> HpdPulsedPhysicalPorts = new();
        public readonly List<int> HpdSkippedEarcPorts = new();
        public readonly List<int> HpdDurationsMs = new();

        public HdmiDiscoveryPlan RunDiscovery() { DiscoveryCalls++; Events.Add("discover"); return Plan; }
        public string? FindHdmiSwitchVideoDevice() => VideoDev;
        public bool TryGetSdpHdmiPmPaths(out string getPath, out string putPath)
        {
            if (HasPmPaths) { getPath = "/mock/sdp-hdmi/get"; putPath = "/mock/sdp-hdmi/put"; return true; }
            getPath = ""; putPath = ""; return false;
        }
        public int? GetPmState() => PmState;
        public int? GetSourceType() { SourceTypeCalls++; return SourceType; }
        public string? GetFullscreenAppId() => FullscreenApp;
        public string? GetPartialAppId() => PartialApp;
        public bool IsModuleLoaded(string modName) { IsModuleLoadedCalls++; return LoadedModules.Contains(modName); }
        public int FinitModule(string modName, byte[] koBytes, out int errno)
        {
            FinitCalls++;
            Events.Add("finit:" + modName);
            if (ForceFinitErrno != 0) { errno = ForceFinitErrno; return -1; }
            if (modName == KoHollower.ModNameHpd && ForceHpdErrno != 0) { errno = ForceHpdErrno; return -1; }
            if (modName == KoHollower.ModNameEdid)
            {
                LoadedModules.Add(modName);
                errno = 0;
                return 0;
            }
            if (modName == KoHollower.ModNameHpd)
            {
                // Decode logical portIndex from emitted ARM `mov r0, #portIndex` (0xE3A0000x) immediately before `blx r7` (Util_GetInputPort),
                // verify `mov r0, r6` (0xE1A00006) precedes `bl tztv_hdmi_soc_switch_request_hpd_toggle_w_time`, and simulate BoardPortMap!
                int targetPort = -1;
                int durMs = -1;
                bool passesPhysReg = false;
                var parsed = KoElfParser.ParseBytes(koBytes, out _);
                if (parsed != null)
                {
                    var textSec = parsed.FindSection(".text");
                    if (textSec != null)
                    {
                        var text = parsed.GetSectionSpan(textSec);
                        var rels = parsed.GetRelocationsForSection(textSec.Index);
                        for (int wi = 4; wi + 4 <= text.Length; wi += 4)
                        {
                            if (BinaryPrimitives.ReadUInt32LittleEndian(text.Slice(wi, 4)) == 0xE12FFF37u) // blx r7
                            {
                                uint movR0 = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice(wi - 4, 4));
                                if ((movR0 & 0xFFFFFF00u) == 0xE3A00000u) targetPort = (int)(movR0 & 0xFFu);
                                break;
                            }
                        }
                        var blRel = rels.FirstOrDefault(r => r.SymName == "tztv_hdmi_soc_switch_request_hpd_toggle_w_time");
                        if (blRel != null && blRel.Offset >= 8)
                        {
                            uint movPhys = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)blRel.Offset - 8, 4));
                            passesPhysReg = movPhys == 0xE1A00006u; // mov r0, r6
                            uint movDur = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)blRel.Offset - 4, 4));
                            if ((movDur & 0xFFF0F000u) == 0xE3001000u) // movw r1, #imm16
                                durMs = (int)(((movDur >> 4) & 0xF000u) | (movDur & 0x0FFFu));
                        }
                    }
                }
                if (!passesPhysReg || targetPort < 0 || targetPort >= BoardPortMap.Length)
                {
                    errno = 22; // -EINVAL
                    return -1;
                }
                int physPort = BoardPortMap[targetPort];
                HpdRequestedPorts.Add(targetPort);
                if (physPort == EarcPhysicalPort && Plan.HasEarcPortGuard)
                {
                    HpdSkippedEarcPorts.Add(targetPort);
                    errno = 13; // -EACCES: physical eARC port dynamically excluded in ring 0!
                    return -1;
                }
                HpdPulsedPorts.Add(targetPort);
                HpdPulsedPhysicalPorts.Add(physPort);
                if (durMs > 0) HpdDurationsMs.Add(durMs);
                errno = 2; // -ENOENT one-shot success
                return -1;
            }
            if (modName == KoHollower.ModNameLp)
            {
                var parsedLp = KoElfParser.ParseBytes(koBytes, out _);
                var textSec = parsedLp?.FindSection(".text");
                if (parsedLp != null && textSec != null)
                {
                    var text = parsedLp.GetSectionSpan(textSec);
                    bool hasMmioCall = false;
                    for (int wi = 0; wi + 4 <= text.Length; wi += 4)
                    {
                        uint w = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice(wi, 4));
                        if (w == 0xE12FFF37u || w == 0xE12FFF38u) { hasMmioCall = true; break; }
                    }
                    if (!hasMmioCall)
                    {
                        RamOnlyLpCalls++;
                        Events.Add("finit:vab_lp_ram");
                    }
                }
            }
            // One-shot modules return -ENOENT (2) on success
            errno = 2;
            return -1;
        }
        public int DeleteModule(string modName, out int errno)
        {
            DeleteCalls++;
            Events.Add("rmmod:" + modName);
            if (FailRmmodTransientCount > 0)
            {
                FailRmmodTransientCount--;
                errno = ForceRmmodErrno;
                return -1;
            }
            LoadedModules.Remove(modName);
            errno = 0;
            return 0;
        }
        public bool WriteSysfsOne(string path)
        {
            if (path.EndsWith("/get", StringComparison.Ordinal)) { GetWrites++; Events.Add("pm:get"); }
            else if (path.EndsWith("/put", StringComparison.Ordinal)) { PutWrites++; Events.Add("pm:put"); }
            return true;
        }
        public bool IoctlEdidDataReload(string videoDevPath, out int errno)
        {
            IoctlCalls++;
            Events.Add("ioctl:reload");
            if (ThrowOnIoctl) throw new IOException("simulated ioctl fault");
            errno = 0;
            return true;
        }
        public bool PersistedExists;
        public bool PersistedEdid;
        public bool PersistedLoopback;
        public int? PersistedPort;
        public HdmiDiscoveryPlan? PersistedPlan;
        public int PersistPlanCalls;
        public int LoadPlanCalls;
        public int IsModuleLoadedCalls;
        public int EdidLockAcquires;
        public int EdidLockReleases;
        public int EdidLockDepth;
        public int MaxEdidLockDepth;
        public bool ForceEdidLockTimeout;
        public readonly List<int> EdidLockTimeoutsRequested = new();
        public readonly List<int> SleepMsLog = new();
        public bool TryAcquireEdidLock(int timeoutMs, out IDisposable? acquired, out string error)
        {
            EdidLockTimeoutsRequested.Add(timeoutMs);
            if (ForceEdidLockTimeout)
            {
                acquired = null;
                error = "edid-lock-timeout";
                Events.Add("edid-lock:timeout");
                return false;
            }
            EdidLockAcquires++;
            EdidLockDepth++;
            if (EdidLockDepth > MaxEdidLockDepth) MaxEdidLockDepth = EdidLockDepth;
            Events.Add("edid-lock:acquire");
            error = "";
            acquired = new MockLockLease(this);
            return true;
        }
        private sealed class MockLockLease : IDisposable
        {
            private readonly MockHdmiSysOps _owner;
            private bool _disposed;
            public MockLockLease(MockHdmiSysOps owner) { _owner = owner; }
            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _owner.EdidLockDepth--;
                _owner.EdidLockReleases++;
                _owner.Events.Add("edid-lock:release");
            }
        }
        public void SleepMs(int ms) { SleepMsLog.Add(ms); Events.Add($"sleep:{ms}"); }
        public void PersistStateFile(bool edidHooked, bool loopbackActive, int? activePort)
        {
            PersistCalls++;
            PersistedExists = true;
            PersistedEdid = edidHooked;
            PersistedLoopback = loopbackActive;
            PersistedPort = activePort;
        }
        public bool TryReadPersistedState(out bool edidHooked, out bool loopbackActive, out int? activePort)
        {
            edidHooked = PersistedEdid;
            loopbackActive = PersistedLoopback;
            activePort = PersistedPort;
            return PersistedExists;
        }
        public void PersistPlan(HdmiDiscoveryPlan plan)
        {
            PersistPlanCalls++;
            PersistedPlan = plan;
        }
        public HdmiDiscoveryPlan? TryLoadPersistedPlan()
        {
            LoadPlanCalls++;
            return PersistedPlan;
        }
        public void DeleteStateFileAndKmodDir()
        {
            CleanCalls++;
            PersistedExists = false;
            PersistedEdid = false;
            PersistedLoopback = false;
            PersistedPort = null;
            PersistedPlan = null;
        }
    }

    private static void RunHdmiPassthroughSelfTests(Action<bool, string> Assert)
    {
        // A. DspConfig defaults: HdmiPassthrough MUST default to false (zero ring-0 by default)
        var defCfg = new DspConfig();
        Assert(!defCfg.HdmiPassthrough && defCfg.HdmiPassthroughEdid, "DspConfig HdmiPassthrough must default to false, Edid to true");

        // B. KoElfParser AArch64 fail-closed + invalid magic
        var fakeArm64Ko = new byte[64];
        fakeArm64Ko[0] = 0x7f; fakeArm64Ko[1] = (byte)'E'; fakeArm64Ko[2] = (byte)'L'; fakeArm64Ko[3] = (byte)'F';
        fakeArm64Ko[4] = 2; fakeArm64Ko[5] = 1;
        fakeArm64Ko[16] = 1; // ET_REL
        fakeArm64Ko[18] = 183; // EM_AARCH64
        var pArm64 = KoElfParser.ParseBytes(fakeArm64Ko, out string arm64Err);
        Assert(pArm64 != null && arm64Err == "unsupported-arch-aarch64", $"AArch64 .ko must fail closed, got {arm64Err}");

        // C. KoHollower round-trip ELF generation & validation for vab_edid, vab_lp (on/off), vab_hpd
        var mockSys = new MockHdmiSysOps();
        byte[] edidKo = KoHollower.BuildEdidModule(mockSys.Plan);
        var parsedEdid = KoElfParser.ParseBytes(edidKo, out string edidErr);
        Assert(parsedEdid != null && string.IsNullOrEmpty(edidErr), $"vab_edid.ko parse failed: {edidErr}");
        Assert(!parsedEdid!.HasUepTrailer, "Generated .ko must not carry :UEP trailer");
        Assert(parsedEdid.GetModInfoValue("vermagic") == mockSys.Plan.Vermagic, "vab_edid vermagic mismatch");
        Assert(parsedEdid.GetModInfoValue("license") == "GPL", "vab_edid license must be GPL");
        Assert(parsedEdid.FindSection(".plt") != null && parsedEdid.FindSection(".init.plt") != null, "vab_edid must keep .plt and .init.plt");
        var tmSec = parsedEdid.FindSection(".gnu.linkonce.this_module");
        Assert(tmSec != null && tmSec.Size == mockSys.Plan.ThisModuleSize, "vab_edid this_module size mismatch");
        var tmRels = parsedEdid.GetRelocationsForSection(tmSec!.Index);
        Assert(tmRels.Any(r => r.Offset == mockSys.Plan.ThisModuleInitOffset && r.SymName == "init_module"), "vab_edid init reloc missing");
        Assert(tmRels.Any(r => r.Offset == mockSys.Plan.ThisModuleExitOffset && r.SymName == "cleanup_module"), "vab_edid exit reloc missing");

        byte[] lpOnKo = KoHollower.BuildLoopbackModule(mockSys.Plan, enable: true);
        byte[] lpOffKo = KoHollower.BuildLoopbackModule(mockSys.Plan, enable: false);
        var parsedLp = KoElfParser.ParseBytes(lpOnKo, out string lpErr);
        var parsedLpOff = KoElfParser.ParseBytes(lpOffKo, out string lpOffErr);
        Assert(parsedLp != null && string.IsNullOrEmpty(lpErr) && parsedLpOff != null && string.IsNullOrEmpty(lpOffErr), $"vab_lp.ko parse failed: {lpErr}/{lpOffErr}");
        var lpTmRels = parsedLp!.GetRelocationsForSection(parsedLp.FindSection(".gnu.linkonce.this_module")!.Index);
        Assert(lpTmRels.Count == 1 && lpTmRels[0].SymName == "init_module", "One-shot vab_lp must NOT emit cleanup_module exit reloc");
        // Verify vab_lp_on/off acquire & release state_machine_thread_sem (down_interruptible + up)
        var lpOnRels = parsedLp.GetRelocationsForSection(parsedLp.FindSection(".text")!.Index);
        var lpOffRels = parsedLpOff!.GetRelocationsForSection(parsedLpOff.FindSection(".text")!.Index);
        Assert(lpOnRels.Count(r => r.SymName == "down_interruptible") == 1 && lpOnRels.Count(r => r.SymName == "up") == 2,
            "vab_lp_on.ko must bracket critical section with down_interruptible and balanced up on ok + ebusy exits");
        Assert(lpOffRels.Count(r => r.SymName == "down_interruptible") == 1 && lpOffRels.Count(r => r.SymName == "up") == 2,
            "vab_lp_off.ko must bracket critical section with down_interruptible and balanced up on ok + ebusy exits");
        // Verify vab_lp_off.ko calls hrx_set_enable_arc_or_earc_hmon(ctx, 0, 1) (mov r2, #1 = 0xE3A02001) BEFORE blx r7 (0xE12FFF37)
        // AND covers all active DMAC states 4..7 (cmp r9, #4 = 0xE3590004 and cmp r9, #7 = 0xE3590007)!
        var lpOffText = parsedLpOff.GetSectionSpan(parsedLpOff.FindSection(".text"));
        bool foundHmonRestoreOne = false, foundCmp4 = false, foundCmp7 = false;
        for (int wi = 0; wi + 4 <= lpOffText.Length; wi += 4)
        {
            uint w0 = BinaryPrimitives.ReadUInt32LittleEndian(lpOffText.Slice(wi, 4));
            if (w0 == 0xE3590004u) foundCmp4 = true;
            if (w0 == 0xE3590007u) foundCmp7 = true;
            if (wi + 8 <= lpOffText.Length)
            {
                uint w1 = BinaryPrimitives.ReadUInt32LittleEndian(lpOffText.Slice(wi + 4, 4));
                if (w0 == 0xE3A02001u && w1 == 0xE12FFF37u) foundHmonRestoreOne = true;
            }
        }
        Assert(foundHmonRestoreOne, "vab_lp_off.ko MUST pass is_earc_en=1 to hrx_set_enable_arc_or_earc_hmon so CLKMUX resets to TV ALSA");
        Assert(foundCmp4 && foundCmp7, "vab_lp_off.ko MUST check earc_state range [4..7] (CONFIG_DMAC..NORMAL) before kicking AUD_CHG_REACQ");

        byte[] hpdKo = KoHollower.BuildHpdModule(mockSys.Plan, 3, 1500);
        var parsedHpd = KoElfParser.ParseBytes(hpdKo, out string hpdErr);
        Assert(parsedHpd != null && string.IsNullOrEmpty(hpdErr), $"vab_hpd.ko parse failed: {hpdErr}");
        var hpdTmRels = parsedHpd!.GetRelocationsForSection(parsedHpd.FindSection(".gnu.linkonce.this_module")!.Index);
        Assert(hpdTmRels.Count == 1 && hpdTmRels[0].SymName == "init_module", "One-shot vab_hpd must NOT emit cleanup_module exit reloc");
        // Verify vab_hpd.ko maps logical -> physical port via Util_GetInputPort (blx r7, bounds check cmp r6, #3,
        // physical earc_port_on_board cmp r0, r6, -EACCES mvn r0, #12, and mov r0, r6 before HPD toggle!)
        var hpdText = parsedHpd.GetSectionSpan(parsedHpd.FindSection(".text"));
        var hpdTextRels = parsedHpd.GetRelocationsForSection(parsedHpd.FindSection(".text")!.Index);
        bool foundHpdEacces = false, foundBlxUtil = false, foundBounds = false, foundPhysCmp = false, foundMovPhys = false;
        for (int wi = 0; wi + 4 <= hpdText.Length; wi += 4)
        {
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(hpdText.Slice(wi, 4));
            if (w == 0xE3E0000Cu) foundHpdEacces = true;
            if (w == 0xE12FFF37u) foundBlxUtil = true;
            if (w == 0xE3560003u) foundBounds = true;
            if (w == 0xE1500006u) foundPhysCmp = true;
            if (w == 0xE1A00006u) foundMovPhys = true;
        }
        Assert(hpdTextRels.Any(r => r.SymName == "tztv_hdmi_switch_get_audio_cap"), "vab_hpd.ko must resolve tztv_hdmi_switch_get_audio_cap for Util_GetInputPort");
        Assert(foundHpdEacces && foundBlxUtil && foundBounds && foundPhysCmp && foundMovPhys,
            $"vab_hpd.ko missing physical port mapping guards: eacces={foundHpdEacces} blx={foundBlxUtil} bounds={foundBounds} cmp={foundPhysCmp} mov={foundMovPhys}");

        // D. CtaEdidRewriter tests: 2.1FS lossless, 2.0 compact (LPCM 2ch overwrite + VSDB trim), idempotency, corrupt/no-space fail-safe
        byte[] BuildSyntheticEdid(ushort pid, byte[] dbcBytes, byte[] dtdBytes)
        {
            byte[] e = new byte[512];
            e[0] = 0x00; e[1] = 0xFF; e[2] = 0xFF; e[3] = 0xFF; e[4] = 0xFF; e[5] = 0xFF; e[6] = 0xFF; e[7] = 0x00;
            e[10] = (byte)(pid & 0xFF); e[11] = (byte)(pid >> 8);
            e[126] = 1;
            e[128] = 0x02; e[129] = 0x03; e[130] = (byte)(4 + dbcBytes.Length); e[131] = 0xF0;
            Array.Copy(dbcBytes, 0, e, 132, dbcBytes.Length);
            Array.Copy(dtdBytes, 0, e, 132 + dbcBytes.Length, dtdBytes.Length);
            int s = 0; for (int i = 0; i < 127; i++) s += e[128 + i];
            e[255] = (byte)((-s) & 0xFF);
            return e;
        }
        // D1: 2.1FS-like (0 DTDs, 10 free bytes) -> lossless-2.1 (zero overwrite, zero VSDB trim)
        byte[] adb15 = Compat.FromHexString("2F0D5707090707150750570700675400"); // 16 B
        byte[] vsdb14 = Compat.FromHexString("6E030C004000B84428008001020304");  // 15 B
        byte[] padFill = new byte[82]; // 4 + 16 + 15 + 82 = 117 (0x75) -> 10 free pad bytes
        padFill[0] = (byte)((2 << 5) | 30); // VDB len 30 -> 31 B
        padFill[31] = (byte)((2 << 5) | 30); // VDB len 30 -> 31 B
        padFill[62] = (byte)((2 << 5) | 19); // VDB len 19 -> 20 B
        byte[] dbc21 = new byte[adb15.Length + vsdb14.Length + padFill.Length];
        Array.Copy(adb15, 0, dbc21, 0, adb15.Length);
        Array.Copy(vsdb14, 0, dbc21, adb15.Length, vsdb14.Length);
        Array.Copy(padFill, 0, dbc21, adb15.Length + vsdb14.Length, padFill.Length);
        byte[] edid21 = BuildSyntheticEdid(0x7340, dbc21, Array.Empty<byte>());
        var r21 = CtaEdidRewriter.RewriteBlock1InPlace(edid21);
        Assert(r21.Modified && r21.Valid && r21.PathUsed == "lossless-2.1" && r21.VsdbTrimBytes == 0 && !r21.OverwroteLpcm2Ch && r21.NewAdbLen == 24 && r21.NewFreePad == 1,
            $"2.1FS lossless rewrite failed: {r21.PathUsed} adb={r21.NewAdbLen} pad={r21.NewFreePad}");
        byte[] edid21Snap = (byte[])edid21.Clone();
        var r21Idem = CtaEdidRewriter.RewriteBlock1InPlace(edid21);
        Assert(!r21Idem.Modified && r21Idem.PathUsed == "already-patched" && edid21.SequenceEqual(edid21Snap), "2.1FS rewrite must be idempotent");

        // D2: 2.0-like (1 DTD = 18 B, 4 free bytes) -> compact-2.0 (overwrites 09 07 07 + trims 2 B HDMI_VIC)
        byte[] padFill20 = new byte[70]; // 4 + 16 + 15 + 70 = 105 (0x69); + 18 DTD = 123 (0x7b) -> 4 free bytes
        padFill20[0] = (byte)((2 << 5) | 30); // 31 B
        padFill20[31] = (byte)((2 << 5) | 30); // 31 B
        padFill20[62] = (byte)((2 << 5) | 7);  // 8 B
        byte[] dbc20 = new byte[adb15.Length + vsdb14.Length + padFill20.Length];
        Array.Copy(adb15, 0, dbc20, 0, adb15.Length);
        Array.Copy(vsdb14, 0, dbc20, adb15.Length, vsdb14.Length);
        Array.Copy(padFill20, 0, dbc20, adb15.Length + vsdb14.Length, padFill20.Length);
        byte[] dtd1 = new byte[18]; dtd1[0] = 0x02; dtd1[1] = 0x3A;
        byte[] edid20 = BuildSyntheticEdid(0x733F, dbc20, dtd1);
        var r20 = CtaEdidRewriter.RewriteBlock1InPlace(edid20);
        Assert(r20.Modified && r20.Valid && r20.PathUsed == "compact-2.0" && r20.VsdbTrimBytes == 2 && r20.OverwroteLpcm2Ch && r20.NewAdbLen == 21 && r20.NewFreePad == 0,
            $"2.0 compact rewrite failed: {r20.PathUsed} trim={r20.VsdbTrimBytes} adb={r20.NewAdbLen} pad={r20.NewFreePad}");
        Assert(edid20[128 + r20.NewDtdOff] == 0x02 && edid20[128 + r20.NewDtdOff + 1] == 0x3A, "2.0 DTD must be preserved intact after shift");

        // D3: No-space & no-VSDB -> fail-safe no-op
        byte[] padFull = new byte[89]; // 4 + 16 + 89 = 109; + 18 DTD = 127 -> 0 free bytes, no VSDB
        padFull[0] = (byte)((2 << 5) | 30);
        padFull[31] = (byte)((2 << 5) | 30);
        padFull[62] = (byte)((2 << 5) | 26);
        byte[] dbcFull = new byte[adb15.Length + padFull.Length];
        Array.Copy(adb15, 0, dbcFull, 0, adb15.Length);
        Array.Copy(padFull, 0, dbcFull, adb15.Length, padFull.Length);
        byte[] edidNoSpace = BuildSyntheticEdid(0x733F, dbcFull, dtd1);
        byte[] noSpaceOrig = (byte[])edidNoSpace.Clone();
        var rNoSp = CtaEdidRewriter.RewriteBlock1InPlace(edidNoSpace);
        Assert(!rNoSp.Modified && rNoSp.PathUsed == "noop-no-space-no-vsdb" && edidNoSpace.SequenceEqual(noSpaceOrig), "No-space EDID must fail-safe no-op");

        // E. HdmiPassthroughController state machine tests (mock IHdmiSysOps)
        var sys1 = new MockHdmiSysOps();
        var ctrl = new HdmiPassthroughController(sys1);
        var earcOut = new AudioOutputState(true, 2, true, false, false, false, false, true, "MAT", "on", 2, MainOutSourceName: "HDMI DEC0");
        var earcHomeOut = new AudioOutputState(true, 2, true, false, false, false, false, true, "MAT", "on", 12, MainOutSourceName: "None");
        var earcMmOut = new AudioOutputState(true, 2, true, false, false, false, false, true, "MAT", "on", 10, MainOutSourceName: "MULTIMEDIA DEC0");
        var earcDipOut = new AudioOutputState(true, 2, false, false, false, false, false, true, "MAT", "on", 2, MainOutSourceName: "HDMI DEC0"); // Summary() == "hdmi"
        var tvOut = new AudioOutputState(true, 0, false, false, false, false, false, false);
        var idleSinks = new MuseSinkSnapshot(false, false);
        var activeMmpcm = new MuseSinkSnapshot(true, false);
        DateTime t0 = new DateTime(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);

        // E1: Disabled -> STRICTLY 0 sys calls!
        var sDis = ctrl.Update(new DspConfig { Enabled = true, HdmiPassthrough = false }, earcOut, idleSinks, "idle", t0);
        Assert(sDis.State == "disabled" && sys1.DiscoveryCalls == 0 && sys1.FinitCalls == 0 && sys1.GetWrites == 0,
            "Disabled HdmiPassthrough must perform zero discovery/ring-0 calls");

        // E2: Enabled -> 10s wake settle -> armed-idle (loads vab_edid + guarded get..ioctl..put)
        var cfgOn = new DspConfig { Enabled = true, HdmiPassthrough = true, HdmiPassthroughEdid = true };
        var sSettle = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0);
        Assert(sSettle.State == "standby-wait" && sSettle.Reason == "wake-settle" && sys1.FinitCalls == 0,
            $"Expected wake-settle before 10s, got {sSettle.State}/{sSettle.Reason}");

        // Still settling at T+9s
        var sSettle9 = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(9));
        Assert(sSettle9.State == "standby-wait" && sys1.FinitCalls == 0, "Must stay in wake-settle at 9s");

        // At T+11s on TV speakers -> stays standby-wait/waiting-earc (no EDID hook on TV speakers!)
        var sWaitEarc = ctrl.Update(cfgOn, tvOut, idleSinks, "idle", t0.AddSeconds(11));
        Assert(sWaitEarc.State == "standby-wait" && sWaitEarc.Reason == "waiting-earc" && sys1.FinitCalls == 0,
            "Must not hook EDID or loopback when output is tv-speakers");

        // At T+12s on eARC + TV app source (-1) -> armed-idle + vab_edid hooked + balanced get/put!
        var sArmed = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(12));
        Assert(sArmed.State == "armed-idle" && sArmed.EdidHooked && !sArmed.LoopbackActive && sys1.GetWrites == 1 && sys1.PutWrites == 1,
            $"Expected armed-idle with balanced get/put, got {sArmed.State} edid={sArmed.EdidHooked} get={sys1.GetWrites} put={sys1.PutWrites}");

        // Switch to HDMI 4 (source_type=16, main out source = HDMI DEC0) for FIRST time after enabling on TV app:
        // First tick starts 1.5s settle (hdmi-settling, 0 ring-0 calls during CEC wake); after 1.5s settles,
        // fires ONE guarded 850 ms auto-HPD pulse on HDMI 4 (logical 3 -> physical 0 on S90C DCBA!), then waits
        // HpdPostSettleSeconds (3.0 s) for FRL+HDCP+ALLM to settle before engaging loopback (2 balanced get/put pairs),
        // AND persists current activePort=4 (not stale previous tick null)!
        int getsBeforeLp = sys1.GetWrites, putsBeforeLp = sys1.PutWrites;
        sys1.SourceType = 16;
        var sLpSettle = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13));
        Assert(sLpSettle.State == "armed-idle" && sLpSettle.Reason == "hdmi-settling" && !sLpSettle.LoopbackActive &&
               sys1.GetWrites == getsBeforeLp && sys1.HpdPulsedPorts.Count == 0 &&
               ctrl.GetNextWaitMs(t0.AddSeconds(13)) == 1500,
            $"First HDMI4 tick must settle 1.5s without immediate vab_lp/vab_hpd churn, got {sLpSettle.State}/{sLpSettle.Reason} wait={ctrl.GetNextWaitMs(t0.AddSeconds(13))}");
        var sLpPostHpd = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(14.6));
        Assert(sLpPostHpd.State == "armed-idle" && sLpPostHpd.Reason == "hdmi-settling" && !sLpPostHpd.LoopbackActive &&
               sys1.HpdPulsedPorts.SequenceEqual(new[] { 3 }) &&
               sys1.HpdPulsedPhysicalPorts.SequenceEqual(new[] { 0 }) &&
               sys1.HpdDurationsMs.Last() == HdmiPassthroughController.HpdPulseMs &&
               sys1.GetWrites == getsBeforeLp + 1 && sys1.PutWrites == putsBeforeLp + 1 &&
               ctrl.GetNextWaitMs(t0.AddSeconds(14.6)) == 3000,
            $"After 1.5s settle, must pulse 850ms HPD (log=3 -> phys=0) and wait 3.0s post-HPD settle before vab_lp, got {sLpPostHpd.State}/{sLpPostHpd.Reason} wait={ctrl.GetNextWaitMs(t0.AddSeconds(14.6))}");
        var sLpOn = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(17.7));
        Assert(sLpOn.State == "loopback-active" && sLpOn.LoopbackActive && sLpOn.ActivePort == 4 &&
               sys1.PersistedPort == 4 &&
               sys1.HpdPulsedPorts.SequenceEqual(new[] { 3 }) &&
               sys1.HpdPulsedPhysicalPorts.SequenceEqual(new[] { 0 }) &&
               sys1.GetWrites == getsBeforeLp + 2 && sys1.PutWrites == putsBeforeLp + 2,
            $"Expected loopback-active + PersistedPort=4 after 3.0s post-HPD settle on HDMI4, got {sLpOn.State} lp={sLpOn.LoopbackActive} pp={sys1.PersistedPort} hpd={string.Join(",", sys1.HpdPulsedPorts)} phys={string.Join(",", sys1.HpdPulsedPhysicalPorts)} get={sys1.GetWrites - getsBeforeLp}");

        // Staying on HDMI 4 must NOT re-pulse HPD!
        var sLpStay = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(18.2));
        Assert(sLpStay.LoopbackActive && sys1.HpdPulsedPorts.SequenceEqual(new[] { 3 }), "Subsequent ticks on HDMI 4 must NOT re-pulse HPD");

        // Switch to HDMI 1 (source_type=13) -> settles 1.5s, then fires ONE guarded HPD pulse on logical 0 -> physical 3!
        sys1.SourceType = 13;
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(18.5));
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(20.1));
        Assert(sys1.HpdPulsedPorts.SequenceEqual(new[] { 3, 0 }) && sys1.HpdPulsedPhysicalPorts.SequenceEqual(new[] { 0, 3 }),
            "First entry to HDMI 1 must fire one-time HPD pulse on physical port 3");

        // Switch to HDMI 3 (source_type=15, logical 2 -> physical 1 == earc_port_on_board!) -> ring-0 returns -EACCES, NEVER pulses HPD, marked handled!
        sys1.SourceType = 15;
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(20.5));
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(22.1));
        int hpdReqAfterEarc1 = sys1.HpdRequestedPorts.Count;
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(24.0));
        Assert(sys1.HpdPulsedPorts.SequenceEqual(new[] { 3, 0 }) && sys1.HpdSkippedEarcPorts.SequenceEqual(new[] { 2 }) &&
               sys1.HpdRequestedPorts.Count == hpdReqAfterEarc1,
            "eARC port (HDMI 3 -> phys 1) must be dynamically excluded (-EACCES) without pulsing HPD or retrying every tick");

        // Switch back to HDMI 4 (already refreshed -> 0 extra HPD pulses)
        sys1.SourceType = 16;
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(24.5));
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(26.5));
        Assert(sys1.HpdPulsedPorts.SequenceEqual(new[] { 3, 0 }), "Returning to already-refreshed HDMI 4 must NOT re-pulse HPD");

        // Layer-0A mmpcmsink becomes active -> loopback MUST disengage IMMEDIATELY (0 ms, no 1.5s debounce)!
        var sAppTakes = ctrl.Update(cfgOn, earcOut, activeMmpcm, "sw-mmpcmsink", t0.AddSeconds(27));
        Assert(sAppTakes.State == "armed-idle" && !sAppTakes.LoopbackActive && sys1.GetWrites == sys1.PutWrites, "mmpcmActive must disengage loopback immediately");

        // Back to idle on HDMI 4 -> settles 1.5s & re-engages loopback, then standby (pm=4) ->
        // MUST execute ZERO-MMIO RAM-only clear (0 sdp-hdmi/get writes, loopbackActive=false, edidHooked=true)!
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(28));
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(29.6));
        Assert(ctrl.Snapshot.LoopbackActive, "Loopback must re-engage after 1.5s settle when TV app returns to idle");
        int getsBeforeStandby = sys1.GetWrites, putsBeforeStandby = sys1.PutWrites, ramBeforeStandby = sys1.RamOnlyLpCalls;
        sys1.PmState = 4;
        var sStandby = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(30));
        Assert(sStandby.State == "standby-wait" && sStandby.Reason == "standby(pm=4)" &&
               !sStandby.LoopbackActive && sStandby.EdidHooked && !sys1.PersistedLoopback &&
               sys1.RamOnlyLpCalls == ramBeforeStandby + 1 &&
               sys1.GetWrites == getsBeforeStandby && sys1.PutWrites == putsBeforeStandby,
            $"Standby (pm!=1) must clear loopback via ZERO-MMIO RAM-only vab_lp without touching sdp-hdmi/get..put (lp={sStandby.LoopbackActive} ram={sys1.RamOnlyLpCalls - ramBeforeStandby} getDelta={sys1.GetWrites - getsBeforeStandby})");

        // Wake back up (pm=1, during wake-settle) -> safely runs ONE HMON/CLKMUX cleanup inside sdp-hdmi/get..put!
        int finitsBeforeWake = sys1.FinitCalls;
        sys1.PmState = 1;
        var sWake = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(31));
        Assert(sWake.State == "standby-wait" && sWake.Reason == "wake-settle" && !sWake.LoopbackActive &&
               sys1.FinitCalls == finitsBeforeWake + 1 && sys1.GetWrites == sys1.PutWrites,
            "Wake (pm=1) must perform single HMON/CLKMUX cleanup inside sdp-hdmi/get..put");
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(32));
        Assert(sys1.FinitCalls == finitsBeforeWake + 1, "Second wake-settle tick must not repeat HMON cleanup");

        // Exception inside IoctlEdidDataReload -> sdp-hdmi/put MUST still execute in finally!
        sys1.ThrowOnIoctl = true;
        int getsBefore = sys1.GetWrites, putsBefore = sys1.PutWrites;
        bool threw = false;
        try { ctrl.TriggerGuardedEdidReload(4); } catch (IOException) { threw = true; }
        Assert(threw && sys1.GetWrites == getsBefore + 1 && sys1.PutWrites == putsBefore + 1,
            "try/finally MUST guarantee sdp-hdmi/put even when VIDIOC_S_CTRL throws");
        sys1.ThrowOnIoctl = false;

        // Toggle OFF while on HDMI 4 -> flushes 'restoring' BEFORE RestoreAll + full rollback (rmmod vab_edid + balanced EDID reload + HPD pulse on HDMI 4 + cleanup)
        int hpdBeforeOff = sys1.Events.Count(ev => ev == "finit:vab_hpd");
        string? preRestoreState = null;
        var sOff = ctrl.Update(new DspConfig { Enabled = true, HdmiPassthrough = false }, earcOut, idleSinks, "idle", t0.AddSeconds(29),
            onBeforeBlockingWork: ps => preRestoreState = $"{ps.State}:{ps.Reason}");
        int hpdAfterOff = sys1.Events.Count(ev => ev == "finit:vab_hpd");
        Assert(preRestoreState == "restoring:unloading-hdmi" && sOff.State == "disabled" && !sOff.EdidHooked && !sOff.LoopbackActive && !sys1.IsModuleLoaded(KoHollower.ModNameEdid) &&
               sys1.GetWrites == sys1.PutWrites && hpdAfterOff == hpdBeforeOff + 1,
            $"Toggle OFF must flush restoring:unloading-hdmi, cleanly rmmod vab_edid, fire HPD on active HDMI port, and keep get/put balanced (pre={preRestoreState})");

        // E3: Fail-closed on One Connect / missing loopback symbol -> 0 FinitModule calls!
        var sysOc = new MockHdmiSysOps { Plan = new HdmiDiscoveryPlan { Ok = false, FailClosedReason = "one-connect-unsupported" } };
        var ctrlOc = new HdmiPassthroughController(sysOc);
        var sOc = ctrlOc.Update(cfgOn, earcOut, idleSinks, "idle", t0);
        Assert(sOc.State == "preflight-blocked" && sOc.FailClosedReason == "one-connect-unsupported" && sysOc.FinitCalls == 0,
            "One Connect discovery failure must fail-closed with zero ring-0 calls");

        // E4: Permanent EPERM (errno=1) on vab_lp fails-closed immediately; transient EBUSY (16) backs off 5s!
        var sysErr = new MockHdmiSysOps { PmState = 1, SourceType = 16 };
        var ctrlErr = new HdmiPassthroughController(sysErr);
        var cfgNoEdid = new DspConfig { Enabled = true, HdmiPassthrough = true, HdmiPassthroughEdid = false };
        ctrlErr.Update(cfgNoEdid, earcOut, idleSinks, "idle", t0);
        sysErr.ForceFinitErrno = 16; // EBUSY (earc-sm-halted)
        ctrlErr.Update(cfgNoEdid, earcOut, idleSinks, "idle", t0.AddSeconds(11)); // starts 1.5s settle
        var sBusy1 = ctrlErr.Update(cfgNoEdid, earcOut, idleSinks, "idle", t0.AddSeconds(12.6));
        int finitsAfterBusy1 = sysErr.FinitCalls;
        var sBusy2 = ctrlErr.Update(cfgNoEdid, earcOut, idleSinks, "idle", t0.AddSeconds(13.6)); // within 5s cooldown
        Assert(sBusy1.State == "armed-idle" && sBusy1.Reason == "earc-sm-halted" && sysErr.FinitCalls == finitsAfterBusy1 && sBusy2.Reason == "earc-sm-halted",
            $"Transient EBUSY must surface reason and respect 5s cooldown, got {sBusy1.State}/{sBusy1.Reason}");
        sysErr.ForceFinitErrno = 1; // EPERM (permanent)
        var sPerm = ctrlErr.Update(cfgNoEdid, earcOut, idleSinks, "idle", t0.AddSeconds(18.6)); // after 5s cooldown
        Assert(sPerm.State == "preflight-blocked" && sPerm.FailClosedReason == "lp-perm-denied",
            $"Permanent EPERM on vab_lp must fail-closed, got {sPerm.State}/{sPerm.FailClosedReason}");

        // E5: RestoreFromDiskStateIfNeeded restores persisted loopback + vab_edid cleanly, prefers live source over stale PersistedPort, and fails when discovery fails
        var sysDisk = new MockHdmiSysOps { PmState = 1, SourceType = 16, PersistedExists = true, PersistedEdid = true, PersistedLoopback = true, PersistedPort = 4 };
        sysDisk.LoadedModules.Add(KoHollower.ModNameEdid);
        bool diskOk = HdmiPassthroughController.RestoreFromDiskStateIfNeeded(sysDisk);
        Assert(diskOk && !sysDisk.IsModuleLoaded(KoHollower.ModNameEdid) && sysDisk.Events.Contains("finit:vab_lp") &&
               sysDisk.Events.Contains("finit:vab_hpd") && sysDisk.GetWrites == sysDisk.PutWrites && sysDisk.CleanCalls == 1,
            "RestoreFromDiskStateIfNeeded must restore persisted loopback + vab_edid + HPD with balanced get/put");
        var sysDiskTvApp = new MockHdmiSysOps { PmState = 1, SourceType = -1, PersistedExists = true, PersistedEdid = true, PersistedLoopback = false, PersistedPort = 4 };
        sysDiskTvApp.LoadedModules.Add(KoHollower.ModNameEdid);
        bool diskTvOk = HdmiPassthroughController.RestoreFromDiskStateIfNeeded(sysDiskTvApp);
        Assert(diskTvOk && !sysDiskTvApp.Events.Contains("finit:vab_hpd"),
            "RestoreFromDiskStateIfNeeded must prefer live TV app source (-1) over stale PersistedPort=4 and skip spurious HPD pulse");
        var sysDiskFail = new MockHdmiSysOps { PmState = 1, PersistedExists = true, PersistedLoopback = true, Plan = new HdmiDiscoveryPlan { Ok = false, FailClosedReason = "missing" } };
        Assert(!HdmiPassthroughController.RestoreFromDiskStateIfNeeded(sysDiskFail),
            "RestoreFromDiskStateIfNeeded must return false when persisted loopback cannot be cleared due to failed discovery");

        // E7: vab_hpd fatal EINVAL fails-closed immediately; transient EIO backs off 5s and caps at 3 attempts (no infinite 4x/sec storm)
        var sysHpdFatal = new MockHdmiSysOps { PmState = 1, SourceType = -1 };
        var ctrlHpdFatal = new HdmiPassthroughController(sysHpdFatal);
        ctrlHpdFatal.Update(cfgOn, earcOut, idleSinks, "idle", t0);
        ctrlHpdFatal.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(11)); // EDID hooked on TV app
        sysHpdFatal.SourceType = 16;
        sysHpdFatal.ForceHpdErrno = 22; // EINVAL -> hpd-guard-mismatch
        ctrlHpdFatal.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(12)); // starts 1.5s settle
        var sHpdEinval = ctrlHpdFatal.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13.6));
        Assert(sHpdEinval.State == "preflight-blocked" && sHpdEinval.FailClosedReason == "hpd-guard-mismatch",
            $"Fatal EINVAL on vab_hpd must fail-closed, got {sHpdEinval.State}/{sHpdEinval.FailClosedReason}");

        var sysHpdTrans = new MockHdmiSysOps { PmState = 1, SourceType = -1 };
        var ctrlHpdTrans = new HdmiPassthroughController(sysHpdTrans);
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0);
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(11));
        sysHpdTrans.SourceType = 16;
        sysHpdTrans.ForceHpdErrno = 5; // transient EIO
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(12));   // starts 1.5s settle
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13.6)); // attempt 1
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(14.1)); // inside 5s cooldown -> 0 calls
        Assert(sysHpdTrans.Events.Count(ev => ev == "finit:vab_hpd") == 1, "Transient vab_hpd EIO must respect 5s cooldown");
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(19.6)); // attempt 2
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(25.6)); // attempt 3 -> caps & marks handled
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(41.6)); // no 4th attempt!
        Assert(sysHpdTrans.Events.Count(ev => ev == "finit:vab_hpd") == 3,
            $"Transient vab_hpd EIO must cap retries at 3, got {sysHpdTrans.Events.Count(ev => ev == "finit:vab_hpd")}");

        // E8: KoHollower.BuildHpdModule MUST refuse to emit unguarded vab_hpd without HasEarcPortGuard OR HasUtilGetInputPort
        bool hpdUnguardedThrew = false;
        try
        {
            var noGuardPlan = new HdmiDiscoveryPlan
            {
                Ok = true, Vermagic = mockSys.Plan.Vermagic, ThisModuleSize = 0x200, ThisModuleNameOffset = 0x0c,
                ThisModuleInitOffset = 0xd8, ThisModuleExitOffset = 0x1d8, HasHpdToggleSym = true, HasEarcPortGuard = false, HasUtilGetInputPort = true
            };
            KoHollower.BuildHpdModule(noGuardPlan, 0, 1500);
        }
        catch (InvalidOperationException) { hpdUnguardedThrew = true; }
        Assert(hpdUnguardedThrew, "KoHollower.BuildHpdModule must refuse to emit unguarded HPD module without HasEarcPortGuard");

        bool hpdNoUtilThrew = false;
        try
        {
            var noUtilPlan = new HdmiDiscoveryPlan
            {
                Ok = true, Vermagic = mockSys.Plan.Vermagic, ThisModuleSize = 0x200, ThisModuleNameOffset = 0x0c,
                ThisModuleInitOffset = 0xd8, ThisModuleExitOffset = 0x1d8, HasHpdToggleSym = true, HasEarcPortGuard = true, HasUtilGetInputPort = false
            };
            KoHollower.BuildHpdModule(noUtilPlan, 0, 1500);
        }
        catch (InvalidOperationException) { hpdNoUtilThrew = true; }
        Assert(hpdNoUtilThrew, "KoHollower.BuildHpdModule must refuse to emit HPD module without Util_GetInputPort physical port mapper");

        // E6: Re-enabling HdmiPassthrough after disable MUST reset _hpdRefreshedPorts so HDMI 4 pulses once again
        var sysRe = new MockHdmiSysOps { PmState = 1, SourceType = -1 };
        var ctrlRe = new HdmiPassthroughController(sysRe);
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0);
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(11)); // EDID hooked on TV app
        sysRe.SourceType = 16; // HDMI 4
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(12));   // settle start
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13.6)); // pulses HDMI 4 (#1)
        Assert(sysRe.HpdPulsedPorts.Count == 1 && sysRe.HpdPulsedPorts[0] == 3, "First enable+entry pulses HDMI 4 once");
        sysRe.SourceType = -1;
        ctrlRe.Update(new DspConfig { Enabled = true, HdmiPassthrough = false }, earcOut, idleSinks, "idle", t0.AddSeconds(14)); // disable -> clears _hpdRefreshedPorts
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(15));
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(26)); // re-armed on TV app
        sysRe.SourceType = 16;
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(27));   // settle start
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(28.6)); // pulses HDMI 4 again (#2)
        Assert(sysRe.HpdPulsedPorts.Count == 2 && sysRe.HpdPulsedPorts[1] == 3, "Re-enable after disable must reset _hpdRefreshedPorts");

        // E9 [CM2]: Deadline-driven GetNextWaitMs & deferred GetSourceType() when pm!=1 / wake-settle / non-eARC
        {
            var sysCm2 = new MockHdmiSysOps { PmState = 4, SourceType = 16 };
            var ctrlCm2 = new HdmiPassthroughController(sysCm2);
            // Standby (pm=4): 0 GetSourceType calls & GetNextWaitMs == null
            ctrlCm2.Update(cfgOn, earcOut, idleSinks, "idle", t0);
            Assert(sysCm2.SourceTypeCalls == 0 && !ctrlCm2.GetNextWaitMs(t0).HasValue,
                $"[CM2] Standby must skip GetSourceType (calls={sysCm2.SourceTypeCalls}) and return null wait");
            // Wake-settle (pm=1, T+0s..T+9s): 0 GetSourceType calls & exact deadline wait (10000 ms -> 1000 ms)
            sysCm2.PmState = 1;
            ctrlCm2.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(1));
            int? w10 = ctrlCm2.GetNextWaitMs(t0.AddSeconds(1));
            int? w1 = ctrlCm2.GetNextWaitMs(t0.AddSeconds(10));
            Assert(sysCm2.SourceTypeCalls == 0 && w10 == 10000 && w1 == 1000,
                $"[CM2] Wake-settle must skip GetSourceType (calls={sysCm2.SourceTypeCalls}) and return exact deadline ({w10}/{w1})");
            // Non-eARC output (TV speakers after settle): still 0 GetSourceType calls & null wait!
            ctrlCm2.Update(cfgOn, tvOut, idleSinks, "idle", t0.AddSeconds(12));
            Assert(sysCm2.SourceTypeCalls == 0 && !ctrlCm2.GetNextWaitMs(t0.AddSeconds(12)).HasValue,
                $"[CM2] Non-eARC output must skip GetSourceType (calls={sysCm2.SourceTypeCalls})");
            // eARC output after settle -> now reads GetSourceType once
            ctrlCm2.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13));
            Assert(sysCm2.SourceTypeCalls == 1, $"[CM2] Settled eARC must read GetSourceType once, got {sysCm2.SourceTypeCalls}");
        }

        // E10: Cross-shard flock (/tmp/vetro-hdmi-edid.lock) coexistence with vetro-lldv-bridge
        {
            Assert(CrossShardLock.DefaultLockPath == "/tmp/vetro-hdmi-edid.lock", "CrossShardLock path must match vetro-lldv-bridge");
            Assert(CrossShardLock.DefaultTimeoutMs == 10000, "CrossShardLock DefaultTimeoutMs must be 10000");

            // 1. Real OS-level lock contention + handoff on temp path
            string tmpLock = Path.Combine(Path.GetTempPath(), $"vab-cross-shard-test-{Guid.NewGuid():N}.lock");
            try
            {
                Assert(CrossShardLock.TryAcquire(tmpLock, 500, out var lk1, out string err1) && lk1 != null && err1 == "",
                    $"First CrossShardLock acquire must succeed: {err1}");
                try
                {
                    Assert(!CrossShardLock.TryAcquire(tmpLock, 120, out var lkFail, out string errFail) && lkFail == null && errFail == "edid-lock-timeout",
                        $"Contended CrossShardLock must time out with edid-lock-timeout, got '{errFail}'");

                    // Release lk1 on background thread after 120 ms while lk2 waits up to 2000 ms
                    var releaser = new System.Threading.Thread(() =>
                    {
                        System.Threading.Thread.Sleep(120);
                        lk1?.Dispose();
                    });
                    releaser.Start();
                    bool ok2 = CrossShardLock.TryAcquire(tmpLock, 2000, out var lk2, out string err2);
                    releaser.Join();
                    Assert(ok2 && lk2 != null && err2 == "", $"Waiting CrossShardLock must acquire once peer releases: {err2}");
                    lk2?.Dispose();
                }
                finally
                {
                    lk1?.Dispose();
                }
            }
            finally
            {
                try { if (File.Exists(tmpLock)) File.Delete(tmpLock); } catch { }
            }

            // 2. Controller serialization: InstallEdidHook + DATA_RELOAD + HPD, standalone HPD, RestoreAll, RestoreFromDiskStateIfNeeded
            var sysLk = new MockHdmiSysOps { PmState = 1, SourceType = 13 }; // HDMI 1
            var ctrlLk = new HdmiPassthroughController(sysLk);
            ctrlLk.Update(cfgOn, earcOut, idleSinks, "idle", t0);
            ctrlLk.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(11)); // installs vab_edid + DATA_RELOAD + HPD under single lock
            Assert(sysLk.EdidLockAcquires == 1 && sysLk.EdidLockReleases == 1 && sysLk.MaxEdidLockDepth == 1 && sysLk.EdidLockDepth == 0,
                $"InstallEdidHook+Reload+HPD must hold 1 non-reentrant lock: acq={sysLk.EdidLockAcquires} rel={sysLk.EdidLockReleases} maxD={sysLk.MaxEdidLockDepth}");
            int iAcq = sysLk.Events.IndexOf("edid-lock:acquire");
            int iIns = sysLk.Events.IndexOf("finit:vab_edid");
            int iIoc = sysLk.Events.IndexOf("ioctl:reload");
            int iHpd = sysLk.Events.IndexOf("finit:vab_hpd");
            int iPut = sysLk.Events.IndexOf("pm:put");
            int iRel = sysLk.Events.IndexOf("edid-lock:release");
            Assert(iAcq >= 0 && iAcq < iIns && iIns < iIoc && iIoc < iHpd && iHpd < iPut && iPut < iRel,
                $"Lock ordering invalid: {string.Join(" -> ", sysLk.Events)}");

            // Standalone HPD pulse on switching to HDMI 2 acquires & releases lock cleanly (after 1.5s settle)
            sysLk.Events.Clear();
            sysLk.SourceType = 14; // HDMI 2
            ctrlLk.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(12));
            ctrlLk.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13.6));
            Assert(sysLk.MaxEdidLockDepth == 1 && sysLk.EdidLockDepth == 0 &&
                   sysLk.Events.IndexOf("edid-lock:acquire") < sysLk.Events.IndexOf("finit:vab_hpd") &&
                   sysLk.Events.IndexOf("finit:vab_hpd") < sysLk.Events.LastIndexOf("edid-lock:release"),
                $"Standalone HPD pulse must execute inside cross-shard lock: {string.Join(" -> ", sysLk.Events)}");

            // Exception inside direct TriggerGuardedEdidReload still releases both pm:put and edid-lock:release
            sysLk.ThrowOnIoctl = true;
            bool edidThrew = false;
            try { ctrlLk.TriggerGuardedEdidReload(2); } catch (IOException) { edidThrew = true; }
            sysLk.ThrowOnIoctl = false;
            Assert(edidThrew && sysLk.EdidLockDepth == 0 && sysLk.GetWrites == sysLk.PutWrites,
                $"Ioctl exception must release both pm refcount and cross-shard lock (depth={sysLk.EdidLockDepth}, get={sysLk.GetWrites}, put={sysLk.PutWrites})");

            // RestoreAll wraps rmmod + DATA_RELOAD + HPD under single RestoreTimeoutMs lock
            sysLk.Events.Clear();
            ctrlLk.RestoreAll();
            Assert(sysLk.MaxEdidLockDepth == 1 && sysLk.EdidLockDepth == 0 &&
                   sysLk.Events.IndexOf("edid-lock:acquire") < sysLk.Events.IndexOf("rmmod:vab_edid") &&
                   sysLk.Events.IndexOf("ioctl:reload") < sysLk.Events.LastIndexOf("edid-lock:release"),
                $"RestoreAll must serialize rmmod+reload under cross-shard lock: {string.Join(" -> ", sysLk.Events)}");

            // RestoreFromDiskStateIfNeeded wraps rmmod + DATA_RELOAD + HPD under cross-shard lock
            var sysDiskLk = new MockHdmiSysOps { PmState = 1, SourceType = 13, PersistedExists = true, PersistedEdid = true, PersistedPort = 1 };
            sysDiskLk.LoadedModules.Add(KoHollower.ModNameEdid);
            Assert(HdmiPassthroughController.RestoreFromDiskStateIfNeeded(sysDiskLk), "RestoreFromDiskStateIfNeeded must succeed");
            Assert(sysDiskLk.EdidLockAcquires == 1 && sysDiskLk.EdidLockReleases == 1 && sysDiskLk.EdidLockDepth == 0 &&
                   sysDiskLk.Events.IndexOf("edid-lock:acquire") < sysDiskLk.Events.IndexOf("rmmod:vab_edid") &&
                   sysDiskLk.Events.IndexOf("ioctl:reload") < sysDiskLk.Events.IndexOf("edid-lock:release"),
                $"RestoreFromDiskStateIfNeeded must hold cross-shard lock across rmmod+reload: {string.Join(" -> ", sysDiskLk.Events)}");

            // 3. Contention behavior: InstallEdidHook timeout is transient (retries after cooldown, never permanently preflight-blocked!)
            var sysCont = new MockHdmiSysOps { PmState = 1, SourceType = 13, ForceEdidLockTimeout = true };
            var ctrlCont = new HdmiPassthroughController(sysCont);
            ctrlCont.Update(cfgOn, earcOut, idleSinks, "idle", t0);
            var snapCont = ctrlCont.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(11));
            Assert(snapCont.State == "standby-wait" && snapCont.Reason == "edid-lock-timeout" && snapCont.FailClosedReason == "" && !snapCont.EdidHooked,
                $"Contended EDID install must be transient standby-wait(edid-lock-timeout), got {snapCont.State}/{snapCont.Reason}/{snapCont.FailClosedReason}");
            Assert(ctrlCont.GetNextWaitMs(t0.AddSeconds(11)) == 5000, "Contended EDID install must schedule 5s retry deadline");
            sysCont.ForceEdidLockTimeout = false;
            var snapRecovered = ctrlCont.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(17));
            Assert(snapRecovered.EdidHooked && snapRecovered.FailClosedReason == "",
                $"EDID install must recover cleanly once cross-shard lock is free, got {snapRecovered.State}/{snapRecovered.Reason}");

            // Contended standalone HPD returns false + EBUSY (16), never fatal
            sysCont.ForceEdidLockTimeout = true;
            Assert(!ctrlCont.TriggerGuardedHpdPulse(2, out int hpdBusyErrno) && hpdBusyErrno == 16,
                $"Contended HPD pulse must return false with EBUSY(16), got errno={hpdBusyErrno}");

            // RestoreAll still completes even if peer holds lock past RestoreTimeoutMs (never hangs teardown!)
            Assert(ctrlCont.RestoreAll() && !sysCont.LoadedModules.Contains(KoHollower.ModNameEdid) && sysCont.EdidLockTimeoutsRequested.Last() == CrossShardLock.RestoreTimeoutMs,
                "RestoreAll must still unload vab_edid cleanly on lock timeout without exceeding RestoreTimeoutMs");
        }

        // E11 (Issue #2 Regressions #1-#4): Home Screen loopback release, wake/CEC hysteresis,
        // transient dip debounce, rmmod EAGAIN/EBUSY retry, VerifyStock FailReason, and EDID ALLM/VRR/HF-VSDB preservation!
        {
            // 11a. OutputDetector.Parse + IsHdmiMainOutSource enum/numeric detection
            var pHdmi = OutputDetector.Parse("SPK|value = 2\nEARC|  : values=on\nSRC|  ; Item #2 'HDMI DEC0'; Item #12 'None';  : values=2;");
            var pHome = OutputDetector.Parse("SPK|value = 2\nEARC|  : values=on\nSRC|  ; Item #2 'HDMI DEC0'; Item #12 'None';  : values=12;");
            var pMm   = OutputDetector.Parse("SPK|value = 2\nEARC|  : values=on\nSRC|  ; Item #10 'MULTIMEDIA DEC0';  : values=10;");
            var pUnk  = OutputDetector.Parse("SPK|value = 2\nEARC|  : values=on\n");
            Assert(pHdmi.MainOutSource == 2 && pHdmi.MainOutSourceName == "HDMI DEC0" && pHdmi.HasMainOutSourceTelemetry && pHdmi.IsHdmiMainOutSource,
                $"HDMI DEC0 must parse as IsHdmiMainOutSource=true (got {pHdmi.MainOutSource}/{pHdmi.MainOutSourceName})");
            Assert(pHome.MainOutSource == 12 && pHome.MainOutSourceName == "None" && pHome.HasMainOutSourceTelemetry && !pHome.IsHdmiMainOutSource,
                $"Home Screen None must parse as IsHdmiMainOutSource=false (got {pHome.MainOutSource}/{pHome.MainOutSourceName})");
            Assert(pMm.MainOutSource == 10 && pMm.MainOutSourceName == "MULTIMEDIA DEC0" && !pMm.IsHdmiMainOutSource,
                $"MULTIMEDIA DEC0 must parse as IsHdmiMainOutSource=false (got {pMm.MainOutSource}/{pMm.MainOutSourceName})");
            Assert(!pUnk.HasMainOutSourceTelemetry, "Missing SRC must leave HasMainOutSourceTelemetry=false");

            // 11b. Home Screen with sticky source_type=16 (HDMI 4) + MainOutSource=None / MULTIMEDIA DEC0:
            //      MUST NOT engage loopback, MUST NOT pulse HPD on Home Screen, and MUST release loopback when returning Home!
            var sysHome = new MockHdmiSysOps { PmState = 1, SourceType = 16 }; // sticky HDMI 4 on S90C Home Screen!
            var ctrlHome = new HdmiPassthroughController(sysHome);
            ctrlHome.Update(cfgOn, earcHomeOut, idleSinks, "idle", t0);
            var sHomeArmed = ctrlHome.Update(cfgOn, earcHomeOut, idleSinks, "idle", t0.AddSeconds(11));
            Assert(sHomeArmed.State == "armed-idle" && sHomeArmed.Reason == "non-hdmi-audio" && sHomeArmed.EdidHooked &&
                   !sHomeArmed.LoopbackActive && sHomeArmed.ActivePort == null &&
                   !sysHome.Events.Contains("finit:vab_lp") && !sysHome.Events.Contains("finit:vab_hpd"),
                $"Home Screen (sticky src=16, mainOut=None) must install EDID without loopback or HPD pulse, got {sHomeArmed.State}/{sHomeArmed.Reason} ev={string.Join(",", sysHome.Events)}");
            Assert(!ctrlHome.GetNextWaitMs(t0.AddSeconds(11)).HasValue, "Steady Home Screen must have 0 pending wakeup timers");

            // Staying on Home Screen (even if MainOutSource flips to MULTIMEDIA DEC0 preview) never engages loopback or HPD
            var sHomeMm = ctrlHome.Update(cfgOn, earcMmOut, idleSinks, "idle", t0.AddSeconds(15));
            Assert(sHomeMm.State == "armed-idle" && sHomeMm.Reason == "non-hdmi-audio" && !sHomeMm.LoopbackActive &&
                   !sysHome.Events.Contains("finit:vab_lp") && !sysHome.Events.Contains("finit:vab_hpd"),
                "Home Screen MULTIMEDIA DEC0 must never engage loopback or pulse HPD");

            // User wakes Apple TV / powers on PS5 Pro -> S90C switches MainOutSource to HDMI DEC0:
            // Must settle for 1.5 s first (zero churn during CEC auto-switch!), fire 1 HPD pulse on phys port 0,
            // wait 3.0 s post-HPD settle for FRL+HDCP+ALLM, then engage loopback!
            var sWake0 = ctrlHome.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(20));
            var sWake1 = ctrlHome.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(21.4));
            Assert(sWake0.Reason == "hdmi-settling" && sWake1.Reason == "hdmi-settling" && !sWake1.LoopbackActive &&
                   !sysHome.Events.Contains("finit:vab_lp") && !sysHome.Events.Contains("finit:vab_hpd"),
                "HDMI viewing < 1.5s must settle without engaging vab_lp or pulsing HPD");
            var sWakeHpd = ctrlHome.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(21.6));
            Assert(sWakeHpd.State == "armed-idle" && sWakeHpd.Reason == "hdmi-settling" && !sWakeHpd.LoopbackActive &&
                   sysHome.HpdPulsedPhysicalPorts.SequenceEqual(new[] { 0 }) && !sysHome.Events.Contains("finit:vab_lp"),
                $"After 1.5s settle must pulse HPD on phys 0 and hold vab_lp for 3.0s post-HPD settle, got {sWakeHpd.State}/{sWakeHpd.Reason}");
            var sWake2 = ctrlHome.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(24.7));
            Assert(sWake2.State == "loopback-active" && sWake2.LoopbackActive && sWake2.ActivePort == 4 &&
                   sysHome.HpdPulsedPhysicalPorts.SequenceEqual(new[] { 0 }),
                $"After 3.0s post-HPD settle, must engage loopback, got {sWake2.State}/{sWake2.Reason}");

            // Transient 0.8s MainOutSource dip and 5.0s eARC ("hdmi") handshake dip MUST NOT disengage loopback!
            int lpCountBeforeDip = sysHome.Events.Count(ev => ev == "finit:vab_lp");
            ctrlHome.Update(cfgOn, earcHomeOut, idleSinks, "idle", t0.AddSeconds(26));
            ctrlHome.Update(cfgOn, earcHomeOut, idleSinks, "idle", t0.AddSeconds(26.8));
            ctrlHome.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(27.0));
            ctrlHome.Update(cfgOn, earcDipOut, idleSinks, "idle", t0.AddSeconds(28.0));
            ctrlHome.Update(cfgOn, earcDipOut, idleSinks, "idle", t0.AddSeconds(33.0)); // 5.0 s < 8.0 s EarcTransientDipHoldSeconds!
            var sAfterDip = ctrlHome.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(33.2));
            Assert(sAfterDip.LoopbackActive && sysHome.Events.Count(ev => ev == "finit:vab_lp") == lpCountBeforeDip,
                "Transient MainOutSource (<1.5s) and eARC handshake (<8.0s) dips must NOT toggle vab_lp");

            // Sustained return to S90C Home Screen (MainOutSource=None >= 1.5s, sticky SourceType=16!) -> MUST release loopback cleanly!
            var sBack0 = ctrlHome.Update(cfgOn, earcHomeOut, idleSinks, "idle", t0.AddSeconds(35.0));
            Assert(sBack0.LoopbackActive && ctrlHome.GetNextWaitMs(t0.AddSeconds(35.0)) == 1500, "Home Screen release must schedule 1.5s debounce");
            var sBack1 = ctrlHome.Update(cfgOn, earcHomeOut, idleSinks, "idle", t0.AddSeconds(36.6));
            Assert(sBack1.State == "armed-idle" && sBack1.Reason == "non-hdmi-audio" && !sBack1.LoopbackActive && sBack1.ActivePort == null &&
                   sysHome.Events.Count(ev => ev == "finit:vab_lp") == lpCountBeforeDip + 1 && sysHome.GetWrites == sysHome.PutWrites,
                $"Sustained non-HDMI audio must release loopback even with sticky source_type=16, got {sBack1.State}/{sBack1.Reason} lp={sBack1.LoopbackActive}");

            // 11c. DeleteEdidModuleWithRetry recovers cleanly from transient EAGAIN (11) / EBUSY (16)
            var sysRetry = new MockHdmiSysOps { FailRmmodTransientCount = 2, ForceRmmodErrno = 11 };
            sysRetry.LoadedModules.Add(KoHollower.ModNameEdid);
            Assert(HdmiPassthroughController.DeleteEdidModuleWithRetry(sysRetry, out int rmErr) &&
                   !sysRetry.IsModuleLoaded(KoHollower.ModNameEdid) && sysRetry.DeleteCalls == 3 && sysRetry.SleepMsLog.Count == 2,
                $"DeleteEdidModuleWithRetry must recover from 2 transient EAGAINs (calls={sysRetry.DeleteCalls}, sleeps={sysRetry.SleepMsLog.Count}, err={rmErr})");

            // 11d. VerifyStockReport FailReason classification
            Assert(Program.ClassifyVerifyFailReason(true, true, false) == "", "All stock must yield empty FailReason");
            Assert(Program.ClassifyVerifyFailReason(true, false, false) == "muse-rxp-patched", "Active Layer 0A + stock EDID -> muse-rxp-patched");
            Assert(Program.ClassifyVerifyFailReason(true, true, true) == "hdmi-edid-hook-loaded", "Loaded vab_edid -> hdmi-edid-hook-loaded");
            Assert(Program.ClassifyVerifyFailReason(false, false, true) == "firmware-disk-mismatch,hdmi-edid-hook-loaded,muse-rxp-patched", "Multiple failures must be joined");

            // 11e. EDID Block 1 preservation of HDMI Forum VSDB (ALLM=1, VRR 48..144, FRL), HDMI 1.4 VSDB (CEC PA 40 00, CNC Game=1), and AMD FreeSync VSDB
            byte[] hfVsdb = Compat.FromHexString("6DD85DC40178806B423090D13405"); // tag 3, len 13 (14 B total), OUI D8 5D C4, ALLM=1 (0x42 bit1), VRR 48..144
            byte[] amdVsdb = Compat.FromHexString("6D1A0000020B3090000400000000"); // tag 3, len 13 (14 B total), OUI 1A 00 00
            byte[] padAllm = new byte[54]; // 4 + 16(adb) + 15(vsdb14) + 14(hfVsdb) + 14(amdVsdb) + 54 = 117 (10 free pad bytes)
            padAllm[0] = (byte)((2 << 5) | 30); // 31 B
            padAllm[31] = (byte)((2 << 5) | 22); // 23 B
            byte[] dbcAllm = new byte[adb15.Length + vsdb14.Length + hfVsdb.Length + amdVsdb.Length + padAllm.Length];
            int offAllm = 0;
            Array.Copy(adb15, 0, dbcAllm, offAllm, adb15.Length); offAllm += adb15.Length;
            Array.Copy(vsdb14, 0, dbcAllm, offAllm, vsdb14.Length); offAllm += vsdb14.Length;
            Array.Copy(hfVsdb, 0, dbcAllm, offAllm, hfVsdb.Length); offAllm += hfVsdb.Length;
            Array.Copy(amdVsdb, 0, dbcAllm, offAllm, amdVsdb.Length); offAllm += amdVsdb.Length;
            Array.Copy(padAllm, 0, dbcAllm, offAllm, padAllm.Length);
            byte[] edidAllm = BuildSyntheticEdid(0x7340, dbcAllm, Array.Empty<byte>());
            var rAllm = CtaEdidRewriter.RewriteBlock1InPlace(edidAllm);
            byte[] b1Out = edidAllm.Skip(128).Take(128).ToArray();
            bool HasSubseq(byte[] hay, byte[] needle)
            {
                for (int i = 0; i <= hay.Length - needle.Length; i++)
                    if (hay.AsSpan(i, needle.Length).SequenceEqual(needle)) return true;
                return false;
            }
            Assert(rAllm.Modified && rAllm.Valid && rAllm.PathUsed == "lossless-2.1" &&
                   HasSubseq(b1Out, hfVsdb) && HasSubseq(b1Out, vsdb14) && HasSubseq(b1Out, amdVsdb),
                "EDID Block 1 rewrite MUST preserve HDMI Forum VSDB (ALLM/VRR), HDMI 1.4 VSDB (CEC PA/CNC Game), and AMD FreeSync VSDB bit-for-bit!");
        }

        // E12 (v1.5.7-beta / Issue #2 Follow-up Regressions):
        //   12a. KoHollower ramOnly=true zero-MMIO ARMv7 verification (+ guard on enable=true)
        //   12b. S90C Home Screen & TV app release even when BOTH SourceType=16 AND MainOutSource=8/HDMI stay sticky
        //   12c. Standby pm=4 zero-MMIO RAM-only loopback release + single wake HMON cleanup without HPD re-pulse
        //   12d. Apple TV 4K Connection Test / PS5 handshake protection (8.0s eARC dip hold, 850ms HPD, 3.0s post-HPD settle, 0ms TV Speakers release)
        //   12e. Program.ResolveReportedActivePath("hdmi-earc-loopback") & OutputDetector.ParseVconfString
        {
            // 12a. KoHollower BuildLoopbackModule(ramOnly: true)
            bool ramOnlyEnableThrew = false;
            try { KoHollower.BuildLoopbackModule(mockSys.Plan, enable: true, ramOnly: true); }
            catch (ArgumentException) { ramOnlyEnableThrew = true; }
            Assert(ramOnlyEnableThrew, "BuildLoopbackModule(enable: true, ramOnly: true) must throw ArgumentException");

            byte[] lpRamOffKo = KoHollower.BuildLoopbackModule(mockSys.Plan, enable: false, ramOnly: true);
            var parsedRam = KoElfParser.ParseBytes(lpRamOffKo, out string ramErr);
            Assert(parsedRam != null && string.IsNullOrEmpty(ramErr), $"vab_lp ramOnly parse failed: {ramErr}");
            var ramText = parsedRam!.GetSectionSpan(parsedRam.FindSection(".text"));
            var ramRels = parsedRam.GetRelocationsForSection(parsedRam.FindSection(".text")!.Index);
            Assert(ramRels.Count(r => r.SymName == "down_interruptible") == 1 && ramRels.Count(r => r.SymName == "up") == 1,
                "vab_lp ramOnly must acquire & release state_machine_thread_sem once");
            bool ramHasBlxR7 = false, ramHasBlxR8 = false, ramClearsFlag = false;
            for (int wi = 0; wi + 4 <= ramText.Length; wi += 4)
            {
                uint w = BinaryPrimitives.ReadUInt32LittleEndian(ramText.Slice(wi, 4));
                if (w == 0xE12FFF37u) ramHasBlxR7 = true;
                if (w == 0xE12FFF38u) ramHasBlxR8 = true;
                if (wi + 8 <= ramText.Length && w == 0xE3A01000u &&
                    BinaryPrimitives.ReadUInt32LittleEndian(ramText.Slice(wi + 4, 4)) == 0xE5C01000u)
                    ramClearsFlag = true;
            }
            Assert(!ramHasBlxR7 && !ramHasBlxR8 && ramClearsFlag,
                $"vab_lp ramOnly MUST emit ZERO MMIO calls (blx r7={ramHasBlxR7}, blx r8={ramHasBlxR8}) and clear is_enable_earc_loopback=0 (clear={ramClearsFlag})");

            // 12b. S90C sticky SourceType=16 + sticky MainOutSource=8 ("HDMI") on Home Screen & TV apps
            var earcStickyHdmi = new AudioOutputState(true, 2, true, false, false, false, false, true, "MAT", "on", 8, MainOutSourceName: "HDMI");
            var sysFg = new MockHdmiSysOps { PmState = 1, SourceType = 16, FullscreenApp = "org.tizen.tv-viewer", PartialApp = "" };
            var ctrlFg = new HdmiPassthroughController(sysFg);
            ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0);
            ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(11));     // EDID + inline HPD (850 ms)
            var sFgActive = ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(14.2)); // > 3.0s post-HPD settle
            Assert(sFgActive.State == "loopback-active" && sFgActive.LoopbackActive && sFgActive.ActivePort == 4,
                $"Expected loopback-active on HDMI 4 with tv-viewer, got {sFgActive.State}/{sFgActive.Reason}");

            // Non-Home partial overlays (e.g. Game Bar / Quick Settings) MUST NOT drop loopback!
            sysFg.PartialApp = "com.samsung.tv.gamebar";
            var sPartial = ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(18));
            Assert(sPartial.State == "loopback-active" && sPartial.LoopbackActive, "Non-Home partial overlay must NOT drop loopback");

            // Samsung Home via current_fullscreen_appid = com.samsung.tv.csfs (SourceType=16 & MainOutSource=8 STILL sticky!)
            sysFg.FullscreenApp = "com.samsung.tv.csfs";
            sysFg.PartialApp = "";
            ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(20)); // start 1.5s debounce
            var sHomeCsfs = ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(21.6));
            Assert(sHomeCsfs.State == "armed-idle" && sHomeCsfs.Reason == "home-screen" && !sHomeCsfs.LoopbackActive && sHomeCsfs.ActivePort == null,
                $"Home Screen (csfs) with sticky src=16 & mainOut=8 MUST release loopback, got {sHomeCsfs.State}/{sHomeCsfs.Reason} lp={sHomeCsfs.LoopbackActive}");

            // Return to HDMI 4 (already HPD-refreshed -> 1.5s settle only, no extra HPD!)
            int hpdBeforeRet = sysFg.HpdPulsedPorts.Count;
            sysFg.FullscreenApp = "org.tizen.tv-viewer";
            ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(23));
            var sRetHdmi = ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(24.6));
            Assert(sRetHdmi.State == "loopback-active" && sRetHdmi.LoopbackActive && sysFg.HpdPulsedPorts.Count == hpdBeforeRet,
                "Returning from Home Screen to HDMI 4 must re-engage loopback in 1.5s without re-pulsing HPD");

            // Samsung Home via current_partial_appid = com.samsung.tv.csfs even if current_fullscreen_appid stays org.tizen.tv-viewer!
            sysFg.PartialApp = "com.samsung.tv.csfs";
            ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(26));
            var sHomePartial = ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(27.6));
            Assert(sHomePartial.State == "armed-idle" && sHomePartial.Reason == "home-screen" && !sHomePartial.LoopbackActive,
                $"current_partial_appid=com.samsung.tv.csfs with lingering tv-viewer MUST release loopback, got {sHomePartial.State}/{sHomePartial.Reason}");

            // Internal TV app in foreground (NuvioTV) with sticky src=16 & mainOut=8 -> armed-idle(tv-app-foreground)
            sysFg.PartialApp = "";
            sysFg.FullscreenApp = "NuvioTV001.NuvioTV";
            var sTvAppFg = ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(28));
            Assert(sTvAppFg.State == "armed-idle" && sTvAppFg.Reason == "tv-app-foreground" && !sTvAppFg.LoopbackActive,
                $"Foreground TV app must stay armed-idle(tv-app-foreground), got {sTvAppFg.State}/{sTvAppFg.Reason}");

            // Older firmware fallback (null vconf strings) fails open cleanly
            sysFg.FullscreenApp = null;
            sysFg.PartialApp = null;
            ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(30));
            var sFailOpen = ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(31.6));
            Assert(sFailOpen.State == "loopback-active" && sFailOpen.LoopbackActive,
                "Null fullscreen/eden vconf keys must fail open so older firmware keeps working");

            // 12c. Standby pm=4 zero-MMIO RAM-only release + single wake HMON cleanup + zero HPD re-pulse on wake
            int getPreSb = sysFg.GetWrites, putPreSb = sysFg.PutWrites, hpdPreSb = sysFg.HpdPulsedPorts.Count;
            sysFg.PmState = 4;
            var sSb1 = ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(33));
            int ramAfterSb1 = sysFg.RamOnlyLpCalls;
            var sSb2 = ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(35));
            Assert(sSb1.State == "standby-wait" && sSb1.Reason == "standby(pm=4)" && !sSb1.LoopbackActive && sSb1.EdidHooked &&
                   ramAfterSb1 == 1 && sysFg.RamOnlyLpCalls == 1 && !sysFg.PersistedLoopback &&
                   sysFg.GetWrites == getPreSb && sysFg.PutWrites == putPreSb,
                $"Standby pm=4 must execute 1 zero-MMIO RAM clear and persist loopback=false (ram={sysFg.RamOnlyLpCalls}, lp={sSb1.LoopbackActive})");
            sysFg.PmState = 1;
            sysFg.FullscreenApp = "org.tizen.tv-viewer";
            ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(40)); // wake-settle start -> 1 HMON cleanup
            ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(51)); // wake-settle done -> starts 1.5s settle
            var sWakeDone = ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(52.6));
            Assert(sWakeDone.State == "loopback-active" && sWakeDone.LoopbackActive && sysFg.HpdPulsedPorts.Count == hpdPreSb,
                "Instant-On wake must re-engage loopback cleanly without re-pulsing HPD");

            // 12d. Handshake protection: 6.0s eARC dip holds loopback; 8.5s sustained eARC loss releases; TV Speakers releases at 0 ms!
            int lpBeforeAtv = sysFg.Events.Count(ev => ev == "finit:vab_lp");
            ctrlFg.Update(cfgOn, earcDipOut, idleSinks, "idle", t0.AddSeconds(60));
            Assert(ctrlFg.GetNextWaitMs(t0.AddSeconds(60)) == 8000, "Transient eARC dip must schedule 8000 ms deadline");
            var sDip6 = ctrlFg.Update(cfgOn, earcDipOut, idleSinks, "idle", t0.AddSeconds(66));
            Assert(sDip6.LoopbackActive && sysFg.Events.Count(ev => ev == "finit:vab_lp") == lpBeforeAtv,
                "6.0s Apple TV Connection Test / PS5 mode-switch dip must NOT toggle vab_lp");
            var sDip85 = ctrlFg.Update(cfgOn, earcDipOut, idleSinks, "idle", t0.AddSeconds(68.5));
            Assert(!sDip85.LoopbackActive && sysFg.Events.Count(ev => ev == "finit:vab_lp") == lpBeforeAtv + 1,
                "Sustained >=8.0s eARC loss must cleanly release loopback");
            // Re-engage, then switch to TV Speakers -> immediate 0 ms release!
            ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(70));
            ctrlFg.Update(cfgOn, earcStickyHdmi, idleSinks, "idle", t0.AddSeconds(71.6));
            Assert(ctrlFg.Snapshot.LoopbackActive, "Must re-engage on eARC recovery");
            var sTvSpkDrop = ctrlFg.Update(cfgOn, tvOut, idleSinks, "idle", t0.AddSeconds(72));
            Assert(!sTvSpkDrop.LoopbackActive, "Switching to TV Speakers must release loopback immediately (0 ms)");

            // 12e. Program.ResolveReportedActivePath & OutputDetector.ParseVconfString
            var lpSnapOn = new HdmiPassthroughSnapshot(true, "loopback-active", "hdmi4", true, true, 4, 1, "vm", "");
            var lpSnapOff = new HdmiPassthroughSnapshot(true, "armed-idle", "home-screen", false, true, null, 1, "vm", "");
            Assert(Program.ResolveReportedActivePath("idle", lpSnapOn) == "hdmi-earc-loopback",
                "Active HDMI loopback while TV audio is idle must report activePath=hdmi-earc-loopback");
            Assert(Program.ResolveReportedActivePath("idle", lpSnapOff) == "idle",
                "Armed-idle HDMI passthrough must still report activePath=idle");
            Assert(Program.ResolveReportedActivePath("sw-mmpcmsink", lpSnapOn) == "sw-mmpcmsink",
                "Active TV app path must never be masked by hdmi-earc-loopback");
            Assert(OutputDetector.ParseVconfString("memory/appfw/current_fullscreen_appid, value = org.tizen.tv-viewer (string)") == "org.tizen.tv-viewer" &&
                   OutputDetector.ParseVconfString("memory/eden/show_status, value = full") == "full" &&
                   OutputDetector.ParseVconfString("") == null,
                "OutputDetector.ParseVconfString must parse vconftool string outputs cleanly");
        }

        // F. Multi-SoC HdmiKernelDiscovery verification (PontusM, RheaL, RheaM + fail-closed mismatches)
        RunMultiSocDiscoveryTests(Assert);
    }

    private static KoElfImage BuildSyntheticKo(
        string modName,
        string vermagic,
        uint[] textWords,
        List<(string Name, uint Off, uint Size, bool Global, ushort Shndx)> syms,
        List<(uint Off, byte RelType, string SymName)> textRels,
        bool includeThisModule = false,
        string[]? exportedSyms = null)
    {
        // Build a minimal valid ARMv7 ET_REL .ko using the exact ELF structure KoElfParser expects
        byte[] textBytes = new byte[textWords.Length * 4];
        for (int i = 0; i < textWords.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(textBytes.AsSpan(i * 4, 4), textWords[i]);

        byte[] modInfo = Encoding.ASCII.GetBytes($"license=GPL\0name={modName}\0vermagic={vermagic}\0");
        byte[] thisMod = includeThisModule ? new byte[0x200] : Array.Empty<byte>();
        if (includeThisModule)
        {
            byte[] nm = Encoding.ASCII.GetBytes(modName);
            Array.Copy(nm, 0, thisMod, 0x0c, nm.Length);
        }

        const int SH_TEXT = 1, SH_THISMOD = 4, SH_SHSTRTAB = 6, SH_SYMTAB = 7, SH_STRTAB = 8, SH_COUNT = 9;
        var strTab = new List<byte> { 0 };
        uint AddStr(string s)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            uint o = (uint)strTab.Count;
            strTab.AddRange(Encoding.ASCII.GetBytes(s));
            strTab.Add(0);
            return o;
        }

        var entries = new List<(uint NameOff, uint Val, uint Size, byte Info, byte Other, ushort Shndx)>();
        var idxByName = new Dictionary<string, int>(StringComparer.Ordinal);
        entries.Add((0, 0, 0, 0, 0, 0));

        // Locals first
        foreach (var s in syms.Where(x => !x.Global))
        {
            idxByName[s.Name] = entries.Count;
            entries.Add((AddStr(s.Name), s.Off, s.Size, 0x02, 0, s.Shndx));
        }
        uint firstGlobal = (uint)entries.Count;
        // Globals
        foreach (var s in syms.Where(x => x.Global))
        {
            idxByName[s.Name] = entries.Count;
            entries.Add((AddStr(s.Name), s.Off, s.Size, 0x12, 0, s.Shndx));
        }
        if (exportedSyms != null)
        {
            foreach (var ex in exportedSyms)
            {
                string ks = "__ksymtab_" + ex;
                if (!idxByName.ContainsKey(ks))
                {
                    idxByName[ks] = entries.Count;
                    entries.Add((AddStr(ks), 0, 8, 0x11, 0, SH_TEXT));
                }
            }
        }
        if (includeThisModule)
        {
            foreach (string need in new[] { "init_module", "cleanup_module" })
            {
                if (!idxByName.ContainsKey(need))
                {
                    idxByName[need] = entries.Count;
                    entries.Add((AddStr(need), 0, 4, 0x12, 0, SH_TEXT));
                }
            }
        }
        foreach (var r in textRels)
        {
            if (!idxByName.ContainsKey(r.SymName))
            {
                idxByName[r.SymName] = entries.Count;
                entries.Add((AddStr(r.SymName), 0, 0, 0x10, 0, 0));
            }
        }

        byte[] relText = new byte[textRels.Count * 8];
        for (int i = 0; i < textRels.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(relText.AsSpan(i * 8, 4), textRels[i].Off);
            BinaryPrimitives.WriteUInt32LittleEndian(relText.AsSpan(i * 8 + 4, 4), ((uint)idxByName[textRels[i].SymName] << 8) | textRels[i].RelType);
        }

        byte[] relThisMod = includeThisModule ? new byte[16] : Array.Empty<byte>();
        if (includeThisModule)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(relThisMod.AsSpan(0, 4), 0xd8u);
            BinaryPrimitives.WriteUInt32LittleEndian(relThisMod.AsSpan(4, 4), ((uint)idxByName["init_module"] << 8) | KoElfImage.R_ARM_ABS32);
            BinaryPrimitives.WriteUInt32LittleEndian(relThisMod.AsSpan(8, 4), 0x1d8u);
            BinaryPrimitives.WriteUInt32LittleEndian(relThisMod.AsSpan(12, 4), ((uint)idxByName["cleanup_module"] << 8) | KoElfImage.R_ARM_ABS32);
        }

        byte[] symBytes = new byte[entries.Count * 16];
        for (int i = 0; i < entries.Count; i++)
        {
            var s = entries[i];
            int o = i * 16;
            BinaryPrimitives.WriteUInt32LittleEndian(symBytes.AsSpan(o, 4), s.NameOff);
            BinaryPrimitives.WriteUInt32LittleEndian(symBytes.AsSpan(o + 4, 4), s.Val);
            BinaryPrimitives.WriteUInt32LittleEndian(symBytes.AsSpan(o + 8, 4), s.Size);
            symBytes[o + 12] = s.Info;
            symBytes[o + 13] = s.Other;
            BinaryPrimitives.WriteUInt16LittleEndian(symBytes.AsSpan(o + 14, 2), s.Shndx);
        }

        string[] secNames = { "", ".text", ".rel.text", ".modinfo", ".gnu.linkonce.this_module", ".rel.gnu.linkonce.this_module", ".shstrtab", ".symtab", ".strtab" };
        var shStr = new List<byte> { 0 };
        uint[] nameOffs = new uint[SH_COUNT];
        for (int i = 1; i < SH_COUNT; i++)
        {
            nameOffs[i] = (uint)shStr.Count;
            shStr.AddRange(Encoding.ASCII.GetBytes(secNames[i]));
            shStr.Add(0);
        }

        byte[][] payloads = { Array.Empty<byte>(), textBytes, relText, modInfo, thisMod, relThisMod, shStr.ToArray(), symBytes, strTab.ToArray() };
        uint[] types = { KoElfImage.SHT_NULL, KoElfImage.SHT_PROGBITS, KoElfImage.SHT_REL, KoElfImage.SHT_PROGBITS, KoElfImage.SHT_PROGBITS, KoElfImage.SHT_REL, KoElfImage.SHT_STRTAB, KoElfImage.SHT_SYMTAB, KoElfImage.SHT_STRTAB };
        uint[] links = { 0, 0, SH_SYMTAB, 0, 0, SH_SYMTAB, 0, SH_STRTAB, 0 };
        uint[] infos = { 0, 0, SH_TEXT, 0, 0, SH_THISMOD, 0, firstGlobal, 0 };
        uint[] ents = { 0, 0, 8, 0, 0, 8, 0, 16, 0 };

        var buf = new List<byte>(2048);
        for (int i = 0; i < 52; i++) buf.Add(0);
        uint[] secOffs = new uint[SH_COUNT];
        for (int i = 1; i < SH_COUNT; i++)
        {
            while ((buf.Count % 4) != 0) buf.Add(0);
            secOffs[i] = (uint)buf.Count;
            buf.AddRange(payloads[i]);
        }
        while ((buf.Count % 4) != 0) buf.Add(0);
        uint shOff = (uint)buf.Count;
        byte[] shdr = new byte[40];
        for (int i = 0; i < SH_COUNT; i++)
        {
            Array.Clear(shdr, 0, 40);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(0, 4), nameOffs[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(4, 4), types[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(16, 4), secOffs[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(20, 4), (uint)payloads[i].Length);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(24, 4), links[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(28, 4), infos[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(32, 4), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(36, 4), ents[i]);
            buf.AddRange(shdr);
        }
        byte[] raw = buf.ToArray();
        raw[0] = 0x7F; raw[1] = (byte)'E'; raw[2] = (byte)'L'; raw[3] = (byte)'F';
        raw[4] = 1; raw[5] = 1; raw[6] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(16, 2), KoElfImage.ET_REL);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(18, 2), KoElfImage.EM_ARM);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(20, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(32, 4), shOff);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(40, 2), 52);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(46, 2), 40);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(48, 2), SH_COUNT);
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(50, 2), SH_SHSTRTAB);
        var img = KoElfParser.ParseBytes(raw, out string err);
        if (img == null || !string.IsNullOrEmpty(err))
            throw new Exception($"Synthetic KO parse failed for {modName}: {err}");
        return img;
    }

    private static HdmiDiscoveryPlan DiscoverFromImages(KoElfImage cmac, KoElfImage sdp, KoElfImage api) =>
        HdmiKernelDiscovery.DiscoverFromBytes(cmac.RawBytes, sdp.RawBytes, api.RawBytes);

    private static void RunMultiSocDiscoveryTests(Action<bool, string> Assert)
    {
        const string vm = "5.4.77, release SMP preempt mod_unload ARMv7 ";
        var cmac = BuildSyntheticKo("cmac", vm, new uint[] { 0xE12FFF1Eu },
            new() { ("init_module", 0, 4, true, 1), ("cleanup_module", 0, 4, true, 1) },
            new(), includeThisModule: true);

        // Minimal synthetic tztv_hdmi_switch_api.ko with WriteEDID calling Util_GetInputPort + tztv_hdmi_soc_switch_set_edid
        var apiWords = new uint[]
        {
            0xE12FFF1Eu, // 0x00: tztv_hdmi_switch_get_audio_cap
            // 0x04..0x48: WriteEDID (size 0x44)
            0xE92D41F0u, // 0x04: push {r4..r8, lr}
            0xEBFFFFFEu, // 0x08: bl Util_GetInputPort
            0xE1A08000u, // 0x0c: mov r8, r0
            0xE1A07001u, // 0x10: mov r7, r1
            0xE1A04002u, // 0x14: mov r4, r2
            0xE1A02004u, // 0x18: mov r2, r4  <- hook site!
            0xE1A01007u, // 0x1c: mov r1, r7
            0xE1A00008u, // 0x20: mov r0, r8
            0xEBFFFFFEu, // 0x24: bl tztv_hdmi_soc_switch_set_edid
            0xE8BD81F0u, // 0x28: pop {r4..r8, pc}
            0,0,0,0,0,0,0,
            // 0x48..0x50: Util_GetInputPort (size 0x08)
            0xE1A0C00Du, // 0x48: mov ip, sp
            0xE12FFF1Eu  // 0x4c: bx lr
        };
        var api = BuildSyntheticKo("tztv_hdmi_switch_api", vm, apiWords,
            new() { ("tztv_hdmi_switch_get_audio_cap", 0, 4, true, 1), ("WriteEDID", 4, 0x44, false, 1), ("Util_GetInputPort", 0x48, 8, false, 1) },
            new() { (0x08u, KoElfImage.R_ARM_CALL, "Util_GetInputPort"), (0x24u, KoElfImage.R_ARM_CALL, "tztv_hdmi_soc_switch_set_edid") },
            exportedSyms: new[] { "tztv_hdmi_switch_get_audio_cap" });

        // 1. RheaL synthetic sdp_hdmi.ko: 0 hops (gsthrx_handle_p = struct sdp_hdmi*), non-zero .LANCHOR0+0x4,
        //    interleaved rpm_dev tryuse, branched `cmp r4, #0; bne .Learc` (ARC store BEFORE eARC store!),
        //    earc_state < 0x1000 direct load ([r0, #0x428]), conditional ldreq for earc_port at 0x420,
        //    g_dbg_is_halt_earc_state_machine at 0x510 + g_dbg_is_earc_with_alsa_sw_dependency at 0x511,
        //    sem via hdmi_param->p_hrx (+0x18) + 0x200 with `down`, NO is_ocl!
        var rhealWords = new List<uint>();
        var rhealRels = new List<(uint, byte, string)>();
        var rhealSyms = new List<(string, uint, uint, bool, ushort)>();
        uint AddFn(List<uint> w, List<(string, uint, uint, bool, ushort)> syms, string name, bool global, uint[] body)
        {
            uint start = (uint)(w.Count * 4);
            w.AddRange(body);
            syms.Add((name, start, (uint)(body.Length * 4), global, 1));
            return start;
        }

        uint rLp = AddFn(rhealWords, rhealSyms, "tztv_hdmi_stc_earc_arc_loopback_ctrl", true, new uint[]
        {
            0xE92D4070u, // +0x00: push {r4, r5, r6, lr}
            0xE1A04000u, // +0x04: mov r4, r0 (is_earc)
            0xE1A05001u, // +0x08: mov r5, r1 (is_loopback_enable)
            0xE3006000u, // +0x0c: movw r6, #0 (.LANCHOR0)
            0xE3406000u, // +0x10: movt r6, #0 (.LANCHOR0)
            0xE596001Cu, // +0x14: ldr r0, [r6, #0x1c] (rpm_dev)
            0xEBFFFFFEu, // +0x18: bl sdp_runtime_pm_tryuse
            0xE3500000u, // +0x1c: cmp r0, #0
            0x18BD8070u, // +0x20: popne {r4, r5, r6, pc}
            0xE5963004u, // +0x24: ldr r3, [r6, #4] (gsthrx_handle_p -> 0 hops!)
            0xE3540000u, // +0x28: cmp r4, #0
            0x1A000001u, // +0x2c: bne +0x38 (.Learc — ARC-else branch comes FIRST!)
            0xE5C3551Du, // +0x30: strb r5, [r3, #0x51d] (g_dbg_is_enable_arc_loopback — MUST be skipped!)
            0xEA000000u, // +0x34: b +0x3c (.Ldone)
            0xE5C35520u, // +0x38: strb r5, [r3, #0x520] (g_dbg_is_enable_earc_loopback — MUST be selected!)
            0xE8BD8070u  // +0x3c: pop {r4, r5, r6, pc}
        });
        rhealRels.Add((rLp + 0x0c, KoElfImage.R_ARM_MOVW_ABS_NC, ".LANCHOR0"));
        rhealRels.Add((rLp + 0x10, KoElfImage.R_ARM_MOVT_ABS, ".LANCHOR0"));
        rhealRels.Add((rLp + 0x18, KoElfImage.R_ARM_CALL, "sdp_runtime_pm_tryuse"));

        AddFn(rhealWords, rhealSyms, "hrx_set_enable_arc_or_earc_hmon", true, new uint[] { 0xE1A0C00Du, 0xE12FFF1Eu });

        AddFn(rhealWords, rhealSyms, "sdp_hdmi_earctx_set_state", true, new uint[]
        {
            0xE1A0C00Du, // +0x00: mov ip, sp
            0xE92D4030u, // +0x04: push {r4, r5, lr}
            0xE1A04000u, // +0x08: mov r4, r0
            0xE5903428u, // +0x0c: ldr r3, [r0, #0x428] (earc_state, direct < 0x1000!)
            0xE1530001u, // +0x10: cmp r3, r1
            0x08BD8030u, // +0x14: popeq {r4, r5, pc}
            0x05943420u, // +0x18: ldreq r3, [r4, #0x420] (conditional RheaL else-arm earc_port_on_board = 0x428 - 8!)
            0xE8BD8030u, // +0x1c: pop {r4, r5, pc}
            0, 0
        });

        AddFn(rhealWords, rhealSyms, "sdp_hdmi_earctx_state_machine", true, new uint[]
        {
            0xE1A0C00Du, // +0x00: mov ip, sp
            0xE92D4010u, // +0x04: push {r4, lr}
            0xE1A04000u, // +0x08: mov r4, r0
            0xE5D43510u, // +0x0c: ldrb r3, [r4, #0x510] (g_dbg_is_halt_earc_state_machine)
            0xE3530000u, // +0x10: cmp r3, #0
            0x18BD8010u, // +0x14: popne {r4, pc}
            0xE5D43511u, // +0x18: ldrb r3, [r4, #0x511] (g_dbg_is_earc_with_alsa_sw_dependency = halt + 1!)
            0xE8BD8010u  // +0x1c: pop {r4, pc}
        });

        uint rSwi = AddFn(rhealWords, rhealSyms, "sdp_swi_toggle_port_hpd_w_time", true, new uint[]
        {
            0xE92D4010u, // +0x00: push {r4, lr}
            0xE1A04000u, // +0x04: mov r4, r0 (hdmi_param)
            0xE5943018u, // +0x08: ldr r3, [r4, #0x18] (hdmi_param->p_hrx)
            0xE2830F80u, // +0x0c: add r0, r3, #0x200 (state_machine_thread_sem; 0x80 ROR 30 = 0x200)
            0xEBFFFFFEu, // +0x10: bl down
            0xE8BD8010u, // +0x14: pop {r4, pc}
            0, 0, 0, 0
        });
        rhealRels.Add((rSwi + 0x10, KoElfImage.R_ARM_CALL, "down"));

        var rhealSdp = BuildSyntheticKo("sdp_hdmi", vm, rhealWords.ToArray(), rhealSyms, rhealRels,
            exportedSyms: new[] { "tztv_hdmi_stc_earc_arc_loopback_ctrl", "tztv_hdmi_soc_switch_request_hpd_toggle_w_time" });

        var rhealPlan = DiscoverFromImages(cmac, rhealSdp, api);
        Assert(rhealPlan.Ok, $"RheaL discovery failed: {rhealPlan.FailClosedReason}");
        Assert(rhealPlan.HasUtilGetInputPort && rhealPlan.UtilGetInputPortOff == 0x48 && rhealPlan.ExpectedUtilGetInputPortInsn == 0xE1A0C00Du,
            $"Util_GetInputPort discovery mismatch: has={rhealPlan.HasUtilGetInputPort} off=0x{rhealPlan.UtilGetInputPortOff:x} insn=0x{rhealPlan.ExpectedUtilGetInputPortInsn:x8}");
        Assert(rhealPlan.SocTopology == "rheal-direct" && rhealPlan.LoopbackHops.Length == 0 && rhealPlan.CtxHopCount == 0 &&
               rhealPlan.AnchorFieldOffset == 4 && rhealPlan.EarcLoopbackFlagTotalOff == 0x520 &&
               rhealPlan.HrxEarcStateTotalOff == 0x428 && rhealPlan.HasEarcPortGuard && rhealPlan.HrxEarcPortTotalOff == 0x420 &&
               rhealPlan.HrxHaltSmTotalOff == 0x510 && rhealPlan.HasRhealAlsaSwDepFlag && rhealPlan.RhealAlsaSwDepTotalOff == 0x511 &&
               !rhealPlan.HasIsOclGuard && rhealPlan.HasStateMachineSem && rhealPlan.SemPtrHopOff == 0x18 && rhealPlan.SemTotalOff == 0x200,
            $"RheaL offsets mismatch: topo={rhealPlan.SocTopology} hops={rhealPlan.LoopbackHops.Length} af={rhealPlan.AnchorFieldOffset} lp=0x{rhealPlan.EarcLoopbackFlagTotalOff:x} st=0x{rhealPlan.HrxEarcStateTotalOff:x} dep={rhealPlan.HasRhealAlsaSwDepFlag}/0x{rhealPlan.RhealAlsaSwDepTotalOff:x}");
        // Verify KoHollower generates valid RheaL modules AND writes inverted alsa_sw_dep (0 on ON, 1 on OFF)
        byte[] rhealLpOn = KoHollower.BuildLoopbackModule(rhealPlan, true);
        byte[] rhealLpOff = KoHollower.BuildLoopbackModule(rhealPlan, false);
        var pRhealOn = KoElfParser.ParseBytes(rhealLpOn, out _);
        var pRhealOff = KoElfParser.ParseBytes(rhealLpOff, out _);
        Assert(pRhealOn != null && pRhealOff != null && KoElfParser.ParseBytes(KoHollower.BuildHpdModule(rhealPlan, 0, 1500), out _) != null,
            "KoHollower must emit valid vab_lp & vab_hpd for RheaL");
        var rhealOnSpan = pRhealOn!.GetSectionSpan(pRhealOn.FindSection(".text"));
        var rhealOffSpan = pRhealOff!.GetSectionSpan(pRhealOff.FindSection(".text"));
        bool rhealOnClearsDep = false, rhealOffSetsDep = false;
        for (int wi = 0; wi + 8 <= rhealOnSpan.Length; wi += 4)
            if (BinaryPrimitives.ReadUInt32LittleEndian(rhealOnSpan.Slice(wi, 4)) == 0xE3A01000u &&
                BinaryPrimitives.ReadUInt32LittleEndian(rhealOnSpan.Slice(wi + 4, 4)) == 0xE5C01000u) rhealOnClearsDep = true;
        for (int wi = 0; wi + 8 <= rhealOffSpan.Length; wi += 4)
            if (BinaryPrimitives.ReadUInt32LittleEndian(rhealOffSpan.Slice(wi, 4)) == 0xE3A01001u &&
                BinaryPrimitives.ReadUInt32LittleEndian(rhealOffSpan.Slice(wi + 4, 4)) == 0xE5C01000u) rhealOffSetsDep = true;
        Assert(rhealOnClearsDep && rhealOffSetsDep, "RheaL vab_lp must clear alsa_sw_dep=0 on ON and restore alsa_sw_dep=1 on OFF");
        byte[] rhealLpRamOff = KoHollower.BuildLoopbackModule(rhealPlan, enable: false, ramOnly: true);
        var pRhealRam = KoElfParser.ParseBytes(rhealLpRamOff, out _);
        Assert(pRhealRam != null, "KoHollower must emit valid ramOnly vab_lp for RheaL");
        var rhealRamSpan = pRhealRam!.GetSectionSpan(pRhealRam.FindSection(".text"));
        bool rhealRamHasMmio = false, rhealRamSetsDep = false;
        for (int wi = 0; wi + 4 <= rhealRamSpan.Length; wi += 4)
        {
            uint w = BinaryPrimitives.ReadUInt32LittleEndian(rhealRamSpan.Slice(wi, 4));
            if (w == 0xE12FFF37u || w == 0xE12FFF38u) rhealRamHasMmio = true;
            if (wi + 8 <= rhealRamSpan.Length && w == 0xE3A01001u &&
                BinaryPrimitives.ReadUInt32LittleEndian(rhealRamSpan.Slice(wi + 4, 4)) == 0xE5C01000u) rhealRamSetsDep = true;
        }
        Assert(!rhealRamHasMmio && rhealRamSetsDep, "RheaL ramOnly vab_lp must emit 0 MMIO calls and restore alsa_sw_dep=1");

        // 1b. Negative fail-closed: RheaL without g_dbg_is_earc_with_alsa_sw_dependency (or loopback flag) read in SM -> sdp-rheal-alsa-dep-mismatch
        var rhealNoDepWords = new List<uint>(rhealWords);
        int smWordIdx = (int)(rhealSyms.First(s => s.Item1 == "sdp_hdmi_earctx_state_machine").Item2 / 4);
        rhealNoDepWords[smWordIdx + 6] = 0xE1A00000u; // nop out ldrb [r4, #0x511]
        var rhealNoDepPlan = DiscoverFromImages(cmac,
            BuildSyntheticKo("sdp_hdmi", vm, rhealNoDepWords.ToArray(), rhealSyms, rhealRels, exportedSyms: new[] { "tztv_hdmi_stc_earc_arc_loopback_ctrl" }), api);
        Assert(!rhealNoDepPlan.Ok && rhealNoDepPlan.FailClosedReason == "sdp-rheal-alsa-dep-mismatch",
            $"RheaL missing alsa_sw_dep in SM must fail closed with sdp-rheal-alsa-dep-mismatch, got {rhealNoDepPlan.FailClosedReason}");

        // 1c. Negative fail-closed: movw overwriting r0 before ldr [r0, #0x428] MUST invalidate r0 (no stale ctx tracking!)
        var rhealMovwClobber = new List<uint>(rhealWords);
        int rSetIdx = (int)(rhealSyms.First(s => s.Item1 == "sdp_hdmi_earctx_set_state").Item2 / 4);
        rhealMovwClobber[rSetIdx + 2] = 0xE3010234u; // movw r0, #0x1234 clobbers ctx in r0!
        var rhealClobberPlan = DiscoverFromImages(cmac,
            BuildSyntheticKo("sdp_hdmi", vm, rhealMovwClobber.ToArray(), rhealSyms, rhealRels, exportedSyms: new[] { "tztv_hdmi_stc_earc_arc_loopback_ctrl" }), api);
        Assert(!rhealClobberPlan.Ok && rhealClobberPlan.FailClosedReason == "sdp-earc-state-offset-mismatch",
            $"movw clobbering r0 must invalidate ctx tracker, got ok={rhealClobberPlan.Ok} reason={rhealClobberPlan.FailClosedReason}");

        // 2. RheaM synthetic sdp_hdmi.ko: 2 hops (g_hdmi_drv_handle->p_hsi(+0x80)->p_hrx(+0x10)),
        //    ctx = p_hsi (CtxHopCount=1), is_ocl on p_hsi (+0x0c), earc_state/earc_port/is_halt/sem all via p_hsi->p_hrx (+0x10)!
        var rheamWords = new List<uint>();
        var rheamRels = new List<(uint, byte, string)>();
        var rheamSyms = new List<(string, uint, uint, bool, ushort)>();

        uint mLp = AddFn(rheamWords, rheamSyms, "tztv_hdmi_stc_earc_arc_loopback_ctrl", true, new uint[]
        {
            0xE92D4070u, // +0x00: push {r4, r5, r6, lr}
            0xE1A04000u, // +0x04: mov r4, r0
            0xE1A05001u, // +0x08: mov r5, r1
            0xE3006000u, // +0x0c: movw r6, #0 (.LANCHOR0)
            0xE3406000u, // +0x10: movt r6, #0 (.LANCHOR0)
            0xEBFFFFFEu, // +0x14: bl hdmi_rpm_dev_tryuse
            0xE3500000u, // +0x18: cmp r0, #0
            0x18BD8070u, // +0x1c: popne {r4, r5, r6, pc}
            0xE5963000u, // +0x20: ldr r3, [r6, #0] (g_hdmi_drv_handle)
            0xE5933080u, // +0x24: ldr r3, [r3, #0x80] (->p_hsi)
            0xE5933010u, // +0x28: ldr r3, [r3, #0x10] (->p_hrx)
            0xE2833A22u, // +0x2c: add r3, r3, #0x22000
            0xE3540000u, // +0x30: cmp r4, #0
            0x15C35C40u, // +0x34: strbne r5, [r3, #0xc40]
            0x05C35C41u, // +0x38: strbeq r5, [r3, #0xc41]
            0xE8BD8070u  // +0x3c: pop {r4, r5, r6, pc}
        });
        rheamRels.Add((mLp + 0x0c, KoElfImage.R_ARM_MOVW_ABS_NC, ".LANCHOR0"));
        rheamRels.Add((mLp + 0x10, KoElfImage.R_ARM_MOVT_ABS, ".LANCHOR0"));
        rheamRels.Add((mLp + 0x14, KoElfImage.R_ARM_CALL, "hdmi_rpm_dev_tryuse"));

        AddFn(rheamWords, rheamSyms, "hrx_set_enable_arc_or_earc_hmon", true, new uint[] { 0xE1A0C00Du, 0xE12FFF1Eu });

        AddFn(rheamWords, rheamSyms, "sdp_hdmi_earctx_set_state", true, new uint[]
        {
            0xE1A0C00Du, // +0x00: mov ip, sp
            0xE92D4070u, // +0x04: push {r4, r5, r6, lr}
            0xE5906010u, // +0x08: ldr r6, [r0, #0x10] (p_hsi->p_hrx)
            0xE2866A22u, // +0x0c: add r6, r6, #0x22000
            0xE59639C0u, // +0x10: ldr r3, [r6, #0x9c0] (earc_state)
            0xE1530001u, // +0x14: cmp r3, r1
            0x08BD8070u, // +0x18: popeq {r4, r5, r6, pc}
            0xE59639B8u, // +0x1c: ldr r3, [r6, #0x9b8] (earc_port_on_board = 0x9c0 - 8)
            0xE8BD8070u, // +0x20: pop {r4, r5, r6, pc}
            0
        });

        AddFn(rheamWords, rheamSyms, "sdp_hdmi_earctx_state_machine", true, new uint[]
        {
            0xE1A0C00Du, // +0x00: mov ip, sp
            0xE92D4030u, // +0x04: push {r4, r5, lr}
            0xE5904010u, // +0x08: ldr r4, [r0, #0x10] (p_hsi->p_hrx)
            0xE2844A22u, // +0x0c: add r4, r4, #0x22000
            0xE5D43C38u, // +0x10: ldrb r3, [r4, #0xc38] (is_halt_earc_state_machine)
            0xE3530000u, // +0x14: cmp r3, #0
            0x18BD8030u, // +0x18: popne {r4, r5, pc}
            0xE8BD8030u  // +0x1c: pop {r4, r5, pc}
        });

        uint mSwi = AddFn(rheamWords, rheamSyms, "sdp_swi_toggle_port_hpd_w_time", true, new uint[]
        {
            0xE92D4030u, // +0x00: push {r4, r5, lr}
            0xE1A04000u, // +0x04: mov r4, r0 (p_hsi)
            0xE5D4300Cu, // +0x08: ldrb r3, [r4, #0x0c] (p_hsi->str_platform_type.is_ocl!)
            0xE3530000u, // +0x0c: cmp r3, #0
            0x18BD8030u, // +0x10: popne {r4, r5, pc}
            0xE5945010u, // +0x14: ldr r5, [r4, #0x10] (p_hsi->p_hrx)
            0xE2855A22u, // +0x18: add r5, r5, #0x22000
            0xE2850080u, // +0x1c: add r0, r5, #0x80 (state_machine_thread_sem)
            0xEBFFFFFEu, // +0x20: bl down_interruptible
            0xE8BD8030u  // +0x24: pop {r4, r5, pc}
        });
        rheamRels.Add((mSwi + 0x20, KoElfImage.R_ARM_CALL, "down_interruptible"));

        var rheamSdp = BuildSyntheticKo("sdp_hdmi", vm, rheamWords.ToArray(), rheamSyms, rheamRels,
            exportedSyms: new[] { "tztv_hdmi_stc_earc_arc_loopback_ctrl", "tztv_hdmi_soc_switch_request_hpd_toggle_w_time" });

        var rheamPlan = DiscoverFromImages(cmac, rheamSdp, api);
        Assert(rheamPlan.Ok, $"RheaM discovery failed: {rheamPlan.FailClosedReason}");
        Assert(rheamPlan.SocTopology == "rheam-hsi-hrx" && rheamPlan.LoopbackHops.SequenceEqual(new[] { 0x80u, 0x10u }) &&
               rheamPlan.CtxHopCount == 1 && rheamPlan.HasIsOclGuard && rheamPlan.HrxIsOclOffset == 0x0c &&
               rheamPlan.EarcLoopbackFlagTotalOff == 0x22c40 && rheamPlan.HrxEarcStateTotalOff == 0x229c0 &&
               rheamPlan.HasEarcPortGuard && rheamPlan.HrxEarcPortTotalOff == 0x229b8 &&
               rheamPlan.HrxHaltSmTotalOff == 0x22c38 && rheamPlan.HasStateMachineSem &&
               rheamPlan.SemPtrHopOff == 0x10 && rheamPlan.SemTotalOff == 0x22080,
            $"RheaM offsets mismatch: topo={rheamPlan.SocTopology} ctxHop={rheamPlan.CtxHopCount} ocl=0x{rheamPlan.HrxIsOclOffset:x} semHop={rheamPlan.SemPtrHopOff} semOff=0x{rheamPlan.SemTotalOff:x}");
        Assert(KoElfParser.ParseBytes(KoHollower.BuildEdidModule(rheamPlan), out _) != null &&
               KoElfParser.ParseBytes(KoHollower.BuildLoopbackModule(rheamPlan, false), out _) != null &&
               KoElfParser.ParseBytes(KoHollower.BuildHpdModule(rheamPlan, 1, 1500), out _) != null,
            "KoHollower must emit valid vab_edid, vab_lp & vab_hpd for RheaM");

        // 3. Negative fail-closed: RheaM with mismatched p_hrx hop between loopback (+0x10) and set_state (+0x14) -> MUST fail closed!
        var badWords = new List<uint>(rheamWords);
        int setStateWordIdx = (int)(rheamSyms.First(s => s.Item1 == "sdp_hdmi_earctx_set_state").Item2 / 4);
        badWords[setStateWordIdx + 2] = 0xE5906014u; // wrong hop +0x14 != +0x10
        var badTopoSdp = BuildSyntheticKo("sdp_hdmi", vm, badWords.ToArray(), rheamSyms, rheamRels,
            exportedSyms: new[] { "tztv_hdmi_stc_earc_arc_loopback_ctrl" });
        var badTopoPlan = DiscoverFromImages(cmac, badTopoSdp, api);
        Assert(!badTopoPlan.Ok && badTopoPlan.FailClosedReason == "sdp-ctx-topology-mismatch",
            $"Mismatched p_hrx hop must fail closed with sdp-ctx-topology-mismatch, got ok={badTopoPlan.Ok} reason={badTopoPlan.FailClosedReason}");

        // 4. Negative fail-closed: missing state_machine_thread_sem call -> MUST fail closed (sdp-sem-offset-mismatch)!
        var noSemRels = rheamRels.Where(r => r.Item3 != "down_interruptible").ToList();
        var noSemSdp = BuildSyntheticKo("sdp_hdmi", vm, rheamWords.ToArray(), rheamSyms, noSemRels,
            exportedSyms: new[] { "tztv_hdmi_stc_earc_arc_loopback_ctrl" });
        var noSemPlan = DiscoverFromImages(cmac, noSemSdp, api);
        Assert(!noSemPlan.Ok && noSemPlan.FailClosedReason == "sdp-sem-offset-mismatch",
            $"Missing state_machine_thread_sem must fail closed with sdp-sem-offset-mismatch, got ok={noSemPlan.Ok} reason={noSemPlan.FailClosedReason}");

        // 5. Negative fail-closed: RheaL with direct semPtrHopOff < 0 (missing ->p_hrx hop) -> MUST fail closed (sdp-sem-topology-mismatch)!
        var rhealBadSemWords = new List<uint>(rhealWords);
        int rSwiIdx = (int)(rhealSyms.First(s => s.Item1 == "sdp_swi_toggle_port_hpd_w_time").Item2 / 4);
        rhealBadSemWords[rSwiIdx + 2] = 0xE1A03004u; // mov r3, r4 (direct instead of ldr r3, [r4, #0x18])
        var rhealBadSemPlan = DiscoverFromImages(cmac,
            BuildSyntheticKo("sdp_hdmi", vm, rhealBadSemWords.ToArray(), rhealSyms, rhealRels, exportedSyms: new[] { "tztv_hdmi_stc_earc_arc_loopback_ctrl" }), api);
        Assert(!rhealBadSemPlan.Ok && rhealBadSemPlan.FailClosedReason == "sdp-sem-topology-mismatch",
            $"RheaL direct sem without ->p_hrx hop must fail closed with sdp-sem-topology-mismatch, got {rhealBadSemPlan.FailClosedReason}");

        // 6. [H1]/[H4] Streaming sequential DiscoverFromFiles parity vs DiscoverFromImages (RheaL & RheaM, with/without SHA-256)
        string tmpDir = Path.Combine(Path.GetTempPath(), $"vab-hdmi-stream-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string cmacFile = Path.Combine(tmpDir, "cmac.ko");
            string apiFile = Path.Combine(tmpDir, "tztv_hdmi_switch_api.ko");
            string rhealFile = Path.Combine(tmpDir, "sdp_hdmi_rheal.ko");
            string rheamFile = Path.Combine(tmpDir, "sdp_hdmi_rheam.ko");
            File.WriteAllBytes(cmacFile, cmac.RawBytes);
            File.WriteAllBytes(apiFile, api.RawBytes);
            File.WriteAllBytes(rhealFile, rhealSdp.RawBytes);
            File.WriteAllBytes(rheamFile, rheamSdp.RawBytes);

            var streamRhealLive = HdmiKernelDiscovery.DiscoverFromFiles(cmacFile, rhealFile, apiFile, computeSha256: false);
            Assert(streamRhealLive.Ok && streamRhealLive.SocTopology == "rheal-direct" &&
                   string.IsNullOrEmpty(streamRhealLive.CmacSha256) && string.IsNullOrEmpty(streamRhealLive.SdpHdmiSha256) &&
                   streamRhealLive.FirmwareKey.EndsWith(":live", StringComparison.Ordinal) &&
                   streamRhealLive.WriteEdidHookOff == rhealPlan.WriteEdidHookOff &&
                   streamRhealLive.EarcLoopbackFlagTotalOff == rhealPlan.EarcLoopbackFlagTotalOff &&
                   streamRhealLive.HasRhealAlsaSwDepFlag == rhealPlan.HasRhealAlsaSwDepFlag &&
                   streamRhealLive.RhealAlsaSwDepTotalOff == rhealPlan.RhealAlsaSwDepTotalOff &&
                   streamRhealLive.SemPtrHopOff == rhealPlan.SemPtrHopOff &&
                   streamRhealLive.SemTotalOff == rhealPlan.SemTotalOff,
                $"[H1]/[H4] streaming RheaL live discovery parity failed: ok={streamRhealLive.Ok} reason={streamRhealLive.FailClosedReason}");

            var streamRheamSha = HdmiKernelDiscovery.DiscoverFromFiles(cmacFile, rheamFile, apiFile, computeSha256: true);
            Assert(streamRheamSha.Ok && streamRheamSha.SocTopology == "rheam-hsi-hrx" &&
                   streamRheamSha.CmacSha256.Length == 64 && streamRheamSha.SdpHdmiSha256.Length == 64 && streamRheamSha.SwitchApiSha256.Length == 64 &&
                   streamRheamSha.LoopbackHops.SequenceEqual(rheamPlan.LoopbackHops) &&
                   streamRheamSha.HrxEarcStateTotalOff == rheamPlan.HrxEarcStateTotalOff &&
                   streamRheamSha.HrxEarcPortTotalOff == rheamPlan.HrxEarcPortTotalOff &&
                   streamRheamSha.SemPtrHopOff == rheamPlan.SemPtrHopOff &&
                   streamRheamSha.SemTotalOff == rheamPlan.SemTotalOff &&
                   KoHollower.BuildEdidModule(streamRheamSha).SequenceEqual(KoHollower.BuildEdidModule(rheamPlan)) &&
                   KoHollower.BuildLoopbackModule(streamRheamSha, true).SequenceEqual(KoHollower.BuildLoopbackModule(rheamPlan, true)),
                $"[H1] streaming RheaM SHA-256 discovery & KoHollower bit-parity failed: ok={streamRheamSha.Ok} reason={streamRheamSha.FailClosedReason}");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        // 7. [H2]/[H6] Non-blocking progress flush, isStopping abort, RAM-only plan cache in --restore-only,
        //    missing SleepMs(600) fix in RestoreFromDiskStateIfNeeded & zero-alloc ReferenceEquals steady-state snapshots
        {
            var earcOut = new AudioOutputState(true, 2, true, false, false, false, false, true, "MCH PCM", "off", 2, MainOutSourceName: "HDMI DEC0");
            var idleSinks = new MuseSinkSnapshot(false, false);
            var cfgOff = new DspConfig { Enabled = true, HdmiPassthrough = false, HdmiPassthroughEdid = true };
            var cfgOn  = new DspConfig { Enabled = true, HdmiPassthrough = true,  HdmiPassthroughEdid = true };

            // 7a. [H6] Idle-OFF RestoreAll() does ZERO IsModuleLoaded / DeleteStateFileAndKmodDir calls
            var sysOff = new MockHdmiSysOps();
            var ctrlOff = new HdmiPassthroughController(sysOff);
            var snapOff1 = ctrlOff.Update(cfgOff, earcOut, idleSinks, "idle", DateTime.UtcNow);
            var snapOff2 = ctrlOff.Update(cfgOff, earcOut, idleSinks, "idle", DateTime.UtcNow.AddSeconds(2));
            Assert(ReferenceEquals(snapOff1, HdmiPassthroughSnapshot.Disabled) && ReferenceEquals(snapOff1, snapOff2),
                "[H6] Idle-OFF must return singleton Disabled snapshot");
            Assert(!ctrlOff.NeedsRestore && ctrlOff.RestoreAll() && sysOff.IsModuleLoadedCalls == 0 && sysOff.CleanCalls == 0,
                "[H6] Idle-OFF RestoreAll must do 0 IsModuleLoaded / 0 CleanCalls");

            // 7b. [H2] isStopping=true aborts before RunDiscovery()
            var sysStop = new MockHdmiSysOps();
            var ctrlStop = new HdmiPassthroughController(sysStop);
            ctrlStop.Update(cfgOn, earcOut, idleSinks, "idle", DateTime.UtcNow, isStopping: () => true);
            Assert(sysStop.DiscoveryCalls == 0, "[H2] isStopping=true must skip RunDiscovery()");

            // 7c. [H2]/[H6] onBeforeBlockingWork flushes 'discovering' & 'arming-edid' BEFORE blocking ops,
            //     PersistPlan caches plan, and steady-state Update returns same snapshot reference (0 alloc)
            var sysH2 = new MockHdmiSysOps { PmState = 1, SourceType = 16 }; // HDMI 4
            var ctrlH2 = new HdmiPassthroughController(sysH2);
            var progressEvents = new List<string>();
            DateTime t0 = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
            var sWake1 = ctrlH2.Update(cfgOn, earcOut, idleSinks, "idle", t0,
                onBeforeBlockingWork: ps => progressEvents.Add($"{ps.State}:{ps.Reason}|disc={sysH2.DiscoveryCalls}"));
            Assert(progressEvents.Count == 1 && progressEvents[0] == "starting:discovering|disc=0",
                $"[H2] onBeforeBlockingWork must fire BEFORE RunDiscovery: {string.Join(",", progressEvents)}");
            Assert(sysH2.PersistPlanCalls == 1 && sysH2.PersistedPlan != null, "[H2] successful preflight must persist plan cache");
            var sWake2 = ctrlH2.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(2));
            Assert(ReferenceEquals(sWake1, sWake2), "[H6] steady standby-wait must reuse existing snapshot reference");

            progressEvents.Clear();
            var sArm1 = ctrlH2.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(12),
                onBeforeBlockingWork: ps => progressEvents.Add($"{ps.State}:{ps.Reason}|edid={sysH2.LoadedModules.Contains(KoHollower.ModNameEdid)}"));
            Assert(progressEvents.Count == 1 && progressEvents[0] == "starting:arming-edid|edid=False",
                $"[H2] onBeforeBlockingWork must fire BEFORE InstallEdidHook: {string.Join(",", progressEvents)}");
            Assert(sArm1.State == "armed-idle" && sArm1.Reason == "hdmi-settling" && sArm1.EdidHooked,
                $"expected armed-idle/hdmi-settling after EDID install, got {sArm1.State}/{sArm1.Reason}");
            var sActive1 = ctrlH2.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(15.1));
            Assert(sActive1.State == "loopback-active" && sActive1.Reason == "hdmi4", $"expected loopback-active/hdmi4, got {sActive1.State}/{sActive1.Reason}");
            var sActive2 = ctrlH2.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(17));
            Assert(ReferenceEquals(sActive1, sActive2), "[H6] steady loopback-active must reuse existing snapshot reference");

            // 7d. [H2] RestoreFromDiskStateIfNeeded uses persisted plan (0 RunDiscovery calls!) AND sleeps 600 ms between DATA_RELOAD and vab_hpd
            var sysRec = new MockHdmiSysOps
            {
                PmState = 1,
                SourceType = 16,
                PersistedExists = true,
                PersistedEdid = true,
                PersistedLoopback = true,
                PersistedPort = 4,
                PersistedPlan = sysH2.PersistedPlan
            };
            sysRec.LoadedModules.Add(KoHollower.ModNameEdid);
            Assert(HdmiPassthroughController.RestoreFromDiskStateIfNeeded(sysRec), "[H2] crash recovery with cached plan must succeed");
            Assert(sysRec.DiscoveryCalls == 0 && sysRec.LoadPlanCalls >= 1,
                $"[H2] RestoreFromDiskStateIfNeeded with cached plan must do 0 RunDiscovery calls (got {sysRec.DiscoveryCalls})");
            int idxIoctl = sysRec.Events.IndexOf("ioctl:reload");
            int idxSleep = sysRec.Events.IndexOf($"sleep:{HdmiPassthroughController.EdidReloadSettleMs}");
            int idxHpd = sysRec.Events.IndexOf("finit:vab_hpd");
            Assert(idxIoctl >= 0 && idxSleep > idxIoctl && idxHpd > idxSleep,
                $"[H2] RestoreFromDiskStateIfNeeded must sleep {HdmiPassthroughController.EdidReloadSettleMs} ms between ioctl:reload and finit:vab_hpd: {string.Join(" -> ", sysRec.Events)}");

            // 7e. [H2] RestoreFromDiskStateIfNeeded falls back to RunDiscovery() when cached plan is null
            //     + verify PersistedHdmiPlanDto System.Text.Json 3.1 round-trip preserves all KoHollower offsets
            var planDto = new PersistedHdmiPlanDto
            {
                OsRelease = "5.4.77",
                CmacLen = 6198, CmacMtimeTicks = 123456,
                SdpLen = 1591462, SdpMtimeTicks = 234567,
                ApiLen = 530806, ApiMtimeTicks = 345678,
                Plan = rheamPlan
            };
            var planDtoBack = System.Text.Json.JsonSerializer.Deserialize<PersistedHdmiPlanDto>(
                System.Text.Json.JsonSerializer.Serialize(planDto));
            Assert(planDtoBack?.Plan != null && planDtoBack.Plan.Ok &&
                   planDtoBack.OsRelease == "5.4.77" &&
                   planDtoBack.Plan.LoopbackHops.SequenceEqual(rheamPlan.LoopbackHops) &&
                   planDtoBack.Plan.SemPtrHopOff == rheamPlan.SemPtrHopOff &&
                   planDtoBack.Plan.SemTotalOff == rheamPlan.SemTotalOff &&
                   KoHollower.BuildLoopbackModule(planDtoBack.Plan, false).SequenceEqual(KoHollower.BuildLoopbackModule(rheamPlan, false)),
                "[H2] PersistedHdmiPlanDto JSON round-trip must preserve all KoHollower offsets bit-for-bit");

            var sysFallback = new MockHdmiSysOps
            {
                PmState = 1,
                SourceType = 16,
                PersistedExists = true,
                PersistedEdid = true,
                PersistedLoopback = true,
                PersistedPort = 4,
                PersistedPlan = null
            };
            sysFallback.LoadedModules.Add(KoHollower.ModNameEdid);
            Assert(HdmiPassthroughController.RestoreFromDiskStateIfNeeded(sysFallback), "[H2] crash recovery fallback must succeed");
            Assert(sysFallback.DiscoveryCalls == 1, $"[H2] missing plan cache must fall back to RunDiscovery once (got {sysFallback.DiscoveryCalls})");
        }

        // 8. Decoupled HdmiPassthrough: pure HDMI-IN mode (Enabled=false, HdmiPassthrough=true)
        //    must work independently without patching muse-server or activating TV DSP Guard.
        {
            Assert(!Program.ShouldScanMuseServer(cfgEnabled: false, trackedPid: 0, corePatched: false),
                "Pure HDMI-only mode must not scan/touch muse-server when never patched");
            Assert(Program.ShouldScanMuseServer(cfgEnabled: false, trackedPid: 1234, corePatched: true),
                "Transitioning Enabled true->false must still resolve muse-server to restore stock");
            Assert(Program.ShouldScanMuseServer(cfgEnabled: true, trackedPid: 0, corePatched: false),
                "Enabled=true must scan muse-server");
            Assert(Program.ResolveDisabledWatchState(hdmiPassthrough: true) == "hdmi-only" &&
                   Program.ResolveDisabledWatchState(hdmiPassthrough: false) == "bypassed-stock",
                "Disabled watch state must distinguish hdmi-only vs bypassed-stock");

            var earcOut = new AudioOutputState(true, 2, true, false, false, false, false, true, "MCH PCM", "off", 2, MainOutSourceName: "HDMI DEC0");
            var tvSpkOut = new AudioOutputState(true, 0, false, false, false, false, false, false);
            var idleSinks = new MuseSinkSnapshot(false, false);
            var cfgHdmiOnly = new DspConfig { Enabled = false, HdmiPassthrough = true, HdmiPassthroughEdid = true };
            var cfgBothOn = new DspConfig { Enabled = true, HdmiPassthrough = true, HdmiPassthroughEdid = true };
            var cfgBothOff = new DspConfig { Enabled = false, HdmiPassthrough = false, HdmiPassthroughEdid = true };

            // 8a. Internal-app DSP plan stays bypassed when Enabled=false even if HdmiPassthrough=true
            var dspPlan = Trampoline.ComputeEffectiveDsp(cfgHdmiOnly, tvSpkOut);
            Assert(!dspPlan.EnableDsp && !dspPlan.ForceSwAc3 && !dspPlan.ForceSwEac3,
                "Enabled=false + HdmiPassthrough=true must keep internal-app DSP and SW AC3/EAC3 off");

            // 8b. HdmiPassthroughController arms & activates loopback purely with Enabled=false
            var sysOnly = new MockHdmiSysOps { PmState = 1, SourceType = 16 }; // HDMI 4
            var ctrlOnly = new HdmiPassthroughController(sysOnly);
            DateTime t0 = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            var s0 = ctrlOnly.Update(cfgHdmiOnly, earcOut, idleSinks, "idle", t0);
            Assert(s0.Enabled && s0.State == "standby-wait" && s0.Reason == "wake-settle" && sysOnly.DiscoveryCalls == 1,
                $"Enabled=false + HdmiPassthrough=true must enter wake-settle (got {s0.State}/{s0.Reason})");

            ctrlOnly.Update(cfgHdmiOnly, earcOut, idleSinks, "idle", t0.AddSeconds(12)); // installs EDID + inline HPD & starts 3.0s post-HPD settle
            var s1 = ctrlOnly.Update(cfgHdmiOnly, earcOut, idleSinks, "idle", t0.AddSeconds(15.1));
            Assert(s1.Enabled && s1.State == "loopback-active" && s1.EdidHooked && s1.LoopbackActive && s1.ActivePort == 4 &&
                   sysOnly.IsModuleLoaded(KoHollower.ModNameEdid) && sysOnly.EdidLockAcquires >= 1 &&
                   sysOnly.EdidLockAcquires == sysOnly.EdidLockReleases && sysOnly.GetWrites == sysOnly.PutWrites,
                $"Pure HDMI-only mode must reach loopback-active on HDMI 4 with EDID hook & balanced locks/PM (got {s1.State}, edid={s1.EdidHooked}, lp={s1.LoopbackActive})");

            // 8c. Live toggle Enabled: false -> true -> false must NOT disturb active HDMI EDID hook or loopback!
            int delBefore = sysOnly.DeleteCalls;
            var s2 = ctrlOnly.Update(cfgBothOn, earcOut, idleSinks, "idle", t0.AddSeconds(16));
            var s3 = ctrlOnly.Update(cfgHdmiOnly, earcOut, idleSinks, "idle", t0.AddSeconds(18));
            Assert(s2.State == "loopback-active" && s3.State == "loopback-active" && s3.EdidHooked && s3.LoopbackActive &&
                   sysOnly.DeleteCalls == delBefore,
                "Toggling Enabled must not disrupt active HdmiPassthrough (0 spurious rmmod/EDID reloads)");

            // 8d. Disabling HdmiPassthrough while Enabled=false performs full 1:1 rollback
            var sOff = ctrlOnly.Update(cfgBothOff, earcOut, idleSinks, "idle", t0.AddSeconds(20));
            Assert(ReferenceEquals(sOff, HdmiPassthroughSnapshot.Disabled) &&
                   !sysOnly.IsModuleLoaded(KoHollower.ModNameEdid) &&
                   sysOnly.CleanCalls >= 1 &&
                   sysOnly.GetWrites == sysOnly.PutWrites &&
                   sysOnly.EdidLockAcquires == sysOnly.EdidLockReleases,
                "Disabling HdmiPassthrough while Enabled=false must fully unload vab_edid, clear loopback, and clean disk state");

            // 8e. Enabled=false + HdmiPassthrough=false from start stays zero-cost
            var sysZero = new MockHdmiSysOps();
            var ctrlZero = new HdmiPassthroughController(sysZero);
            var sZero = ctrlZero.Update(cfgBothOff, earcOut, idleSinks, "idle", t0);
            Assert(ReferenceEquals(sZero, HdmiPassthroughSnapshot.Disabled) &&
                   sysZero.DiscoveryCalls == 0 && sysZero.FinitCalls == 0 && sysZero.GetWrites == 0 && !ctrlZero.NeedsRestore,
                "Both Enabled=false & HdmiPassthrough=false must perform zero work");
        }
    }
}
