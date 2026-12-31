using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AudioBridge;

public static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static int Main(string[] args)
    {
#if DEV_CLI
        if (args.Length == 0 || args[0] == "--self-test")
            return RunSelfTest();
#else
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: audio-bridge --watch|--restore-only|--verify-stock|--night-vol-guard");
            return 2;
        }
#endif

        switch (args[0])
        {
            case "--restore-only":
                return RunRestoreOnly();
            case "--verify-stock":
                return RunVerifyStock();
#if DEV_CLI
            case "--discover-check":
                return RunDiscoverCheck(args);
            case "--hdmi-discover-check":
                return RunHdmiDiscoverCheck(args);
            case "--alsa-discover-check":
                return RunAlsaDiscoverCheck(args);
            case "--spatial-step0-ro":
                return RunSpatialStep0Ro();
            case "--spatial-v2b-silent-test":
                return RunSpatialV2bSilentTest(args);
            case "--spatial-v12-loopback-test":
                return RunSpatialV12LoopbackTest(args);
            case "--bench-native":
                return RunBenchNative(args);
            case "--smoke-play":
                return RunSmokePlay(args);
#endif
#if HDMI_DIAG
            case "--hdmi-live-smoke":
                return RunHdmiLiveSmoke();
#endif
            case "--watch":
                return RunWatch(args);
            case "--night-vol-guard":
                return NightVolumeGuard.RunCli(args);
            default:
                Console.Error.WriteLine($"Unknown mode: {args[0]}");
                return 2;
        }
    }

#if DEV_CLI
    // Compact on-device ARMv7 smoke self-test (full unit/mock suite lives in helper-tests/ to keep .vplugin slim).
    private static int RunSelfTest()
    {
        static void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("SELF-TEST FAIL: " + msg);
        }

        // 1. Trampoline single-page geometry, 37 patches, and 76 B MmpcmCave
        Assert(Trampoline.OFF_3B_CODE == 0x1393e0 &&
               Trampoline.OFF_PROBE_CODE + (uint)Trampoline.CodeProbe.Length <= 0x139da8 &&
               (Trampoline.OFF_3B_CODE >> 12) == ((Trampoline.OFF_PROBE_CODE + (uint)Trampoline.CodeProbe.Length - 1) >> 12) &&
               Trampoline.MmpcmCave.Length == 76, "Trampoline/MmpcmCave geometry");
        var patches = Trampoline.BuildCodePatches();
        Assert(patches.Count == 37, "patch count");
        foreach (var p in patches)
            Assert(p.Expected.Length == p.Replacement.Length && !p.Expected.SequenceEqual(p.Replacement), p.Label);

        // 2. DSP matrices, EffectiveDspPlan, BuildHdr + BuildInitRegion, OutputDetector
        Assert(Trampoline.BuildMixMatrix(6, 6.0).Contains("0.5012") && Trampoline.BuildDownmixMatrix(8, 3.0).StartsWith("<<"), "mix matrices");
        var tvSpk = new AudioOutputState(true, 0, false, false, false, false, false, false);
        var earc = new AudioOutputState(true, 2, true, false, false, false, false, true, "MCH PCM", "off", 10);
        var cfg = new DspConfig { Enabled = true, SoundMode = "dialog", TvParityGainDb = 6.0, DialogBoostDb = 6.0, LimiterEnabled = true };
        var pTv = Trampoline.ComputeEffectiveDsp(cfg, tvSpk);
        Assert(pTv.EnableDsp && !Trampoline.ComputeEffectiveDsp(cfg, earc).EnableDsp, "DSP plan");
        var syms = new MuseSymbols(0x71001111u, 0x72002222u, 0x72003333u, 0x72004444u, 0x71005555u, 0x71006666u,
            0x71007777u, 0x71008888u, 0x71009999u, 0x7100aaaau, 0x7100bbbbu, 0x7200ccccu);
        byte[] hdr = Trampoline.BuildHdr(0x70010000u, 0x70010000u + Trampoline.OFF_HDR, syms, cfg, pTv, mmpcmReady: true, hdrSeq: 2u);
        Assert(hdr.Length == Trampoline.HDR_LEN && Trampoline.BuildInitRegion(hdr).Length == Trampoline.REGION_LEN, "HDR/Region");
        Assert(OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 2\nEARC|  : values=on").Summary() == "earc", "OutputDetector");

        // 3. HdmiPassthrough fail-closed defaults, AArch64 reject & KoHollower round-trip smoke
        var defCfg = new DspConfig();
        Assert(!defCfg.HdmiPassthrough && defCfg.HdmiPassthroughEdid, "HdmiPassthrough default");
        var fake64 = new byte[64];
        fake64[0] = 0x7f; fake64[1] = (byte)'E'; fake64[2] = (byte)'L'; fake64[3] = (byte)'F';
        fake64[4] = 2; fake64[5] = 1; fake64[16] = 1; fake64[18] = 183;
        using (var r64 = KoElfStreamReader.OpenBytes(fake64, false, out string e64))
            Assert(r64 == null && e64 == "unsupported-arch-aarch64", "AArch64 guard");
        var plan = new HdmiDiscoveryPlan
        {
            Ok = true, SocTopology = "pontusm-hrx", Vermagic = "5.4.77, release SMP preempt mod_unload ARMv7 ",
            ThisModuleSize = 0x200, ThisModuleNameOffset = 0x0c, ThisModuleInitOffset = 0xd8, ThisModuleExitOffset = 0x1d8,
            ApiAnchorSymOff = 0x2d5c, WriteEdidHookOff = 0x10144, WriteEdidExpectedInsn = 0xE1A02004u, EdidPtrReg = 7, EdidBlockCountReg = 4,
            HasUtilGetInputPort = true, UtilGetInputPortOff = 0xa204, ExpectedUtilGetInputPortInsn = 0xE1A0C00Du,
            HasIsOclGuard = true, HrxIsOclOffset = 0xa, SdpLoopbackSymOff = 0xe0, LoopbackMovwRelOff = 0x0c, LoopbackMovtRelOff = 0x14,
            LoopbackMovwMaskPattern = 0xE3003000u, LoopbackMovtMaskPattern = 0xE3403000u, LoopbackHops = new[] { 0xb0cu }, CtxHopCount = 1,
            DrvHrxOffset = 0xb0c, EarcLoopbackFlagTotalOff = 0x22c24, SdpHmonSymOff = 0x27dd8, ExpectedHmonInsn = 0xE1A0C00Du,
            SdpSetStateSymOff = 0x534bc, ExpectedSetStateInsn = 0xE1A0C00Du, HrxEarcStateTotalOff = 0x229b0,
            HasEarcPortGuard = true, HrxEarcPortTotalOff = 0x229a8, HrxHaltSmTotalOff = 0x22c1c,
            HasStateMachineSem = true, SemPtrHopOff = -1, SemTotalOff = 0x22078, HasHpdToggleSym = true
        };
        using (var r1 = KoElfStreamReader.OpenBytes(KoHollower.BuildEdidModule(plan), false, out string e1))
        using (var r2 = KoElfStreamReader.OpenBytes(KoHollower.BuildLoopbackModule(plan, true), false, out string e2))
        using (var r3 = KoElfStreamReader.OpenBytes(KoHollower.BuildLoopbackModule(plan, false), false, out string e3))
        using (var r4 = KoElfStreamReader.OpenBytes(KoHollower.BuildHpdModule(plan, 3, 1500), false, out string e4))
            Assert(r1 != null && string.IsNullOrEmpty(e1) &&
                   r2 != null && string.IsNullOrEmpty(e2) &&
                   r3 != null && string.IsNullOrEmpty(e3) &&
                   r4 != null && string.IsNullOrEmpty(e4), "KoHollower");

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            selfTest = "PASS",
            version = "1.5.10-beta",
            patches = patches.Count,
            regionBytes = Trampoline.REGION_LEN,
            hdrBytes = Trampoline.HDR_LEN,
            mmpcmCaveBytes = Trampoline.MmpcmCave.Length,
            singlePageHdr = true,
            tier1LiveProbe = true,
            breakthroughB = true,
            option2a = true,
            semanticDiscovery = true,
            hdmiPassthroughFoundation = true
        }, JsonOpts));
        return 0;
    }

    private static int RunHdmiDiscoverCheck(string[] args)
    {
        string cmacPath, sdpPath, apiPath;
        string? emitDir = null;

        var positional = new List<string>();
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--emit-dir" && i + 1 < args.Length) { emitDir = args[++i]; }
            else positional.Add(args[i]);
        }

        if (positional.Count == 0 && Compat.IsLinux())
        {
            var resolved = LinuxHdmiSysOps.ResolveKernelPaths();
            cmacPath = resolved.CmacPath;
            sdpPath = resolved.SdpHdmiPath;
            apiPath = resolved.SwitchApiPath;
        }
        else if (positional.Count >= 3)
        {
            cmacPath = positional[0];
            sdpPath = positional[1];
            apiPath = positional[2];
        }
        else
        {
            Console.Error.WriteLine("Usage: --hdmi-discover-check [<cmac.ko> <sdp_hdmi.ko> <tztv_hdmi_switch_api.ko> [edidDir]] [--emit-dir <dir>]");
            return 2;
        }

        var plan = HdmiKernelDiscovery.DiscoverFromFiles(cmacPath, sdpPath, apiPath, computeSha256: true);
        var emitted = new Dictionary<string, object>();
        if (plan.Ok && !string.IsNullOrEmpty(emitDir))
        {
            Directory.CreateDirectory(emitDir);
            byte[] edidKo = KoHollower.BuildEdidModule(plan);
            byte[] lpOnKo = KoHollower.BuildLoopbackModule(plan, true);
            byte[] lpOffKo = KoHollower.BuildLoopbackModule(plan, false);
            File.WriteAllBytes(Path.Combine(emitDir, "vab_edid.ko"), edidKo);
            File.WriteAllBytes(Path.Combine(emitDir, "vab_lp_on.ko"), lpOnKo);
            File.WriteAllBytes(Path.Combine(emitDir, "vab_lp_off.ko"), lpOffKo);
            emitted["vab_edid.ko"] = new { bytes = edidKo.Length, sha256 = Compat.Sha256HexLower(edidKo) };
            emitted["vab_lp_on.ko"] = new { bytes = lpOnKo.Length, sha256 = Compat.Sha256HexLower(lpOnKo) };
            emitted["vab_lp_off.ko"] = new { bytes = lpOffKo.Length, sha256 = Compat.Sha256HexLower(lpOffKo) };
            if (plan.HasHpdToggleSym && plan.HasEarcPortGuard && plan.HasUtilGetInputPort)
            {
                byte[] hpdKo = KoHollower.BuildHpdModule(plan, 3, 1500);
                File.WriteAllBytes(Path.Combine(emitDir, "vab_hpd_p3.ko"), hpdKo);
                emitted["vab_hpd_p3.ko"] = new { bytes = hpdKo.Length, sha256 = Compat.Sha256HexLower(hpdKo) };
            }
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = plan.Ok,
            failClosedReason = plan.FailClosedReason,
            socTopology = plan.SocTopology,
            firmwareKey = plan.FirmwareKey,
            vermagic = plan.Vermagic,
            cmacSha256 = plan.CmacSha256,
            sdpHdmiSha256 = plan.SdpHdmiSha256,
            switchApiSha256 = plan.SwitchApiSha256,
            thisModuleSize = plan.ThisModuleSize,
            thisModuleNameOffset = $"0x{plan.ThisModuleNameOffset:x}",
            thisModuleInitOffset = $"0x{plan.ThisModuleInitOffset:x}",
            thisModuleExitOffset = $"0x{plan.ThisModuleExitOffset:x}",
            apiAnchorSymOff = $"0x{plan.ApiAnchorSymOff:x}",
            writeEdidFuncOff = $"0x{plan.WriteEdidFuncOff:x}",
            writeEdidHookOff = $"0x{plan.WriteEdidHookOff:x}",
            writeEdidExpectedInsn = $"0x{plan.WriteEdidExpectedInsn:x8}",
            edidPtrReg = plan.EdidPtrReg,
            edidBlockCountReg = plan.EdidBlockCountReg,
            hasUtilGetInputPort = plan.HasUtilGetInputPort,
            utilGetInputPortOff = $"0x{plan.UtilGetInputPortOff:x}",
            expectedUtilGetInputPortInsn = $"0x{plan.ExpectedUtilGetInputPortInsn:x8}",
            hrxIsOclOffset = $"0x{plan.HrxIsOclOffset:x}",
            hasIsOclGuard = plan.HasIsOclGuard,
            sdpLoopbackSymOff = $"0x{plan.SdpLoopbackSymOff:x}",
            loopbackMovwRelOff = $"0x{plan.LoopbackMovwRelOff:x}",
            loopbackMovtRelOff = $"0x{plan.LoopbackMovtRelOff:x}",
            anchorFieldOffset = $"0x{plan.AnchorFieldOffset:x}",
            loopbackHops = plan.LoopbackHops.Select(h => $"0x{h:x}").ToArray(),
            ctxHopCount = plan.CtxHopCount,
            drvHrxOffset = $"0x{plan.DrvHrxOffset:x}",
            earcLoopbackFlagTotalOff = $"0x{plan.EarcLoopbackFlagTotalOff:x}",
            sdpHmonSymOff = $"0x{plan.SdpHmonSymOff:x}",
            expectedHmonInsn = $"0x{plan.ExpectedHmonInsn:x8}",
            sdpSetStateSymOff = $"0x{plan.SdpSetStateSymOff:x}",
            expectedSetStateInsn = $"0x{plan.ExpectedSetStateInsn:x8}",
            hrxEarcStateOffset = $"0x{plan.HrxEarcStateTotalOff:x}",
            hasEarcPortGuard = plan.HasEarcPortGuard,
            hrxEarcPortOffset = $"0x{plan.HrxEarcPortTotalOff:x}",
            hrxHaltSmOffset = $"0x{plan.HrxHaltSmTotalOff:x}",
            hasRhealAlsaSwDepFlag = plan.HasRhealAlsaSwDepFlag,
            rhealAlsaSwDepOffset = $"0x{plan.RhealAlsaSwDepTotalOff:x}",
            hasStateMachineSem = plan.HasStateMachineSem,
            semPtrHopOff = plan.SemPtrHopOff >= 0 ? $"0x{plan.SemPtrHopOff:x}" : "none",
            semTotalOff = $"0x{plan.SemTotalOff:x}",
            hasHpdToggleSym = plan.HasHpdToggleSym,
            edidChecks = Array.Empty<object>(),
            emitted = emitted.Count > 0 ? emitted : null
        }, JsonOpts));
        return plan.Ok ? 0 : 1;
    }

    private static int RunAlsaDiscoverCheck(string[] args)
    {
        string cmacPath, alsaPath, hdmiPath;
        string? emitDir = null;
        var positional = new List<string>();
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--emit-dir" && i + 1 < args.Length) emitDir = args[++i];
            else positional.Add(args[i]);
        }

        if (positional.Count == 0 && Compat.IsLinux())
        {
            (cmacPath, alsaPath, hdmiPath) = LinuxSpatialSysOps.ResolveKernelPaths();
        }
        else if (positional.Count >= 3)
        {
            cmacPath = positional[0];
            alsaPath = positional[1];
            hdmiPath = positional[2];
        }
        else
        {
            Console.Error.WriteLine("Usage: --alsa-discover-check [<cmac.ko> <sdp_alsa.ko> <sdp_hdmi.ko>] [--emit-dir <dir>]");
            return 2;
        }

        var plan = AlsaKernelDiscovery.DiscoverFromFiles(cmacPath, alsaPath, hdmiPath, computeSha256: true);
        var emitted = new Dictionary<string, object>();
        if (plan.Ok && !string.IsNullOrEmpty(emitDir))
        {
            Directory.CreateDirectory(emitDir);
            byte[] roKo = KoHollower.BuildSpatialStep0RoModule(plan);
            byte[] spKo = KoHollower.BuildSpatialRingModule(plan);
            File.WriteAllBytes(Path.Combine(emitDir, "vab_sp_ro.ko"), roKo);
            File.WriteAllBytes(Path.Combine(emitDir, "vab_spatial.ko"), spKo);
            emitted["vab_sp_ro.ko"] = new { bytes = roKo.Length, sha256 = Compat.Sha256HexLower(roKo) };
            emitted["vab_spatial.ko"] = new { bytes = spKo.Length, sha256 = Compat.Sha256HexLower(spKo) };
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = plan.Ok,
            failClosedReason = plan.FailClosedReason,
            vermagic = plan.Vermagic,
            firmwareKey = plan.FirmwareKey,
            alsaAnchorOff = $"0x{plan.AnchorSymOff:x}",
            spdifOutFormatGetOff = $"0x{plan.SpdifOutFormatGetOff:x}",
            spdifBypassRelOff = $"0x{plan.SpdifBypassRelOff:x}",
            prevSpdifBypassRelOff = $"0x{plan.PrevSpdifBypassRelOff:x}",
            hasHdmiV3Info = plan.HasHdmiV3Info,
            drvHrxOffset = $"0x{plan.DrvHrxOffset:x}",
            hrxHdmiRegsOffset = $"0x{plan.HrxHdmiRegsOffset:x}",
            hasDebugfsExports = plan.HasDebugfsExports,
            hasCopyUserExports = plan.HasCopyUserExports,
            emitted = emitted.Count > 0 ? emitted : null
        }, JsonOpts));
        return plan.Ok ? 0 : 1;
    }

    private static int RunSpatialStep0Ro()
    {
        if (!Compat.IsLinux())
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = "linux-only" }, JsonOpts));
            return 2;
        }
        var sys = new LinuxSpatialSysOps();
        var plan = sys.RunDiscovery();
        if (!plan.Ok)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = plan.FailClosedReason }, JsonOpts));
            return 1;
        }
        byte[] roKo = KoHollower.BuildSpatialStep0RoModule(plan);
        int rc = sys.FinitModule(KoHollower.ModNameSpatialRo, roKo, out int errno);
        bool stillLoaded = sys.IsModuleLoaded(KoHollower.ModNameSpatialRo);
        if (stillLoaded) sys.DeleteModule(KoHollower.ModNameSpatialRo, out _);
        bool ok = rc != 0 && errno == 125 && !stillLoaded;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok,
            rc,
            errno,
            expectedErrno = 125,
            stillLoaded,
            koBytes = roKo.Length,
            vermagic = plan.Vermagic
        }, JsonOpts));
        return ok ? 0 : 1;
    }

    private static int RunSpatialV2bSilentTest(string[] args)
    {
        if (!Compat.IsLinux())
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = "linux-only" }, JsonOpts));
            return 2;
        }
        string? spdifPath = null;
        bool skipDecUse = false;
        bool silentNoSetPort = false;
        bool probeV11 = false;
        bool dspDbg = false;
        int maxFrames = 16;
        int holdMs = 300;
        int keepOpenMs = 0;
        int paceMs = 0; // 0 = push burst without underrun pause; >0 = pace after prefill
        int prefillFrames = 8;
        int frameBytes = Iec61937Packer.MatFrameBytes;
        int startDelayMs = 30;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--skip-dec-use") skipDecUse = true;
            else if (args[i] == "--no-setport") silentNoSetPort = true;
            else if (args[i] == "--probe-v11") probeV11 = true;
            else if (args[i] == "--dsp-dbg") dspDbg = true;
            else if (args[i] == "--frames" && i + 1 < args.Length && int.TryParse(args[i + 1], out int mf)) { maxFrames = Math.Clamp(mf, 1, 200); i++; }
            else if (args[i] == "--hold-ms" && i + 1 < args.Length && int.TryParse(args[i + 1], out int hm)) { holdMs = Math.Clamp(hm, 50, 10000); i++; }
            else if (args[i] == "--keep-open-ms" && i + 1 < args.Length && int.TryParse(args[i + 1], out int kom)) { keepOpenMs = Math.Clamp(kom, 0, 30000); i++; }
            else if (args[i] == "--pace-ms" && i + 1 < args.Length && int.TryParse(args[i + 1], out int pm)) { paceMs = Math.Clamp(pm, 0, 200); i++; }
            else if (args[i] == "--prefill" && i + 1 < args.Length && int.TryParse(args[i + 1], out int pf)) { prefillFrames = Math.Clamp(pf, 0, 28); i++; }
            else if (args[i] == "--frame-bytes" && i + 1 < args.Length && int.TryParse(args[i + 1], out int fb)) { frameBytes = Math.Clamp(fb & ~3, 4096, 65536); i++; }
            else if (args[i] == "--start-delay-ms" && i + 1 < args.Length && int.TryParse(args[i + 1], out int sd)) { startDelayMs = Math.Clamp(sd, 0, 500); i++; }
            else if (!args[i].StartsWith("--", StringComparison.Ordinal)) spdifPath = args[i];
        }

        var sys = new LinuxSpatialSysOps();
        var plan = sys.RunDiscovery();
        if (!plan.Ok)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = plan.FailClosedReason }, JsonOpts));
            return 1;
        }

        byte[] spdifData;
        if (!string.IsNullOrEmpty(spdifPath) && File.Exists(spdifPath))
            spdifData = File.ReadAllBytes(spdifPath);
        else
        {
            spdifData = new byte[Iec61937Packer.MatFrameBytes];
            Iec61937Packer.WritePauseBurst(spdifData, bigEndian16: true, Iec61937Packer.MatFrameBytes);
        }

        sys.EnsureDebugfsMounted();
        byte[] ko = KoHollower.BuildSpatialRingModule(plan);
        int finitRc = sys.FinitModule(KoHollower.ModNameSpatial, ko, out int finitErr);
        if (finitRc != 0)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, step = "finit", finitRc, finitErr }, JsonOpts));
            return 1;
        }

        int fd = -1;
        try
        {
            fd = sys.OpenDebugfs(out int openErr);
            if (fd < 0)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { ok = false, step = "open", openErr }, JsonOpts));
                return 1;
            }

            byte[] cmdBuf = new byte[VabProtocol.CMD_HDR_SIZE + Math.Max(Iec61937Packer.MatFrameBytes, frameBytes)];
            byte[] stBuf = new byte[VabKernelStatus.SIZE];

            // arg0: bit0=silentV11, bit1=skipDecUse, bit2=dspDbg (diag TDSP0+TDSP1 printf ring dump on OP_STOP)
            uint v2bFlags = (silentNoSetPort ? 1u : 0u) | (skipDecUse ? 2u : 0u) | (dspDbg ? 4u : 0u);
            Console.Error.WriteLine($"[v2b] step=OP_START_V2B flags={v2bFlags}"); Console.Error.Flush();
            VabProtocol.WriteCmdHeader(cmdBuf, VabProtocol.OP_START_V2B, arg0: v2bFlags, arg1: 0u);
            int startRc = sys.WriteDebugfs(fd, cmdBuf.AsSpan(0, VabProtocol.CMD_HDR_SIZE), out int startErr);
            Console.Error.WriteLine($"[v2b] step=OP_START_V2B_DONE rc={startRc} err={startErr}"); Console.Error.Flush();
            if (startDelayMs > 0) sys.SleepMs(startDelayMs); // wait past TDSP0 "I2S Rx Input Buffer Clear" (~8ms)
            sys.ReadDebugfs(fd, stBuf, out _);
            var stStart = VabKernelStatus.Parse(stBuf);
            Console.Error.WriteLine($"[v2b] step=READ_START rp=0x{stStart.Vr2438Rp:x} wp=0x{stStart.Vr243cWp:x} codec={stStart.Dec0Codec} flags=0x{stStart.StateFlags:x}"); Console.Error.Flush();

            // NOTE: Standalone comprC2D2 capture without comprC2D0 dereferences NULL gptr_es_param[0] in sdp_compress_decoder_read!
            // Keep V11 capture opt-in ONLY when safe (disabled standalone here to prevent kernel NULL deref).
            int v11TotalBytes = 0;
            int v11NonZeroBytes = 0;
            bool v11Opened = false;
            _ = probeV11;

            int totalFrames = Math.Min(maxFrames, Math.Max(1, spdifData.Length / frameBytes));
            int pushed = 0;
            uint maxAtmos = 0;
            uint maxMidMainNonZero = 0;
            uint maxPriMainNonZero = 0;
            for (int f = 0; f < totalFrames; f++)
            {
                int off = (f * frameBytes) % spdifData.Length;
                int len = Math.Min(frameBytes, spdifData.Length - off);
                VabProtocol.WriteCmdHeader(cmdBuf, VabProtocol.OP_PUSH_MAT, arg0: 0u, arg1: (uint)len);
                spdifData.AsSpan(off, len).CopyTo(cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE, len));
                int prc = sys.WriteDebugfs(fd, cmdBuf.AsSpan(0, VabProtocol.CMD_HDR_SIZE + len), out _);
                if (prc >= 0) pushed++;
                if ((f & 3) == 3)
                {
                    sys.ReadDebugfs(fd, stBuf, out _);
                    var stP = VabKernelStatus.Parse(stBuf);
                    if (stP.AtmosPresent > maxAtmos) maxAtmos = stP.AtmosPresent;
                    uint midNz = stP.V2bMidMainNonZeroWords & 0xFFFFu;
                    uint priNz = stP.V2bMidMainNonZeroWords >> 16;
                    if (midNz > maxMidMainNonZero) maxMidMainNonZero = midNz;
                    if (priNz > maxPriMainNonZero) maxPriMainNonZero = priNz;
                }
                if (paceMs > 0 && f + 1 >= prefillFrames) sys.SleepMs(paceMs);
            }

            var rpTrace = new List<object>();
            uint maxRpDelta = 0;
            uint lastVr2460 = 0;
            var swHold = Stopwatch.StartNew();
            while (swHold.ElapsedMilliseconds < holdMs)
            {
                sys.ReadDebugfs(fd, stBuf, out _);
                var stMid = VabKernelStatus.Parse(stBuf);
                uint dRp = stMid.Vr2438Rp >= stStart.Vr2438Rp ? stMid.Vr2438Rp - stStart.Vr2438Rp : 0u;
                if (dRp > maxRpDelta) maxRpDelta = dRp;
                if (stMid.AtmosPresent > maxAtmos) maxAtmos = stMid.AtmosPresent;
                uint midNz = stMid.V2bMidMainNonZeroWords & 0xFFFFu;
                uint priNz = stMid.V2bMidMainNonZeroWords >> 16;
                if (midNz > maxMidMainNonZero) maxMidMainNonZero = midNz;
                if (priNz > maxPriMainNonZero) maxPriMainNonZero = priNz;
                lastVr2460 = stMid.V2bVr2460;
                if (rpTrace.Count < 24)
                    rpTrace.Add(new { ms = swHold.ElapsedMilliseconds, rpDelta = dRp, atmos = stMid.AtmosPresent, codec = stMid.Dec0Codec, midNz, priNz, vr2460 = $"0x{stMid.V2bVr2460:x}" });
                sys.SleepMs(50);
            }

            sys.ReadDebugfs(fd, stBuf, out _);
            var stAfter = VabKernelStatus.Parse(stBuf);
            if (stAfter.AtmosPresent > maxAtmos) maxAtmos = stAfter.AtmosPresent;
            uint midAfter = stAfter.V2bMidMainNonZeroWords & 0xFFFFu;
            uint priAfter = stAfter.V2bMidMainNonZeroWords >> 16;
            if (midAfter > maxMidMainNonZero) maxMidMainNonZero = midAfter;
            if (priAfter > maxPriMainNonZero) maxPriMainNonZero = priAfter;
            lastVr2460 = stAfter.V2bVr2460;

            if (keepOpenMs > 0)
            {
                Console.Error.WriteLine($"[v2b-test] PID={Compat.ProcessId} holding debugfs fd open for {keepOpenMs}ms (ready for SIGKILL test)");
                Console.Error.Flush();
                sys.SleepMs(keepOpenMs);
            }

            VabProtocol.WriteCmdHeader(cmdBuf, VabProtocol.OP_STOP);
            int stopRc = sys.WriteDebugfs(fd, cmdBuf.AsSpan(0, VabProtocol.CMD_HDR_SIZE), out int stopErr);
            sys.ReadDebugfs(fd, stBuf, out _);
            var stStop = VabKernelStatus.Parse(stBuf);

            sys.CloseDebugfs(fd);
            fd = -1;
            int rmRc = sys.DeleteModule(KoHollower.ModNameSpatial, out int rmErr);
            bool stillLoaded = sys.IsModuleLoaded(KoHollower.ModNameSpatial);

            bool rpMoved = stAfter.Vr2438Rp != stStart.Vr2438Rp;
            bool ok = startRc >= 0 && pushed > 0 && stopRc >= 0 && rmRc == 0 && !stillLoaded;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                ok,
                koBytes = ko.Length,
                startRc,
                startErr,
                pushed,
                rpStart = $"0x{stStart.Vr2438Rp:x}",
                wpStart = $"0x{stStart.Vr243cWp:x}",
                rpAfter = $"0x{stAfter.Vr2438Rp:x}",
                wpAfter = $"0x{stAfter.Vr243cWp:x}",
                rpMoved,
                maxRpDelta,
                atmosPresent = maxAtmos,
                atmosPresentEnd = stAfter.AtmosPresent,
                midMainNonZeroWords = maxMidMainNonZero,
                priMainNonZeroWords = maxPriMainNonZero,
                vr2460 = $"0x{lastVr2460:x}",
                rpTrace,
                dec0Codec = stAfter.Dec0Codec,
                v11Opened,
                v11TotalBytes,
                v11NonZeroBytes,
                stateAfter = $"0x{stAfter.StateFlags:x}",
                stateStop = $"0x{stStop.StateFlags:x}",
                stopRc,
                stopErr,
                rmRc,
                rmErr,
                stillLoaded
            }, JsonOpts));
            return ok ? 0 : 1;
        }
        finally
        {
            if (fd >= 0) sys.CloseDebugfs(fd);
            if (sys.IsModuleLoaded(KoHollower.ModNameSpatial)) sys.DeleteModule(KoHollower.ModNameSpatial, out _);
        }
    }

    private static int RunSpatialV12LoopbackTest(string[] args)
    {
        if (!Compat.IsLinux())
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = "linux-only" }, JsonOpts));
            return 2;
        }
        bool caTest = args.Any(a => a == "--ca-test");
        var sys = new LinuxSpatialSysOps();
        var plan = sys.RunDiscovery();
        if (!plan.Ok)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = plan.FailClosedReason }, JsonOpts));
            return 1;
        }

        sys.EnsureDebugfsMounted();
        byte[] ko = KoHollower.BuildSpatialRingModule(plan);
        int finitRc = sys.FinitModule(KoHollower.ModNameSpatial, ko, out int finitErr);
        if (finitRc != 0)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, step = "finit", finitRc, finitErr }, JsonOpts));
            return 1;
        }

        int fd = -1;
        try
        {
            fd = sys.OpenDebugfs(out int openErr);
            if (fd < 0)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { ok = false, step = "open", openErr }, JsonOpts));
                return 1;
            }

            byte[] cmdBuf = new byte[VabProtocol.CMD_HDR_SIZE + Iec61937Packer.MatFrameBytes];
            byte[] stBuf = new byte[VabKernelStatus.SIZE];

            var packer = new Iec61937Packer();
            byte[] fakeThd = new byte[512];
            fakeThd[0] = 0x01; fakeThd[1] = 0x00; fakeThd[2] = 0x00; fakeThd[3] = 0x00;
            fakeThd[4] = 0xF8; fakeThd[5] = 0x72; fakeThd[6] = 0x6F; fakeThd[7] = 0xBA;
            for (int i = 8; i < fakeThd.Length; i++) fakeThd[i] = (byte)((i * 37) ^ 0xA5);
            packer.FeedTrueHdAccessUnit(fakeThd, cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE, Iec61937Packer.MatFrameBytes), bigEndian16: false);
            packer.FlushMatFrame(cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE, Iec61937Packer.MatFrameBytes), bigEndian16: false);
            // OP_LOOPBACK_TEST: arg0 = waitMs (120 ms), arg1 = payloadLen (61440 B)
            VabProtocol.WriteCmdHeader(cmdBuf, VabProtocol.OP_LOOPBACK_TEST, arg0: 120u, arg1: (uint)Iec61937Packer.MatFrameBytes);
            int matRc = sys.WriteDebugfs(fd, cmdBuf.AsSpan(0, VabProtocol.CMD_HDR_SIZE + Iec61937Packer.MatFrameBytes), out int matErr);
            sys.ReadDebugfs(fd, stBuf, out _);
            var stMat = VabKernelStatus.Parse(stBuf);

            byte[] fakeDts = new byte[2048];
            fakeDts[0] = 0x7F; fakeDts[1] = 0xFE; fakeDts[2] = 0x80; fakeDts[3] = 0x01;
            for (int i = 4; i < fakeDts.Length; i++) fakeDts[i] = (byte)((i * 53) ^ 0x5A);
            int dtsLen = packer.PackDtsHdHbr(fakeDts, cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE, Iec61937Packer.DtsHdHbrBurstBytes), bigEndian16: false);
            VabProtocol.WriteCmdHeader(cmdBuf, VabProtocol.OP_LOOPBACK_TEST, arg0: 120u, arg1: (uint)dtsLen);
            int dtsRc = sys.WriteDebugfs(fd, cmdBuf.AsSpan(0, VabProtocol.CMD_HDR_SIZE + dtsLen), out int dtsErr);
            sys.ReadDebugfs(fd, stBuf, out _);
            var stDts = VabKernelStatus.Parse(stBuf);

            // 8ch 24-bit PCM loopback test (TX4 case 0x16 @ +0x28b0000 -> 0xa210b0 -> RX2 case 12 @ +0x22e3000, top byte 0x00 for 24-bit I2S exactness!)
            const int pcmLen = 4096;
            for (int i = 0; i < pcmLen; i += 4)
            {
                uint w = (uint)(((i * 0x13579Bu) ^ 0x005A3C19u) & 0x00FFFFFFu);
                if (w == 0) w = 0x00123456u;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE + i, 4), w);
            }
            VabProtocol.WriteCmdHeader(cmdBuf, VabProtocol.OP_LOOPBACK_TEST, arg0: 0x10000u | 150u, arg1: pcmLen);
            int pcmRc = sys.WriteDebugfs(fd, cmdBuf.AsSpan(0, VabProtocol.CMD_HDR_SIZE + pcmLen), out int pcmErr);
            sys.ReadDebugfs(fd, stBuf, out _);
            var stPcm = VabKernelStatus.Parse(stBuf);

            ushort caSet4020 = 0, caSet3910 = 0, caRestored4020 = 0, caRestored3910 = 0;
            bool caOk = true;
            if (caTest)
            {
                // arg0 = 0x2F, arg1 = 1 (forceDiag skips earc_state==7 check for cableless MMIO verify)
                VabProtocol.WriteCmdHeader(cmdBuf, VabProtocol.OP_SET_CA, arg0: 0x2Fu, arg1: 1u);
                int caSetRc = sys.WriteDebugfs(fd, cmdBuf.AsSpan(0, VabProtocol.CMD_HDR_SIZE), out _);
                sys.ReadDebugfs(fd, stBuf, out _);
                var stCaSet = VabKernelStatus.Parse(stBuf);
                caSet4020 = stCaSet.LastCa4020Low16;
                caSet3910 = stCaSet.LastCa3910Low16;

                // arg0 = 0 restores saved original 0x4020 & 0x3910
                VabProtocol.WriteCmdHeader(cmdBuf, VabProtocol.OP_SET_CA, arg0: 0u, arg1: 1u);
                int caRestRc = sys.WriteDebugfs(fd, cmdBuf.AsSpan(0, VabProtocol.CMD_HDR_SIZE), out _);
                sys.ReadDebugfs(fd, stBuf, out _);
                var stCaRest = VabKernelStatus.Parse(stBuf);
                caRestored4020 = stCaRest.LastCa4020Low16;
                caRestored3910 = stCaRest.LastCa3910Low16;
                caOk = caSetRc >= 0 && caRestRc >= 0 && ((caSet4020 >> 8) & 0xFF) == 0x2Fu && ((caSet3910 >> 8) & 0xFF) == 0x2Fu;
            }

            sys.CloseDebugfs(fd);
            fd = -1;
            int rmRc = sys.DeleteModule(KoHollower.ModNameSpatial, out int rmErr);
            bool stillLoaded = sys.IsModuleLoaded(KoHollower.ModNameSpatial);

            bool ok = matRc >= 0 && dtsRc >= 0 && caOk && rmRc == 0 && !stillLoaded &&
                      stMat.LoopbackMatchedBytes == (uint)Iec61937Packer.MatFrameBytes &&
                      stDts.LoopbackMatchedBytes == (uint)dtsLen;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                ok,
                koBytes = ko.Length,
                matRc, matErr,
                matMatchedBytes = stMat.LoopbackMatchedBytes,
                matExpectedBytes = Iec61937Packer.MatFrameBytes,
                matSyncOff = $"0x{stMat.RingWp:x}",
                matRxNonZeroWords = stMat.FramesWritten,
                matVr243cWp = $"0x{stMat.Vr243cWp:x}",
                dtsRc, dtsErr,
                dtsMatchedBytes = stDts.LoopbackMatchedBytes,
                dtsExpectedBytes = dtsLen,
                dtsSyncOff = $"0x{stDts.RingWp:x}",
                dtsRxNonZeroWords = stDts.FramesWritten,
                dtsVr243cWp = $"0x{stDts.Vr243cWp:x}",
                pcmRc, pcmErr,
                pcmMatchedBytes = stPcm.LoopbackMatchedBytes,
                pcmExpectedBytes = pcmLen,
                pcmSyncOff = $"0x{stPcm.RingWp:x}",
                pcmRxNonZeroWords = stPcm.FramesWritten,
                pcmVr243cWp = $"0x{stPcm.Vr243cWp:x}",
                caTest,
                caOk,
                caSet4020 = $"0x{caSet4020:x4}",
                caSet3910 = $"0x{caSet3910:x4}",
                caRestored4020 = $"0x{caRestored4020:x4}",
                caRestored3910 = $"0x{caRestored3910:x4}",
                rmRc, rmErr, stillLoaded
            }, JsonOpts));
            return ok ? 0 : 1;
        }
        finally
        {
            if (fd >= 0) sys.CloseDebugfs(fd);
            if (sys.IsModuleLoaded(KoHollower.ModNameSpatial)) sys.DeleteModule(KoHollower.ModNameSpatial, out _);
        }
    }
#endif

#if HDMI_DIAG
    // Opt-in RAM-only live smoke test of LinuxHdmiSysOps (direct syscall finit_module/delete_module + guarded VIDIOC_S_CTRL DATA_RELOAD + 1:1 rollback)
    private static int RunHdmiLiveSmoke()
    {
        if (!Compat.IsLinux())
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = "linux-only" }, JsonOpts));
            return 2;
        }
        var sys = new LinuxHdmiSysOps();
        var plan = sys.RunDiscovery();
        int? pmState = sys.GetPmState();
        int? srcType = sys.GetSourceType();
        string? videoDev = sys.FindHdmiSwitchVideoDevice();
        bool hasPmPaths = sys.TryGetSdpHdmiPmPaths(out string getP, out string putP);
        if (!plan.Ok || pmState != 1 || string.IsNullOrEmpty(videoDev) || !hasPmPaths)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                ok = false,
                error = "preflight-failed",
                planOk = plan.Ok,
                failClosedReason = plan.FailClosedReason,
                pmState,
                srcType,
                videoDev,
                hasPmPaths
            }, JsonOpts));
            return 1;
        }

        byte[] edidKo = KoHollower.BuildEdidModule(plan);
        int rc1 = sys.FinitModule(KoHollower.ModNameEdid, edidKo, out int err1);
        bool loaded1 = sys.IsModuleLoaded(KoHollower.ModNameEdid);
        bool reloadHookedOk = false;
        int ioctlErr1 = 0;
        bool reloadStockOk = false;
        int ioctlErr2 = 0;
        int rmRc1 = -1, rmErr1 = 0;
        bool loadedAfterRm1 = true;
        int rc2 = -1, err2 = 0;
        bool loaded2 = false;
        int rmRc2 = -1, rmErr2 = 0;
        bool loadedAfterRm2 = true;

        try
        {
            if (rc1 == 0 && loaded1)
            {
                if (sys.WriteSysfsOne(getP))
                {
                    try
                    {
                        reloadHookedOk = sys.IoctlEdidDataReload(videoDev, out ioctlErr1);
                        if (reloadHookedOk) sys.SleepMs(HdmiPassthroughController.EdidReloadSettleMs);
                    }
                    finally { for (int a = 0; a < 3; a++) { if (sys.WriteSysfsOne(putP)) break; sys.SleepMs(50); } }
                }
                rmRc1 = sys.DeleteModule(KoHollower.ModNameEdid, out rmErr1);
                loadedAfterRm1 = sys.IsModuleLoaded(KoHollower.ModNameEdid);
                if (!loadedAfterRm1 && sys.WriteSysfsOne(getP))
                {
                    try
                    {
                        reloadStockOk = sys.IoctlEdidDataReload(videoDev, out ioctlErr2);
                        if (reloadStockOk) sys.SleepMs(HdmiPassthroughController.EdidReloadSettleMs);
                    }
                    finally { for (int a = 0; a < 3; a++) { if (sys.WriteSysfsOne(putP)) break; sys.SleepMs(50); } }
                }
                // 2nd load proves cleanup_module restored exact WriteEDID instruction bit-for-bit!
                if (!loadedAfterRm1)
                {
                    rc2 = sys.FinitModule(KoHollower.ModNameEdid, edidKo, out err2);
                    loaded2 = sys.IsModuleLoaded(KoHollower.ModNameEdid);
                    if (loaded2)
                    {
                        rmRc2 = sys.DeleteModule(KoHollower.ModNameEdid, out rmErr2);
                        loadedAfterRm2 = sys.IsModuleLoaded(KoHollower.ModNameEdid);
                    }
                }
            }
        }
        finally
        {
            if (sys.IsModuleLoaded(KoHollower.ModNameEdid))
                sys.DeleteModule(KoHollower.ModNameEdid, out _);
            sys.DeleteStateFileAndKmodDir();
        }

        bool finalClean = !sys.IsModuleLoaded(KoHollower.ModNameEdid);
        bool allOk = rc1 == 0 && loaded1 && reloadHookedOk && rmRc1 == 0 && !loadedAfterRm1 &&
                     reloadStockOk && rc2 == 0 && loaded2 && rmRc2 == 0 && !loadedAfterRm2 && finalClean;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = allOk,
            firmwareKey = plan.FirmwareKey,
            pmState,
            srcType,
            videoDev,
            rc1, err1, loaded1,
            reloadHookedOk, ioctlErr1,
            rmRc1, rmErr1, loadedAfterRm1,
            reloadStockOk, ioctlErr2,
            rc2, err2, loaded2,
            rmRc2, rmErr2, loadedAfterRm2,
            finalClean
        }, JsonOpts));
        return allOk ? 0 : 1;
    }
#endif

#if DEV_CLI
    private static int RunDiscoverCheck(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("Usage: --discover-check <libmmfplayer.so> <libgstffmpeg.so> <libgstmmpcmsink.so>");
            return 2;
        }
        var plan = SemanticPatcher.DiscoverFromFiles(args[1], args[2], args[3]);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = plan.Ok,
            error = plan.Error,
            firmwareId = plan.FirmwareId,
            discoveryMode = plan.DiscoveryMode,
            mmfSha256 = plan.MmfSha256,
            ffSha256 = plan.FfSha256,
            mmpcmSha256 = plan.MmpcmSha256,
            regionStart = $"0x{plan.RegionStart:x}",
            hdrOffset = $"0x{plan.HdrOffset:x}",
            hdrLength = plan.HdrLength,
            probeOffset = $"0x{plan.ProbeOffset:x}",
            regionLength = plan.RegionLength,
            swChannelsVaddr = $"0x{plan.SwChannelsVaddr:x}",
            swChannelsDiskOffset = $"0x{plan.SwChannelsDiskOffset:x}",
            swChannelsStockHex = Compat.ToHexStringLower(plan.SwChannelsStockBytes),
            swChannelsStackOffset = $"0x{plan.SwChannelsStackOffset:x}",
            mmpcmCaveOffset = $"0x{plan.MmpcmCaveOffset:x}",
            mmpcmCaveLength = plan.MmpcmCaveBytes.Length,
            mmpcmCaveHex = Compat.ToHexStringLower(plan.MmpcmCaveBytes),
            mmpcmMaxLatenessCount = plan.MmpcmMaxLatenessCount,
            degradedOptional = plan.DegradedOptional,
            patchCount = plan.AllPatches.Count,
            trampolines = plan.Ok ? new
            {
                code3B = Compat.ToHexStringLower(plan.Code3B),
                codeAutoplugAc3 = Compat.ToHexStringLower(plan.CodeAutoplugAc3),
                code3A = Compat.ToHexStringLower(plan.Code3A),
                codeWaitMmpcm = Compat.ToHexStringLower(plan.CodeWaitMmpcm),
                codeIni = Compat.ToHexStringLower(plan.CodeIni),
                codeTrackCap = Compat.ToHexStringLower(plan.CodeTrackCap),
                codeTrackInfoCap = Compat.ToHexStringLower(plan.CodeTrackInfoCap),
                codeSetArgDup = Compat.ToHexStringLower(plan.CodeSetArgDup),
                code3BHelper = Compat.ToHexStringLower(plan.Code3BHelper),
                attachProbe = Compat.ToHexStringLower(plan.AttachProbe),
                codeProbe = Compat.ToHexStringLower(plan.CodeProbe)
            } : null,
            patches = plan.AllPatches.Select(p => new
            {
                label = p.Label,
                targetLib = p.TargetLib,
                fileOffset = $"0x{p.FileOffset:x}",
                expectedHex = Compat.ToHexStringLower(p.Expected),
                replacementHex = Compat.ToHexStringLower(p.Replacement)
            }).ToArray()
        }, JsonOpts));
        return plan.Ok ? 0 : 1;
    }
#endif

    internal const string LAST_VERIFY_PATH = "/tmp/vetro-audio-bridge-last-verify.json";

    internal sealed record VerifyStockReport(
        bool Ok,
        int MusePid,
        bool FirmwareDiskOk,
        string FirmwareDetail,
        bool AllRxpStock,
        int MappedCount,
        List<RxpVerifyEntry> Entries,
        string Source,
        string Timestamp,
        bool HdmiEdidHookLoaded = false,
        string FailReason = "");

    internal static string ClassifyVerifyFailReason(bool firmwareDiskOk, bool allRxpStock, bool hdmiEdidHookLoaded)
    {
        if (firmwareDiskOk && allRxpStock && !hdmiEdidHookLoaded) return "";
        var parts = new List<string>(3);
        if (!firmwareDiskOk) parts.Add("firmware-disk-mismatch");
        if (hdmiEdidHookLoaded) parts.Add("hdmi-edid-hook-loaded");
        if (!allRxpStock) parts.Add("muse-rxp-patched");
        return string.Join(",", parts);
    }

    internal static VerifyStockReport BuildVerifyStockReport(int pid, string source)
    {
        if (pid > 1 && Compat.IsLinux() && !MusePatcher.IsLiveMuseServer(pid))
            pid = MusePatcher.FindMuseServerPid();
        // [D1]: Parse /proc/<pid>/maps once and share between firmware baseline discovery and stock r-xp verification
        var preParsedMaps = pid > 1 ? ElfInspector.ReadProcMaps(pid) : null;
        var fw = MusePatcher.VerifyFirmwareDiskBaselines(pid, preParsedMaps);
        var entries = pid > 1 ? MusePatcher.VerifyStockRxp(pid, preParsedMaps) : new List<RxpVerifyEntry>();
        bool hasMmf = entries.Any(e => e.Library.Contains("libmmfplayer.so", StringComparison.Ordinal));
        bool allMatch = pid <= 1 || (hasMmf && entries.All(e => e.Match));
        bool hdmiEdidLoaded = LinuxHdmiSysOps.IsKernelModuleLoaded(KoHollower.ModNameEdid) ||
                              LinuxHdmiSysOps.IsKernelModuleLoaded(KoHollower.ModNameSpatial) ||
                              LinuxHdmiSysOps.IsKernelModuleLoaded(KoHollower.ModNameSpatialRo);
        string failReason = ClassifyVerifyFailReason(fw.Ok, allMatch, hdmiEdidLoaded);
        return new VerifyStockReport(
            Ok: fw.Ok && allMatch && !hdmiEdidLoaded,
            MusePid: pid,
            FirmwareDiskOk: fw.Ok,
            FirmwareDetail: fw.Detail,
            AllRxpStock: allMatch,
            MappedCount: entries.Count,
            Entries: entries,
            Source: source,
            Timestamp: DateTime.UtcNow.ToString("o"),
            HdmiEdidHookLoaded: hdmiEdidLoaded,
            FailReason: failReason);
    }

    internal static bool PersistVerifyStockReport(VerifyStockReport report, string? path = null)
    {
        string target = path ?? LAST_VERIFY_PATH;
        if (path == null && !Compat.IsLinux()) return false;
        string tmp = $"{target}.{Compat.ProcessId}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(report, JsonOpts) + "\n";
            File.WriteAllText(tmp, json);
            SetWorldReadableSmackFloor(tmp);
            File.Move(tmp, target, true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    private static int RunRestoreOnly()
    {
        int pid = MusePatcher.FindMuseServerPid();
        var res = MusePatcher.RestoreToStock(pid);
        bool tvDspRestored = TvDspGuard.RestoreUnconditional();
        bool hdmiRestored = HdmiPassthroughController.RestoreFromDiskStateIfNeeded();
        SpatialBridgeController.RestoreFromDiskStateIfNeeded();
        VerifyStockReport? verify = null;
        try
        {
            verify = BuildVerifyStockReport(pid, "restore-only");
            PersistVerifyStockReport(verify);
        }
        catch { }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = res.Ok && tvDspRestored && hdmiRestored,
            musePid = res.MusePid,
            restored = res.RestoredCount,
            total = res.TotalCount,
            tvDspRestored,
            hdmiRestored,
            verifyOk = verify?.Ok,
            firmwareDiskOk = verify?.FirmwareDiskOk,
            allRxpStock = verify?.AllRxpStock,
            hdmiEdidHookLoaded = verify?.HdmiEdidHookLoaded,
            failReason = verify?.FailReason,
            message = res.Message
        }, JsonOpts));
        return (res.Ok && tvDspRestored && hdmiRestored) ? 0 : 1;
    }

    private static int RunVerifyStock()
    {
        int pid = MusePatcher.FindMuseServerPid();
        var report = BuildVerifyStockReport(pid, "verify-stock");
        PersistVerifyStockReport(report);
        Console.WriteLine(JsonSerializer.Serialize(report, JsonOpts));
        return report.Ok ? 0 : 1;
    }

#if DEV_CLI
    private static int RunBenchNative(string[] args)
    {
        int alsaListenMs = 5000;
        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i] == "--alsa-listen-ms" && int.TryParse(args[i + 1], out int parsedMs))
            {
                alsaListenMs = Math.Clamp(parsedMs, 0, 30000);
                i++;
            }
        }

        var swProbeCold = Stopwatch.StartNew();
        var output = OutputDetector.Probe();
        swProbeCold.Stop();

        var swProbeWarm = Stopwatch.StartNew();
        var outputWarm = OutputDetector.Probe();
        swProbeWarm.Stop();

        var swFastAlsa = Stopwatch.StartNew();
        NativeAlsa.TryReadMainOutSource(out int fastSrc);
        NativeAlsa.TryReadDec0Locked(out bool fastLock);
        swFastAlsa.Stop();

        var swFastSpk = Stopwatch.StartNew();
        int? cachedSpk = OutputDetector.TryGetFastSpeakerSelection();
        swFastSpk.Stop();

        var swFreshSpk = Stopwatch.StartNew();
        int? freshSpk = OutputDetector.TryGetFastSpeakerSelection(forceRefresh: true);
        swFreshSpk.Stop();

        int musePid = MusePatcher.FindMuseServerPid();
        var swSinkCold = Stopwatch.StartNew();
        var sinkCold = OutputDetector.ProbeMuseSinks(musePid, forceFullScan: true);
        swSinkCold.Stop();
        var swSinkFullWarm = Stopwatch.StartNew();
        var sinkFullWarm = OutputDetector.ProbeMuseSinks(musePid, forceFullScan: true);
        swSinkFullWarm.Stop();
        var swSinkWarm = Stopwatch.StartNew();
        var sinkWarm = OutputDetector.ProbeMuseSinks(musePid, forceFullScan: false);
        swSinkWarm.Stop();

        var swBoostFull = Stopwatch.StartNew();
        int boostedFull = OutputDetector.BoostHttpStreamingThreads(musePid, forceFullScan: true);
        swBoostFull.Stop();
        var swBoostWarm = Stopwatch.StartNew();
        int boostedWarm = OutputDetector.BoostHttpStreamingThreads(musePid, forceFullScan: false);
        swBoostWarm.Stop();

        var (avoc, avocMs) = TvDspGuard.BenchmarkReadAvocBatch();

        // Read-only ALSA event monitor observation window (does not modify any ALSA/AVOC controls or disturb active playback)
        bool alsaMonitorActive = false;
        int alsaTotalEvents = 0;
        int alsaStreamEvents = 0, alsaRoutingEvents = 0, alsaDspEvents = 0, alsaTelemetryEvents = 0, alsaUnmonitoredEvents = 0;
        var alsaEventsByControl = new Dictionary<string, int>(StringComparer.Ordinal);
        double alsaObservedMs = 0;
        using (var mon = new NativeAlsa.AlsaEventMonitor())
        {
            alsaMonitorActive = mon.IsActive;
            if (mon.IsActive && alsaListenMs > 0)
            {
                var swMon = Stopwatch.StartNew();
                while (swMon.ElapsedMilliseconds < alsaListenMs)
                {
                    int rem = (int)Math.Max(1, Math.Min(250, alsaListenMs - swMon.ElapsedMilliseconds));
                    mon.WaitForEvents(rem, alsaEventsByControl);
                }
                swMon.Stop();
                alsaObservedMs = Math.Round(swMon.Elapsed.TotalMilliseconds, 1);
                foreach (var kv in alsaEventsByControl)
                {
                    alsaTotalEvents += kv.Value;
                    var kind = NativeAlsa.AlsaEventMonitor.ClassifyControl(kv.Key);
                    if (kind == AlsaWakeKind.Stream) alsaStreamEvents += kv.Value;
                    else if (kind == AlsaWakeKind.Routing) alsaRoutingEvents += kv.Value;
                    else if (kind == AlsaWakeKind.Dsp) alsaDspEvents += kv.Value;
                    else if (kind == AlsaWakeKind.Telemetry) alsaTelemetryEvents += kv.Value;
                    else alsaUnmonitoredEvents += kv.Value;
                }
            }
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = output.Ok && outputWarm.Ok,
            nativeAlsa = NativeAlsa.IsAvailable,
            nativeAvoc = NativeAvoc.IsAvailable,
            cachedAlsaElems = NativeAlsa.CachedElementCount,
            probeMs = Math.Round(swProbeCold.Elapsed.TotalMilliseconds, 2),
            probeWarmMs = Math.Round(swProbeWarm.Elapsed.TotalMilliseconds, 2),
            fastAlsaPairMs = Math.Round(swFastAlsa.Elapsed.TotalMilliseconds, 3),
            cachedSpkMs = Math.Round(swFastSpk.Elapsed.TotalMilliseconds, 3),
            freshSpkMs = Math.Round(swFreshSpk.Elapsed.TotalMilliseconds, 3),
            sinkColdMs = Math.Round(swSinkCold.Elapsed.TotalMilliseconds, 3),
            sinkFullWarmMs = Math.Round(swSinkFullWarm.Elapsed.TotalMilliseconds, 3),
            sinkWarmMs = Math.Round(swSinkWarm.Elapsed.TotalMilliseconds, 3),
            boostFullMs = Math.Round(swBoostFull.Elapsed.TotalMilliseconds, 3),
            boostWarmMs = Math.Round(swBoostWarm.Elapsed.TotalMilliseconds, 3),
            boostedFull,
            boostedWarm,
            musePid,
            mmpcmOpen = sinkWarm.MmpcmOpen,
            hwComprOpen = sinkWarm.HwComprOpen,
            avocBatchMs = Math.Round(avocMs, 2),
            alsaMonitorActive,
            alsaListenMs = alsaObservedMs,
            alsaTotalEvents,
            alsaEventsByKind = new
            {
                stream = alsaStreamEvents,
                routing = alsaRoutingEvents,
                dsp = alsaDspEvents,
                telemetry = alsaTelemetryEvents,
                unmonitored = alsaUnmonitoredEvents
            },
            alsaEventsByControl,
            fastSrc,
            fastLock,
            cachedSpk,
            freshSpk,
            mainOutSource = outputWarm.MainOutSource,
            mainOutMuted = outputWarm.MainOutMuted,
            dec0Locked = outputWarm.Dec0Locked,
            dec0Codec = outputWarm.Dec0Codec,
            spdifFormat = outputWarm.SpdifFormat,
            mchPcmOutCh = outputWarm.MchPcmOutCh,
            dnseScene = outputWarm.DnseScene,
            dnse3dOn = outputWarm.Dnse3dOn,
            alsaAutoVol = outputWarm.AlsaAutoVol,
            alsaSoundMode = outputWarm.AlsaSoundMode,
            liveSm = avoc.LiveSm,
            dbSm = avoc.DbSm,
            liveAv = avoc.LiveAv,
            dbAv = avoc.DbAv,
            dbAi = avoc.DbAi,
            liveEq = avoc.LiveEq,
            dbEq = avoc.DbEq
        }, JsonOpts));
        NativeAlsa.Close();
        NativeAvoc.Close();
        return 0;
    }
#endif

    private static readonly byte[] SmackFloorBytes = { (byte)'_' };

    [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
    private static extern int NativeChmod(string path, uint mode);

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int NativeSetXattr(string path, string name, byte[] value, IntPtr size, int flags);

    private static void SetWorldReadableSmackFloor(string path)
    {
        if (!Compat.IsLinux()) return;
        try { NativeChmod(path, 0x1A4u); } catch { } // 0644
        try { NativeSetXattr(path, "security.SMACK64", SmackFloorBytes, (IntPtr)SmackFloorBytes.Length, 0); } catch { }
    }

    private static int RunWatch(string[] args)
    {
        // [D7] Hard invariant: --watch MUST NEVER load libcapi-media-sound-manager-tv.so.0 (+71 .so, +3 GLib/GDBus threads)
        Volatile.Write(ref OutputDetector.DisableCapiFallback, true);
        int parentPid = 0;
        long parentStart = -1;
        int parentGraceSec = 45;
        string parentPidPath = "/tmp/vetro-audio-bridge/parent.pid";
        string configPath = "/tmp/vetro-audio-bridge/config.json";
        string statusPath = "/tmp/vetro-audio-bridge/status.json";

        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i] == "--parent-pid" && int.TryParse(args[i + 1], out int pp)) { parentPid = pp; i++; }
            else if (args[i] == "--parent-start" && long.TryParse(args[i + 1], out long ps)) { parentStart = ps; i++; }
            else if (args[i] == "--parent-grace-sec" && int.TryParse(args[i + 1], out int pg)) { parentGraceSec = Math.Max(45, pg); i++; }
            else if (args[i] == "--parent-pid-file") { parentPidPath = args[i + 1]; i++; }
            else if (args[i] == "--config") { configPath = args[i + 1]; i++; }
            else if (args[i] == "--status") { statusPath = args[i + 1]; i++; }
        }
        DateTime? parentGoneSinceUtc = null;

        // #67: Reflection-based PosixSignalRegistration on .NET 6/8/10+, plus ProcessExit + Unloading barrier for .NET Core 3.1.
        // WatchShutdownScope cleanly unsubscribes ALC.Default.Unloading and guards Wait() against post-dispose ObjectDisposedException (SIGABRT).
        using var stopScope = new WatchShutdownScope(why => Console.WriteLine($"[audio-bridge] stop requested: {why}"), registerProcessHooks: true);

        object stateLock = new();
        int patchedPid = 0;
        long patchedMuseStart = -1;
        uint mmfBase = 0, hdrAddr = 0, swChAddr = 0;
        MuseSymbols? syms = null;
        string firmwareProfile = "";
        string discoveryMode = "";
        string lastCfgRaw = "";
        DspConfig cfg = LoadConfig(configPath, ref lastCfgRaw);
        string lastCfgFp = "";
        string lastOutFp = "";
        string lastTelFp = "";
        string lastNonSceneTelFp = "";
        string lastGuardFp = "";
        long lastGuardEventSeq = 0;
        bool prevMmpcmOpen = false;
        bool prevHwComprOpen = false;
        int? lastSwChannels = null;
        string activePath = "idle";
        DateTime lastOutputProbeUtc = DateTime.UtcNow;
        DateTime lastCfgPollUtc = DateTime.UtcNow;
        DateTime lastFullSinkScanUtc = DateTime.MinValue;
        DateTime lastSwChReadUtc = DateTime.MinValue;
        DateTime lastHttpBoostUtc = DateTime.MinValue;
        DateTime lastHttpFullScanUtc = DateTime.MinValue;
        DateTime lastStatusWriteUtc = DateTime.MinValue;
        DateTime? pendingHttpBoostUtc = null;
        AudioOutputState output = OutputDetector.Probe();
        int? fastPrevSrc = output.MainOutSource;
        bool? fastPrevLock = output.Dec0Locked;
        int? fastPrevSpk = output.SpeakerSelection;
        int? cachedSwCh = null;
        bool nightAgcEverEngaged = false;
        TvDspGuardSnapshot guardSnap = TvDspGuard.GetSnapshot();
        HdmiPassthroughController? hdmiCtrl = null; // [H6]: Lazy-init only when opt-in HdmiPassthrough is enabled
        HdmiPassthroughSnapshot hdmiSnap = HdmiPassthroughSnapshot.Disabled;
        SpatialBridgeController? spatialCtrl = null; // Lazy-init only when opt-in HwSpatialMode != 'off'
        SpatialBridgeSnapshot spatialSnap = SpatialBridgeSnapshot.Disabled;
        string lastSpatialFp = "";
        bool lastSpatialRingReady = false;
        Task<AudioOutputState>? probeTask = null;
        int probeEpoch = 0;
        int activeProbeEpoch = 0;
        int reapplyCount = 0;
        bool corePatched = false;
        bool mmpcmPatched = false;
        bool otaBlocked = false;
        string state = "starting";
        string lastMsg = "";
        DeviceCapabilities? deviceCaps = null;
        string cachedPlanCfgFp = "";
        string cachedPlanOutFp = "";
        EffectiveDspPlan? cachedPlan = null;

        EffectiveDspPlan GetCachedPlan(DspConfig c, AudioOutputState o)
        {
            string cfp = c.Fingerprint();
            string ofp = o.Fingerprint();
            if (cachedPlan != null && cfp == cachedPlanCfgFp && ofp == cachedPlanOutFp)
                return cachedPlan;
            cachedPlanCfgFp = cfp;
            cachedPlanOutFp = ofp;
            cachedPlan = Trampoline.ComputeEffectiveDsp(c, o);
            return cachedPlan;
        }

        void WriteStatusUnlocked()
        {
            try
            {
                var plan = Trampoline.ComputeEffectiveDsp(cfg, output);
                string tmp = statusPath + ".tmp";
                string json = JsonSerializer.Serialize(new
                {
                    state,
                    otaBlocked,
                    musePid = patchedPid,
                    mmpcmPatched,
                    reapplyCount,
                    output = output.Summary(),
                    earcOn = output.EarcOn,
                    arcOn = output.ArcOn,
                    symphonyOn = output.SymphonyOn,
                    wifiSymphonyTv = output.WifiSymphonyTv,
                    speakerSelection = output.SpeakerSelection,
                    speakerVolume = output.SpeakerVolume,
                    spdifFormat = output.SpdifFormat,
                    passThrough = output.PassThrough,
                    mchPcmOutCh = output.MchPcmOutCh,
                    symphonyMode = output.SymphonyMode,
                    symphonyStereoMode = output.SymphonyStereoMode,
                    symphonyDspVersion = output.SymphonyDspVersion,
                    symphonySoundbarInfo = output.SymphonySoundbarInfo,
                    mainOutDelayMs = output.MainOutDelayMs,
                    spdifOutDelayMs = output.SpdifOutDelayMs,
                    soundObjectGain = output.SoundObjectGain,
                    mainOutSource = output.MainOutSource,
                    mainOutSourceName = output.MainOutSourceName,
                    dec0Locked = output.Dec0Locked,
                    dec0Codec = output.Dec0Codec,
                    atmosPresent = output.AtmosPresent,
                    dec0Channels = output.Dec0Channels,
                    swChannels = lastSwChannels,
                    activePath = ResolveReportedActivePath(activePath, hdmiSnap),
                    soundMode = cfg.SoundMode,
                    cinemaStyle = cfg.CinemaStyle,
                    nightStyle = cfg.NightStyle,
                    effectiveDsp = plan.EnableDsp,
                    effectiveBaseGainDb = plan.BaseGainDb,
                    effectiveDialogBoostDb = plan.DialogBoostDb,
                    effectiveLimiter = plan.LimiterEnabled,
                    effectiveOutputMode = plan.OutputMode,
                    effectiveReason = plan.Reason,
                    nightMode = cfg.NightMode,
                    nightAutoVolActive = guardSnap.NightActive,
                    nightAgcEverEngaged,
                    extraDialog = cfg.ExtraDialog,
                    tvDspGuardMode = cfg.TvDspGuardMode,
                    tvDspGuardState = guardSnap.State,
                    tvDspGuardDetail = guardSnap.Detail,
                    tvEqActive = guardSnap.EqActive,
                    tvEqBands = guardSnap.EqBands,
                    tv3dActive = guardSnap.ThreeDActive,
                    tvAutoVolActive = guardSnap.AutoVolActive,
                    tvAiBoostActive = guardSnap.AiBoostActive,
                    alsaAutoVol = output.AlsaAutoVol,
                    alsaSoundMode = output.AlsaSoundMode,
                    dnseScene = output.DnseScene,
                    dnse3dOn = output.Dnse3dOn,
                    tvDspGuardEvents = guardSnap.RecentEvents,
                    mmpcmActive = guardSnap.MmpcmActive,
                    fastRenderingMs = cfg.FastRenderingMs,
                    vodBufferTuning = cfg.VodBufferTuning,
                    httpMaxRingBufferBytes = cfg.HttpMaxRingBufferBytes,
                    httpBufferingTimeSec = cfg.HttpBufferingTimeSec,
                    ac3DialogBoost = cfg.Ac3DialogBoost,
                    effectiveForceSwAc3 = plan.ForceSwAc3,
                    eac3DialogBoost = cfg.Eac3DialogBoost,
                    effectiveForceSwEac3 = plan.ForceSwEac3,
                    hdmiPassthrough = new
                    {
                        enabled = hdmiSnap.Enabled,
                        state = hdmiSnap.State,
                        reason = hdmiSnap.Reason,
                        loopbackActive = hdmiSnap.LoopbackActive,
                        edidHooked = hdmiSnap.EdidHooked,
                        activePort = hdmiSnap.ActivePort,
                        pmState = hdmiSnap.PmState,
                        vermagic = hdmiSnap.Vermagic,
                        failClosedReason = hdmiSnap.FailClosedReason
                    },
                    hwSpatialMode = cfg.HwSpatialMode,
                    hwSpatialAutoFallback = cfg.HwSpatialAutoFallback,
                    hwAudioDelayMs = cfg.HwAudioDelayMs,
                    spatialBridge = new
                    {
                        enabled = spatialSnap.Enabled,
                        mode = spatialSnap.Mode,
                        state = spatialSnap.State,
                        codec = spatialSnap.Codec,
                        atmosPresent = spatialSnap.AtmosPresent,
                        framesSent = spatialSnap.FramesSent,
                        underruns = spatialSnap.Underruns,
                        failClosedReason = spatialSnap.FailClosedReason,
                        alsaDiscoveryOk = spatialSnap.AlsaDiscoveryOk,
                        moduleLoaded = spatialSnap.ModuleLoaded,
                        delayMs = spatialSnap.DelayMs,
                        ringReady = spatialSnap.RingReady,
                        dec0CodecId = spatialSnap.Dec0CodecId
                    },
                    configFingerprint = cfg.Fingerprint().ToLowerInvariant(),
                    liveDspSupported = deviceCaps == null || deviceCaps.PatchMode != "tv-dsp-only",
                    firmwareProfile,
                    discoveryMode,
                    capabilities = deviceCaps,
                    fingerprint = deviceCaps?.Fingerprint,
                    message = lastMsg,
                    updatedAtUtc = DateTime.UtcNow.ToString("o")
                }, JsonOpts);
                File.WriteAllText(tmp, json);
                SetWorldReadableSmackFloor(tmp);
                File.Move(tmp, statusPath, true);
                lastStatusWriteUtc = DateTime.UtcNow;
            }
            catch { }
        }

        void WriteStatus()
        {
            lock (stateLock) WriteStatusUnlocked();
        }

        using var cfgWakeEvent = new AutoResetEvent(false);
        var alsaWakeEvent = new AutoResetEvent(false);
        var mmpcmWakeEvent = new AutoResetEvent(false);
        WaitHandle[] mmpcmIdleHandles = { stopScope.WaitHandle, mmpcmWakeEvent };
        var alsaMonitor = new NativeAlsa.AlsaEventMonitor();
        var alsaCoalescer = new AlsaWakeCoalescer();
        alsaCoalescer.NotifyProbeCompleted(lastOutputProbeUtc);
        int alsaWakeMask = 0;
        int cfgDirtyFlag = 1;
        WaitHandle[] mainWaitHandles = { stopScope.WaitHandle, cfgWakeEvent, alsaWakeEvent };
        Thread? alsaThread = null;
        if (alsaMonitor.IsActive)
        {
            alsaThread = new Thread(() =>
            {
                try
                {
                    int alsaWaitTimeout = alsaMonitor.SupportsEventFdWake ? -1 : 500;
                    while (!stopScope.IsCancellationRequested)
                    {
                        AlsaWakeKind evKind = alsaMonitor.WaitForEvents(alsaWaitTimeout);
                        if (evKind != AlsaWakeKind.None)
                        {
                            Compat.InterlockedOr(ref alsaWakeMask, (int)evKind);
                            // Wake the main loop immediately for Stream/Routing/Dsp events;
                            // pure Telemetry / SceneTelemetry rides the normal tick so bursts cannot spin the main thread.
                            if ((evKind & ~(AlsaWakeKind.Telemetry | AlsaWakeKind.SceneTelemetry)) != AlsaWakeKind.None)
                            {
                                try { alsaWakeEvent.Set(); } catch { }
                            }
                        }
                    }
                }
                catch { }
            }) { IsBackground = true, Name = "alsa-events", Priority = ThreadPriority.AboveNormal };
            alsaThread.Start();
        }
        FileSystemWatcher? cfgWatcher = null;
        try
        {
            string? cfgDir = Path.GetDirectoryName(configPath);
            string cfgFile = Path.GetFileName(configPath);
            if (!string.IsNullOrEmpty(cfgDir) && !string.IsNullOrEmpty(cfgFile) && Directory.Exists(cfgDir))
            {
                cfgWatcher = new FileSystemWatcher(cfgDir, cfgFile)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };
                FileSystemEventHandler onCfgFs = (_, _) => { Interlocked.Exchange(ref cfgDirtyFlag, 1); try { cfgWakeEvent.Set(); } catch { } };
                RenamedEventHandler onCfgRen = (_, e) => { if (string.Equals(e.Name, cfgFile, StringComparison.Ordinal)) { Interlocked.Exchange(ref cfgDirtyFlag, 1); try { cfgWakeEvent.Set(); } catch { } } };
                cfgWatcher.Changed += onCfgFs;
                cfgWatcher.Created += onCfgFs;
                cfgWatcher.Renamed += onCfgRen;
            }
        }
        catch
        {
            try { cfgWatcher?.Dispose(); } catch { }
            cfgWatcher = null;
        }

        var openMonitor = new MusePatcher.FileOpenMonitor(MusePatcher.ResolveLibraryPaths().MmpcmPath);
        var mmpcmThread = new Thread(() =>
        {
            try
            {
                int lastFallbackPid = 0;
                DateTime lastFallbackScanUtc = DateTime.MinValue;
                while (!stopScope.IsCancellationRequested)
                {
                    int targetPid;
                    bool shouldWatch;
                    uint curHdrAddr;
                    lock (stateLock)
                    {
                        targetPid = patchedPid;
                        curHdrAddr = hdrAddr;
                        shouldWatch = targetPid > 1 && corePatched && cfg.Enabled && !mmpcmPatched && !otaBlocked;
                    }
                    if (!shouldWatch)
                    {
                        // Zero-wakeup park once libgstmmpcmsink.so is patched (or engine idle/disabled);
                        // main loop signals mmpcmWakeEvent on muse respawn / re-enable / stop.
                        try { WaitHandle.WaitAny(mmpcmIdleHandles); } catch { }
                        if (stopScope.IsCancellationRequested) break;
                        continue;
                    }

                    bool inotifyActive = openMonitor.IsActive;
                    int openWaitMs = inotifyActive ? (openMonitor.SupportsEventFdWake ? -1 : 500) : 100;
                    bool opened = openMonitor.WaitForOpen(openWaitMs);
                    if (stopScope.IsCancellationRequested) break;

                    if (!opened && inotifyActive)
                    {
                        DateTime nowUtc = DateTime.UtcNow;
                        if (targetPid == lastFallbackPid && (nowUtc - lastFallbackScanUtc).TotalMilliseconds < 5000)
                            continue;
                        lastFallbackPid = targetPid;
                        lastFallbackScanUtc = nowUtc;
                    }

                    int tries = opened ? 40 : 1;
                    for (int t = 0; t < tries && !stopScope.IsCancellationRequested; t++)
                    {
                        lock (stateLock)
                        {
                            if (patchedPid != targetPid || !corePatched || !cfg.Enabled || mmpcmPatched || otaBlocked) break;
                            curHdrAddr = hdrAddr;
                        }
                        var mr = MusePatcher.ApplyMmpcmIfMapped(targetPid, curHdrAddr);
                        if (mr.Mapped)
                        {
                            bool needRollbackCore = false;
                            lock (stateLock)
                            {
                                if (patchedPid == targetPid && corePatched && cfg.Enabled && !mmpcmPatched && !otaBlocked)
                                {
                                    if (mr.OtaBlocked)
                                    {
                                        otaBlocked = true;
                                        corePatched = false;
                                        mmpcmPatched = false;
                                        mmfBase = 0;
                                        hdrAddr = 0;
                                        swChAddr = 0;
                                        syms = null;
                                        state = "tv-dsp-only";
                                        if (deviceCaps != null)
                                        {
                                            deviceCaps.PatchMode = "tv-dsp-only";
                                            deviceCaps.FailClosedReason = mr.Message;
                                            deviceCaps.CoreUnlock = false;
                                            deviceCaps.LiveDspTier1 = false;
                                            deviceCaps.MmpcmS24Align = false;
                                            deviceCaps.TrackCap32 = false;
                                            deviceCaps.Fingerprint = deviceCaps.BuildFingerprintSummary();
                                        }
                                        lastMsg = mr.Message;
                                        needRollbackCore = true;
                                        Console.Error.WriteLine($"[audio-bridge] mmpcm patch refused pid={targetPid}: {lastMsg} — rolling back core patches to tv-dsp-only");
                                    }
                                    else if (mr.Ok)
                                    {
                                        mmpcmPatched = true;
                                        var p = Trampoline.ComputeEffectiveDsp(cfg, output);
                                        lastMsg = $"{mr.Message} (mmpcm={mr.AppliedCount}, dsp={p.Reason})";
                                        Console.WriteLine($"[audio-bridge] lazy-patched libgstmmpcmsink.so pid={targetPid}: {lastMsg}");
                                        WriteStatusUnlocked();
                                    }
                                    else
                                    {
                                        lastMsg = mr.Message;
                                        WriteStatusUnlocked();
                                    }
                                }
                            }
                            if (needRollbackCore)
                            {
                                try { MusePatcher.RestoreToStock(targetPid); } catch { }
                                WriteStatus();
                            }
                            break;
                        }
                        if (t + 1 < tries) Thread.Sleep(1);
                    }
                }
            }
            catch { }
        }) { IsBackground = true, Name = "mmpcm-watch", Priority = ThreadPriority.AboveNormal };
        mmpcmThread.Start();

        const string CLEAN_STOP_SENTINEL = "/tmp/vab.ok";
        try { if (File.Exists(CLEAN_STOP_SENTINEL)) File.Delete(CLEAN_STOP_SENTINEL); } catch { }
        int waitingMmfPid = 0;
        long waitingMmfStart = -1;

        try
        {
            while (!stopScope.IsCancellationRequested)
            {
                // 1. Parent vetrotvapp.svc liveness check (every 250 ms) with >= 45 s Tizen 10 restart grace period
                if (parentPid > 1)
                {
                    long curStart = MusePatcher.ReadProcessStartTime(parentPid);
                    bool parentAlive = curStart > 0 && (parentStart <= 0 || curStart == parentStart);
                    if (parentAlive)
                    {
                        parentGoneSinceUtc = null;
                    }
                    else
                    {
                        // Check if Vetro restarted and refreshed parent.pid within the grace window
                        bool adopted = false;
                        try
                        {
                            if (File.Exists(parentPidPath))
                            {
                                string[] parts = File.ReadAllText(parentPidPath).Trim().Split(new[] { ' ', ':', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length >= 1 && int.TryParse(parts[0], out int newPid) && newPid > 1)
                                {
                                    long newStart = MusePatcher.ReadProcessStartTime(newPid);
                                    if (newStart > 0 && (newPid != parentPid || (parentStart > 0 && newStart != parentStart)))
                                    {
                                        parentPid = newPid;
                                        parentStart = newStart;
                                        parentGoneSinceUtc = null;
                                        adopted = true;
                                    }
                                }
                            }
                        }
                        catch { }

                        if (!adopted)
                        {
                            parentGoneSinceUtc ??= DateTime.UtcNow;
                            if ((DateTime.UtcNow - parentGoneSinceUtc.Value).TotalSeconds >= parentGraceSec)
                            {
                                stopScope.RequestStop($"parent-exited(pid={parentPid},grace={parentGraceSec}s)");
                                break;
                            }
                        }
                    }
                }

                DateTime tickNowUtc = DateTime.UtcNow;

                // 2. Reload config JSON when FileSystemWatcher flags a change (or 30 s safety fallback when watcher active)
                bool cfgChanged = false;
                bool shouldCheckCfg = cfgWatcher == null ||
                    Interlocked.Exchange(ref cfgDirtyFlag, 0) != 0 ||
                    (tickNowUtc - lastCfgPollUtc).TotalMilliseconds >= 30000;
                if (shouldCheckCfg)
                {
                    lastCfgPollUtc = tickNowUtc;
                    if (File.Exists(configPath))
                    {
                        DspConfig? reloaded = TryReloadConfig(configPath, ref lastCfgRaw);
                        if (reloaded != null)
                        {
                            lock (stateLock)
                            {
                                cfg = reloaded;
                                string fp = cfg.Fingerprint();
                                if (fp != lastCfgFp) { cfgChanged = true; lastCfgFp = fp; }
                            }
                        }
                    }
                }

                // 3. Harvest completed async TV output probe (periodic launch runs after sync-probe check to avoid duplicate probes)
                bool outChanged = false;
                bool telChanged = false;
                bool nonSceneTelChanged = false;
                if (probeTask != null && probeTask.IsCompleted)
                {
                    if (probeTask.IsCompletedSuccessfully && activeProbeEpoch == probeEpoch)
                    {
                        var probed = probeTask.Result;
                        lock (stateLock)
                        {
                            if (probed.Ok || !output.Ok)
                            {
                                output = probed;
                                fastPrevSrc = probed.MainOutSource;
                                fastPrevLock = probed.Dec0Locked;
                                fastPrevSpk = probed.SpeakerSelection;
                                string ofp = output.Fingerprint();
                                if (ofp != lastOutFp) { outChanged = true; lastOutFp = ofp; }
                                string tfp = output.TelemetryFingerprint();
                                if (tfp != lastTelFp) { telChanged = true; lastTelFp = tfp; }
                                string nsfp = output.NonSceneTelemetryFingerprint();
                                if (nsfp != lastNonSceneTelFp) { nonSceneTelChanged = true; lastNonSceneTelFp = nsfp; }
                            }
                        }
                        alsaCoalescer.NotifyProbeCompleted(
                            tickNowUtc,
                            probed.ProbedAtUtc != DateTime.MinValue ? probed.ProbedAtUtc : (DateTime?)null);
                    }
                    probeTask = null;
                }
                bool guardHoldActive = TvDspGuard.IsInHysteresisHold;
                bool isIdleWatch = !prevMmpcmOpen && !prevHwComprOpen && activePath == "idle" && !guardHoldActive;
                int periodicProbeMs = isIdleWatch
                    ? (alsaMonitor.IsActive ? 60000 : 3000)
                    : (guardHoldActive ? 2000 : (alsaMonitor.IsActive ? 15000 : 3000));

                // 4. Watch muse-server PID + starttime & apply/re-apply or update live HDR via 3-step seqlock
                int trackedPid;
                long trackedStart;
                bool cfgEnabled;
                DspConfig cfgSnap;
                AudioOutputState outSnap;
                lock (stateLock)
                {
                    trackedPid = patchedPid;
                    trackedStart = patchedMuseStart;
                    cfgEnabled = cfg.Enabled;
                    cfgSnap = cfg;
                    outSnap = output;
                }

                int curMusePid = 0;
                long curMuseStart = -1;
                if (ShouldScanMuseServer(cfgEnabled, trackedPid, corePatched))
                {
                    if (trackedPid > 1)
                    {
                        long st = MusePatcher.ReadProcessStartTime(trackedPid);
                        if (st > 0 && (trackedStart <= 0 || st == trackedStart))
                        {
                            curMusePid = trackedPid;
                            curMuseStart = st;
                        }
                    }
                    if (curMusePid <= 1)
                    {
                        curMusePid = MusePatcher.FindMuseServerPid();
                        curMuseStart = curMusePid > 1 ? MusePatcher.ReadProcessStartTime(curMusePid) : -1;
                    }
                }

                var plan = GetCachedPlan(cfgSnap, outSnap);
                AlsaWakeKind rawAlsaWake = (AlsaWakeKind)Interlocked.Exchange(ref alsaWakeMask, 0);
                // [QS1]: Separate TV-speaker-only dnse scene info (SceneTelemetry) from external/Q-Symphony telemetry
                // so dnse scene info NEVER wakes Q-Symphony/eARC every 5 s, while live mch/symphony updates surface cleanly.
                bool allowSceneTelemetryWake = outSnap.IsStandaloneTvSpeakers && !(outSnap.DnseScene > 0 && outSnap.Dnse3dOn != true);
                bool allowTelemetryWake = !outSnap.IsStandaloneTvSpeakers;
                AlsaWakeDecision alsaDecision = alsaCoalescer.Evaluate(rawAlsaWake, tickNowUtc, allowTelemetryWake, allowSceneTelemetryWake);

                // Fast O(1) SRC/LOCK/SPK checks run BEFORE sink probe so stream transitions trigger immediate full sink scan.
                // When alsaMonitor.IsActive, ALSA events wake us in <1 ms on SRC/LOCK changes so skip redundant per-tick ioctls.
                bool fastSrcChanged = false;
                bool fastLockChanged = false;
                bool fastSpkChanged = false;
                if (NativeAlsa.IsAvailable && !alsaMonitor.IsActive)
                {
                    if (NativeAlsa.TryReadMainOutSource(out int curFastSrc) && curFastSrc != fastPrevSrc)
                    {
                        fastPrevSrc = curFastSrc;
                        fastSrcChanged = true;
                    }
                    if (NativeAlsa.TryReadDec0Locked(out bool curFastLock) && curFastLock != fastPrevLock)
                    {
                        fastPrevLock = curFastLock;
                        fastLockChanged = true;
                    }
                }
                int? curFastSpk = OutputDetector.TryGetFastSpeakerSelection();
                if (curFastSpk.HasValue && curFastSpk != fastPrevSpk)
                {
                    fastPrevSpk = curFastSpk;
                    fastSpkChanged = true;
                }

                int fullSinkIntervalMs = (prevMmpcmOpen || prevHwComprOpen)
                    ? 15000
                    : (alsaMonitor.HasComprInotify ? 15000 : (alsaMonitor.IsActive ? 5000 : 1000));
                bool needFullSinkScan = cfgChanged ||
                    alsaDecision.ShouldFullSinkScan ||
                    fastSrcChanged ||
                    fastLockChanged ||
                    curMusePid != trackedPid ||
                    (tickNowUtc - lastFullSinkScanUtc).TotalMilliseconds >= fullSinkIntervalMs;
                MuseSinkSnapshot sinkSnap;
                if (!cfgEnabled || curMusePid <= 1)
                {
                    sinkSnap = new MuseSinkSnapshot(false, false);
                }
                else if (needFullSinkScan || prevMmpcmOpen || prevHwComprOpen)
                {
                    sinkSnap = OutputDetector.ProbeMuseSinks(curMusePid, forceFullScan: needFullSinkScan);
                    if (needFullSinkScan) lastFullSinkScanUtc = tickNowUtc;
                }
                else
                {
                    sinkSnap = new MuseSinkSnapshot(false, false);
                }

                bool sinkChanged = sinkSnap.MmpcmOpen != prevMmpcmOpen || sinkSnap.HwComprOpen != prevHwComprOpen;
                if (sinkChanged)
                {
                    prevMmpcmOpen = sinkSnap.MmpcmOpen;
                    prevHwComprOpen = sinkSnap.HwComprOpen;
                }
                bool periodicProbeDue = probeTask == null && (tickNowUtc - lastOutputProbeUtc).TotalMilliseconds >= periodicProbeMs;
                if ((cfgChanged && NativeAlsa.IsAvailable) || alsaDecision.ShouldProbe || fastSrcChanged || fastLockChanged || fastSpkChanged || sinkChanged ||
                    (periodicProbeDue && NativeAlsa.IsAvailable))
                {
                    var freshOut = OutputDetector.Probe();
                    if (freshOut.Ok || !outSnap.Ok)
                    {
                        probeEpoch++;
                        lastOutputProbeUtc = DateTime.UtcNow;
                        alsaCoalescer.NotifyProbeCompleted(
                            lastOutputProbeUtc,
                            freshOut.ProbedAtUtc != DateTime.MinValue ? freshOut.ProbedAtUtc : (DateTime?)null);
                        fastPrevSrc = freshOut.MainOutSource;
                        fastPrevLock = freshOut.Dec0Locked;
                        fastPrevSpk = freshOut.SpeakerSelection;
                        lock (stateLock)
                        {
                            output = freshOut;
                            outSnap = freshOut;
                            string ofp = output.Fingerprint();
                            if (ofp != lastOutFp) { outChanged = true; lastOutFp = ofp; }
                            string tfp = output.TelemetryFingerprint();
                            if (tfp != lastTelFp) { telChanged = true; lastTelFp = tfp; }
                            string nsfp = output.NonSceneTelemetryFingerprint();
                            if (nsfp != lastNonSceneTelFp) { nonSceneTelChanged = true; lastNonSceneTelFp = nsfp; }
                        }
                        plan = GetCachedPlan(cfgSnap, outSnap);
                    }
                    else
                    {
                        lastOutputProbeUtc = DateTime.UtcNow;
                    }
                }
                else if (periodicProbeDue)
                {
                    lastOutputProbeUtc = tickNowUtc;
                    activeProbeEpoch = probeEpoch;
                    probeTask = Task.Run(OutputDetector.Probe);
                }

                // Keep mmhttpsrc_task / http_streaming_ / queue2 above normal nice 0 during active playback so high-bitrate 4K VOD I/O is never starved
                if (!cfgEnabled || curMusePid <= 1 || (!sinkSnap.MmpcmOpen && !sinkSnap.HwComprOpen))
                {
                    pendingHttpBoostUtc = null;
                }
                else
                {
                    if (sinkChanged)
                    {
                        pendingHttpBoostUtc = tickNowUtc.AddMilliseconds(1500);
                    }
                    bool settleHttpDue = pendingHttpBoostUtc.HasValue && tickNowUtc >= pendingHttpBoostUtc.Value;
                    bool periodicFullHttpDue = (tickNowUtc - lastHttpFullScanUtc).TotalMilliseconds >= 60000;
                    bool periodicCheckDue = (tickNowUtc - lastHttpBoostUtc).TotalMilliseconds >= 10000;
                    if (sinkChanged || settleHttpDue || periodicFullHttpDue || periodicCheckDue)
                    {
                        bool forceHttpFull = sinkChanged || settleHttpDue || periodicFullHttpDue;
                        if (settleHttpDue) pendingHttpBoostUtc = null;
                        lastHttpBoostUtc = tickNowUtc;
                        if (forceHttpFull) lastHttpFullScanUtc = tickNowUtc;
                        int boosted = OutputDetector.BoostHttpStreamingThreads(curMusePid, forceFullScan: forceHttpFull);
                        if (boosted > 0)
                        {
                            Console.WriteLine($"[audio-bridge] boosted {boosted} HTTP streaming thread(s) to SCHED_RR rtprio {OutputDetector.HttpThreadRtPrio} (fallback nice {OutputDetector.HttpThreadNice}, pid={curMusePid})");
                        }
                    }
                }

                string nextActivePath = OutputDetector.ClassifyActivePath(outSnap, sinkSnap);
                bool pathChanged = nextActivePath != activePath;

                // Read live SW input channels from writable rw-p scratch cell while mmpcmsink is open (cleared when closed).
                // Throttle retries when null (>= 2 s) and steady-state refreshes (>= 5 s) to avoid hammering /proc/<musePid>/mem mmap_lock!
                uint curMmfBase, curSwChAddr;
                lock (stateLock) { curMmfBase = mmfBase; curSwChAddr = swChAddr; }
                if (!sinkSnap.MmpcmOpen || curMusePid <= 1 || (curMmfBase == 0 && curSwChAddr == 0))
                {
                    cachedSwCh = null;
                }
                else if (sinkChanged || cfgChanged ||
                         (!cachedSwCh.HasValue && (tickNowUtc - lastSwChReadUtc).TotalMilliseconds >= 2000) ||
                         (cachedSwCh.HasValue && (tickNowUtc - lastSwChReadUtc).TotalMilliseconds >= 5000))
                {
                    lastSwChReadUtc = tickNowUtc;
                    cachedSwCh = MusePatcher.ReadSwChannels(curMusePid, curMmfBase, curSwChAddr);
                }
                int? curSwCh = cachedSwCh;

                // Update opt-in HW 3D Spatial Audio bridge strictly OUTSIDE stateLock (0 alloc / 0 work when 'off')
                // Run BEFORE live HDR update so newly created /dev/shm/vab_es_ring & live earc_state==7 immediately propagate into HDR+0x78..0x83!
                SpatialBridgeSnapshot nextSpatial;
                if (spatialCtrl == null && string.Equals(cfgSnap.HwSpatialMode, "off", StringComparison.OrdinalIgnoreCase))
                {
                    nextSpatial = SpatialBridgeSnapshot.Disabled;
                }
                else
                {
                    spatialCtrl ??= new SpatialBridgeController();
                    nextSpatial = spatialCtrl.Update(cfgSnap, outSnap, nativeSinkActive: sinkSnap.MmpcmOpen || sinkSnap.HwComprOpen);
                }
                string spFp = nextSpatial.Fingerprint();
                bool spatialChanged = spFp != lastSpatialFp;
                if (spatialChanged) lastSpatialFp = spFp;
                bool curSpatialRingReady = spatialCtrl?.IsRingReady == true;
                bool spatialRingChanged = curSpatialRingReady != lastSpatialRingReady;
                if (spatialRingChanged) lastSpatialRingReady = curSpatialRingReady;

                // Push live HDR update BEFORE TvDspGuard.Update() when already patched so SW DSP / HW spatial switches in <2 ms
                // instead of waiting ~500 ms for synchronous TV D-Bus AVOC calls!
                bool hdrUpdatedEarly = false;
                if (cfgEnabled && curMusePid > 1 && curMusePid == trackedPid &&
                    (trackedStart <= 0 || curMuseStart <= 0 || curMuseStart == trackedStart) &&
                    (cfgChanged || outChanged || spatialRingChanged))
                {
                    bool mmpcmReadySnap;
                    DeviceCapabilities? capsSnap;
                    lock (stateLock) { mmpcmReadySnap = mmpcmPatched; capsSnap = deviceCaps; }
                    if (MusePatcher.UpdateLiveHdr(trackedPid, mmfBase, hdrAddr, syms, cfgSnap, plan, mmpcmReadySnap, capsSnap, curSwChAddr > 0 ? curSwChAddr : (uint?)null, curMuseStart, spatialRingReady: curSpatialRingReady))
                    {
                        hdrUpdatedEarly = true;
                        lock (stateLock)
                        {
                            lastMsg = $"hdr-live-updated (output={outSnap.Summary()}, mode={cfgSnap.SoundMode}, dsp={plan.Reason}, outMode={plan.OutputMode}, spatial={cfgSnap.HwSpatialMode}:{(curSpatialRingReady ? "ready" : "off")})";
                            Console.WriteLine($"[audio-bridge] {lastMsg}");
                        }
                    }
                }

                // Update context-aware TV DSP Guard + RAM-only 7-band EQ + 3D Interlock strictly OUTSIDE stateLock
                bool alsaMonitorQuiet = alsaMonitor.IsActive && rawAlsaWake == AlsaWakeKind.None;
                var nextGuard = TvDspGuard.Update(cfgSnap, outSnap, plan, sinkSnap, swChannels: curSwCh, alsaMonitorQuiet: alsaMonitorQuiet, hwSpatialV2bActive: spatialCtrl?.IsV2bActive == true);
                bool isNightAgcCfg = cfgSnap.Enabled &&
                    cfgSnap.SoundMode == "night" &&
                    cfgSnap.TvDspGuardMode != "off" &&
                    cfgSnap.NightStyle != "gentle";
                bool nextNightAgcEver = isNightAgcCfg &&
                    (nightAgcEverEngaged || nextGuard.NightActive || (nextGuard.Engaged && nextGuard.AutoVolActive));
                bool nightAgcEverChanged = nextNightAgcEver != nightAgcEverEngaged;
                string eqFp = nextGuard.EqBands != null ? string.Join(",", nextGuard.EqBands) : "";
                string gfp = $"{nextGuard.State}|{nextGuard.Mode}|{nextGuard.Detail}|{nextGuard.MmpcmActive}|{nextGuard.NightActive}|{nextNightAgcEver}|{nextGuard.EqActive}|{nextGuard.ThreeDActive}|{nextGuard.AutoVolActive}|{nextGuard.AiBoostActive}|{eqFp}|{nextActivePath}|{curSwCh}|{nextGuard.EventSeq}";
                bool guardChanged = gfp != lastGuardFp || pathChanged || nightAgcEverChanged;
                if (guardChanged) lastGuardFp = gfp;
                if (nextGuard.EventSeq != lastGuardEventSeq)
                {
                    long deltaEvents = nextGuard.EventSeq - lastGuardEventSeq;
                    lastGuardEventSeq = nextGuard.EventSeq;
                    var evs = nextGuard.RecentEvents;
                    if (evs != null && evs.Length > 0)
                    {
                        int newCount = (int)Math.Min(evs.Length, Math.Max(1L, deltaEvents));
                        bool guardMutated = false;
                        for (int ei = evs.Length - newCount; ei < evs.Length; ei++)
                        {
                            string k = evs[ei].Kind;
                            bool isNoop = evs[ei].Detail.EndsWith(" noop", StringComparison.Ordinal);
                            if (k == "interlock" || k == "restore-cancelled" || ((k == "apply" || k == "restore") && !isNoop))
                            {
                                guardMutated = true;
                                break;
                            }
                        }
                        if (guardMutated)
                        {
                            // Invalidate any stale in-flight pre-apply probe and promptly refresh live ALSA telemetry
                            probeEpoch++;
                            lastOutputProbeUtc = DateTime.MinValue;
                        }
                    }
                }
                // Update opt-in HDMI-IN -> eARC passthrough strictly OUTSIDE stateLock ([H6]: 0 alloc / 0 work when OFF)
                HdmiPassthroughSnapshot nextHdmi;
                if (hdmiCtrl == null && !cfgSnap.HdmiPassthrough)
                {
                    nextHdmi = HdmiPassthroughSnapshot.Disabled;
                }
                else
                {
                    hdmiCtrl ??= new HdmiPassthroughController();
                    nextHdmi = hdmiCtrl.Update(
                        cfgSnap, outSnap, sinkSnap, nextActivePath, tickNowUtc,
                        onBeforeBlockingWork: preSnap =>
                        {
                            lock (stateLock)
                            {
                                activePath = nextActivePath;
                                lastSwChannels = curSwCh;
                                guardSnap = nextGuard;
                                hdmiSnap = preSnap;
                                WriteStatusUnlocked();
                            }
                        },
                        isStopping: () => stopScope.IsCancellationRequested);
                }
                bool hdmiChanged = !ReferenceEquals(nextHdmi, hdmiSnap) || spatialChanged;
                lock (stateLock)
                {
                    activePath = nextActivePath;
                    lastSwChannels = curSwCh;
                    nightAgcEverEngaged = nextNightAgcEver;
                    guardSnap = nextGuard;
                    hdmiSnap = nextHdmi;
                    spatialSnap = nextSpatial;
                }

                if (!cfgEnabled)
                {
                    waitingMmfPid = 0;
                    waitingMmfStart = -1;
                    string targetState = ResolveDisabledWatchState(cfgSnap.HdmiPassthrough);
                    bool needBypass;
                    bool needRestore;
                    lock (stateLock)
                    {
                        needBypass = patchedPid != 0 || state != targetState || guardChanged || hdmiChanged || telChanged || cfgChanged;
                        needRestore = curMusePid > 1 && (corePatched || MusePatcher.HasAppliedPlanForPid(curMusePid));
                    }
                    if (needBypass)
                    {
                        PatchRestoreResult? rr = needRestore ? MusePatcher.RestoreToStock(curMusePid) : null;
                        lock (stateLock)
                        {
                            patchedPid = 0; patchedMuseStart = -1; mmfBase = 0; hdrAddr = 0; swChAddr = 0; syms = null; mmpcmPatched = false; corePatched = false; otaBlocked = false;
                            state = targetState;
                            lastMsg = rr == null
                                ? (cfgSnap.HdmiPassthrough ? "hdmi-passthrough-only (muse-server untouched)" : "disabled-by-config")
                                : (rr.Ok ? targetState + " (" + rr.Message + ")" : rr.Message);
                            WriteStatusUnlocked();
                        }
                    }
                }
                else if (curMusePid <= 1)
                {
                    waitingMmfPid = 0;
                    waitingMmfStart = -1;
                    lock (stateLock)
                    {
                        if (patchedPid != 0 || state != "waiting-muse-server" || guardChanged || hdmiChanged || telChanged || cfgChanged)
                        {
                            patchedPid = 0; patchedMuseStart = -1; mmfBase = 0; hdrAddr = 0; syms = null; mmpcmPatched = false; corePatched = false;
                            state = "waiting-muse-server";
                            lastMsg = "muse-server not running";
                            WriteStatusUnlocked();
                        }
                    }
                }
                else if (curMusePid != trackedPid || (trackedStart > 0 && curMuseStart > 0 && curMuseStart != trackedStart))
                {
                    // Lightweight gate while waiting for libmmfplayer.so + libgstffmpeg.so to map after muse-server respawn:
                    // avoids calling ProbeDeviceCapabilities() (libavcodec.so full read + ALSA/D-Bus HAL calls) 4x/sec while idle.
                    if (waitingMmfPid == curMusePid && waitingMmfStart == curMuseStart)
                    {
                        if (!MusePatcher.AreCoreMuseMapsReady(curMusePid))
                        {
                            try { WaitHandle.WaitAny(mainWaitHandles, 250); } catch { }
                            continue;
                        }
                        waitingMmfPid = 0;
                        waitingMmfStart = -1;
                    }

                    // New muse-server PID or recycled PID after respawn
                    bool wasPreviouslyPatched = trackedPid != 0;
                    lock (stateLock) { mmpcmPatched = false; }
                    var probedCaps = MusePatcher.ProbeDeviceCapabilities(curMusePid, out var probedMaps);
                    lock (stateLock) { deviceCaps = probedCaps; }
                    if (probedCaps.PatchMode == "tv-dsp-only")
                    {
                        bool transientNotMapped = string.Equals(probedCaps.FailClosedReason, "libmmfplayer-not-mapped", StringComparison.Ordinal);
                        lock (stateLock)
                        {
                            if (transientNotMapped)
                            {
                                // Transient cold-respawn race: muse-server has not mapped libmmfplayer.so yet.
                                // Do NOT latch patchedPid; gate future ticks cheaply with AreCoreMuseMapsReady!
                                waitingMmfPid = curMusePid;
                                waitingMmfStart = curMuseStart;
                                bool changed = state != "waiting-mmfplayer";
                                patchedPid = 0;
                                patchedMuseStart = -1;
                                corePatched = false;
                                mmpcmPatched = false;
                                otaBlocked = false;
                                state = "waiting-mmfplayer";
                                lastMsg = $"waiting for libmmfplayer.so to map in muse-server pid={curMusePid}";
                                if (changed)
                                {
                                    Console.WriteLine($"[audio-bridge] {lastMsg}");
                                    WriteStatusUnlocked();
                                }
                            }
                            else
                            {
                                patchedPid = curMusePid;
                                patchedMuseStart = curMuseStart;
                                corePatched = false;
                                mmpcmPatched = false;
                                otaBlocked = false;
                                state = "tv-dsp-only";
                                lastMsg = $"tv-dsp-only ({probedCaps.Arch}: {probedCaps.FailClosedReason})";
                                lastCfgFp = cfgSnap.Fingerprint();
                                lastOutFp = outSnap.Fingerprint();
                                lastTelFp = outSnap.TelemetryFingerprint();
                                lastNonSceneTelFp = outSnap.NonSceneTelemetryFingerprint();
                                Console.WriteLine($"[audio-bridge] fail-closed tv-dsp-only pid={curMusePid}: {lastMsg}");
                                WriteStatusUnlocked();
                            }
                        }
                    }
                    else
                    {
                    var ar = MusePatcher.ApplyAll(curMusePid, cfgSnap, plan, out mmfBase, out hdrAddr, out syms, probedCaps, preParsedMaps: probedMaps, spatialRingReady: curSpatialRingReady);
                    if (ar.Ok)
                    {
                        waitingMmfPid = 0;
                        waitingMmfStart = -1;
                        lock (stateLock)
                        {
                            if (wasPreviouslyPatched) reapplyCount++;
                            patchedPid = curMusePid;
                            patchedMuseStart = curMuseStart;
                            swChAddr = ar.SwChRuntimeAddr;
                            firmwareProfile = ar.FirmwareId;
                            discoveryMode = ar.DiscoveryMode;
                            corePatched = true;
                            mmpcmPatched = ar.MmpcmPatched;
                            otaBlocked = false;
                            state = "active";
                            lastMsg = $"{ar.Message} (fw={ar.FirmwareId}, patches={ar.AppliedCount}, mmpcm={mmpcmPatched}, dsp={plan.Reason})";
                            lastCfgFp = cfgSnap.Fingerprint();
                            lastOutFp = outSnap.Fingerprint();
                            lastTelFp = outSnap.TelemetryFingerprint();
                            lastNonSceneTelFp = outSnap.NonSceneTelemetryFingerprint();
                            Console.WriteLine($"[audio-bridge] patched muse-server pid={curMusePid}: {lastMsg}");
                            WriteStatusUnlocked();
                        }
                        if (!ar.MmpcmPatched)
                        {
                            try { mmpcmWakeEvent.Set(); } catch { }
                        }
                        // Compact & return one-time startup buffers (ELF/Capabilities/JSON) to OS immediately
                        try
                        {
                            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                        }
                        catch { }
                    }
                    else if (!ar.OtaBlocked && string.Equals(ar.Message, "muse-maps-missing", StringComparison.Ordinal))
                    {
                        waitingMmfPid = curMusePid;
                        waitingMmfStart = curMuseStart;
                        lock (stateLock)
                        {
                            bool changed = state != "waiting-mmfplayer";
                            state = "waiting-mmfplayer";
                            lastMsg = $"waiting for core muse-server maps pid={curMusePid}";
                            if (changed)
                            {
                                Console.WriteLine($"[audio-bridge] {lastMsg}");
                                WriteStatusUnlocked();
                            }
                        }
                    }
                    else
                    {
                        lock (stateLock)
                        {
                            otaBlocked = ar.OtaBlocked;
                            if (ar.OtaBlocked)
                            {
                                // Fail-closed into safe tv-dsp-only without spin-retrying (zero /proc/pid/mem writes)
                                patchedPid = curMusePid;
                                patchedMuseStart = curMuseStart;
                                corePatched = false;
                                mmpcmPatched = false;
                                state = "tv-dsp-only";
                                if (deviceCaps != null)
                                {
                                    deviceCaps.PatchMode = "tv-dsp-only";
                                    deviceCaps.FailClosedReason = ar.Message;
                                    deviceCaps.CoreUnlock = false;
                                    deviceCaps.LiveDspTier1 = false;
                                    deviceCaps.MmpcmS24Align = false;
                                    deviceCaps.TrackCap32 = false;
                                    deviceCaps.Fingerprint = deviceCaps.BuildFingerprintSummary();
                                }
                                lastCfgFp = cfgSnap.Fingerprint();
                                lastOutFp = outSnap.Fingerprint();
                                lastTelFp = outSnap.TelemetryFingerprint();
                                lastNonSceneTelFp = outSnap.NonSceneTelemetryFingerprint();
                            }
                            else
                            {
                                state = "error";
                            }
                            lastMsg = ar.Message;
                            Console.Error.WriteLine($"[audio-bridge] patch refused/failed pid={curMusePid}: {lastMsg}");
                            WriteStatusUnlocked();
                        }
                    }
                    }
                }
                else
                {
                    bool wroteStatus = false;
                    if (!hdrUpdatedEarly && (cfgChanged || outChanged || spatialRingChanged))
                    {
                        bool mmpcmReadySnap;
                        DeviceCapabilities? capsSnap;
                        lock (stateLock) { mmpcmReadySnap = mmpcmPatched; capsSnap = deviceCaps; }
                        if (MusePatcher.UpdateLiveHdr(trackedPid, mmfBase, hdrAddr, syms, cfgSnap, plan, mmpcmReadySnap, capsSnap, curSwChAddr > 0 ? curSwChAddr : (uint?)null, curMuseStart, spatialRingReady: curSpatialRingReady))
                        {
                            lock (stateLock)
                            {
                                lastMsg = $"hdr-live-updated (output={outSnap.Summary()}, mode={cfgSnap.SoundMode}, dsp={plan.Reason}, outMode={plan.OutputMode})";
                                Console.WriteLine($"[audio-bridge] {lastMsg}");
                                WriteStatusUnlocked();
                                wroteStatus = true;
                            }
                        }
                    }
                    bool sceneOnlyTelChange = telChanged && !nonSceneTelChanged && !hdrUpdatedEarly && !guardChanged && !hdmiChanged && !cfgChanged && !outChanged;
                    bool shouldWriteTelemetry = telChanged && (!sceneOnlyTelChange || (tickNowUtc - lastStatusWriteUtc).TotalMilliseconds >= 5000);
                    if (!wroteStatus && (hdrUpdatedEarly || guardChanged || hdmiChanged || shouldWriteTelemetry || cfgChanged || outChanged))
                    {
                        WriteStatus();
                    }
                }

                // [CM2]: Unified deadline-driven wait calculation (eliminates 4 Hz 250 ms spin during 15 s Night hysteresis,
                // 10 s HDMI wake-settle, 1.5 s HTTP boost, and 5 s retry backoffs; ALSA/config/stop events still wake in <1 ms).
                bool urgentFastPoll = parentGoneSinceUtc.HasValue || waitingMmfPid > 1 || alsaCoalescer.HasPendingDsp ||
                    probeTask != null || state == "error" || state == "starting" ||
                    lastOutputProbeUtc == DateTime.MinValue;
                int? deferredAlsaWaitMs = (alsaDecision.HasPendingDeferred && !alsaCoalescer.HasPendingDsp)
                    ? alsaCoalescer.GetNextDeferredWaitMs(tickNowUtc)
                    : (int?)null;
                int loopWaitMs = ComputeLoopWaitMs(
                    tickNowUtc,
                    alsaMonitor.IsActive,
                    mediaActive: prevMmpcmOpen || prevHwComprOpen || activePath != "idle",
                    urgentFastPoll: urgentFastPoll,
                    pendingHttpBoostUtc: pendingHttpBoostUtc,
                    guardWaitMs: TvDspGuard.GetNextWaitMs(tickNowUtc),
                    hdmiWaitMs: hdmiCtrl?.GetNextWaitMs(tickNowUtc),
                    deferredAlsaWaitMs: deferredAlsaWaitMs);

                try
                {
                    WaitHandle.WaitAny(mainWaitHandles, loopWaitMs);
                }
                catch { }
            }
        }
        finally
        {
            try { cfgWatcher?.Dispose(); } catch { }
            try { stopScope.Cancel(); } catch { }
            try { alsaMonitor.SignalStop(); } catch { }
            try { openMonitor.SignalStop(); } catch { }
            try { mmpcmWakeEvent.Set(); } catch { }
            // [SG2]: Shared 1500 ms deadline across parallel thread/task teardown (saves up to 1.8 s under TimeoutStopSec=8s).
            DateTime joinDeadlineUtc = DateTime.UtcNow.AddMilliseconds(1500);
            bool alsaJoined = true;
            if (alsaThread != null)
            {
                int remMs = Math.Max(0, (int)(joinDeadlineUtc - DateTime.UtcNow).TotalMilliseconds);
                try { alsaJoined = alsaThread.Join(remMs); } catch { alsaJoined = false; }
            }
            if (alsaJoined)
            {
                try { alsaMonitor.Dispose(); } catch { }
                try { alsaWakeEvent.Dispose(); } catch { }
            }
            bool mmpcmJoined = true;
            {
                int remMs = Math.Max(0, (int)(joinDeadlineUtc - DateTime.UtcNow).TotalMilliseconds);
                try { mmpcmJoined = mmpcmThread.Join(remMs); } catch { mmpcmJoined = false; }
            }
            if (mmpcmJoined)
            {
                try { openMonitor.Dispose(); } catch { }
                try { mmpcmWakeEvent.Dispose(); } catch { }
            }
            if (probeTask != null && !probeTask.IsCompleted)
            {
                int remMs = Math.Min(300, Math.Max(0, (int)(joinDeadlineUtc - DateTime.UtcNow).TotalMilliseconds));
                if (remMs > 0)
                {
                    try { probeTask.Wait(remMs); } catch { }
                }
            }
            int targetPid;
            bool shouldRestore;
            lock (stateLock)
            {
                targetPid = patchedPid > 1 ? patchedPid : MusePatcher.FindMuseServerPid();
                shouldRestore = targetPid > 1 && (corePatched || MusePatcher.HasAppliedPlanForPid(targetPid));
            }
            // [H2]: If opt-in HDMI passthrough was active, run its independent teardown (vab_lp/vab_edid + 600 ms
            // EdidTask settle) in parallel with MusePatcher.RestoreToStock + TvDspGuard.RestoreUnconditional to stay
            // comfortably inside TimeoutStopSec=8s / STOP_BUDGET_MS=9000ms. Pre-read pmState/srcType on main thread.
            Task<bool>? hdmiRestoreTask = null;
            if (hdmiCtrl != null && hdmiCtrl.NeedsRestore)
            {
                int? prePm = OutputDetector.TryGetPmState();
                int? preSrc = OutputDetector.TryGetSourceType();
                var ctrlToRestore = hdmiCtrl;
                hdmiRestoreTask = Task.Run(() =>
                {
                    try { return ctrlToRestore.RestoreAll(prePm, preSrc); }
                    catch { return false; }
                });
            }
            bool restoreOk = true;
            if (shouldRestore)
            {
                try
                {
                    var rr = MusePatcher.RestoreToStock(targetPid);
                    restoreOk = rr.Ok;
                    lock (stateLock)
                    {
                        state = rr.Ok ? "restored-stock" : "restore-error";
                        lastMsg = rr.Message;
                        Console.WriteLine($"[audio-bridge] teardown restore pid={targetPid}: {rr.Message}");
                    }
                }
                catch (Exception ex)
                {
                    restoreOk = false;
                    lock (stateLock)
                    {
                        state = "restore-error";
                        lastMsg = ex.Message;
                    }
                }
            }
            else
            {
                lock (stateLock) { state = "stopped"; }
            }
            bool dspRestored = false;
            try { dspRestored = TvDspGuard.RestoreUnconditional(); } catch { }
            try { spatialCtrl?.Dispose(); } catch { }
            bool hdmiRestored = true;
            if (hdmiRestoreTask != null)
            {
                try { hdmiRestored = hdmiRestoreTask.GetAwaiter().GetResult(); } catch { hdmiRestored = false; }
            }
            VerifyStockReport? stopVerify = null;
            try
            {
                int verifyPid = targetPid > 1 ? targetPid : MusePatcher.FindMuseServerPid();
                stopVerify = BuildVerifyStockReport(verifyPid, "watcher-stop");
                PersistVerifyStockReport(stopVerify);
                Console.WriteLine($"[audio-bridge] post-stop verify pid={stopVerify.MusePid}: ok={stopVerify.Ok} diskFw={stopVerify.FirmwareDiskOk} allRxpStock={stopVerify.AllRxpStock} hdmiEdidHookLoaded={stopVerify.HdmiEdidHookLoaded}");
            }
            catch { }
            bool verifyClean = !shouldRestore || (stopVerify != null && stopVerify.AllRxpStock);
            bool hdmiClean = stopVerify == null || !stopVerify.HdmiEdidHookLoaded;
            if (restoreOk && dspRestored && hdmiRestored && verifyClean && hdmiClean)
            {
                try { File.WriteAllText(CLEAN_STOP_SENTINEL, "ok\n"); } catch { }
            }
            try { NativeAlsa.Close(); } catch { }
            try { NativeAvoc.Close(); } catch { }
            TvDspGuardSnapshot? finalGuard = null;
            try { finalGuard = TvDspGuard.GetSnapshot(); } catch { }
            lock (stateLock)
            {
                if (finalGuard != null) guardSnap = finalGuard;
                hdmiSnap = hdmiCtrl?.Snapshot ?? HdmiPassthroughSnapshot.Disabled;
                patchedPid = 0;
                patchedMuseStart = -1;
                mmfBase = 0;
                hdrAddr = 0;
                syms = null;
                corePatched = false;
                mmpcmPatched = false;
                WriteStatusUnlocked();
            }
            stopScope.MarkTeardownComplete();
        }
        return 0;
    }

    internal sealed class WatchShutdownScope : IDisposable
    {
        private readonly CancellationTokenSource _stopCts = new();
        private readonly ManualResetEventSlim _teardownDone = new(false);
        private readonly List<IDisposable> _posixRegs;
        private readonly ConsoleCancelEventHandler _cancelHandler;
        private readonly EventHandler _exitHandler;
        private readonly Action<System.Runtime.Loader.AssemblyLoadContext> _unloadingHandler;
        private readonly Action<string>? _onStopRequested;
        private int _stopRequested;
        private int _teardownCompleted;
        private int _handlersDetached;
        private int _disposed;

        public bool IsCancellationRequested => Volatile.Read(ref _stopRequested) != 0;
        public WaitHandle WaitHandle => _stopCts.Token.WaitHandle;
        public int PosixRegistrationCount => _posixRegs.Count;

        public WatchShutdownScope(Action<string>? onStopRequested = null, bool registerProcessHooks = true)
        {
            _onStopRequested = onStopRequested;
            _cancelHandler = (_, e) => { e.Cancel = true; RequestStop("SIGINT"); };
            _exitHandler = (_, _) => HandleProcessShutdown("ProcessExit");
            _unloadingHandler = _ => HandleProcessShutdown("ALCUnloading");
            if (registerProcessHooks)
            {
                _posixRegs = RegisterPosixSignals(RequestStop);
                Console.CancelKeyPress += _cancelHandler;
                AppDomain.CurrentDomain.ProcessExit += _exitHandler;
                System.Runtime.Loader.AssemblyLoadContext.Default.Unloading += _unloadingHandler;
            }
            else
            {
                _posixRegs = new List<IDisposable>();
            }
        }

        public void RequestStop(string why)
        {
            Volatile.Write(ref _stopRequested, 1);
            if (Volatile.Read(ref _teardownCompleted) != 0 || Volatile.Read(ref _disposed) != 0) return;
            try { _stopCts.Cancel(); } catch { }
            try { _onStopRequested?.Invoke(why); } catch { }
        }

        public void Cancel()
        {
            Volatile.Write(ref _stopRequested, 1);
            if (Volatile.Read(ref _disposed) != 0) return;
            try { _stopCts.Cancel(); } catch { }
        }

        internal void HandleProcessShutdown(string why, int waitTimeoutMs = 6000)
        {
            if (Volatile.Read(ref _teardownCompleted) != 0 || Volatile.Read(ref _disposed) != 0) return;
            RequestStop(why);
            if (Volatile.Read(ref _teardownCompleted) != 0 || Volatile.Read(ref _disposed) != 0) return;
            try { _teardownDone.Wait(waitTimeoutMs); } catch (ObjectDisposedException) { } catch { }
        }

        public void MarkTeardownComplete()
        {
            Volatile.Write(ref _stopRequested, 1);
            Volatile.Write(ref _teardownCompleted, 1);
            DetachHandlers();
            try { _teardownDone.Set(); } catch { }
        }

        private void DetachHandlers()
        {
            if (Interlocked.Exchange(ref _handlersDetached, 1) != 0) return;
            try { Console.CancelKeyPress -= _cancelHandler; } catch { }
            try { AppDomain.CurrentDomain.ProcessExit -= _exitHandler; } catch { }
            try { System.Runtime.Loader.AssemblyLoadContext.Default.Unloading -= _unloadingHandler; } catch { }
            foreach (var reg in _posixRegs) { try { reg.Dispose(); } catch { } }
        }

        public void Dispose()
        {
            MarkTeardownComplete();
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _teardownDone.Dispose(); } catch { }
            try { _stopCts.Dispose(); } catch { }
        }
    }

    private sealed class PosixSignalBridge<TCtx>
    {
        private readonly Action<TCtx, bool> _setCancel;
        private readonly Action<string> _requestStop;
        private readonly string _signalName;

        public PosixSignalBridge(Action<TCtx, bool> setCancel, Action<string> requestStop, string signalName)
        {
            _setCancel = setCancel;
            _requestStop = requestStop;
            _signalName = signalName;
        }

        public void Handle(TCtx ctx)
        {
            try
            {
                _setCancel(ctx, true);
                _requestStop(_signalName);
            }
            catch { }
        }
    }

    internal static (Type? RegType, Type? SigEnum, Type? CtxType) ResolvePosixSignalTypes()
    {
        static Type? Find(string fullName) =>
            Type.GetType($"{fullName}, System.Runtime.InteropServices")
            ?? Type.GetType($"{fullName}, System.Private.CoreLib")
            ?? Type.GetType($"{fullName}, System.Runtime.InteropServices.RuntimeInformation")
            ?? Type.GetType($"{fullName}, System.Runtime");

        return (
            Find("System.Runtime.InteropServices.PosixSignalRegistration"),
            Find("System.Runtime.InteropServices.PosixSignal"),
            Find("System.Runtime.InteropServices.PosixSignalContext"));
    }

    private static List<IDisposable> RegisterPosixSignals(Action<string> requestStop)
    {
        var list = new List<IDisposable>();
        try
        {
            var (regType, sigEnum, ctxType) = ResolvePosixSignalTypes();
            if (regType == null || sigEnum == null || ctxType == null) return list;

            var actionType = typeof(Action<>).MakeGenericType(ctxType);
            var createMethod = regType.GetMethod("Create", new[] { sigEnum, actionType });
            var cancelSetter = ctxType.GetProperty("Cancel")?.GetSetMethod();
            if (createMethod == null || cancelSetter == null) return list;

            var setCancelType = typeof(Action<,>).MakeGenericType(ctxType, typeof(bool));
            var setCancelDel = Delegate.CreateDelegate(setCancelType, cancelSetter);
            var bridgeType = typeof(PosixSignalBridge<>).MakeGenericType(ctxType);
            var handleMethod = bridgeType.GetMethod("Handle");
            if (handleMethod == null) return list;

            foreach (var name in new[] { "SIGTERM", "SIGINT" })
            {
                object sigVal = Enum.Parse(sigEnum, name);
                object? bridge = Activator.CreateInstance(bridgeType, setCancelDel, requestStop, name);
                if (bridge == null) continue;
                var del = Delegate.CreateDelegate(actionType, bridge, handleMethod);
                if (createMethod.Invoke(null, new[] { sigVal, del }) is IDisposable disp)
                    list.Add(disp);
            }
        }
        catch { }
        return list;
    }

    private static DspConfig LoadConfig(string path, ref string lastRaw)
    {
        var reloaded = TryReloadConfig(path, ref lastRaw);
        if (reloaded != null) return reloaded;
        var def = new DspConfig();
        def.Clamp();
        return def;
    }

    private static DspConfig? TryReloadConfig(string path, ref string lastRaw)
    {
        try
        {
            if (File.Exists(path))
            {
                string raw = File.ReadAllText(path);
                if (raw == lastRaw) return null;
                var loaded = JsonSerializer.Deserialize<DspConfig>(raw, JsonOpts);
                if (loaded != null)
                {
                    lastRaw = raw;
                    loaded.Clamp();
                    return loaded;
                }
            }
        }
        catch { }
        return null;
    }

#if DEV_CLI
    // Minimal on-TV smoke playback verifier using signed libcapi-media-player.so.0 (only when --smoke-play is explicitly invoked)
    [DllImport("libcapi-media-player.so.0")] private static extern int player_create(out IntPtr player);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_set_uri(IntPtr player, string uri);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_prepare(IntPtr player);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_start(IntPtr player);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_pause(IntPtr player);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_stop(IntPtr player);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_unprepare(IntPtr player);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_destroy(IntPtr player);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_get_play_position(IntPtr player, out int ms);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_set_play_position(IntPtr player, int ms, bool accurate, IntPtr cb, IntPtr userData);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_get_audio_stream_info(IntPtr player, out int rate, out int ch, out int br);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_get_codec_info(IntPtr player, out IntPtr acodec, out IntPtr vcodec);
    [DllImport("libcapi-media-player.so.0")] private static extern int player_select_track(IntPtr player, int type, int index);
    [DllImport("libglib-2.0.so.0")] private static extern void g_free(IntPtr p);

    private static int RunSmokePlay(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("Usage: --smoke-play <uri> [playMs] [trackIdx]"); return 2; }
        string uri = args[1];
        int playMs = args.Length > 2 && int.TryParse(args[2], out int m) ? m : 3000;
        int trackIdx = args.Length > 3 && int.TryParse(args[3], out int ti) ? ti : -1;
        bool pauseSeekTest = args.Any(a => a == "--pause-seek");

        int rcCreate = player_create(out IntPtr pl);
        if (rcCreate != 0)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, step = "create", rc = rcCreate }, JsonOpts));
            return 1;
        }
        try
        {
            player_set_uri(pl, uri);
            var sw = Stopwatch.StartNew();
            int rp = player_prepare(pl);
            sw.Stop();
            int rs = rp == 0 ? player_start(pl) : -1;
            int p1 = 0, p2 = 0, pPause = -1, pSeek = -1;
            if (rp == 0 && rs == 0)
            {
                if (trackIdx >= 0)
                {
                    Thread.Sleep(500);
                    player_select_track(pl, 1, trackIdx);
                }
                Thread.Sleep(400);
                player_get_play_position(pl, out p1);
                Thread.Sleep(playMs);
                player_get_play_position(pl, out p2);
                if (pauseSeekTest)
                {
                    player_pause(pl);
                    Thread.Sleep(350);
                    player_get_play_position(pl, out pPause);
                    player_set_play_position(pl, Math.Max(1000, pPause / 2), false, IntPtr.Zero, IntPtr.Zero);
                    Thread.Sleep(400);
                    player_start(pl);
                    Thread.Sleep(700);
                    player_get_play_position(pl, out pSeek);
                }
            }
            player_get_audio_stream_info(pl, out int sr, out int ch, out int br);
            player_get_codec_info(pl, out IntPtr acPtr, out IntPtr vcPtr);
            string ac = acPtr != IntPtr.Zero ? (Marshal.PtrToStringAnsi(acPtr) ?? "") : "";
            string vc = vcPtr != IntPtr.Zero ? (Marshal.PtrToStringAnsi(vcPtr) ?? "") : "";
            if (acPtr != IntPtr.Zero) g_free(acPtr);
            if (vcPtr != IntPtr.Zero) g_free(vcPtr);

            if (rp == 0 && rs == 0) player_stop(pl);
            player_unprepare(pl);

            bool ok = rp == 0 && rs == 0 && p2 > p1;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                ok,
                uri,
                prepareRc = rp,
                prepareMs = sw.ElapsedMilliseconds,
                startRc = rs,
                posStartMs = p1,
                posEndMs = p2,
                posDeltaMs = p2 - p1,
                posPauseMs = pPause,
                posAfterSeekMs = pSeek,
                audioCodec = ac,
                videoCodec = vc,
                sampleRate = sr,
                channels = ch,
                bitrate = br
            }, JsonOpts));
            return ok ? 0 : 1;
        }
        finally
        {
            player_destroy(pl);
        }
    }
#endif

    internal static bool ShouldScanMuseServer(bool cfgEnabled, int trackedPid, bool corePatched) =>
        cfgEnabled || trackedPid > 1 || corePatched;

    internal static string ResolveDisabledWatchState(bool hdmiPassthrough) =>
        hdmiPassthrough ? "hdmi-only" : "bypassed-stock";

    internal static string ResolveReportedActivePath(string tvAudioPath, HdmiPassthroughSnapshot hdmiSnap) =>
        (string.Equals(tvAudioPath, "idle", StringComparison.Ordinal) &&
         hdmiSnap.LoopbackActive &&
         string.Equals(hdmiSnap.State, "loopback-active", StringComparison.Ordinal))
            ? "hdmi-earc-loopback"
            : tvAudioPath;

    internal static int ComputeLoopWaitMs(
        DateTime nowUtc,
        bool alsaMonitorActive,
        bool mediaActive,
        bool urgentFastPoll,
        DateTime? pendingHttpBoostUtc,
        int? guardWaitMs,
        int? hdmiWaitMs,
        int? deferredAlsaWaitMs)
    {
        if (urgentFastPoll) return 250;
        int waitMs = mediaActive
            ? (alsaMonitorActive ? 1500 : 250)
            : (alsaMonitorActive ? 2500 : 500);
        if (pendingHttpBoostUtc.HasValue)
        {
            int rem = Math.Max(50, (int)Math.Ceiling((pendingHttpBoostUtc.Value - nowUtc).TotalMilliseconds));
            if (rem < waitMs) waitMs = rem;
        }
        if (guardWaitMs.HasValue && guardWaitMs.Value < waitMs)
            waitMs = Math.Max(50, guardWaitMs.Value);
        if (hdmiWaitMs.HasValue && hdmiWaitMs.Value < waitMs)
            waitMs = Math.Max(50, hdmiWaitMs.Value);
        if (deferredAlsaWaitMs.HasValue && deferredAlsaWaitMs.Value < waitMs)
            waitMs = Math.Max(50, deferredAlsaWaitMs.Value);
        return waitMs;
    }
}
