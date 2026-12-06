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
        if (args.Length == 0 || args[0] == "--self-test")
            return RunSelfTest();

        switch (args[0])
        {
            case "--restore-only":
                return RunRestoreOnly();
            case "--verify-stock":
                return RunVerifyStock();
            case "--watch":
                return RunWatch(args);
            case "--smoke-play":
                return RunSmokePlay(args);
            default:
                Console.Error.WriteLine($"Unknown mode: {args[0]}");
                return 2;
        }
    }

    private static int RunSelfTest()
    {
        void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("SELF-TEST FAIL: " + msg);
        }

        // 1. Verify Trampoline geometry sits inside a single 4 KiB page (0x139000..0x139fff) and < 0x139da8
        Assert(Trampoline.OFF_3B_CODE == 0x1393e0, "OFF_3B_CODE");
        Assert(Trampoline.OFF_3B_CODE + (uint)Trampoline.Code3B.Length <= Trampoline.OFF_3A_CODE, "Code3B overlap");
        Assert(Trampoline.OFF_3A_CODE + (uint)Trampoline.Code3A.Length <= Trampoline.OFF_WAIT_MMPCM_CODE, "Code3A overlap");
        Assert(Trampoline.OFF_WAIT_MMPCM_CODE + (uint)Trampoline.CodeWaitMmpcm.Length <= Trampoline.OFF_INI_CODE, "CodeWaitMmpcm overlap");
        Assert(Trampoline.OFF_INI_CODE + (uint)Trampoline.CodeIni.Length <= Trampoline.OFF_TRACKCAP_CODE, "CodeIni overlap");
        Assert(Trampoline.OFF_TRACKCAP_CODE + (uint)Trampoline.CodeTrackCap.Length <= Trampoline.OFF_TRACKINFOCAP_CODE, "CodeTrackCap overlap");
        Assert(Trampoline.OFF_TRACKINFOCAP_CODE + (uint)Trampoline.CodeTrackInfoCap.Length <= Trampoline.OFF_HDR, "CodeTrackInfoCap overlap");
        Assert(Trampoline.OFF_HDR + (uint)Trampoline.HDR_LEN <= Trampoline.OFF_SETARGDUP_CODE, "HDR/CodeSetArgDup overlap");
        Assert(Trampoline.OFF_SETARGDUP_CODE + (uint)Trampoline.CodeSetArgDup.Length <= Trampoline.OFF_ATTACH_PROBE_CODE, "CodeSetArgDup/AttachProbe overlap");
        Assert(Trampoline.OFF_ATTACH_PROBE_CODE + (uint)Trampoline.AttachProbe.Length <= Trampoline.OFF_PROBE_CODE, "AttachProbe/CodeProbe overlap");
        Assert(Trampoline.OFF_PROBE_CODE + (uint)Trampoline.CodeProbe.Length <= 0x139da8, "0-xref end overflow");
        Assert((Trampoline.OFF_3B_CODE >> 12) == ((Trampoline.OFF_PROBE_CODE + (uint)Trampoline.CodeProbe.Length - 1) >> 12),
            "Entire trampoline + HDR + CodeProbe must fit in single 4 KiB page");
        Assert(Trampoline.OFF_MMPCM_CAVE == 0xba0c, "OFF_MMPCM_CAVE");
        Assert(Trampoline.OFF_MMPCM_CAVE + (uint)Trampoline.MmpcmCave.Length <= Trampoline.OFF_MMPCM_CAVE_END,
            "MmpcmCave must fit strictly inside 0xba0c..0xbdc4");

        // 2. Verify all 27 code patches have matching Expected/Replacement lengths & safe ordering
        var patches = Trampoline.BuildCodePatches();
        Assert(patches.Count == 27, $"Expected 27 patches, got {patches.Count}");
        var labels = new HashSet<string>();
        int idxInfoCap = -1, idxCountCap = -1;
        for (int i = 0; i < patches.Count; i++)
        {
            var p = patches[i];
            Assert(labels.Add(p.Label), $"Duplicate patch label {p.Label}");
            Assert(p.Expected.Length == p.Replacement.Length, $"Length mismatch in {p.Label}");
            Assert(!p.Expected.SequenceEqual(p.Replacement), $"No-op patch {p.Label}");
            if (p.Label == "mmf_hook_track_info_cap") idxInfoCap = i;
            if (p.Label == "mmf_hook_track_cap") idxCountCap = i;
        }
        Assert(idxInfoCap >= 0 && idxCountCap >= 0 && idxInfoCap < idxCountCap,
            "mmf_hook_track_info_cap must precede mmf_hook_track_cap");

        // 3. Verify BuildMixMatrix & BuildDownmixMatrix bounds (strict <= 1.0, row L1 sum <= 1.0, FC ratio)
        string mx6 = Trampoline.BuildMixMatrix(6, 6.0);
        string mx8 = Trampoline.BuildMixMatrix(8, 9.0);
        Assert(mx6.Contains("(float)1.0000") && mx6.Contains("(float)0.5012"), "mx6 +6 dB values");
        Assert(mx8.Contains("(float)1.0000") && mx8.Contains("(float)0.3548"), "mx8 +9 dB values");
        Assert(mx6.Split("<").Length - 2 == 6, "mx6 row count");
        Assert(mx8.Split("<").Length - 2 == 8, "mx8 row count");

        foreach (int ch in new[] { 6, 8 })
        {
            foreach (double dDb in new[] { 0.0, 3.0, 6.0, 9.0 })
            {
                string dmx = Trampoline.BuildDownmixMatrix(ch, dDb);
                Assert(dmx.StartsWith("<<") && dmx.EndsWith(">>"), "downmix wrapper");
                string inner = dmx.Substring(2, dmx.Length - 4);
                string[] rows = inner.Split(">,<");
                Assert(rows.Length == 2, $"downmix row count {ch}");
                double[] sums = new double[2];
                double[][] vals = new double[2][];
                for (int r = 0; r < 2; r++)
                {
                    string[] cols = rows[r].Split(',');
                    Assert(cols.Length == ch, $"downmix col count {ch}");
                    vals[r] = new double[ch];
                    for (int c = 0; c < ch; c++)
                    {
                        double v = double.Parse(cols[c].Replace("(float)", ""), System.Globalization.CultureInfo.InvariantCulture);
                        Assert(v >= 0.0 && v <= 1.0, $"downmix coef out of [0,1]: {v}");
                        vals[r][c] = v;
                        sums[r] += v;
                    }
                    Assert(sums[r] <= 1.00005, $"downmix row {r} L1 sum > 1.0: {sums[r]}");
                }
                double expectedRatio = 0.70710678 * Math.Pow(10.0, dDb / 20.0);
                double actualRatio = vals[0][2] / vals[0][0];
                Assert(Math.Abs(actualRatio - expectedRatio) < 0.002, $"downmix FC/FL ratio ch={ch} d={dDb}: {actualRatio} vs {expectedRatio}");
            }
        }

        // 4. Verify EffectiveDspPlan: TV Speakers vs eARC Bit-Exact vs Keep-DSP vs ExtraDialog vs Night
        var cfg = new DspConfig { Enabled = true, TvParityGainDb = 6.0, DialogBoostDb = 6.0, LimiterEnabled = true, EarcDspMode = "bit-exact", FastRenderingMs = 40 };
        var tvSpk = new AudioOutputState(true, 0, false, false, false, false, false, false);
        var earc  = new AudioOutputState(true, 1, true,  false, false, false, false, true, "MCH PCM", "off", 10);
        var arc   = new AudioOutputState(true, 1, false, true,  false, false, false, true, "PCM", "off", 10);

        var pTv = Trampoline.ComputeEffectiveDsp(cfg, tvSpk);
        Assert(pTv.EnableDsp && Math.Abs(pTv.BaseGainDb - 6.0) < 1e-6 && Math.Abs(pTv.DialogBoostDb - 6.0) < 1e-6 && pTv.LimiterEnabled, "TV speaker Cinema DSP");

        var pEarc = Trampoline.ComputeEffectiveDsp(cfg, earc);
        Assert(!pEarc.EnableDsp && pEarc.Reason == "earc-bit-exact", "eARC bit-exact bypass");

        var pArc = Trampoline.ComputeEffectiveDsp(cfg, arc);
        Assert(!pArc.EnableDsp && pArc.Reason == "external-bit-exact", "ARC bit-exact bypass");

        var unknownOut = new AudioOutputState(false, null, false, false, false, false, false, false);
        var pUnk = Trampoline.ComputeEffectiveDsp(cfg, unknownOut);
        Assert(!pUnk.EnableDsp && pUnk.Reason == "unknown-output-bit-exact", "unknown output must fail-safe to bit-exact");

        cfg.EarcDspMode = "keep-dsp";
        cfg.ExtraDialog = true; // 6 + 3 = 9 dB
        var pKeep = Trampoline.ComputeEffectiveDsp(cfg, earc);
        Assert(pKeep.EnableDsp && Math.Abs(pKeep.BaseGainDb) < 1e-6 && Math.Abs(pKeep.DialogBoostDb - 9.0) < 1e-6, "eARC keep-dsp drops TV parity but keeps dialog + extraDialog");

        var nightCfg = new DspConfig { Enabled = true, TvParityGainDb = 3.0, DialogBoostDb = 3.0, ExtraDialog = true, LimiterEnabled = true, NightMode = true };
        var pNight = Trampoline.ComputeEffectiveDsp(nightCfg, tvSpk);
        Assert(pNight.EnableDsp && Math.Abs(pNight.BaseGainDb - 3.0) < 1e-6 && Math.Abs(pNight.DialogBoostDb - 6.0) < 1e-6 && pNight.Reason == "tv-speakers-night-dsp", "Night + ExtraDialog");

        // 5. Verify fast-rendering clamp & enum defaults
        var badCfg = new DspConfig { FastRenderingMs = 200, TvParityGainDb = 99, DialogBoostDb = -5, OutputMode = "bogus", TvDspGuardMode = "bogus" };
        badCfg.Clamp();
        Assert(badCfg.FastRenderingMs == 80, "fast-rendering clamped to <= 80 ms");
        Assert(Math.Abs(badCfg.TvParityGainDb - 9.0) < 1e-6, "TvParityGainDb clamped to 9");
        Assert(Math.Abs(badCfg.DialogBoostDb) < 1e-6, "DialogBoostDb clamped to 0");
        Assert(badCfg.OutputMode == "auto-mch" && badCfg.TvDspGuardMode == "full", "invalid OutputMode/TvDspGuardMode reset to defaults");

        // 6. Verify Option 2a BuildHdr + BuildInitRegion + seqlock + dithering=0 across Bit-Exact, auto-mch, stereo-downmix
        var syms = new MuseSymbols(
            FnSetArg: 0x71001111u, FnStrdup: 0x72002222u, FnFree: 0x72003333u, FnUsleep: 0x72004444u,
            FnGetStaticPad: 0x71005555u, FnAddProbe: 0x71006666u, FnObjUnref: 0x71007777u,
            FnGetCurrCaps: 0x71008888u, FnCapsGetStruct: 0x71009999u, FnStructGetInt: 0x7100aaaau,
            FnMiniObjUnref: 0x7100bbbbu, FnMalloc0: 0x7200ccccu);
        const uint mmfBase = 0x70010000u;
        const uint hdrAddr = mmfBase + Trampoline.OFF_HDR;

        string ReadCString(byte[] hdrBuf, uint ptr)
        {
            int off = checked((int)(ptr - hdrAddr));
            int end = Array.IndexOf(hdrBuf, (byte)0, off);
            return Encoding.ASCII.GetString(hdrBuf, off, end - off);
        }

        cfg.EarcDspMode = "bit-exact";
        cfg.ExtraDialog = false;
        cfg.DialogBoostDb = 9.0;
        byte[] hdr = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, cfg, pTv, mmpcmReady: false, hdrSeq: 4u);
        Assert(hdr.Length == Trampoline.HDR_LEN, "HDR length");
        Assert(BitConverter.ToUInt32(hdr, 0x04) == 1u, "runCode3B == 1");
        Assert(BitConverter.ToUInt32(hdr, 0x08) == 4u, "creates == 4 for Option 2a");
        Assert(BitConverter.ToUInt32(hdr, 0x0c) == 4u, "staticProps == 4 (slot9, slot17, slot15 dithering=0, slot16)");
        Assert(BitConverter.ToUInt32(hdr, 0x20) >= hdrAddr + 0x108u, "mx6Ptr valid");
        Assert(BitConverter.ToUInt32(hdr, 0x24) >= hdrAddr + 0x108u, "mx8Ptr valid");
        Assert(BitConverter.ToUInt32(hdr, 0x38) == 1u, "enableIniOverride == 1");
        Assert(BitConverter.ToUInt32(hdr, 0x3c) == 33554432u, "32 MB ring buffer");
        Assert(Math.Abs(BitConverter.ToDouble(hdr, 0x40) - 3000.0) < 1e-6, "3000.0 ms buffering time");
        Assert(Encoding.ASCII.GetString(hdr, 0x48, 9) == "mmpcmsink", "pcmSinkName == mmpcmsink");
        Assert(BitConverter.ToUInt32(hdr, 0x54) == 0u, "mmpcmReady == 0 when awaiting");
        Assert(BitConverter.ToUInt32(hdr, 0x88) == syms.FnUsleep, "fnUsleep == 0x72004444");
        Assert(BitConverter.ToUInt32(hdr, 0x8c) == 4u, "hdrSeq == 4");
        Assert(BitConverter.ToUInt32(hdr, 0xf8) == 0u, "outputModeId == 0 for auto-mch");
        Assert(BitConverter.ToUInt32(hdr, 0xfc) == ((mmfBase + Trampoline.OFF_PROBE_CODE) | 1u), "probeFnAddr has Thumb bit");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x100)) == "<>", "emptyMxPtr == <>");
        // Verify PropTable contains slot 15 dithering=0
        bool foundDitherZero = false;
        for (int pIdx = 0; pIdx < 4; pIdx++)
        {
            int pOff = 0x90 + pIdx * 12;
            uint slot = BitConverter.ToUInt32(hdr, pOff);
            string pName = ReadCString(hdr, BitConverter.ToUInt32(hdr, pOff + 4));
            string pVal  = ReadCString(hdr, BitConverter.ToUInt32(hdr, pOff + 8));
            if (slot == 15 && pName == "dithering" && pVal == "0") foundDitherZero = true;
        }
        Assert(foundDitherZero, "Option 2a must explicitly set slot 15 dithering=0");

        // 6b. Option 2a Bit-Exact: DSP chain STILL instantiated (creates == 4) with volume=1.0, rglimiter enabled=false, mix-matrix=<>, dithering=0
        var bitExactCfg = new DspConfig { Enabled = true, TvParityGainDb = 0.0, DialogBoostDb = 0.0, LimiterEnabled = false, OutputMode = "auto-mch", EarcDspMode = "bit-exact" };
        var pBitExact = Trampoline.ComputeEffectiveDsp(bitExactCfg, earc);
        Assert(!pBitExact.EnableDsp && pBitExact.Reason == "earc-bit-exact", "Bit-Exact plan");
        byte[] hdrBitExact = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, bitExactCfg, pBitExact, mmpcmReady: true, hdrSeq: 2u);
        Assert(BitConverter.ToUInt32(hdrBitExact, 0x04) == 1u, "Option 2a Bit-Exact keeps Code3B active");
        Assert(BitConverter.ToUInt32(hdrBitExact, 0x08) == 4u, "Option 2a Bit-Exact creates all 4 DSP slots");
        Assert(BitConverter.ToUInt32(hdrBitExact, 0x0c) == 4u, "Option 2a Bit-Exact sets 4 staticProps");
        Assert(ReadCString(hdrBitExact, BitConverter.ToUInt32(hdrBitExact, 0x20)) == "<>", "Bit-Exact mx6 == <>");
        Assert(ReadCString(hdrBitExact, BitConverter.ToUInt32(hdrBitExact, 0x24)) == "<>", "Bit-Exact mx8 == <>");
        Assert(ReadCString(hdrBitExact, BitConverter.ToUInt32(hdrBitExact, 0x28)) == "1.000000", "Bit-Exact volDialog == 1.000000");
        Assert(ReadCString(hdrBitExact, BitConverter.ToUInt32(hdrBitExact, 0x2c)) == "1.000000", "Bit-Exact volBase == 1.000000");
        Assert(ReadCString(hdrBitExact, BitConverter.ToUInt32(hdrBitExact, 0xf4)) == "false", "Bit-Exact rglimiter enabled == false");

        // 6c. Option 2a S24LE/Bit-Exact stereo-downmix: creates == 4, slot 9 F32LE channels=2, volume=1.0, rglimiter=false, mx6/mx8 2x6/2x8
        var s24DownCfg = new DspConfig { Enabled = true, TvParityGainDb = 0.0, DialogBoostDb = 0.0, LimiterEnabled = false, OutputMode = "stereo-downmix", EarcDspMode = "bit-exact" };
        var pS24Down = Trampoline.ComputeEffectiveDsp(s24DownCfg, earc);
        byte[] hdrS24Down = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, s24DownCfg, pS24Down, mmpcmReady: true, hdrSeq: 6u);
        Assert(BitConverter.ToUInt32(hdrS24Down, 0x08) == 4u && BitConverter.ToUInt32(hdrS24Down, 0x0c) == 4u, "Option 2a downmix creates=4, props=4");
        Assert(BitConverter.ToUInt32(hdrS24Down, 0xf8) == 1u, "outputModeId == 1 for stereo-downmix");
        Assert(ReadCString(hdrS24Down, BitConverter.ToUInt32(hdrS24Down, 0xec)) == "audio/x-raw,format=F32LE,layout=interleaved,channels=2", "Option 2a downmix slot 9 F32LE ch=2");
        Assert(ReadCString(hdrS24Down, BitConverter.ToUInt32(hdrS24Down, 0x20)).StartsWith("<<"), "downmix mx6 is 2x6");
        Assert(ReadCString(hdrS24Down, BitConverter.ToUInt32(hdrS24Down, 0x24)).StartsWith("<<"), "downmix mx8 is 2x8");
        Assert(ReadCString(hdrS24Down, BitConverter.ToUInt32(hdrS24Down, 0x28)) == "1.000000", "Bit-Exact downmix vol == 1.000000");

        // 6d. F32LE stereo-downmix (+6 dB stereo / +8 dB MCH parity)
        var f32DownCfg = new DspConfig { Enabled = true, TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true, OutputMode = "stereo-downmix" };
        var pF32Down = Trampoline.ComputeEffectiveDsp(f32DownCfg, tvSpk);
        byte[] hdrF32Down = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, f32DownCfg, pF32Down, mmpcmReady: true, hdrSeq: 8u);
        Assert(ReadCString(hdrF32Down, BitConverter.ToUInt32(hdrF32Down, 0x2c)) == "1.995262", "F32LE downmix +6dB stereo parity");
        Assert(ReadCString(hdrF32Down, BitConverter.ToUInt32(hdrF32Down, 0x28)) == "2.511886", "F32LE downmix +8dB MCH parity");
        Assert(ReadCString(hdrF32Down, BitConverter.ToUInt32(hdrF32Down, 0xf4)) == "true", "F32LE downmix limiter true");

        // 6e. Disabled config sets runCode3B == 0 and creates == 0
        var disCfg = new DspConfig { Enabled = false };
        var pDis = Trampoline.ComputeEffectiveDsp(disCfg, tvSpk);
        byte[] hdrDis = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, disCfg, pDis, mmpcmReady: true, hdrSeq: 2u);
        Assert(BitConverter.ToUInt32(hdrDis, 0x04) == 0u && BitConverter.ToUInt32(hdrDis, 0x08) == 0u, "Disabled config sets runCode3B=0, creates=0");

        // 6f. Verify worst-case StringPool headroom (Base=9, Dialog=9, ExtraDialog=true, FR=80, auto-mch)
        var maxStrCfg = new DspConfig
        {
            Enabled = true, TvParityGainDb = 9.0, DialogBoostDb = 9.0, ExtraDialog = true,
            LimiterEnabled = true, OutputMode = "auto-mch", FastRenderingMs = 80
        };
        var pMaxStr = Trampoline.ComputeEffectiveDsp(maxStrCfg, tvSpk);
        byte[] hdrMaxStr = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, maxStrCfg, pMaxStr, mmpcmReady: true, hdrSeq: 10u);
        Assert(hdrMaxStr.Length == Trampoline.HDR_LEN, "Worst-case HDR StringPool must fit inside HDR_LEN");

        byte[] region = Trampoline.BuildInitRegion(hdr);
        Assert(region.Length == Trampoline.REGION_LEN, "Region length");
        Assert(region.AsSpan((int)(Trampoline.OFF_WAIT_MMPCM_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeWaitMmpcm.Length)
            .SequenceEqual(Trampoline.CodeWaitMmpcm), "CodeWaitMmpcm embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_TRACKCAP_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeTrackCap.Length)
            .SequenceEqual(Trampoline.CodeTrackCap), "CodeTrackCap embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_TRACKINFOCAP_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeTrackInfoCap.Length)
            .SequenceEqual(Trampoline.CodeTrackInfoCap), "CodeTrackInfoCap embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_ATTACH_PROBE_CODE - Trampoline.OFF_3B_CODE), Trampoline.AttachProbe.Length)
            .SequenceEqual(Trampoline.AttachProbe), "AttachProbe embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_PROBE_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeProbe.Length)
            .SequenceEqual(Trampoline.CodeProbe), "CodeProbe embedded in InitRegion");

        // 7. Verify OutputDetector parsing + TvDspGuard state transitions + AVOC parsing
        var parsedTv = OutputDetector.Parse(
            "SPK|file/private/sound/feature/SpeakerSelection, value = 0\n" +
            "EARC|  : values=off\nARC|  : values=off\nSYMPH|  : values=off\nWIFI|  : values=0\nBT|  : values=off\n" +
            "SPDIF|; Item #3 'PCM'; Item #7 'MCH PCM';  : values=3\nPT|  : values=off\nSRC|  : values=10");
        Assert(parsedTv.Ok && !parsedTv.ExternalSpeaker && parsedTv.IsStandaloneTvSpeakers && parsedTv.Summary() == "tv-speakers", "Parse TV speakers");
        Assert(parsedTv.SpdifFormat == "PCM" && parsedTv.PassThrough == "off" && parsedTv.MainOutSource == 10, "Parse telemetry PCM/off/10");
        var parsedEarc = OutputDetector.Parse(
            "SPK|file/private/sound/feature/SpeakerSelection, value = 2\nEARC|  : values=on\nARC|  : values=off\n" +
            "SPDIF|; Item #3 'PCM'; Item #7 'MCH PCM';  : values=7\nPT|  : values=on\nSRC|  : values=10");
        Assert(parsedEarc.Ok && parsedEarc.EarcOn && parsedEarc.ExternalSpeaker && !parsedEarc.IsStandaloneTvSpeakers && parsedEarc.Summary() == "earc", "Parse eARC");
        Assert(parsedEarc.SpdifFormat == "MCH PCM" && parsedEarc.PassThrough == "on", "Parse telemetry MCH PCM/on");

        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var trEngage = TvDspGuard.EvaluateTransition(true, TvDspGuardMode.Full, true, 10, new MuseSinkSnapshot(true, false), false, null, t0);
        Assert(trEngage == ("engage", "active", "engaged-mmpcmsink"), "Guard engages on TV speakers + mmpcmsink");
        var trHw = TvDspGuard.EvaluateTransition(true, TvDspGuardMode.Full, true, 10, new MuseSinkSnapshot(false, true), true, null, t0);
        Assert(trHw == ("restore-now", "standby", "standby-hw-codec"), "Guard disengages immediately on HW mmaudiosink");
        var trHold = TvDspGuard.EvaluateTransition(true, TvDspGuardMode.Full, true, 12, new MuseSinkSnapshot(false, false), true, t0, t0.AddMilliseconds(1000));
        Assert(trHold == ("hold", "active", "hysteresis-hold"), "Guard holds during 1.8s pause/seek hysteresis");
        var trExpire = TvDspGuard.EvaluateTransition(true, TvDspGuardMode.Full, true, 12, new MuseSinkSnapshot(false, false), true, t0, t0.AddMilliseconds(1850));
        Assert(trExpire == ("restore-now", "standby", "standby-idle"), "Guard restores after hysteresis expires");
        var trExt = TvDspGuard.EvaluateTransition(true, TvDspGuardMode.Full, false, 10, new MuseSinkSnapshot(true, false), true, null, t0);
        Assert(trExt == ("restore-now", "standby", "standby-external"), "Guard restores on external speaker");
        var trDec1 = TvDspGuard.EvaluateTransition(true, TvDspGuardMode.Full, true, 11, new MuseSinkSnapshot(true, false), true, null, t0);
        Assert(trDec1 == ("restore-now", "standby", "standby-dec1"), "Guard yields on DEC1");

        var avocParsed = TvDspGuard.ParseAvocBatch("SM0=ui 1 0\nSM1=ui 5 0\nAV0=ui 2 0\nAV1=ui 0 0\nAI=ii 1 0\nSCN=  : values=0,17830838,543,0");
        Assert(avocParsed.Sm0Ok && avocParsed.LiveSm == 1 && avocParsed.Sm1Ok && avocParsed.DbSm == 5, "ParseAvocBatch SM");
        Assert(avocParsed.Av0Ok && avocParsed.LiveAv == 2 && avocParsed.Av1Ok && avocParsed.DbAv == 0, "ParseAvocBatch AV");
        Assert(avocParsed.AiOk && avocParsed.DbAi == 1 && avocParsed.LiveScene == 0, "ParseAvocBatch AI/SCN");
        if (File.Exists("/bin/sh"))
        {
            string shOut = OutputDetector.RunShell("echo RUNSHELL_OK", 2000).Trim();
            Assert(shOut == "RUNSHELL_OK", $"OutputDetector.RunShell failed: got '{shOut}'");
            using var mon = new MusePatcher.FileOpenMonitor("/bin/sh");
            Assert(mon.IsActive, "FileOpenMonitor inotify must activate on Linux");
            using (File.OpenRead("/bin/sh")) { }
            Assert(mon.WaitForOpen(500), "FileOpenMonitor must catch open('/bin/sh')");
        }
        else
        {
            using var mon = new MusePatcher.FileOpenMonitor("nonexistent");
            Assert(!mon.IsActive, "FileOpenMonitor must be inactive on non-Linux");
        }

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            selfTest = "PASS",
            patches = patches.Count,
            regionBytes = Trampoline.REGION_LEN,
            hdrBytes = Trampoline.HDR_LEN,
            singlePageHdr = true,
            tier1LiveProbe = true,
            option2a = true
        }, JsonOpts));
        return 0;
    }

    private static int RunRestoreOnly()
    {
        int pid = MusePatcher.FindMuseServerPid();
        var res = MusePatcher.RestoreToStock(pid);
        bool tvDspRestored = TvDspGuard.RestoreUnconditional();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = res.Ok && tvDspRestored,
            musePid = res.MusePid,
            restored = res.RestoredCount,
            total = res.TotalCount,
            tvDspRestored,
            message = res.Message
        }, JsonOpts));
        return (res.Ok && tvDspRestored) ? 0 : 1;
    }

    private static int RunVerifyStock()
    {
        int pid = MusePatcher.FindMuseServerPid();
        var fw = MusePatcher.VerifyFirmwareDiskBaselines();
        var entries = pid > 1 ? MusePatcher.VerifyStockRxp(pid) : new List<RxpVerifyEntry>();
        bool hasMmf = entries.Any(e => e.Library == Trampoline.LIB_MMF);
        bool allMatch = pid <= 1 || (hasMmf && entries.All(e => e.Match));
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = fw.Ok && allMatch,
            musePid = pid,
            firmwareDiskOk = fw.Ok,
            firmwareDetail = fw.Detail,
            allRxpStock = allMatch,
            mappedCount = entries.Count,
            entries
        }, JsonOpts));
        return (fw.Ok && allMatch) ? 0 : 1;
    }

    private static int RunWatch(string[] args)
    {
        int parentPid = 0;
        long parentStart = -1;
        string configPath = "/tmp/vetro-audio-bridge/config.json";
        string statusPath = "/tmp/vetro-audio-bridge/status.json";

        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i] == "--parent-pid" && int.TryParse(args[i + 1], out int pp)) { parentPid = pp; i++; }
            else if (args[i] == "--parent-start" && long.TryParse(args[i + 1], out long ps)) { parentStart = ps; i++; }
            else if (args[i] == "--config") { configPath = args[i + 1]; i++; }
            else if (args[i] == "--status") { statusPath = args[i + 1]; i++; }
        }

        using var stopCts = new CancellationTokenSource();
        void RequestStop(string why)
        {
            Console.WriteLine($"[audio-bridge] stop requested: {why}");
            try { stopCts.Cancel(); } catch { }
        }

        using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; RequestStop("SIGTERM"); });
        using var sigInt  = PosixSignalRegistration.Create(PosixSignal.SIGINT,  ctx => { ctx.Cancel = true; RequestStop("SIGINT"); });

        object stateLock = new();
        int patchedPid = 0;
        long patchedMuseStart = -1;
        uint mmfBase = 0, hdrAddr = 0;
        MuseSymbols? syms = null;
        string lastCfgRaw = "";
        DspConfig cfg = LoadConfig(configPath, ref lastCfgRaw);
        string lastCfgFp = "";
        string lastOutFp = "";
        string lastTelFp = "";
        string lastGuardFp = "";
        bool prevMmpcmOpen = false;
        DateTime lastOutputProbeUtc = DateTime.UtcNow;
        AudioOutputState output = OutputDetector.Probe();
        TvDspGuardSnapshot guardSnap = TvDspGuard.GetSnapshot();
        Task<AudioOutputState>? probeTask = null;
        int reapplyCount = 0;
        bool corePatched = false;
        bool mmpcmPatched = false;
        bool otaBlocked = false;
        string state = "starting";
        string lastMsg = "";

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
                    speakerSelection = output.SpeakerSelection,
                    spdifFormat = output.SpdifFormat,
                    passThrough = output.PassThrough,
                    mainOutSource = output.MainOutSource,
                    effectiveDsp = plan.EnableDsp,
                    effectiveBaseGainDb = plan.BaseGainDb,
                    effectiveDialogBoostDb = plan.DialogBoostDb,
                    effectiveLimiter = plan.LimiterEnabled,
                    effectiveOutputMode = plan.OutputMode,
                    effectiveReason = plan.Reason,
                    nightMode = cfg.NightMode,
                    extraDialog = cfg.ExtraDialog,
                    tvDspGuardMode = cfg.TvDspGuardMode,
                    tvDspGuardState = guardSnap.State,
                    tvDspGuardDetail = guardSnap.Detail,
                    mmpcmActive = guardSnap.MmpcmActive,
                    fastRenderingMs = cfg.FastRenderingMs,
                    vodBufferTuning = cfg.VodBufferTuning,
                    httpMaxRingBufferBytes = cfg.HttpMaxRingBufferBytes,
                    httpBufferingTimeSec = cfg.HttpBufferingTimeSec,
                    configFingerprint = cfg.Fingerprint().ToLowerInvariant(),
                    liveDspSupported = true,
                    message = lastMsg,
                    updatedAtUtc = DateTime.UtcNow.ToString("o")
                }, JsonOpts);
                File.WriteAllText(tmp, json);
                File.Move(tmp, statusPath, true);
            }
            catch { }
        }

        void WriteStatus()
        {
            lock (stateLock) WriteStatusUnlocked();
        }

        using var cfgWakeEvent = new AutoResetEvent(false);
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
                FileSystemEventHandler onCfgFs = (_, _) => { try { cfgWakeEvent.Set(); } catch { } };
                RenamedEventHandler onCfgRen = (_, e) => { if (string.Equals(e.Name, cfgFile, StringComparison.Ordinal)) { try { cfgWakeEvent.Set(); } catch { } } };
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

        using var openMonitor = new MusePatcher.FileOpenMonitor(Trampoline.LIB_MMPCM);
        var mmpcmThread = new Thread(() =>
        {
            while (!stopCts.IsCancellationRequested)
            {
                int targetPid;
                bool shouldWatch;
                uint curHdrAddr;
                lock (stateLock)
                {
                    targetPid = patchedPid;
                    curHdrAddr = hdrAddr;
                    shouldWatch = targetPid > 1 && cfg.Enabled && !mmpcmPatched && !otaBlocked;
                }
                if (!shouldWatch)
                {
                    WaitMs(100, stopCts.Token);
                    continue;
                }

                bool opened = openMonitor.WaitForOpen(100);
                if (stopCts.IsCancellationRequested) break;

                int tries = opened ? 40 : 1;
                for (int t = 0; t < tries && !stopCts.IsCancellationRequested; t++)
                {
                    lock (stateLock)
                    {
                        if (patchedPid != targetPid || !cfg.Enabled || mmpcmPatched || otaBlocked) break;
                        curHdrAddr = hdrAddr;
                    }
                    var mr = MusePatcher.ApplyMmpcmIfMapped(targetPid, curHdrAddr);
                    if (mr.Mapped)
                    {
                        lock (stateLock)
                        {
                            if (patchedPid == targetPid && cfg.Enabled && !mmpcmPatched && !otaBlocked)
                            {
                                if (mr.OtaBlocked)
                                {
                                    otaBlocked = true;
                                    state = "ota-blocked";
                                    lastMsg = mr.Message;
                                    Console.Error.WriteLine($"[audio-bridge] mmpcm patch refused pid={targetPid}: {lastMsg}");
                                    WriteStatusUnlocked();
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
                        break;
                    }
                    if (t + 1 < tries) Thread.Sleep(1);
                }
            }
        }) { IsBackground = true, Name = "mmpcm-watch", Priority = ThreadPriority.AboveNormal };
        mmpcmThread.Start();

        try
        {
            while (!stopCts.IsCancellationRequested)
            {
                // 1. Parent vetrotvapp.svc liveness check (every 250 ms)
                if (parentPid > 1)
                {
                    long curStart = MusePatcher.ReadProcessStartTime(parentPid);
                    if (curStart <= 0 || (parentStart > 0 && curStart != parentStart))
                    {
                        RequestStop($"parent-exited(pid={parentPid})");
                        break;
                    }
                }

                // 2. Reload config JSON by content (safe against coarse tmpfs mtime granularity!)
                bool cfgChanged = false;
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

                // 3. Probe TV output asynchronously every 2.5 s so RunWatch never stalls on vconftool/amixer
                bool outChanged = false;
                bool telChanged = false;
                if (probeTask != null && probeTask.IsCompleted)
                {
                    if (probeTask.IsCompletedSuccessfully)
                    {
                        var probed = probeTask.Result;
                        lock (stateLock)
                        {
                            if (probed.Ok || !output.Ok)
                            {
                                output = probed;
                                string ofp = output.Fingerprint();
                                if (ofp != lastOutFp) { outChanged = true; lastOutFp = ofp; }
                                string tfp = output.TelemetryFingerprint();
                                if (tfp != lastTelFp) { telChanged = true; lastTelFp = tfp; }
                            }
                        }
                    }
                    probeTask = null;
                }
                if (probeTask == null && (DateTime.UtcNow - lastOutputProbeUtc).TotalMilliseconds >= 2500)
                {
                    lastOutputProbeUtc = DateTime.UtcNow;
                    probeTask = Task.Run(OutputDetector.Probe);
                }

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

                var plan = Trampoline.ComputeEffectiveDsp(cfgSnap, outSnap);
                var sinkSnap = (cfgEnabled && curMusePid > 1)
                    ? OutputDetector.ProbeMuseSinks(curMusePid)
                    : new MuseSinkSnapshot(false, false);

                // Refresh output telemetry immediately on mmpcmsink open/close transitions
                if (sinkSnap.MmpcmOpen != prevMmpcmOpen)
                {
                    prevMmpcmOpen = sinkSnap.MmpcmOpen;
                    var freshOut = OutputDetector.Probe();
                    if (freshOut.Ok || !outSnap.Ok)
                    {
                        lock (stateLock)
                        {
                            output = freshOut;
                            outSnap = freshOut;
                            string ofp = output.Fingerprint();
                            if (ofp != lastOutFp) { outChanged = true; lastOutFp = ofp; }
                            string tfp = output.TelemetryFingerprint();
                            if (tfp != lastTelFp) { telChanged = true; lastTelFp = tfp; }
                        }
                        plan = Trampoline.ComputeEffectiveDsp(cfgSnap, outSnap);
                    }
                }

                // Update context-aware TV DSP Guard strictly OUTSIDE stateLock
                var nextGuard = TvDspGuard.Update(cfgSnap, outSnap, plan, sinkSnap);
                string gfp = $"{nextGuard.State}|{nextGuard.Mode}|{nextGuard.Detail}|{nextGuard.MmpcmActive}|{nextGuard.NightActive}";
                bool guardChanged = gfp != lastGuardFp;
                if (guardChanged) lastGuardFp = gfp;
                lock (stateLock) guardSnap = nextGuard;

                if (curMusePid <= 1)
                {
                    lock (stateLock)
                    {
                        if (patchedPid != 0 || state != "waiting-muse-server" || guardChanged || telChanged)
                        {
                            patchedPid = 0; patchedMuseStart = -1; mmfBase = 0; hdrAddr = 0; syms = null; mmpcmPatched = false; corePatched = false;
                            state = "waiting-muse-server";
                            lastMsg = "muse-server not running";
                            WriteStatusUnlocked();
                        }
                    }
                }
                else if (!cfgEnabled)
                {
                    bool needBypass;
                    lock (stateLock)
                    {
                        needBypass = patchedPid != 0 || state != "bypassed-stock" || guardChanged || telChanged;
                    }
                    if (needBypass)
                    {
                        var rr = MusePatcher.RestoreToStock(curMusePid);
                        lock (stateLock)
                        {
                            patchedPid = 0; patchedMuseStart = -1; mmfBase = 0; hdrAddr = 0; syms = null; mmpcmPatched = false; corePatched = false;
                            state = "bypassed-stock";
                            lastMsg = rr.Ok ? "disabled-by-config (" + rr.Message + ")" : rr.Message;
                            WriteStatusUnlocked();
                        }
                    }
                }
                else if (curMusePid != trackedPid || (trackedStart > 0 && curMuseStart > 0 && curMuseStart != trackedStart))
                {
                    // New muse-server PID or recycled PID after respawn
                    bool wasPreviouslyPatched = trackedPid != 0;
                    lock (stateLock) { mmpcmPatched = false; }
                    var ar = MusePatcher.ApplyAll(curMusePid, cfgSnap, plan, out mmfBase, out hdrAddr, out syms);
                    if (ar.Ok)
                    {
                        lock (stateLock)
                        {
                            if (wasPreviouslyPatched) reapplyCount++;
                            patchedPid = curMusePid;
                            patchedMuseStart = curMuseStart;
                            corePatched = true;
                            mmpcmPatched = ar.MmpcmPatched;
                            otaBlocked = false;
                            state = "active";
                            lastMsg = $"{ar.Message} (patches={ar.AppliedCount}, mmpcm={mmpcmPatched}, dsp={plan.Reason})";
                            lastCfgFp = cfgSnap.Fingerprint();
                            lastOutFp = outSnap.Fingerprint();
                            lastTelFp = outSnap.TelemetryFingerprint();
                            Console.WriteLine($"[audio-bridge] patched muse-server pid={curMusePid}: {lastMsg}");
                            WriteStatusUnlocked();
                        }
                    }
                    else
                    {
                        lock (stateLock)
                        {
                            otaBlocked = ar.OtaBlocked;
                            state = ar.OtaBlocked ? "ota-blocked" : "error";
                            lastMsg = ar.Message;
                            Console.Error.WriteLine($"[audio-bridge] patch refused/failed pid={curMusePid}: {lastMsg}");
                            WriteStatusUnlocked();
                        }
                        if (ar.OtaBlocked)
                        {
                            // Fail-closed: do not spin-retry an OTA-mismatched binary
                            WaitMs(5000, stopCts.Token);
                            continue;
                        }
                    }
                }
                else
                {
                    if (cfgChanged || outChanged)
                    {
                        bool mmpcmReadySnap;
                        lock (stateLock) mmpcmReadySnap = mmpcmPatched;
                        if (MusePatcher.UpdateLiveHdr(trackedPid, mmfBase, hdrAddr, syms, cfgSnap, plan, mmpcmReadySnap))
                        {
                            lock (stateLock)
                            {
                                lastMsg = $"hdr-live-updated (output={outSnap.Summary()}, dsp={plan.Reason}, outMode={plan.OutputMode})";
                                Console.WriteLine($"[audio-bridge] {lastMsg}");
                                WriteStatusUnlocked();
                            }
                        }
                    }
                    else if (guardChanged || telChanged)
                    {
                        WriteStatus();
                    }
                }

                WaitMsOrEvent(250, cfgWakeEvent, stopCts.Token);
            }
        }
        finally
        {
            try { cfgWatcher?.Dispose(); } catch { }
            try { stopCts.Cancel(); } catch { }
            try { mmpcmThread.Join(500); } catch { }
            int targetPid;
            bool shouldRestore;
            lock (stateLock)
            {
                targetPid = patchedPid > 1 ? patchedPid : MusePatcher.FindMuseServerPid();
                shouldRestore = targetPid > 1 && (corePatched || !otaBlocked);
            }
            if (shouldRestore)
            {
                var rr = MusePatcher.RestoreToStock(targetPid);
                lock (stateLock)
                {
                    state = rr.Ok ? "restored-stock" : "restore-error";
                    lastMsg = rr.Message;
                    Console.WriteLine($"[audio-bridge] teardown restore pid={targetPid}: {rr.Message}");
                }
            }
            else
            {
                lock (stateLock) { state = "stopped"; }
            }
            TvDspGuard.RestoreUnconditional();
            var finalGuard = TvDspGuard.GetSnapshot();
            lock (stateLock)
            {
                guardSnap = finalGuard;
                patchedPid = 0;
                patchedMuseStart = -1;
                mmfBase = 0;
                hdrAddr = 0;
                syms = null;
                corePatched = false;
                mmpcmPatched = false;
                WriteStatusUnlocked();
            }
        }
        return 0;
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

    private static void WaitMs(int ms, CancellationToken ct)
    {
        try { ct.WaitHandle.WaitOne(ms); } catch { }
    }

    private static void WaitMsOrEvent(int ms, WaitHandle wakeEvent, CancellationToken ct)
    {
        try { WaitHandle.WaitAny(new[] { ct.WaitHandle, wakeEvent }, ms); } catch { }
    }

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
}
