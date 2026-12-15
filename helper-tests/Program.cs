using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using AudioBridge;

namespace AudioBridge.Tests;

public static class TestRunner
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public static int Main(string[] args)
    {
        return RunSelfTest();
    }

    private static int RunSelfTest()
    {
        void Assert(bool cond, string msg)
        {
            if (!cond) throw new Exception("SELF-TEST FAIL: " + msg);
        }

        // 1. Verify Trampoline geometry sits inside a single 4 KiB page (0x139000..0x139fff) and < 0x139da8
        Assert(Trampoline.OFF_3B_CODE == 0x1393e0, "OFF_3B_CODE");
        Assert(Trampoline.OFF_3B_CODE + (uint)Trampoline.Code3B.Length <= Trampoline.OFF_AUTOPLUG_AC3_CODE, "Code3B/CodeAutoplugAc3 overlap");
        Assert(Trampoline.OFF_AUTOPLUG_AC3_CODE + (uint)Trampoline.CodeAutoplugAc3.Length <= Trampoline.OFF_3A_CODE, "CodeAutoplugAc3/Code3A overlap");
        Assert(Trampoline.OFF_3A_CODE + (uint)Trampoline.Code3A.Length <= Trampoline.OFF_WAIT_MMPCM_CODE, "Code3A overlap");
        Assert(Trampoline.OFF_WAIT_MMPCM_CODE + (uint)Trampoline.CodeWaitMmpcm.Length <= Trampoline.OFF_INI_CODE, "CodeWaitMmpcm overlap");
        Assert(Trampoline.OFF_INI_CODE + (uint)Trampoline.CodeIni.Length <= Trampoline.OFF_TRACKCAP_CODE, "CodeIni overlap");
        Assert(Trampoline.OFF_TRACKCAP_CODE + (uint)Trampoline.CodeTrackCap.Length <= Trampoline.OFF_TRACKINFOCAP_CODE, "CodeTrackCap overlap");
        Assert(Trampoline.OFF_TRACKINFOCAP_CODE + (uint)Trampoline.CodeTrackInfoCap.Length <= Trampoline.OFF_HDR, "CodeTrackInfoCap overlap");
        Assert(Trampoline.OFF_HDR + (uint)Trampoline.HDR_LEN <= Trampoline.OFF_SETARGDUP_CODE, "HDR/CodeSetArgDup overlap");
        Assert(Trampoline.OFF_SETARGDUP_CODE + (uint)Trampoline.CodeSetArgDup.Length <= Trampoline.OFF_3B_HELPER_CODE, "CodeSetArgDup/Code3BHelper overlap");
        Assert(Trampoline.OFF_3B_HELPER_CODE + (uint)Trampoline.Code3BHelper.Length <= Trampoline.OFF_ATTACH_PROBE_CODE, "Code3BHelper/AttachProbe overlap");
        Assert(Trampoline.OFF_ATTACH_PROBE_CODE + (uint)Trampoline.AttachProbe.Length <= Trampoline.OFF_PROBE_CODE, "AttachProbe/CodeProbe overlap");
        Assert(Trampoline.OFF_PROBE_CODE + (uint)Trampoline.CodeProbe.Length <= 0x139da8, "0-xref end overflow");
        Assert((Trampoline.OFF_3B_CODE >> 12) == ((Trampoline.OFF_PROBE_CODE + (uint)Trampoline.CodeProbe.Length - 1) >> 12),
            "Entire trampoline + HDR + CodeProbe must fit in single 4 KiB page");
        Assert(Trampoline.OFF_SW_CHANNELS_RW == 0x14c430 && Trampoline.OFF_SW_CHANNELS_RW + 4u <= 0x14c76c, "swCh cell must sit in shdr tail (0x14c430..0x14c76c) before dl-minimal-malloc");
        Assert(Trampoline.OFF_MMPCM_CAVE == 0xba0c, "OFF_MMPCM_CAVE");
        Assert(Trampoline.MmpcmCave.Length == 76, $"MmpcmCave must be tightened to 76 B, got {Trampoline.MmpcmCave.Length}");
        Assert(Trampoline.OFF_MMPCM_CAVE + (uint)Trampoline.MmpcmCave.Length <= Trampoline.OFF_MMPCM_CAVE_END,
            "MmpcmCave must fit strictly inside 0xba0c..0xbdc4");

        // 2. Verify all 37 S90C reference code patches have matching Expected/Replacement lengths & safe ordering
        var patches = Trampoline.BuildCodePatches();
        Assert(patches.Count == 37, $"Expected 37 patches, got {patches.Count}");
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
        var ac3Autoplug = patches.First(p => p.Label == "mmf_autoplug_truehd_noini");
        Assert(ac3Autoplug.Expected.Length == 84, $"mmf_autoplug_truehd_noini expected 84 B, got {ac3Autoplug.Expected.Length}");

        // 3. Verify BuildMixMatrix & BuildDownmixMatrix bounds (3.0/4.0/5.0 -> 5.1 6x3/6x4/6x5, 6x6, 8x8; 2x3/2x4/2x5/2x6/2x8)
        string mx3 = Trampoline.BuildMixMatrix(3, 6.0);
        string mx4 = Trampoline.BuildMixMatrix(4, 0.0);
        string mx5 = Trampoline.BuildMixMatrix(5, 6.0);
        string mx6 = Trampoline.BuildMixMatrix(6, 6.0);
        string mx8 = Trampoline.BuildMixMatrix(8, 9.0);
        Assert(mx3 == "<<0.5012,0,0>,<0,0.5012,0>,<0,0,1>,<0,0,0>,<0,0,0>,<0,0,0>>", $"mx3 +6 dB unexpected: {mx3}");
        Assert(mx4 == "<<1,0,0,0>,<0,1,0,0>,<0,0,0,0>,<0,0,0,0>,<0,0,1,0>,<0,0,0,1>>", $"mx4 unity unexpected: {mx4}");
        Assert(mx5.Contains(",1,") && mx5.Contains("0.5012"), "mx5 +6 dB values");
        Assert(mx5.Split("<").Length - 2 == 6, "mx5 6x5 output row count == 6");
        Assert(mx5.Contains("<0,0,0,0,0>"), "mx5 row 3 (LFE) must be exact silence");
        Assert(mx6.Contains(",1,") && mx6.Contains("0.5012"), "mx6 +6 dB values");
        Assert(mx8.Contains(",1,") && mx8.Contains("0.3548"), "mx8 +9 dB values");
        Assert(mx6.Split("<").Length - 2 == 6, "mx6 row count");
        Assert(mx8.Split("<").Length - 2 == 8, "mx8 row count");

        foreach (int ch in new[] { 3, 4, 5, 6, 8 })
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
                if (ch != 4)
                {
                    double expectedRatio = 0.70710678 * Math.Pow(10.0, dDb / 20.0);
                    double actualRatio = vals[0][2] / vals[0][0];
                    Assert(Math.Abs(actualRatio - expectedRatio) < 0.002, $"downmix FC/FL ratio ch={ch} d={dDb}: {actualRatio} vs {expectedRatio}");
                }
                else
                {
                    double expectedSurRatio = 0.70710678;
                    double actualSurRatio = vals[0][2] / vals[0][0];
                    Assert(Math.Abs(actualSurRatio - expectedSurRatio) < 0.002, $"downmix 4.0 SL/FL ratio: {actualSurRatio} vs {expectedSurRatio}");
                }
            }
        }

        // 4. Verify EffectiveDspPlan: TV Speakers vs eARC Bit-Exact/Pass-Through/Keep-DSP vs CinemaStyle vs Original vs Night
        var cfg = new DspConfig { Enabled = true, SoundMode = "dialog", TvParityGainDb = 6.0, DialogBoostDb = 6.0, LimiterEnabled = true, EarcDspMode = "bit-exact", FastRenderingMs = 40 };
        var tvSpk = new AudioOutputState(true, 0, false, false, false, false, false, false);
        var earc  = new AudioOutputState(true, 2, true,  false, false, false, false, true, "MCH PCM", "off", 10);
        var earcPt = new AudioOutputState(true, 2, true, false, false, false, false, true, "MAT", "on", 10);
        var arc   = new AudioOutputState(true, 2, false, true,  false, false, false, true, "PCM", "off", 10);

        var pTv = Trampoline.ComputeEffectiveDsp(cfg, tvSpk);
        Assert(pTv.EnableDsp && Math.Abs(pTv.BaseGainDb - 6.0) < 1e-6 && Math.Abs(pTv.DialogBoostDb - 6.0) < 1e-6 && pTv.LimiterEnabled, "TV speaker Dialog DSP");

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

        var pEarcPt = Trampoline.ComputeEffectiveDsp(cfg, earcPt);
        Assert(!pEarcPt.EnableDsp && pEarcPt.Reason == "earc-passthrough-bypass", "eARC Pass-Through must always be honest bypass");

        // Bug A: Optical/HDMI Pass-Through must also bypass, while Bluetooth with lingering HDMI PassThrough=on must NOT be treated as Pass-Through
        var opticalPt = new AudioOutputState(true, 1, false, false, false, false, false, true, "AC3", "on", 10);
        var pOptPt = Trampoline.ComputeEffectiveDsp(cfg, opticalPt);
        Assert(!pOptPt.EnableDsp && pOptPt.Reason == "earc-passthrough-bypass", "Optical Pass-Through must bypass");
        var btLingeringPt = new AudioOutputState(true, 5, false, false, false, false, true, true, "MAT", "on", 10);
        Assert(!btLingeringPt.IsEffectivePassThrough, "Bluetooth must never be treated as digital Pass-Through");
        var pBtKeep = Trampoline.ComputeEffectiveDsp(cfg, btLingeringPt);
        Assert(pBtKeep.EnableDsp && pBtKeep.Reason == "external-keep-dsp" && Math.Abs(pBtKeep.BaseGainDb) < 1e-6 && pBtKeep.LimiterEnabled, "Bluetooth keep-dsp stays active even if HDMI PassThrough ALSA flag is on");

        cfg.EarcDspMode = "force-dsp";
        var pForceExt = Trampoline.ComputeEffectiveDsp(cfg, earc);
        Assert(pForceExt.EnableDsp && Math.Abs(pForceExt.BaseGainDb) < 1e-6, "External output must NEVER receive TV speaker parity gain");

        // Spatial Cinema (spatial-ai default) & Smooth Spatial (spatial-smooth) & Warm Cinema & 3D Surround & Amplify+3D & Pure Cinema on SW
        var spatialCinemaCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "spatial-ai", TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true };
        var pSpatial = Trampoline.ComputeEffectiveDsp(spatialCinemaCfg, tvSpk);
        Assert(pSpatial.EnableDsp && Math.Abs(pSpatial.BaseGainDb - 6.0) < 1e-6 && Math.Abs(pSpatial.DialogBoostDb) < 1e-6 && pSpatial.Reason == "tv-speakers-cinema-spatial", "Spatial Cinema SW gets +6 dB parity, 0 dB FC, limiter");

        var smoothCinemaCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "spatial-smooth", TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true };
        var pSmooth = Trampoline.ComputeEffectiveDsp(smoothCinemaCfg, tvSpk);
        Assert(pSmooth.EnableDsp && Math.Abs(pSmooth.BaseGainDb - 6.0) < 1e-6 && Math.Abs(pSmooth.DialogBoostDb) < 1e-6 && pSmooth.Reason == "tv-speakers-cinema-spatial-smooth", "Smooth Spatial Cinema SW gets +6 dB parity, 0 dB FC, limiter");

        var livingCinemaCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "living-room", TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true };
        var pLiving = Trampoline.ComputeEffectiveDsp(livingCinemaCfg, tvSpk);
        Assert(pLiving.EnableDsp && Math.Abs(pLiving.BaseGainDb - 6.0) < 1e-6 && Math.Abs(pLiving.DialogBoostDb) < 1e-6 && pLiving.Reason == "tv-speakers-cinema-dsp", "Warm Cinema SW gets +6 dB parity, 0 dB FC (no forced +3 dB FC), limiter");

        var cinema3dCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "3d-surround", TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true };
        var pCinema3d = Trampoline.ComputeEffectiveDsp(cinema3dCfg, tvSpk);
        Assert(pCinema3d.EnableDsp && Math.Abs(pCinema3d.BaseGainDb - 3.0) < 1e-6 && Math.Abs(pCinema3d.DialogBoostDb) < 1e-6 && pCinema3d.Reason == "tv-speakers-cinema-3d", "3D Surround SW gets -3 dB parity comp (+3 dB), 0 dB FC");

        // Bug #3 fix: stereo-downmix outputs 2.0 stereo where Samsung bypasses DNSE 3D, so MUST NOT subtract -3 dB parity!
        var cinema3dDownCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "3d-surround", TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true, OutputMode = "stereo-downmix" };
        var pCinema3dDown = Trampoline.ComputeEffectiveDsp(cinema3dDownCfg, tvSpk);
        Assert(pCinema3dDown.EnableDsp && Math.Abs(pCinema3dDown.BaseGainDb - 6.0) < 1e-6, "3D Surround in stereo-downmix must NOT apply -3 dB parity comp (3D bypassed on 2.0)");

        var cinemaAmp3dCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "amplify-3d", TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true };
        var pCinemaAmp3d = Trampoline.ComputeEffectiveDsp(cinemaAmp3dCfg, tvSpk);
        Assert(pCinemaAmp3d.EnableDsp && Math.Abs(pCinemaAmp3d.BaseGainDb - 6.0) < 1e-6 && Math.Abs(pCinemaAmp3d.DialogBoostDb) < 1e-6 && pCinemaAmp3d.Reason == "tv-speakers-cinema-amplify-3d", "Cinema Loud (Amplify+3D) SW gets full +6 dB parity (no -3 dB comp), 0 dB FC");

        var pureCinemaCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "pure", TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true };
        var pPure = Trampoline.ComputeEffectiveDsp(pureCinemaCfg, tvSpk);
        Assert(pPure.EnableDsp && Math.Abs(pPure.BaseGainDb - 6.0) < 1e-6 && Math.Abs(pPure.DialogBoostDb) < 1e-6 && pPure.Reason == "tv-speakers-cinema-pure", "Pure Cinema SW gets +6 dB parity, 0 dB FC baseline");

        // Original mode keeps Enabled=true (Layer 0A alive) with pure 24-bit bypass
        var origCfg = new DspConfig { Enabled = true, SoundMode = "original", TvParityGainDb = 6.0, DialogBoostDb = 6.0, ExtraDialog = true, LimiterEnabled = true };
        var pOrig = Trampoline.ComputeEffectiveDsp(origCfg, tvSpk);
        Assert(!pOrig.EnableDsp && pOrig.Reason == "original-bypass" && Math.Abs(pOrig.BaseGainDb) < 1e-6 && Math.Abs(pOrig.DialogBoostDb) < 1e-6 && !pOrig.LimiterEnabled, "Original mode is pure bypass while Layer 0A stays enabled");

        var nightCfg = new DspConfig { Enabled = true, TvParityGainDb = 6.0, DialogBoostDb = 3.0, ExtraDialog = true, LimiterEnabled = true, NightMode = true };
        var pNight = Trampoline.ComputeEffectiveDsp(nightCfg, tvSpk);
        Assert(pNight.EnableDsp && Math.Abs(pNight.BaseGainDb - 6.0) < 1e-6 && Math.Abs(pNight.DialogBoostDb - 6.0) < 1e-6 && pNight.Reason == "tv-speakers-night-dsp", "Night +6 dB parity + ExtraDialog");

        // 5. Verify fast-rendering clamp, VOD buffer caps & enum defaults
        var badCfg = new DspConfig { FastRenderingMs = 200, TvParityGainDb = 99, DialogBoostDb = -5, HttpMaxRingBufferBytes = 268435456u, HttpBufferingTimeSec = 30.0, OutputMode = "bogus", TvDspGuardMode = "bogus", SoundMode = "bogus", CinemaStyle = "bogus" };
        badCfg.Clamp();
        Assert(badCfg.FastRenderingMs == 80, "fast-rendering clamped to <= 80 ms");
        Assert(Math.Abs(badCfg.TvParityGainDb - 9.0) < 1e-6, "TvParityGainDb clamped to 9");
        Assert(Math.Abs(badCfg.DialogBoostDb) < 1e-6, "DialogBoostDb clamped to 0");
        Assert(badCfg.HttpMaxRingBufferBytes == 134217728u, "HttpMaxRingBufferBytes clamped to 128 MB max");
        Assert(Math.Abs(badCfg.HttpBufferingTimeSec - 15.0) < 1e-6, "HttpBufferingTimeSec clamped to 15.0 s max");
        var nanBufCfg = new DspConfig { HttpBufferingTimeSec = double.NaN };
        nanBufCfg.Clamp();
        Assert(Math.Abs(nanBufCfg.HttpBufferingTimeSec - 5.0) < 1e-6, "NaN HttpBufferingTimeSec falls back to 5.0 s");
        Assert(badCfg.OutputMode == "auto-mch" && badCfg.TvDspGuardMode == "full", "invalid OutputMode/TvDspGuardMode reset to defaults");
        Assert(badCfg.SoundMode == "cinema" && badCfg.CinemaStyle == "spatial-ai", "invalid SoundMode/CinemaStyle reset to defaults (cinema / spatial-ai)");
        var defCfg = new DspConfig();
        Assert(defCfg.CinemaStyle == "spatial-ai" && defCfg.Ac3DialogBoost && !defCfg.Eac3DialogBoost, "Default DspConfig uses Spatial Cinema (spatial-ai), ac3DialogBoost=true, eac3DialogBoost=false");
        Assert(defCfg.FastRenderingMs == 60 && defCfg.HttpMaxRingBufferBytes == 67108864u && Math.Abs(defCfg.HttpBufferingTimeSec - 5.0) < 1e-6, "Default DspConfig uses FastRenderingMs=60, 64 MB ring buffer, 5.0 s buffering");
        Assert(OutputDetector.IsHttpStreamingThreadComm("mmhttpsrc_task\n") && OutputDetector.IsHttpStreamingThreadComm("http_streaming_") && OutputDetector.IsHttpStreamingThreadComm("queue2-0:src"), "HTTP streaming comm matcher accepts mmhttpsrc/http_streaming/queue2");
        Assert(!OutputDetector.IsHttpStreamingThreadComm("ffdemux_matrosk") && !OutputDetector.IsHttpStreamingThreadComm("multiqueue60-sr") && !OutputDetector.IsHttpStreamingThreadComm(null), "HTTP streaming comm matcher rejects non-HTTP threads");
        Assert(TvDspGuard.NativeDriftCheckIntervalMs == 15000 && OutputDetector.FastSpeakerSelectionCacheMs == 2000, "Native polling cadence constants");

        // 6. Verify Option 2a BuildHdr + BuildInitRegion + seqlock + dithering=0 across Original, Bit-Exact, auto-mch, stereo-downmix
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
        Assert(BitConverter.ToUInt32(hdr, 0x08) == 5u, "creates == 5 for Option 2a with audiobuffersplit");
        Assert(BitConverter.ToUInt32(hdr, Trampoline.HDR_CREATE_TABLE_OFF) == 7u &&
            ReadCString(hdr, BitConverter.ToUInt32(hdr, Trampoline.HDR_CREATE_TABLE_OFF + 4)) == "audiobuffersplit" &&
            ReadCString(hdr, BitConverter.ToUInt32(hdr, Trampoline.HDR_CREATE_TABLE_OFF + 8)) == "vab-split",
            "CreateTable[0] @ +0x4e0 must be slot 7 audiobuffersplit (vab-split)");
        byte[] hdrNoSplit = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, cfg, pTv, mmpcmReady: false, hdrSeq: 4u, audioBufferSplitAvailable: false);
        Assert(BitConverter.ToUInt32(hdrNoSplit, 0x08) == 4u && BitConverter.ToUInt32(hdrNoSplit, Trampoline.HDR_CREATE_TABLE_OFF) == 8u,
            "Fallback creates == 4 (starting at slot 8 volume) when audiobuffersplit plugin is absent");
        Assert(BitConverter.ToUInt32(hdr, 0x0c) == 4u, "staticProps == 4 (slot9, slot17, slot15 dithering=0, slot16)");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x20)).StartsWith("<<"), "mx6Ptr valid 6x6 in single-page HDR");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x24)).StartsWith("<<"), "mx8Ptr valid 8x8 in single-page HDR");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x10c)).StartsWith("<<"), "mx5Ptr valid 6x5 in single-page HDR");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x118)).StartsWith("<<"), "mx3Ptr valid 6x3 in single-page HDR");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x11c)).StartsWith("<<"), "mx4Ptr valid 6x4 in single-page HDR");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x2c)) == "1.000000", "Bug Fix #1: volBasePtr MUST ALWAYS be 1.000000 (0 dB unity for SW 1.0/2.0!)");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x28)) == "3.981072", "volDialogPtr carries Base+Dialog (+12 dB = 3.981072)");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x110)) == "1.995262", "volMchParityPtr carries +6 dB base parity for 3/4ch");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x114)) == "audio/x-raw,format=F32LE,layout=interleaved,channels=6", "slot9Pad6CapsPtr pads 3/4/5ch -> 6ch in auto-mch");
        Assert(BitConverter.ToUInt32(hdr, 0x108) == mmfBase + Trampoline.OFF_SW_CHANNELS_RW, "HDR+0x108 swChPtr points to writable rw-p cell");
        Assert(BitConverter.ToUInt32(hdr, 0x18) != 0u && ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x18)) == "40000000", "frValPtr == 40000000 ns when FastRenderingMs == 40");
        Assert(BitConverter.ToUInt32(hdr, 0x38) == 1u, "enableIniOverride == 1");
        Assert(BitConverter.ToUInt32(hdr, 0x3c) == 67108864u, "64 MB ring buffer");
        Assert(Math.Abs(BitConverter.ToDouble(hdr, 0x40) - 5000.0) < 1e-6, "5000.0 ms buffering time");
        Assert(Encoding.ASCII.GetString(hdr, 0x48, 9) == "mmpcmsink", "pcmSinkName == mmpcmsink");
        Assert(BitConverter.ToUInt32(hdr, 0x54) == 0u, "mmpcmReady == 0 when awaiting");
        Assert(BitConverter.ToUInt32(hdr, 0x88) == syms.FnUsleep, "fnUsleep == 0x72004444");
        Assert(BitConverter.ToUInt32(hdr, 0x8c) == 4u, "hdrSeq == 4");
        Assert(BitConverter.ToUInt32(hdr, 0xf8) == 0u, "outputModeId == 0 for auto-mch");
        Assert(BitConverter.ToUInt32(hdr, 0xfc) == ((mmfBase + Trampoline.OFF_PROBE_CODE) | 1u), "probeFnAddr has Thumb bit");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x100)) == "<>", "emptyMxPtr == <>");
        Assert(BitConverter.ToUInt32(hdr, 0x104) == 1u, "HDR+0x104 forceSwMask == 1 by default on TV speakers (Ac3DialogBoost=true, Eac3DialogBoost=false)");

        // Verify Cinema (0 dB dialog, +6 dB parity, default FastRenderingMs=60): volBase == 1.000000 (for 2.0), volDialog == 1.995262 (for 5.0/5.1/7.1)!
        byte[] hdrCin = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, livingCinemaCfg, pLiving, mmpcmReady: true, hdrSeq: 2u);
        Assert(BitConverter.ToUInt32(hdrCin, 0x18) != 0u && ReadCString(hdrCin, BitConverter.ToUInt32(hdrCin, 0x18)) == "60000000", "frValPtr == 60000000 ns when FastRenderingMs == 60 (default DEC0 pre-buffer)");
        var frZeroCfg = new DspConfig { Enabled = true, SoundMode = "cinema", FastRenderingMs = 0 };
        byte[] hdrFrZero = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, frZeroCfg, pLiving, mmpcmReady: true, hdrSeq: 2u);
        Assert(BitConverter.ToUInt32(hdrFrZero, 0x18) == 0u, "frValPtr == 0 when FastRenderingMs == 0");
        Assert(ReadCString(hdrCin, BitConverter.ToUInt32(hdrCin, 0x2c)) == "1.000000", "Cinema volBasePtr == 1.000000 for SW 1.0/2.0");
        Assert(ReadCString(hdrCin, BitConverter.ToUInt32(hdrCin, 0x28)) == "1.995262", "Cinema volDialogPtr == 1.995262 (+6 dB) for SW 5.0/5.1/7.1 even when dialog==0");
        Assert(ReadCString(hdrCin, BitConverter.ToUInt32(hdrCin, 0x10c)) == Trampoline.BuildMixMatrix(5, 0.0), "Cinema mx5Ptr uses explicit bit-exact 6x5 zero-LFE matrix (never GStreamer <> default)");

        // Verify HDR+0x104 Option A (AC-3) & Option B (E-AC-3) bitmask & safety matrix
        var ac3OffCfg = new DspConfig { Enabled = true, SoundMode = "cinema", Ac3DialogBoost = false, Eac3DialogBoost = false };
        var ac3OnCfg = new DspConfig { Enabled = true, SoundMode = "cinema", Ac3DialogBoost = true, Eac3DialogBoost = false };
        var eac3OnlyCfg = new DspConfig { Enabled = true, SoundMode = "cinema", Ac3DialogBoost = false, Eac3DialogBoost = true };
        var bothAc3Eac3Cfg = new DspConfig { Enabled = true, SoundMode = "cinema", Ac3DialogBoost = true, Eac3DialogBoost = true };
        var ac3OnOrigCfg = new DspConfig { Enabled = true, SoundMode = "original", Ac3DialogBoost = true, Eac3DialogBoost = true };
        Assert(BitConverter.ToUInt32(Trampoline.BuildHdr(mmfBase, hdrAddr, syms, ac3OffCfg, Trampoline.ComputeEffectiveDsp(ac3OffCfg, tvSpk), mmpcmReady: true, hdrSeq: 2u), 0x104) == 0u, "HDR+0x104 == 0 when both AC3 & EAC3 off");
        Assert(BitConverter.ToUInt32(Trampoline.BuildHdr(mmfBase, hdrAddr, syms, ac3OnCfg, Trampoline.ComputeEffectiveDsp(ac3OnCfg, tvSpk), mmpcmReady: true, hdrSeq: 2u), 0x104) == 1u, "HDR+0x104 == 1 on TV speakers with Ac3DialogBoost=true");
        Assert(BitConverter.ToUInt32(Trampoline.BuildHdr(mmfBase, hdrAddr, syms, eac3OnlyCfg, Trampoline.ComputeEffectiveDsp(eac3OnlyCfg, tvSpk), mmpcmReady: true, hdrSeq: 2u), 0x104) == 2u, "HDR+0x104 == 2 on TV speakers with Eac3DialogBoost=true only");
        Assert(BitConverter.ToUInt32(Trampoline.BuildHdr(mmfBase, hdrAddr, syms, bothAc3Eac3Cfg, Trampoline.ComputeEffectiveDsp(bothAc3Eac3Cfg, tvSpk), mmpcmReady: true, hdrSeq: 2u), 0x104) == 3u, "HDR+0x104 == 3 on TV speakers with both AC3 & EAC3 enabled");
        Assert(!Trampoline.ComputeEffectiveDsp(ac3OnCfg, new AudioOutputState(true, 1, false, false, false, false, false, true)).ForceSwAc3, "Optical spk=1 disables ForceSwAc3");
        Assert(!Trampoline.ComputeEffectiveDsp(ac3OnCfg, arc).ForceSwAc3, "ARC without eARC disables ForceSwAc3");
        Assert(!Trampoline.ComputeEffectiveDsp(ac3OnCfg, earcPt).ForceSwAc3, "eARC Pass-Through disables ForceSwAc3");
        Assert(!Trampoline.ComputeEffectiveDsp(ac3OnCfg, unknownOut).ForceSwAc3, "Unknown output disables ForceSwAc3");
        Assert(!Trampoline.ComputeEffectiveDsp(ac3OnOrigCfg, tvSpk).ForceSwAc3 && !Trampoline.ComputeEffectiveDsp(ac3OnOrigCfg, tvSpk).ForceSwEac3, "Original (Music) MUST keep AC-3/E-AC-3 on stock HW OMX (no -6 dB SW drop or Atmos strip)");
        Assert(!Trampoline.ComputeEffectiveDsp(new DspConfig { Enabled = false, Ac3DialogBoost = true, Eac3DialogBoost = true }, tvSpk).ForceSwAc3, "Disabled engine clears ForceSwAc3");
        Assert(!Trampoline.ComputeEffectiveDsp(new DspConfig { Enabled = false, Ac3DialogBoost = true, Eac3DialogBoost = true }, tvSpk).ForceSwEac3, "Disabled engine clears ForceSwEac3");
        // Option B (ForceSwEac3) MUST be strictly standalone TV speakers ONLY (never eARC even with keep-dsp/force-dsp, Optical, ARC, BT, PT, unknown!)
        var eac3EarcKeepCfg = new DspConfig { Enabled = true, SoundMode = "dialog", EarcDspMode = "keep-dsp", Eac3DialogBoost = true };
        Assert(!Trampoline.ComputeEffectiveDsp(eac3EarcKeepCfg, earc).ForceSwEac3, "eARC keep-dsp MUST NEVER enable ForceSwEac3");
        Assert(!Trampoline.ComputeEffectiveDsp(bothAc3Eac3Cfg, earcPt).ForceSwEac3, "eARC Pass-Through MUST NEVER enable ForceSwEac3");
        Assert(!Trampoline.ComputeEffectiveDsp(bothAc3Eac3Cfg, arc).ForceSwEac3, "ARC MUST NEVER enable ForceSwEac3");
        Assert(!Trampoline.ComputeEffectiveDsp(bothAc3Eac3Cfg, opticalPt).ForceSwEac3, "Optical MUST NEVER enable ForceSwEac3");
        Assert(!Trampoline.ComputeEffectiveDsp(bothAc3Eac3Cfg, btLingeringPt).ForceSwEac3, "Bluetooth MUST NEVER enable ForceSwEac3");
        Assert(!Trampoline.ComputeEffectiveDsp(bothAc3Eac3Cfg, unknownOut).ForceSwEac3, "Unknown output MUST NEVER enable ForceSwEac3");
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

        // 6b. Option 2a Original/Bit-Exact: DSP chain STILL instantiated (creates == 5) with volume=1.0, rglimiter enabled=false, mix-matrix=<>, dithering=0
        byte[] hdrOrig = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, origCfg, pOrig, mmpcmReady: true, hdrSeq: 2u);
        Assert(BitConverter.ToUInt32(hdrOrig, 0x04) == 1u, "Option 2a Original keeps Code3B active");
        Assert(BitConverter.ToUInt32(hdrOrig, 0x08) == 5u, "Option 2a Original creates all 5 DSP slots (incl. bit-exact slot 7 audiobuffersplit)");
        Assert(BitConverter.ToUInt32(hdrOrig, 0x0c) == 4u, "Option 2a Original sets 4 staticProps");
        Assert(ReadCString(hdrOrig, BitConverter.ToUInt32(hdrOrig, 0x10c)) == Trampoline.BuildMixMatrix(5, 0.0), "Original mx5 == explicit 6x5 unity zero-LFE matrix");
        Assert(ReadCString(hdrOrig, BitConverter.ToUInt32(hdrOrig, 0x118)) == Trampoline.BuildMixMatrix(3, 0.0), "Original mx3 == explicit 6x3 unity zero-LFE matrix");
        Assert(ReadCString(hdrOrig, BitConverter.ToUInt32(hdrOrig, 0x11c)) == Trampoline.BuildMixMatrix(4, 0.0), "Original mx4 == explicit 6x4 unity zero-LFE matrix");
        Assert(ReadCString(hdrOrig, BitConverter.ToUInt32(hdrOrig, 0x20)) == "<>", "Original mx6 == <>");
        Assert(ReadCString(hdrOrig, BitConverter.ToUInt32(hdrOrig, 0x24)) == "<>", "Original mx8 == <>");
        Assert(ReadCString(hdrOrig, BitConverter.ToUInt32(hdrOrig, 0x28)) == "1.000000", "Original volDialog == 1.000000");
        Assert(ReadCString(hdrOrig, BitConverter.ToUInt32(hdrOrig, 0x2c)) == "1.000000", "Original volBase == 1.000000");
        Assert(ReadCString(hdrOrig, BitConverter.ToUInt32(hdrOrig, 0xf4)) == "false", "Original rglimiter enabled == false");

        // 6c. Option 2a S24LE/Bit-Exact stereo-downmix: creates == 5, slot 9 F32LE channels=2, volume=1.0, rglimiter=false, mx5/mx6/mx8 2x5/2x6/2x8
        var s24DownCfg = new DspConfig { Enabled = true, SoundMode = "original", OutputMode = "stereo-downmix", EarcDspMode = "bit-exact" };
        var pS24Down = Trampoline.ComputeEffectiveDsp(s24DownCfg, earc);
        byte[] hdrS24Down = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, s24DownCfg, pS24Down, mmpcmReady: true, hdrSeq: 6u);
        Assert(BitConverter.ToUInt32(hdrS24Down, 0x08) == 5u && BitConverter.ToUInt32(hdrS24Down, 0x0c) == 4u, "Option 2a downmix creates=5, props=4");
        Assert(BitConverter.ToUInt32(hdrS24Down, 0xf8) == 1u, "outputModeId == 1 for stereo-downmix");
        Assert(ReadCString(hdrS24Down, BitConverter.ToUInt32(hdrS24Down, 0xec)) == "audio/x-raw,format=F32LE,layout=interleaved,channels=2", "Option 2a downmix slot 9 F32LE ch=2");
        Assert(ReadCString(hdrS24Down, BitConverter.ToUInt32(hdrS24Down, 0x114)) == "audio/x-raw,format=F32LE,layout=interleaved,channels=2", "downmix slot9Pad6CapsPtr == channels=2");
        Assert(ReadCString(hdrS24Down, BitConverter.ToUInt32(hdrS24Down, 0x10c)).StartsWith("<<"), "downmix mx5 is 2x5 in HDR");
        Assert(ReadCString(hdrS24Down, BitConverter.ToUInt32(hdrS24Down, 0x20)).StartsWith("<<"), "downmix mx6 is 2x6 in HDR");
        Assert(ReadCString(hdrS24Down, BitConverter.ToUInt32(hdrS24Down, 0x24)).StartsWith("<<"), "downmix mx8 is 2x8 in HDR");
        Assert(ReadCString(hdrS24Down, BitConverter.ToUInt32(hdrS24Down, 0x28)) == "1.000000", "Bit-Exact downmix vol == 1.000000");

        // 6d. F32LE stereo-downmix (0 dB stereo unity / +8 dB MCH parity in Pure Cinema)
        var f32DownCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "pure", TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true, OutputMode = "stereo-downmix" };
        var pF32Down = Trampoline.ComputeEffectiveDsp(f32DownCfg, tvSpk);
        byte[] hdrF32Down = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, f32DownCfg, pF32Down, mmpcmReady: true, hdrSeq: 8u);
        Assert(ReadCString(hdrF32Down, BitConverter.ToUInt32(hdrF32Down, 0x2c)) == "1.000000", "F32LE downmix 0 dB unity for native 1.0/2.0 stereo");
        Assert(ReadCString(hdrF32Down, BitConverter.ToUInt32(hdrF32Down, 0x28)) == "2.511886", "F32LE downmix +8 dB MCH parity");
        Assert(ReadCString(hdrF32Down, BitConverter.ToUInt32(hdrF32Down, 0xf4)) == "true", "F32LE downmix limiter true");

        // 6e. Disabled config sets runCode3B == 0 and creates == 0
        var disCfg = new DspConfig { Enabled = false };
        var pDis = Trampoline.ComputeEffectiveDsp(disCfg, tvSpk);
        byte[] hdrDis = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, disCfg, pDis, mmpcmReady: true, hdrSeq: 2u);
        Assert(BitConverter.ToUInt32(hdrDis, 0x04) == 0u && BitConverter.ToUInt32(hdrDis, 0x08) == 0u, "Disabled config sets runCode3B=0, creates=0");

        // 6f. Verify worst-case StringPool headroom (Base=9, Dialog=9, ExtraDialog=true, FR=80, auto-mch)
        var maxStrCfg = new DspConfig
        {
            Enabled = true, SoundMode = "dialog", TvParityGainDb = 9.0, DialogBoostDb = 9.0, ExtraDialog = true,
            LimiterEnabled = true, OutputMode = "auto-mch", FastRenderingMs = 80
        };
        var pMaxStr = Trampoline.ComputeEffectiveDsp(maxStrCfg, tvSpk);
        byte[] hdrMaxStr = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, maxStrCfg, pMaxStr, mmpcmReady: true, hdrSeq: 10u);
        Assert(hdrMaxStr.Length == Trampoline.HDR_LEN, "Worst-case HDR StringPool must fit inside HDR_LEN");

        // 6g. Verify rglimiter is bypassed on 0 dB unity streams (eARC keep-dsp with 0 dB gain & 0 dB dialog)
        //     and ComputeSafeRingBufferBytes caps 64 MiB -> 32 MiB on constrained devices (< 1.2 GiB RAM or <= 320 MiB cgroup)
        var unityKeepCfg = new DspConfig { Enabled = true, SoundMode = "cinema", TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true, EarcDspMode = "keep-dsp" };
        var pUnityKeep = Trampoline.ComputeEffectiveDsp(unityKeepCfg, earc);
        Assert(pUnityKeep.EnableDsp && Math.Abs(pUnityKeep.BaseGainDb) < 1e-6 && Math.Abs(pUnityKeep.DialogBoostDb) < 1e-6, "eARC keep-dsp 0 dB plan");
        byte[] hdrUnityKeep = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, unityKeepCfg, pUnityKeep, mmpcmReady: true, hdrSeq: 12u);
        Assert(ReadCString(hdrUnityKeep, BitConverter.ToUInt32(hdrUnityKeep, 0xf4)) == "false", "rglimiter must bypass (enabled=false) when BaseGainDb == 0 && DialogBoostDb == 0");
        var constrainedCaps = new DeviceCapabilities { CgroupMemoryLimitBytes = 256L * 1024 * 1024, MemTotalBytes = 1024L * 1024 * 1024 };
        byte[] hdrConstrained = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, maxStrCfg, pMaxStr, mmpcmReady: true, hdrSeq: 14u, deviceCaps: constrainedCaps);
        Assert(BitConverter.ToUInt32(hdrConstrained, 0x3c) == 32u * 1024u * 1024u, "BuildHdr must cap ring buffer to 32 MiB on constrained devices via DeviceCapabilities");
        Assert(TvDspGuard.QuietNativeDriftCheckIntervalMs == 60000, "QuietNativeDriftCheckIntervalMs == 60000");
        Assert(typeof(MuseSinkSnapshot).IsValueType, "MuseSinkSnapshot must be a zero-alloc value type");

        byte[] region = Trampoline.BuildInitRegion(hdr);
        Assert(region.Length == Trampoline.REGION_LEN, "Region length");
        Assert(region.AsSpan((int)(Trampoline.OFF_AUTOPLUG_AC3_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeAutoplugAc3.Length)
            .SequenceEqual(Trampoline.CodeAutoplugAc3), "CodeAutoplugAc3 embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_WAIT_MMPCM_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeWaitMmpcm.Length)
            .SequenceEqual(Trampoline.CodeWaitMmpcm), "CodeWaitMmpcm embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_TRACKCAP_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeTrackCap.Length)
            .SequenceEqual(Trampoline.CodeTrackCap), "CodeTrackCap embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_TRACKINFOCAP_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeTrackInfoCap.Length)
            .SequenceEqual(Trampoline.CodeTrackInfoCap), "CodeTrackInfoCap embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_3B_HELPER_CODE - Trampoline.OFF_3B_CODE), Trampoline.Code3BHelper.Length)
            .SequenceEqual(Trampoline.Code3BHelper), "Code3BHelper embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_ATTACH_PROBE_CODE - Trampoline.OFF_3B_CODE), Trampoline.AttachProbe.Length)
            .SequenceEqual(Trampoline.AttachProbe), "AttachProbe embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_PROBE_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeProbe.Length)
            .SequenceEqual(Trampoline.CodeProbe), "CodeProbe embedded in InitRegion");

        // 7. Verify OutputDetector parsing (SpeakerSelection map + dec0 telemetry + active path classification)
        var parsedTv = OutputDetector.Parse(
            "SPK|file/private/sound/feature/SpeakerSelection, value = 0\n" +
            "EARC|  : values=off\nARC|  : values=off\nSYMPH|  : values=off\nWIFI|  : values=0\nBT|  : values=off\n" +
            "SPDIF|; Item #3 'PCM'; Item #7 'MCH PCM';  : values=3\nPT|  : values=off\nSRC|  : values=10\n" +
            "LOCK|  : values=1\nCODEC|; Item #1 'AC3'; Item #2 'EAC3';  : values=2\nATMOS|  : values=1\nDEC0CH|  : values=6");
        Assert(parsedTv.Ok && !parsedTv.ExternalSpeaker && parsedTv.IsStandaloneTvSpeakers && parsedTv.Summary() == "tv-speakers", "Parse TV speakers");
        Assert(parsedTv.SpdifFormat == "PCM" && parsedTv.PassThrough == "off" && parsedTv.MainOutSource == 10, "Parse telemetry PCM/off/10");
        Assert(parsedTv.Dec0Locked && parsedTv.Dec0Codec == "EAC3" && parsedTv.AtmosPresent && parsedTv.Dec0Channels == 6, "Parse dec0 lock/codec/atmos/ch");
        Assert(OutputDetector.ClassifyActivePath(parsedTv, new MuseSinkSnapshot(true, false)) == "sw-mmpcmsink", "Classify SW mmpcmsink");
        Assert(OutputDetector.ClassifyActivePath(parsedTv, new MuseSinkSnapshot(false, true)) == "hw-mmaudiosink", "Classify HW mmaudiosink");
        Assert(OutputDetector.ClassifyActivePath(parsedTv, new MuseSinkSnapshot(false, false)) == "plusplayer", "Classify PlusPlayer");
        var parsedIdle = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 0\nSRC|  : values=12\nLOCK|  : values=0\nMUTE|  : values=off\nCODEC|  : values=0\nATMOS|  : values=0");
        Assert(!parsedIdle.Dec0Locked && OutputDetector.ClassifyActivePath(parsedIdle, new MuseSinkSnapshot(false, false)) == "idle", "Classify Idle");
        var parsedYtOpus = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 0\nSRC|  : values=10\nLOCK|  : values=0\nMUTE|  : values=off\nCODEC|; Item #20 'OPUS';  : values=20\nATMOS|  : values=0");
        Assert(parsedYtOpus.Dec0Codec == "OPUS" && !parsedYtOpus.MainOutMuted && OutputDetector.ClassifyActivePath(parsedYtOpus, new MuseSinkSnapshot(false, false)) == "plusplayer", "Classify YouTube Cobalt OPUS (SRC=10, LOCK=0, MUTE=off)");
        var parsedMuted = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 0\nSRC|  : values=10\nLOCK|  : values=0\nMUTE|  : values=on\nCODEC|  : values=20");
        Assert(parsedMuted.MainOutMuted && OutputDetector.ClassifyActivePath(parsedMuted, new MuseSinkSnapshot(false, false)) == "idle", "Classify SRC=10 LOCK=0 MUTE=on as idle");

        var parsedEarc = OutputDetector.Parse(
            "SPK|file/private/sound/feature/SpeakerSelection, value = 2\nEARC|  : values=on\nARC|  : values=off\n" +
            "SPDIF|; Item #3 'PCM'; Item #7 'MCH PCM';  : values=7\nPT|  : values=on\nSRC|  : values=10");
        Assert(parsedEarc.Ok && parsedEarc.EarcOn && parsedEarc.ExternalSpeaker && !parsedEarc.IsStandaloneTvSpeakers && parsedEarc.Summary() == "earc", "Parse eARC");
        Assert(parsedEarc.SpdifFormat == "MCH PCM" && parsedEarc.PassThrough == "on" && parsedEarc.IsPassThroughActive, "Parse telemetry MCH PCM/on");

        // Bug Fix #5: Full VETRO SpeakerSelection mapping
        var spkExpected = new (int spk, string name)[]
        {
            (0, "tv-speakers"), (1, "optical"), (2, "hdmi"), (3, "sound-share"), (4, "wifi-speaker"),
            (5, "bluetooth"), (6, "bluetooth"), (8, "symphony"), (9, "optical"), (10, "wifi-symphony"),
            (11, "optical"), (12, "symphony"), (13, "headphones"), (14, "line-out"), (15, "usb-headset"),
            (16, "wifi-symphony"), (17, "symphony"), (18, "optical"), (19, "auracast")
        };
        foreach (var (spkVal, expName) in spkExpected)
        {
            var pSpk = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {spkVal}\nEARC|  : values=off\nARC|  : values=off");
            Assert(pSpk.Summary() == expName, $"SpeakerSelection={spkVal} expected '{expName}' got '{pSpk.Summary()}'");
            Assert(pSpk.IsStandaloneTvSpeakers == (spkVal == 0), $"SpeakerSelection={spkVal} standalone mismatch");
        }
        // Q-Symphony & explicit Bluetooth with lingering eARC flag must report symphony / bluetooth, not earc
        var parsedSymphEarc = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 8\nEARC|  : values=on");
        Assert(parsedSymphEarc.Summary() == "symphony" && !parsedSymphEarc.IsStandaloneTvSpeakers, "Symphony + eARC reports symphony");
        var parsedBtEarc = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 5\nEARC|  : values=on\nPT|  : values=on");
        Assert(parsedBtEarc.Summary() == "bluetooth" && !parsedBtEarc.IsEffectivePassThrough, "Bluetooth + lingering eARC/PT reports bluetooth and NOT Pass-Through");

        // Q-Symphony & stale ALSA flag fixes (v1.5.0-beta.1):
        // 1) Authoritative SpeakerSelection == 0 beats stale SYMPH/EARC/ARC/WIFI/BT flags
        var parsedTvStale = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection: Int32: 0\nSYMPH|  : values=on\nEARC|  : values=on\nARC|  : values=on\nWIFI|  : values=1\nBT|  : values=on");
        Assert(parsedTvStale.Ok && parsedTvStale.SpeakerSelection == 0 && !parsedTvStale.ExternalSpeaker && parsedTvStale.IsStandaloneTvSpeakers && parsedTvStale.Summary() == "tv-speakers",
            $"SpeakerSelection=0 with stale ALSA flags must be tv-speakers standalone, got summary={parsedTvStale.Summary()} ext={parsedTvStale.ExternalSpeaker}");
        var tvStaleDspCfg = new DspConfig { Enabled = true, SoundMode = "cinema", TvParityGainDb = 6.0, Ac3DialogBoost = true };
        var tvStalePlan = Trampoline.ComputeEffectiveDsp(tvStaleDspCfg, parsedTvStale);
        Assert(Math.Abs(tvStalePlan.BaseGainDb - 6.0) < 0.01, $"SpeakerSelection=0 with stale ALSA flags must still apply TV Parity Gain 6.0 dB, got {tvStalePlan.BaseGainDb}");
        Assert(Trampoline.ComputeForceSwAc3(tvStaleDspCfg, parsedTvStale), "SpeakerSelection=0 with stale ALSA flags must allow ComputeForceSwAc3");

        // 2) Optical Q-Symphony (9, 18), HDMI Q-Symphony (8, 12, 17), Wi-Fi Q-Symphony (10, 16) with stale EARC=on & keep-dsp must NOT force SW AC3
        var keepDspAc3Cfg = new DspConfig { Enabled = true, SoundMode = "dialog", DialogBoostDb = 6.0, Ac3DialogBoost = true, EarcDspMode = "keep-dsp" };
        foreach (int qSpk in new[] { 8, 9, 10, 12, 16, 17, 18 })
        {
            var pQ = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {qSpk}\nEARC|  : values=on\nPT|  : values=off");
            Assert(!Trampoline.ComputeForceSwAc3(keepDspAc3Cfg, pQ), $"SpeakerSelection={qSpk} + stale EARC=on must NOT force SW AC3");
        }
        var pRealEarc = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 2\nEARC|  : values=on\nPT|  : values=off");
        Assert(Trampoline.ComputeForceSwAc3(keepDspAc3Cfg, pRealEarc), "Real eARC (SpeakerSelection=2 + EARC=on) with keep-dsp MUST allow ComputeForceSwAc3");

        // 3) Wi-Fi Q-Symphony (10, 16) is excluded from IsDigitalPassThroughOutput / IsEffectivePassThrough; HDMI Q-Symphony (8) is included
        foreach (int wSpk in new[] { 10, 16 })
        {
            var pWifiSymph = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {wSpk}\nPT|  : values=on");
            Assert(pWifiSymph.Summary() == "wifi-symphony" && !pWifiSymph.IsDigitalPassThroughOutput && !pWifiSymph.IsEffectivePassThrough,
                $"Wi-Fi Q-Symphony SpeakerSelection={wSpk} must NOT report Pass-Through");
        }
        var pHdmiSymphPt = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 8\nPT|  : values=on");
        Assert(pHdmiSymphPt.Summary() == "symphony" && pHdmiSymphPt.IsDigitalPassThroughOutput && pHdmiSymphPt.IsEffectivePassThrough,
            "HDMI Q-Symphony SpeakerSelection=8 with PT=on MUST report Pass-Through");

        // Bug #1 & Bug C: ShouldAllow7BandEq uses live swChannels (when present) to allow full vocal EQ on SW 1.0/2.0/4.0 (no discrete FC)
        // while keeping SW 3.0/5.0/5.1/7.1 (with discrete FC) on SM=5 + FC / non-vocal Night EQ
        var tvSw2ch = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "PCM", false, 2);
        var tvSw4ch = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "PCM", false, 4);
        var tvSw6ch = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "PCM", false, 6);
        var tvSwUnk = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "PCM", false, null);
        Assert(TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(false, true), tvSw6ch, pLiving), "HW mmaudiosink allows 7-band EQ");
        Assert(TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(false, false), tvSw6ch, pLiving), "PlusPlayer allows 7-band EQ");
        Assert(TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSw2ch, pLiving), "SW 2.0 auto-mch allows 7-band EQ");
        Assert(TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSw4ch, pLiving), "SW 4.0 Quad Dec0Channels=4 allows 7-band EQ");
        Assert(TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSwUnk, pLiving, swChannels: 4), "SW live swChannels=4 (4.0 Quad, no discrete FC) MUST allow full 7-band vocal EQ");
        Assert(TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSwUnk, pLiving, swChannels: 2), "SW live swChannels=2 overrides null Dec0Channels and allows full 7-band vocal EQ");
        Assert(TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSwUnk, pLiving, swChannels: 1), "SW live swChannels=1 (Mono FLAC) allows full 7-band vocal EQ");
        Assert(!TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSwUnk, pLiving, swChannels: 3), "SW live swChannels=3 (3.0 with FC) blocks vocal EQ double-stack");
        Assert(!TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSw2ch, pLiving, swChannels: 5), "SW live swChannels=5 (5.0->5.1) blocks vocal double-stack");
        Assert(!TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSw6ch, pLiving, swChannels: 6), "SW 5.1 auto-mch blocks vocal double-stack");
        Assert(!TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSw6ch, pLiving, swChannels: 8), "SW 7.1 auto-mch blocks vocal double-stack");
        Assert(!TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSwUnk, pLiving), "SW unknown ch fails safe and blocks vocal double-stack");
        Assert(!TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSw2ch, pF32Down, swChannels: 6), "SW stereo-downmix 5.1 MUST block vocal double-stack");
        Assert(!TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSw2ch, pF32Down, swChannels: null), "SW stereo-downmix unknown ch MUST block vocal double-stack");
        Assert(TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSw2ch, pF32Down, swChannels: 4), "SW stereo-downmix native 4.0 Quad (swChannels=4) MUST allow full 7-band vocal EQ");
        Assert(TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSw2ch, pF32Down, swChannels: 2), "SW stereo-downmix native 2.0 (swChannels=2) MUST allow full 7-band vocal EQ");
        Assert(TvDspGuard.ShouldAllow7BandEq(new MuseSinkSnapshot(true, false), tvSw2ch, pF32Down, swChannels: 1), "SW stereo-downmix native 1.0 (swChannels=1) MUST allow full 7-band vocal EQ");

        // 8. Verify TvDspGuard Bug Fix #1, calibrated 5-preset curves, SM/AV routing, Atmos tv3dActive, 3D interlock & live drift detection
        Assert(TvDspGuard.ShouldForceStandardMode(TvDspGuardMode.Full, false), "Full forces Standard");
        Assert(!TvDspGuard.ShouldForceStandardMode(TvDspGuardMode.KeepTone, false), "Bug Fix #1: KeepTone must NOT force Standard when !enableDsp");
        Assert(!TvDspGuard.ShouldForceStandardMode(TvDspGuardMode.KeepTone, true), "KeepTone must NOT force Standard when enableDsp");
        Assert(!TvDspGuard.ShouldForceStandardMode(TvDspGuardMode.Off, false), "Off must NOT force Standard");

        // Verify standby GetSnapshot() reflects configured mode (not hardcoded Full)
        var snapKeep = TvDspGuard.Update(
            new DspConfig { Enabled = true, SoundMode = "cinema", TvDspGuardMode = "keep-tone" },
            parsedIdle, pLiving, new MuseSinkSnapshot(false, false));
        Assert(snapKeep.Mode == "keep-tone" && TvDspGuard.GetSnapshot().Mode == "keep-tone", "Bug Fix #1: GetSnapshot() in standby preserves configured keep-tone mode");

        // Row 1: Spatial Cinema (spatial-ai default), Smooth Spatial (spatial-smooth), Cinema Loud (amplify-3d), Warm Cinema, 3D Surround, Pure
        Assert(TvDspGuard.ComputeTargetEqDeltasDb(spatialCinemaCfg, allow7BandEq: true) == null, "Spatial Cinema (spatial-ai) returns null EQ");
        Assert(TvDspGuard.ComputeTargetSoundMode(spatialCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true) == 5, "Spatial Cinema uses SM=5 (Amplify)");
        Assert(TvDspGuard.ComputeTargetSoundMode(spatialCinemaCfg, TvDspGuardMode.Full, allow7BandEq: false) == 5, "Spatial Cinema SW MCH uses SM=5 (Amplify)");
        Assert(TvDspGuard.ComputeTargetAiScene(spatialCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Spatial Cinema uses AI=1");
        Assert(TvDspGuard.ComputeTargetAutoVolume(spatialCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Spatial Cinema uses AV=0");
        Assert(!TvDspGuard.ComputeTarget3dSound(spatialCinemaCfg, TvDspGuardMode.Full, 1), "Hard Interlock: Spatial Cinema AI=1 MUST keep 3D=off");
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(spatialCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true, targetAi: 1) == null, "Spatial Cinema @ 0 dB keeps numid=172 stock (null)");
        var spatialCinemaDlgCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "spatial-ai", DialogBoostDb = 6.0 };
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(spatialCinemaDlgCfg, TvDspGuardMode.Full, allow7BandEq: true, targetAi: 1) == TvDspGuard.VocalAiSoundValue, "Spatial Cinema + Dialog Boost > 0 engages numid=172 vocal filter on HW/2.0/4.0");
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(spatialCinemaDlgCfg, TvDspGuardMode.Full, allow7BandEq: false, targetAi: 1) == null, "Spatial Cinema + Dialog Boost > 0 keeps numid=172=0 on SW MCH (uses discrete FC)");

        Assert(TvDspGuard.ComputeTargetSoundMode(smoothCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true) == 5, "Smooth Spatial uses SM=5");
        Assert(TvDspGuard.ComputeTargetAiScene(smoothCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Smooth Spatial uses AI=1");
        Assert(TvDspGuard.ComputeTargetAutoVolume(smoothCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Smooth Spatial uses AV=0");
        Assert(!TvDspGuard.ComputeTarget3dSound(smoothCinemaCfg, TvDspGuardMode.Full, 1), "Hard Interlock: Smooth Spatial AI=1 MUST keep 3D=off");
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(smoothCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true, targetAi: 1) == TvDspGuard.VocalAiSoundValue, "Smooth Spatial engages numid=172 vocal/treble filter");
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(smoothCinemaCfg, TvDspGuardMode.Full, allow7BandEq: false, targetAi: 1) == TvDspGuard.VocalAiSoundValue, "Smooth Spatial @ 0 dB FC engages numid=172 on SW MCH too");
        var smoothCinemaDlgCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "spatial-smooth", DialogBoostDb = 6.0 };
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(smoothCinemaDlgCfg, TvDspGuardMode.Full, allow7BandEq: false, targetAi: 1) == null, "Smooth Spatial + Dialog Boost > 0 on SW MCH avoids double-stacking numid=172 on discrete FC");

        Assert(TvDspGuard.ComputeTargetEqDeltasDb(cinemaAmp3dCfg, allow7BandEq: true) == null, "Cinema Loud (amplify-3d) returns null EQ (SM=5 ignores EQ)");
        Assert(TvDspGuard.ComputeTargetEqDeltasDb(cinemaAmp3dCfg, allow7BandEq: false) == null, "Cinema Loud SW MCH returns null EQ");
        Assert(TvDspGuard.ComputeTargetSoundMode(cinemaAmp3dCfg, TvDspGuardMode.Full, allow7BandEq: true) == 5, "Cinema Loud HW/2.0/4.0 uses SM=5 (Amplify)");
        Assert(TvDspGuard.ComputeTargetSoundMode(cinemaAmp3dCfg, TvDspGuardMode.Full, allow7BandEq: false) == 5, "Cinema Loud SW MCH uses SM=5 (Amplify)");
        Assert(TvDspGuard.ComputeTargetAutoVolume(cinemaAmp3dCfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Cinema Loud uses AV=0");
        Assert(TvDspGuard.ComputeTargetAiScene(cinemaAmp3dCfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Cinema Loud uses AI=0");
        Assert(TvDspGuard.ComputeTarget3dSound(cinemaAmp3dCfg, TvDspGuardMode.Full, 0), "Cinema Loud enables 3D=on when AI=0");
        Assert(TvDspGuard.ComputeReported3dActive(true, true, atmosPresent: false), "tv3dActive == true when engaged, 3D=on, non-Atmos");
        Assert(!TvDspGuard.ComputeReported3dActive(true, true, atmosPresent: true), "tv3dActive == false when AtmosPresent == true (MS12 Atmos DAP bypasses dnse 3d)");

        var eqLiving = TvDspGuard.ComputeTargetEqDeltasDb(livingCinemaCfg, allow7BandEq: true);
        Assert(eqLiving != null && eqLiving.SequenceEqual(new[] { 4, 0, 1, 5, 6, 3, -1 }), "Warm Cinema Open Cinema EQ deltas [+4,0,+1,+5,+6,+3,-1]");
        Assert(TvDspGuard.ComputeTargetEqValues(eqLiving!, TvDspGuardMode.Full).SequenceEqual(new[] { 70, 50, 55, 75, 80, 65, 45 }), "Warm Cinema Open Cinema EQ [70,50,55,75,80,65,45]");
        var eqLivingSw = TvDspGuard.ComputeTargetEqDeltasDb(livingCinemaCfg, allow7BandEq: false);
        Assert(eqLivingSw != null && TvDspGuard.ComputeTargetEqValues(eqLivingSw, TvDspGuardMode.Full).SequenceEqual(new[] { 70, 50, 55, 75, 80, 65, 45 }), "Warm Cinema SW MCH also gets Open Cinema EQ [70,50,55,75,80,65,45]");
        Assert(TvDspGuard.ComputeTargetAiScene(livingCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Warm Cinema forces AI=0");
        Assert(TvDspGuard.ComputeTargetSoundMode(livingCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Warm Cinema uses SM=1");
        Assert(TvDspGuard.ComputeTargetAutoVolume(livingCinemaCfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Warm Cinema uses AV=0");
        Assert(!TvDspGuard.ComputeTarget3dSound(livingCinemaCfg, TvDspGuardMode.Full, 0), "Warm Cinema keeps 3D=off");

        var eq3d = TvDspGuard.ComputeTargetEqDeltasDb(cinema3dCfg, allow7BandEq: false);
        Assert(eq3d != null && TvDspGuard.ComputeTargetEqValues(eq3d, TvDspGuardMode.Full).SequenceEqual(new[] { 70, 50, 55, 75, 80, 65, 45 }), "3D Surround gets Open Cinema EQ");
        Assert(TvDspGuard.ComputeTargetSoundMode(cinema3dCfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "3D Surround uses SM=1");
        Assert(TvDspGuard.ComputeTarget3dSound(cinema3dCfg, TvDspGuardMode.Full, 0), "3D Surround enables 3D=on when AI=0");
        Assert(!TvDspGuard.ComputeTarget3dSound(cinema3dCfg, TvDspGuardMode.Full, 1), "Hard Interlock: 3D MUST NEVER enable when targetAi != 0");
        Assert(!TvDspGuard.ComputeTarget3dSound(cinema3dCfg, TvDspGuardMode.Off, 0), "Hard Interlock: 3D MUST NEVER enable when Guard == Off");

        Assert(TvDspGuard.ComputeTargetEqDeltasDb(pureCinemaCfg, allow7BandEq: true) == null, "Pure Cinema has flat (null) EQ");
        Assert(TvDspGuard.ComputeTargetEqDeltasDb(origCfg, allow7BandEq: true) == null, "Original (Music) has null EQ");
        Assert(TvDspGuard.ComputeTargetAiScene(origCfg, TvDspGuardMode.Full, allow7BandEq: true) == -1, "Original (Music) leaves AI scene untouched");
        Assert(TvDspGuard.ComputeTargetSoundMode(origCfg, TvDspGuardMode.Full, allow7BandEq: true) == -1, "Original (Music) leaves SoundMode untouched");
        Assert(TvDspGuard.ComputeTargetAutoVolume(origCfg, TvDspGuardMode.Full, allow7BandEq: true) == -1, "Original (Music) leaves AutoVolume untouched");
        Assert(!TvDspGuard.ComputeTarget3dSound(origCfg, TvDspGuardMode.Full, -1), "Original (Music) forces 3D=off");

        // Row 2: Clear Dialog — HW/SW 1.0-2.0-4.0 (SM=5 + AI=1 + AV=0 + numid=172 vocal filter) vs SW MCH with FC (SM=5 + AI=1 + AV=0 + numid=172=0 + discrete FC)
        var dialog6Cfg = new DspConfig { Enabled = true, SoundMode = "dialog", DialogBoostDb = 6.0, ExtraDialog = false };
        Assert(TvDspGuard.ComputeTargetEqDeltasDb(dialog6Cfg, allow7BandEq: true) == null, "Clear Dialog HW/2.0/4.0 uses SM=5 + AI=1 + numid=172 (null 7-band EQ)");
        Assert(TvDspGuard.ComputeTargetSoundMode(dialog6Cfg, TvDspGuardMode.Full, allow7BandEq: true) == 5, "Clear Dialog HW/2.0/4.0 uses SM=5 Amplify");
        Assert(TvDspGuard.ComputeTargetAiScene(dialog6Cfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Clear Dialog HW/2.0/4.0 keeps AI=1 spatiality");
        Assert(TvDspGuard.ComputeTargetAutoVolume(dialog6Cfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Clear Dialog HW/2.0/4.0 uses AV=0");
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(dialog6Cfg, TvDspGuardMode.Full, allow7BandEq: true, targetAi: 1) == TvDspGuard.VocalAiSoundValue, "Clear Dialog HW/2.0/4.0 engages numid=172 vocal filter");
        Assert(TvDspGuard.ComputeTargetEqDeltasDb(dialog6Cfg, allow7BandEq: false) == null, "Clear Dialog SW MCH keeps TV EQ null (uses discrete FC on SM=5)");
        Assert(TvDspGuard.ComputeTargetSoundMode(dialog6Cfg, TvDspGuardMode.Full, allow7BandEq: false) == 5, "Clear Dialog SW MCH uses SM=5 Amplify");
        Assert(TvDspGuard.ComputeTargetAiScene(dialog6Cfg, TvDspGuardMode.Full, allow7BandEq: false) == 1, "Clear Dialog SW MCH keeps AI=1 spatiality");
        Assert(TvDspGuard.ComputeTargetAutoVolume(dialog6Cfg, TvDspGuardMode.Full, allow7BandEq: false) == 0, "Clear Dialog SW MCH uses AV=0");
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(dialog6Cfg, TvDspGuardMode.Full, allow7BandEq: false, targetAi: 1) == null, "Clear Dialog SW MCH keeps numid=172=0 so discrete FC is not double-colored");
        Assert(!TvDspGuard.ComputeTarget3dSound(dialog6Cfg, TvDspGuardMode.Full, 1), "Hard Interlock: Clear Dialog AI=1 keeps 3D=off");

        // Row 3: Max Dialog — HW/SW 1.0-2.0-4.0 (SM=1 + AI=0 + AV=0 NO AGC collapse! + Speech Isolation C500) vs SW MCH with FC (SM=5 + AI=1 + AV=0 + null EQ + +9 dB FC)
        var dialog9Cfg = new DspConfig { Enabled = true, SoundMode = "dialog", DialogBoostDb = 9.0, ExtraDialog = false };
        var eqDlg9Tv = TvDspGuard.ComputeTargetEqDeltasDb(dialog9Cfg, allow7BandEq: true);
        Assert(eqDlg9Tv != null && eqDlg9Tv.SequenceEqual(new[] { -10, -10, -5, 10, 10, 10, 5 }), "Max Dialog HW/2.0/4.0 C500 deltas [-10,-10,-5,+10,+10,+10,+5]");
        Assert(TvDspGuard.ComputeTargetEqValues(eqDlg9Tv!, TvDspGuardMode.Full).SequenceEqual(new[] { 0, 0, 25, 100, 100, 100, 75 }), "Max Dialog C500 EQ [0,0,25,100,100,100,75]");
        Assert(TvDspGuard.ComputeTargetSoundMode(dialog9Cfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Max Dialog HW/2.0/4.0 uses SM=1 Standard");
        Assert(TvDspGuard.ComputeTargetAutoVolume(dialog9Cfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Max Dialog HW/2.0/4.0 uses AV=0 (no -8.4 dB AGC collapse!)");
        Assert(TvDspGuard.ComputeTargetAiScene(dialog9Cfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Max Dialog HW/2.0/4.0 forces AI=0 for C500 EQ");
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(dialog9Cfg, TvDspGuardMode.Full, allow7BandEq: true, targetAi: 0) == null, "Max Dialog HW/2.0/4.0 keeps numid=172=0");
        Assert(TvDspGuard.ComputeTargetEqDeltasDb(dialog9Cfg, allow7BandEq: false) == null, "Max Dialog SW MCH keeps TV EQ null (uses discrete +9 dB FC on SM=5)");
        Assert(TvDspGuard.ComputeTargetSoundMode(dialog9Cfg, TvDspGuardMode.Full, allow7BandEq: false) == 5, "Max Dialog SW MCH uses SM=5 Amplify");
        Assert(TvDspGuard.ComputeTargetAutoVolume(dialog9Cfg, TvDspGuardMode.Full, allow7BandEq: false) == 0, "Max Dialog SW MCH uses AV=0");
        Assert(TvDspGuard.ComputeTargetAiScene(dialog9Cfg, TvDspGuardMode.Full, allow7BandEq: false) == 1, "Max Dialog SW MCH keeps AI=1 spatiality");
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(dialog9Cfg, TvDspGuardMode.Full, allow7BandEq: false, targetAi: 1) == null, "Max Dialog SW MCH keeps numid=172=0");
        Assert(!TvDspGuard.ComputeTarget3dSound(dialog9Cfg, TvDspGuardMode.Full, 0), "Max Dialog keeps 3D=off");
        Assert(!TvDspGuard.ComputeTarget3dSound(dialog9Cfg, TvDspGuardMode.Full, 1), "Hard Interlock: Max Dialog SW AI=1 keeps 3D=off");

        // Row 4: Night — SM=1 + AI=0 + AV=1 + Soft Night EQ (HW/SW 1.0-2.0-4.0) vs Soft Night Bass-Cut (SW MCH)
        var nightBaseCfg = new DspConfig { Enabled = true, SoundMode = "night", NightMode = true, TvParityGainDb = 6.0, DialogBoostDb = 3.0, ExtraDialog = false };
        var eqNightBase = TvDspGuard.ComputeTargetEqDeltasDb(nightBaseCfg, allow7BandEq: true);
        Assert(eqNightBase != null && eqNightBase.SequenceEqual(new[] { -10, -8, 0, 7, 7, 2, -7 }), "Night HW/2.0/4.0 Soft Night deltas [-10,-8,0,+7,+7,+2,-7]");
        Assert(TvDspGuard.ComputeTargetEqValues(eqNightBase!, TvDspGuardMode.Full).SequenceEqual(new[] { 0, 10, 50, 85, 85, 60, 15 }), "Night HW/2.0/4.0 Soft Night EQ [0,10,50,85,85,60,15]");
        var eqNightSw = TvDspGuard.ComputeTargetEqDeltasDb(nightBaseCfg, allow7BandEq: false);
        Assert(eqNightSw != null && eqNightSw.SequenceEqual(new[] { -10, -8, 0, 0, 0, -2, -7 }), "Night SW MCH Soft Night Bass-Cut deltas [-10,-8,0,0,0,-2,-7]");
        Assert(TvDspGuard.ComputeTargetEqValues(eqNightSw!, TvDspGuardMode.Full).SequenceEqual(new[] { 0, 10, 50, 50, 50, 40, 15 }), "Night SW MCH Soft Night Bass-Cut EQ [0,10,50,50,50,40,15]");
        Assert(TvDspGuard.ComputeTargetSoundMode(nightBaseCfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Night HW uses SM=1");
        Assert(TvDspGuard.ComputeTargetSoundMode(nightBaseCfg, TvDspGuardMode.Full, allow7BandEq: false) == 1, "Night SW MCH uses SM=1");
        Assert(TvDspGuard.ComputeTargetAutoVolume(nightBaseCfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Night HW uses AV=1");
        Assert(TvDspGuard.ComputeTargetAutoVolume(nightBaseCfg, TvDspGuardMode.Full, allow7BandEq: false) == 1, "Night SW MCH uses AV=1");
        Assert(TvDspGuard.ComputeTargetAiScene(nightBaseCfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Night forces AI=0");
        var nightZeroCfg = new DspConfig { Enabled = true, SoundMode = "night", NightMode = true, DialogBoostDb = 0.0, ExtraDialog = false };
        var eqNightZero = TvDspGuard.ComputeTargetEqDeltasDb(nightZeroCfg, allow7BandEq: true);
        Assert(eqNightZero != null && TvDspGuard.ComputeTargetEqValues(eqNightZero, TvDspGuardMode.Full).SequenceEqual(new[] { 0, 10, 50, 50, 50, 40, 15 }), "Night 0 dB EQ [0,10,50,50,50,40,15]");

        // Verify live drift detection (DnseScene, Dnse3dOn, SoundMode, AutoVolume, 7-Band EQ)
        var driftOutClean = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 0, false);
        var driftLiveClean = TvDspGuard.ParseAvocLiveDrift(
            "SM0=ui 1 0\nAV0=ui 1 0\nEQ0_0=ii 0 0\nEQ0_1=ii 0 0\nEQ0_2=ii 25 0\nEQ0_3=ii 100 0\nEQ0_4=ii 100 0\nEQ0_5=ii 100 0\nEQ0_6=ii 75 0");
        var expectedC500 = new[] { 0, 0, 25, 100, 100, 100, 75 };
        Assert(!TvDspGuard.HasLiveAvocDrift(0, false, 1, 1, true, expectedC500, driftOutClean, driftLiveClean), "No drift when SM, AV, EQ, SCN, 3D all match");
        var driftLiveSm = TvDspGuard.ParseAvocLiveDrift("SM0=ui 5 0\nAV0=ui 1 0");
        Assert(TvDspGuard.HasLiveAvocDrift(0, false, 1, 1, false, null, driftOutClean, driftLiveSm), "Drift detected on SoundMode reset (1 -> 5)");
        var driftLiveAv = TvDspGuard.ParseAvocLiveDrift("SM0=ui 1 0\nAV0=ui 0 0");
        Assert(TvDspGuard.HasLiveAvocDrift(0, false, 1, 1, false, null, driftOutClean, driftLiveAv), "Drift detected on AutoVolume reset (1 -> 0)");
        var driftLiveEq = TvDspGuard.ParseAvocLiveDrift(
            "SM0=ui 1 0\nAV0=ui 1 0\nEQ0_0=ii 0 0\nEQ0_1=ii 0 0\nEQ0_2=ii 25 0\nEQ0_3=ii 50 0\nEQ0_4=ii 100 0\nEQ0_5=ii 100 0\nEQ0_6=ii 75 0");
        Assert(TvDspGuard.HasLiveAvocDrift(0, false, 1, 1, true, expectedC500, driftOutClean, driftLiveEq), "Drift detected on 7-Band EQ band 3 reset (100 -> 50)");
        Assert(!TvDspGuard.HasLiveAvocDrift(0, false, -1, 1, false, null, driftOutClean, driftLiveSm), "No false SM drift when targetSm == -1 (KeepTone)");
        var driftOutAi = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false);
        Assert(TvDspGuard.HasLiveAvocDrift(0, false, 1, 0, false, null, driftOutAi, null), "Drift detected on DnseScene > 0");
        var driftOut3d = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 0, false);
        Assert(TvDspGuard.HasLiveAvocDrift(0, true, 5, 0, false, null, driftOut3d, null), "Drift detected on Dnse3dOn == false when 3D expected on");
        var driftOutAiDropped = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 0, false, default, TvDspGuard.VocalAiSoundValue);
        Assert(TvDspGuard.HasLiveAvocDrift(1, false, 5, 0, false, null, driftOutAiDropped, null, TvDspGuard.VocalAiSoundValue), "Drift detected when AI=1 expected but DnseScene == 0");
        var driftOutAiSoundReset = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false, default, TvDspGuard.StockAiSoundValue);
        Assert(TvDspGuard.HasLiveAvocDrift(1, false, 5, 0, false, null, driftOutAiSoundReset, null, TvDspGuard.VocalAiSoundValue), "Drift detected when numid=172 reset to stock while VocalAiSoundValue expected");
        var driftOutAiSoundOk = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false, default, TvDspGuard.VocalAiSoundValue);
        Assert(!TvDspGuard.HasLiveAvocDrift(1, false, 5, 0, false, null, driftOutAiSoundOk, null, TvDspGuard.VocalAiSoundValue), "No drift when AI=1, D3D=off, and numid=172 matches VocalAiSoundValue");
        var driftOutAiSoundDirty = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false, default, TvDspGuard.VocalAiSoundValue);
        Assert(TvDspGuard.HasLiveAvocDrift(1, false, 5, 0, false, null, driftOutAiSoundDirty, null, null), "Drift detected when numid=172 is dirty (VocalAiSoundValue) while stock (null) is expected");
        var driftOutAiSoundStockOk = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false, default, TvDspGuard.StockAiSoundValue);
        Assert(!TvDspGuard.HasLiveAvocDrift(1, false, 5, 0, false, null, driftOutAiSoundStockOk, null, null), "No drift when AI=1, D3D=off, and numid=172 matches stock 0,0,0,0,0,0,0,0");

        // Verify stale-probe freshness gate prevents redundant AVOC thrashing & false 3D kill before next 1.5s probe
        var tApply = new DateTime(2026, 6, 1, 12, 0, 10, DateTimeKind.Utc);
        var staleSameRef = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false, tApply.AddMilliseconds(-500));
        var staleInFlight = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false, tApply.AddMilliseconds(-100));
        var freshPostApply = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false, tApply.AddMilliseconds(500));
        Assert(!TvDspGuard.IsOutputFreshSinceApply(staleSameRef, staleSameRef, tApply), "Same AudioOutputState ref after ApplyGuardLocked must be treated as stale");
        Assert(!TvDspGuard.IsOutputFreshSinceApply(staleInFlight, staleSameRef, tApply), "In-flight probe started before ApplyGuardLocked must be treated as stale");
        Assert(TvDspGuard.IsOutputFreshSinceApply(freshPostApply, staleSameRef, tApply), "Fresh probe started after ApplyGuardLocked must be eligible for drift/collision detection");
        Assert(TvDspGuard.IsOutputFreshSinceApply(staleSameRef, null, DateTime.MinValue), "Before any apply, output is fresh");

        // On non-Linux hosts, also exercise TvDspGuard.Update() Atmos tv3dActive=false (HW) vs true (stale Atmos on SW mmpcmsink) & AutoVolActive snapshot transitions
        if (!Compat.IsLinux())
        {
            var hwAtmosOut = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", true, 6, false, 0, true);
            var hwDdOut = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 0, true);
            var snapAtmos = TvDspGuard.Update(cinemaAmp3dCfg, hwAtmosOut, pCinemaAmp3d, new MuseSinkSnapshot(false, true));
            Assert(snapAtmos.Engaged && !snapAtmos.ThreeDActive, "Snapshot reports tv3dActive=false when AtmosPresent==true on HW");
            Assert(!TvDspGuard.GetSnapshot().ThreeDActive, "GetSnapshot() also reports tv3dActive=false when AtmosPresent==true on HW");
            var snapSwStaleAtmos = TvDspGuard.Update(cinemaAmp3dCfg, hwAtmosOut, pCinemaAmp3d, new MuseSinkSnapshot(true, false), swChannels: 6);
            Assert(snapSwStaleAtmos.Engaged && snapSwStaleAtmos.ThreeDActive, "SW mmpcmsink ignores stale AtmosPresent==true and reports tv3dActive=true");
            var snapDd = TvDspGuard.Update(cinemaAmp3dCfg, hwDdOut, pCinemaAmp3d, new MuseSinkSnapshot(false, true));
            Assert(snapDd.Engaged && snapDd.ThreeDActive, "Snapshot reports tv3dActive=true when AtmosPresent==false");
            var snapDlgHw = TvDspGuard.Update(dialog6Cfg, hwDdOut, Trampoline.ComputeEffectiveDsp(dialog6Cfg, hwDdOut), new MuseSinkSnapshot(false, true));
            Assert(snapDlgHw.Engaged && snapDlgHw.AiBoostActive && !snapDlgHw.AutoVolActive && !snapDlgHw.EqActive && !snapDlgHw.ThreeDActive, "Clear Dialog HW sets AiBoostActive=true (numid=172), AutoVolActive=false, EqActive=false, ThreeDActive=false");
            var snapDlgSw = TvDspGuard.Update(dialog6Cfg, tvSw6ch, Trampoline.ComputeEffectiveDsp(dialog6Cfg, tvSw6ch), new MuseSinkSnapshot(true, false), swChannels: 6);
            Assert(snapDlgSw.Engaged && !snapDlgSw.AiBoostActive && !snapDlgSw.AutoVolActive && !snapDlgSw.EqActive && !snapDlgSw.ThreeDActive, "Clear Dialog SW 5.1 sets AiBoostActive=false (uses discrete FC), EqActive=false");
            var snapMaxHw = TvDspGuard.Update(dialog9Cfg, hwDdOut, Trampoline.ComputeEffectiveDsp(dialog9Cfg, hwDdOut), new MuseSinkSnapshot(false, true));
            Assert(snapMaxHw.Engaged && !snapMaxHw.AutoVolActive && !snapMaxHw.NightActive && snapMaxHw.EqActive && !snapMaxHw.AiBoostActive, "Max Dialog HW sets AutoVolActive=false (no AGC collapse!), NightActive=false, EqActive=true, AiBoostActive=false");
            var snapMaxSw4 = TvDspGuard.Update(dialog9Cfg, tvSw4ch, Trampoline.ComputeEffectiveDsp(dialog9Cfg, tvSw4ch), new MuseSinkSnapshot(true, false), swChannels: 4);
            Assert(snapMaxSw4.Engaged && !snapMaxSw4.AutoVolActive && !snapMaxSw4.NightActive && snapMaxSw4.EqActive && !snapMaxSw4.AiBoostActive, "Max Dialog SW 4.0 Quad sets AutoVolActive=false, EqActive=true (C500)");
            var snapMaxSw = TvDspGuard.Update(dialog9Cfg, tvSw6ch, Trampoline.ComputeEffectiveDsp(dialog9Cfg, tvSw6ch), new MuseSinkSnapshot(true, false), swChannels: 6);
            Assert(snapMaxSw.Engaged && !snapMaxSw.AutoVolActive && !snapMaxSw.EqActive && !snapMaxSw.AiBoostActive, "Max Dialog SW 5.1 sets AutoVolActive=false, EqActive=false, AiBoostActive=false (SM=5 + AI=1 + FC)");
            TvDspGuard.RestoreUnconditional();
        }

        // Verify active-playback gate transitions (SW mmpcmsink, HW mmaudiosink, PlusPlayer, Original, Hysteresis, External, DEC1)
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var trSw = TvDspGuard.EvaluateTransition(true, "cinema", TvDspGuardMode.Full, true, true, 10, false, new MuseSinkSnapshot(true, false), false, null, t0);
        Assert(trSw == ("engage", "active", "engaged-mmpcmsink"), "Guard engages on TV speakers + SW mmpcmsink");
        var trHw = TvDspGuard.EvaluateTransition(true, "cinema", TvDspGuardMode.Full, true, true, 10, true, new MuseSinkSnapshot(false, true), false, null, t0);
        Assert(trHw == ("engage", "active", "engaged-hw-codec"), "Guard engages on TV speakers + HW mmaudiosink (mainOut=10 & dec0Locked)");
        var trPp = TvDspGuard.EvaluateTransition(true, "night", TvDspGuardMode.Full, true, true, 10, true, new MuseSinkSnapshot(false, false), false, null, t0);
        Assert(trPp == ("engage", "active", "engaged-plusplayer"), "Guard engages on TV speakers + PlusPlayer (mainOut=10 & dec0Locked)");
        var trYtOpus = TvDspGuard.EvaluateTransition(true, "dialog", TvDspGuardMode.Full, true, true, 10, false, new MuseSinkSnapshot(false, false), false, null, t0, mainOutMuted: false);
        Assert(trYtOpus == ("engage", "active", "engaged-plusplayer"), "Guard engages on YouTube Cobalt OPUS (mainOut=10, dec0Locked=false, mainOutMuted=false)");
        var trMuted = TvDspGuard.EvaluateTransition(true, "dialog", TvDspGuardMode.Full, true, true, 10, false, new MuseSinkSnapshot(false, false), false, null, t0, mainOutMuted: true);
        Assert(trMuted == ("noop", "standby", "standby-idle"), "Guard stays standby when mainOut=10, dec0Locked=false and mainOutMuted=true");
        var trPreRoll = TvDspGuard.EvaluateTransition(true, "dialog", TvDspGuardMode.Full, true, true, 10, false, new MuseSinkSnapshot(false, false), false, null, t0, mainOutMuted: true, preRollActive: true);
        Assert(trPreRoll == ("engage", "active", "engaged-plusplayer"), "Guard engages during muted DEC0 pre-roll window (preRollActive=true)");
        var trPreRollOff = TvDspGuard.EvaluateTransition(true, "dialog", TvDspGuardMode.Full, true, true, 10, false, new MuseSinkSnapshot(false, false), false, null, t0, mainOutMuted: true, preRollActive: false);
        Assert(trPreRollOff == ("noop", "standby", "standby-idle"), "Guard stays standby when muted and preRollActive=false");
        var trIdle = TvDspGuard.EvaluateTransition(true, "cinema", TvDspGuardMode.Full, true, true, 12, false, new MuseSinkSnapshot(false, false), false, null, t0, mainOutMuted: false);
        Assert(trIdle == ("noop", "standby", "standby-idle"), "Guard stays standby on idle SRC=12");
        var trOrig = TvDspGuard.EvaluateTransition(true, "original", TvDspGuardMode.Full, false, true, 10, true, new MuseSinkSnapshot(false, true), true, null, t0);
        Assert(trOrig == ("restore-now", "bypass", "original-bypass"), "Original mode restores AVOC immediately without disabling Layer 0A");
        var trHold = TvDspGuard.EvaluateTransition(true, "cinema", TvDspGuardMode.Full, true, true, 12, false, new MuseSinkSnapshot(false, false), true, t0, t0.AddMilliseconds(1000));
        Assert(trHold == ("hold", "active", "hysteresis-hold"), "Guard holds during 1.8s pause/seek hysteresis");
        var trExpire = TvDspGuard.EvaluateTransition(true, "cinema", TvDspGuardMode.Full, true, true, 12, false, new MuseSinkSnapshot(false, false), true, t0, t0.AddMilliseconds(1850));
        Assert(trExpire == ("restore-now", "standby", "standby-idle"), "Guard restores after hysteresis expires");
        var trExt = TvDspGuard.EvaluateTransition(true, "cinema", TvDspGuardMode.Full, true, false, 10, true, new MuseSinkSnapshot(true, false), true, null, t0);
        Assert(trExt == ("restore-now", "standby", "standby-external"), "Guard restores on external speaker");
        var trDec1 = TvDspGuard.EvaluateTransition(true, "cinema", TvDspGuardMode.Full, true, true, 11, true, new MuseSinkSnapshot(true, false), true, null, t0);
        Assert(trDec1 == ("restore-now", "standby", "standby-dec1"), "Guard yields on DEC1");

        var avocParsed = TvDspGuard.ParseAvocBatch(
            "SM0=ui 1 0\nSM1=ui 5 0\nAV0=ui 2 0\nAV1=ui 0 0\nAI=ii 1 0\nSCN=  : values=0,17830838,543,0\n" +
            "AVALSA=  : values=1\nSMALSA=  : values=1\n" +
            "EQ0_0=ii 45 0\nEQ1_0=ii 50 0\nEQ0_4=ii 60 0\nEQ1_4=ii 50 0");
        Assert(avocParsed.Sm0Ok && avocParsed.LiveSm == 1 && avocParsed.Sm1Ok && avocParsed.DbSm == 5, "ParseAvocBatch SM");
        Assert(avocParsed.Av0Ok && avocParsed.LiveAv == 2 && avocParsed.Av1Ok && avocParsed.DbAv == 0, "ParseAvocBatch AV");
        Assert(avocParsed.AiOk && avocParsed.DbAi == 1 && avocParsed.LiveScene == 0, "ParseAvocBatch AI/SCN");
        Assert(avocParsed.AlsaAvOk && avocParsed.AlsaAv == 1 && avocParsed.AlsaSmOk && avocParsed.AlsaSm == 1 && avocParsed.ShellOk, "ParseAvocBatch AVALSA/SMALSA/ShellOk");
        Assert(avocParsed.EqLiveOk[0] && avocParsed.LiveEq[0] == 45 && avocParsed.EqDbOk[0] && avocParsed.DbEq[0] == 50, "ParseAvocBatch EQ band 0");
        Assert(avocParsed.EqLiveOk[4] && avocParsed.LiveEq[4] == 60 && avocParsed.EqDbOk[4] && avocParsed.DbEq[4] == 50, "ParseAvocBatch EQ band 4");

        // 9. Verify ALSA 'dnse auto vol' & 'sound mode' parsing, desync detection, bounce healing, stream-open settle re-check, RunShell hardening & event ring buffer
        var parsedAlsa = OutputDetector.Parse(
            "SPK|file/private/sound/feature/SpeakerSelection, value = 0\n" +
            "EARC|  : values=off\nARC|  : values=off\nSRC|  : values=10\nLOCK|  : values=1\nCODEC|; Item #2 'EAC3';  : values=2\n" +
            "SCN|  : values=0,0,0,0\nD3D|  : values=off\nAVALSA|  : values=1\nSMALSA|  : values=1");
        Assert(parsedAlsa.AlsaAutoVol == 1 && parsedAlsa.AlsaSoundMode == 1, "OutputDetector parses AVALSA & SMALSA");
        var parsedAlsaDrifted = OutputDetector.Parse(
            "SPK|file/private/sound/feature/SpeakerSelection, value = 0\n" +
            "EARC|  : values=off\nARC|  : values=off\nSRC|  : values=10\nLOCK|  : values=1\nCODEC|; Item #2 'EAC3';  : values=2\n" +
            "SCN|  : values=0,0,0,0\nD3D|  : values=off\nAVALSA|  : values=0\nSMALSA|  : values=5");
        Assert(parsedAlsaDrifted.AlsaAutoVol == 0 && parsedAlsaDrifted.AlsaSoundMode == 5, "OutputDetector parses drifted AVALSA=0 & SMALSA=5");
        Assert(parsedAlsa.TelemetryFingerprint() != parsedAlsaDrifted.TelemetryFingerprint(), "TelemetryFingerprint includes AlsaAutoVol & AlsaSoundMode");

        // HasLiveAvocDrift / DescribeLiveAvocDrift detects ALSA vs AVOC desync even when D-Bus SM0/AV0 cache matches target!
        var liveDriftDesyncAv = TvDspGuard.ParseAvocLiveDrift("SM0=ui 1 0\nSMALSA=  : values=1\nAV0=ui 1 0\nAVALSA=  : values=0\nSCN=  : values=0,0,0,0\nD3D=  : values=off");
        Assert(liveDriftDesyncAv.AlsaAvOk && liveDriftDesyncAv.AlsaAv == 0 && liveDriftDesyncAv.AlsaSmOk && liveDriftDesyncAv.AlsaSm == 1, "ParseAvocLiveDrift parses AVALSA/SMALSA");
        Assert(TvDspGuard.DescribeLiveAvocDrift(0, false, 1, 1, false, null, null, liveDriftDesyncAv) == "alsaAv=0!=1", "DescribeLiveAvocDrift catches ALSA AutoVol desync when AV0==1");
        Assert(TvDspGuard.HasLiveAvocDrift(0, false, 1, 1, false, null, null, liveDriftDesyncAv), "HasLiveAvocDrift catches ALSA AutoVol desync");
        var liveDriftDesyncSm = TvDspGuard.ParseAvocLiveDrift("SM0=ui 1 0\nSMALSA=  : values=5\nAV0=ui 1 0\nAVALSA=  : values=1");
        Assert(TvDspGuard.DescribeLiveAvocDrift(0, false, 1, 1, false, null, null, liveDriftDesyncSm) == "alsaSm=5!=1", "DescribeLiveAvocDrift catches ALSA SoundMode desync when SM0==1");
        Assert(TvDspGuard.DescribeLiveAvocDrift(0, false, 1, 1, false, null, parsedAlsaDrifted, null) == "alsaSm=5!=1", "AudioOutputState probe catches ALSA SM desync");
        var parsedAlsaAvOnly = parsedAlsa with { AlsaAutoVol = 0 };
        Assert(TvDspGuard.DescribeLiveAvocDrift(0, false, 1, 1, false, null, parsedAlsaAvOnly, null) == "alsaAv=0!=1", "AudioOutputState probe catches ALSA AV desync");
        Assert(TvDspGuard.DescribeLiveAvocDrift(0, false, 1, 1, false, null, parsedAlsa, null) == null, "No drift when ALSA SM=1 and AV=1 match Night targets");

        // BuildApplyPlan: bounce healing when D-Bus cache matches target while hardware ALSA drifted
        var eqFlatOk = new[] { true, true, true, true, true, true, true };
        var eqFlatVals = new[] { 50, 50, 50, 50, 50, 50, 50 };
        var batchAvDesync = new AvocBatchState(
            Sm0Ok: true, LiveSm: 1, Sm1Ok: true, DbSm: 5,
            Av0Ok: true, LiveAv: 1, Av1Ok: true, DbAv: 0,
            AiOk: true, DbAi: 1, LiveScene: 0,
            EqLiveOk: eqFlatOk, LiveEq: eqFlatVals, EqDbOk: eqFlatOk, DbEq: eqFlatVals,
            D3dOk: true, Live3d: false, AiSoundOk: true, LiveAiSound: TvDspGuard.StockAiSoundValue,
            AlsaAvOk: true, AlsaAv: 0, AlsaSmOk: true, AlsaSm: 1, ShellOk: true);
        var planAvBounce = TvDspGuard.BuildApplyPlan(
            TvDspGuardMode.Full, targetSm: 1, targetAv: 1, target3d: false, targetEqDeltas: null, targetAi: 0, targetAiSound: null,
            batchAvDesync, soundModeForced: true, autoVolModified: true, aiSceneForced: true, aiSoundForced: false, threeDForced: false, needLiveEq: false);
        Assert(planAvBounce.BouncedAv && !planAvBounce.BouncedSm, "BuildApplyPlan sets BouncedAv when AV0==1 && AVALSA==0");
        Assert(planAvBounce.Script.Contains("SetAutoVolume uu 0 0") && planAvBounce.Script.Contains("sleep 0.15;") && planAvBounce.Script.Contains("SetAutoVolume uu 1 0"),
            $"BuildApplyPlan must bounce SetAutoVolume 0 -> 1: {planAvBounce.Script}");
        Assert(planAvBounce.Script.IndexOf("SetAutoVolume uu 0 0", StringComparison.Ordinal) < planAvBounce.Script.IndexOf("SetAutoVolume uu 1 0", StringComparison.Ordinal),
            "AutoVolume bounce must write 0 before 1");
        Assert(planAvBounce.Script.StartsWith("err=0; ", StringComparison.Ordinal) && planAvBounce.Script.EndsWith("exit $err", StringComparison.Ordinal),
            "Apply script must propagate errors via err=0 / exit $err");
        Assert(!planAvBounce.Script.Contains(" 1 >/dev/null"), "Apply script must NEVER use save_type=1");

        var batchAvOffDesync = batchAvDesync with { LiveAv = 0, AlsaAv = 1 };
        var planAvOffBounce = TvDspGuard.BuildApplyPlan(
            TvDspGuardMode.Full, targetSm: 1, targetAv: 0, target3d: false, targetEqDeltas: null, targetAi: 0, targetAiSound: null,
            batchAvOffDesync, soundModeForced: true, autoVolModified: true, aiSceneForced: true, aiSoundForced: false, threeDForced: false, needLiveEq: false);
        Assert(planAvOffBounce.BouncedAv && planAvOffBounce.Script.IndexOf("SetAutoVolume uu 1 0", StringComparison.Ordinal) < planAvOffBounce.Script.IndexOf("SetAutoVolume uu 0 0", StringComparison.Ordinal),
            "AutoVolume target=0 desync must bounce 1 -> 0");

        var batchSmDesync = batchAvDesync with { LiveSm = 1, AlsaSm = 5, Live3d = true, AlsaAv = 1 };
        var planSmBounce = TvDspGuard.BuildApplyPlan(
            TvDspGuardMode.Full, targetSm: 1, targetAv: 1, target3d: false, targetEqDeltas: null, targetAi: 0, targetAiSound: null,
            batchSmDesync, soundModeForced: true, autoVolModified: true, aiSceneForced: true, aiSoundForced: false, threeDForced: true, needLiveEq: false);
        Assert(planSmBounce.BouncedSm && planSmBounce.TouchedSm, "BuildApplyPlan sets BouncedSm when SM0==1 && SMALSA==5");
        int idxD3dOff = planSmBounce.Script.IndexOf("dnse 3d sound enable' off", StringComparison.Ordinal);
        int idxSmBounce5 = planSmBounce.Script.IndexOf("SetSoundMode uu 5 0", StringComparison.Ordinal);
        int idxSmTarget1 = planSmBounce.Script.IndexOf("SetSoundMode uu 1 0", StringComparison.Ordinal);
        int idxSettle = planSmBounce.Script.IndexOf("sleep 0.35;", StringComparison.Ordinal);
        int idxAvAfter = planSmBounce.Script.IndexOf("SetAutoVolume uu 1 0", StringComparison.Ordinal);
        Assert(idxD3dOff >= 0 && idxSmBounce5 > idxD3dOff && idxSmTarget1 > idxSmBounce5 && idxSettle > idxSmTarget1 && idxAvAfter > idxSettle,
            $"SoundMode bounce ordering invalid: {planSmBounce.Script}");

        // Normal switch (AV0=0 != targetAv=1) writes directly without unnecessary bounce
        var batchNormal = batchAvDesync with { LiveSm = 5, AlsaSm = 5, LiveAv = 0, AlsaAv = 0 };
        var planNormal = TvDspGuard.BuildApplyPlan(
            TvDspGuardMode.Full, targetSm: 1, targetAv: 1, target3d: false, targetEqDeltas: null, targetAi: 0, targetAiSound: null,
            batchNormal, soundModeForced: false, autoVolModified: false, aiSceneForced: false, aiSoundForced: false, threeDForced: false, needLiveEq: false);
        Assert(!planNormal.BouncedSm && !planNormal.BouncedAv && planNormal.TouchedSm, "Normal SM/AV switch must not bounce unnecessarily");
        Assert(!planNormal.Script.Contains("SetAutoVolume uu 0 0"), "Normal Night switch from AV0=0 must not bounce 0 -> 1");

        // Hard interlock AI=1 => 3D=off even if target3d=true
        var planInterlock = TvDspGuard.BuildApplyPlan(
            TvDspGuardMode.Full, targetSm: 5, targetAv: 0, target3d: true, targetEqDeltas: null, targetAi: 1, targetAiSound: null,
            batchNormal with { Live3d = true, LiveScene = 0 }, soundModeForced: false, autoVolModified: false, aiSceneForced: false, aiSoundForced: false, threeDForced: true, needLiveEq: false);
        Assert(!planInterlock.ThreeDForced && !planInterlock.Script.Contains("dnse 3d sound enable' on") && planInterlock.Script.Contains("dnse 3d sound enable' off"),
            "Hard Interlock: AI=1 must always force 3D=off");

        // DetectStreamTransition unit tests
        var stIdleOut = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 12, false, "unknown", false, null, false);
        var stHwEac3 = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false);
        var stHwAc3  = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "AC3", false, 6, false);
        var stSwPcm  = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, false, "IAMF", false, 6, false);
        Assert(!TvDspGuard.DetectStreamTransition(new MuseSinkSnapshot(false, true), stHwEac3, false, false, false, "idle", "unknown").Opened, "First baseline tick must not fire streamOpened");
        var dtMmpcm = TvDspGuard.DetectStreamTransition(new MuseSinkSnapshot(true, false), stSwPcm, true, false, true, "hw-mmaudiosink", "EAC3");
        Assert(dtMmpcm.Opened && dtMmpcm.Reason == "mmpcm-open" && dtMmpcm.ActivePath == "sw-mmpcmsink", "MmpcmOpen false->true fires mmpcm-open");
        var dtHw = TvDspGuard.DetectStreamTransition(new MuseSinkSnapshot(false, true), stHwEac3, true, false, false, "plusplayer", "unknown");
        Assert(dtHw.Opened && dtHw.Reason == "hw-open", "HwComprOpen false->true fires hw-open");
        var dtCodec = TvDspGuard.DetectStreamTransition(new MuseSinkSnapshot(false, true), stHwAc3, true, false, true, "hw-mmaudiosink", "EAC3");
        Assert(dtCodec.Opened && dtCodec.Reason == "codec:EAC3->AC3", "Codec change on active path fires codec transition");
        var dtSteady = TvDspGuard.DetectStreamTransition(new MuseSinkSnapshot(true, false), stSwPcm, true, true, false, "sw-mmpcmsink", "IAMF");
        Assert(!dtSteady.Opened, "Steady stream must not re-trigger transition");
        var dtIdle = TvDspGuard.DetectStreamTransition(new MuseSinkSnapshot(false, false), stIdleOut, true, true, false, "sw-mmpcmsink", "IAMF");
        Assert(!dtIdle.Opened, "Transition to idle must not schedule stream-open settle recheck");
        // PlusPlayer same-codec movie switch (Dec0Locked false -> true) MUST fire dec0-lock
        var dtDec0Lock = TvDspGuard.DetectStreamTransition(new MuseSinkSnapshot(false, false), stHwEac3, true, false, false, "plusplayer", "EAC3", prevDec0Locked: false);
        Assert(dtDec0Lock.Opened && dtDec0Lock.Reason == "dec0-lock", "PlusPlayer Dec0Locked false->true must fire dec0-lock");
        // Sink close falling back to unlocked menu (SRC=10, MUTE=off, Dec0Locked=false) MUST NOT fire spurious transition
        var stMenuUnlocked = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, false, "EAC3", false, 6, false);
        var dtSinkClose = TvDspGuard.DetectStreamTransition(new MuseSinkSnapshot(false, false), stMenuUnlocked, true, true, false, "sw-mmpcmsink", "EAC3", prevDec0Locked: false);
        Assert(!dtSinkClose.Opened, "Closing sw-mmpcmsink to unlocked menu must not fire spurious stream-transition");
        // Idle -> PlusPlayer (e.g. YouTube OPUS with Dec0Locked=false) MUST fire path transition
        var dtYtOpen = TvDspGuard.DetectStreamTransition(new MuseSinkSnapshot(false, false), stMenuUnlocked, true, false, false, "idle", "unknown", prevDec0Locked: false);
        Assert(dtYtOpen.Opened && dtYtOpen.Reason == "path:idle->plusplayer", "Idle -> PlusPlayer must fire path transition");

        // End-to-end TvDspGuard shell-path tests using deterministic ShellRunnerOverride (exact live TV bug reproduction + timeout/retry + backoff + ring buffer!)
        try
        {
            TvDspGuard.ResetForTest();
            int mockSm0 = 5, mockAv0 = 0, mockScn = 1, mockAlsaSm = 5, mockAlsaAv = 0;
            bool mock3d = false;
            string mockAiSound = TvDspGuard.StockAiSoundValue;
            int[] mockEq0 = { 50, 50, 50, 50, 50, 50, 50 };
            bool failNextRead = false;
            bool emptyDbusNextRead = false;
            bool emptyAllNextRead = false;
            bool omitAlsaNextRead = false;
            bool failNextWrite = false;
            bool timeoutNextWrite = false;
            bool stickyAlsaAvZero = false;
            var executedScripts = new List<string>();

            string FormatMockRead(bool includeDb, bool includeDbus = true, bool includeAlsa = true)
            {
                var rsb = new StringBuilder();
                if (includeDbus)
                {
                    rsb.Append($"SM0=ui {mockSm0} 0\n");
                    if (includeDb) rsb.Append("SM1=ui 5 0\n");
                    rsb.Append($"AV0=ui {mockAv0} 0\n");
                    if (includeDb) rsb.Append("AV1=ui 0 0\nAI=ii 1 0\n");
                }
                else
                {
                    rsb.Append("SM0=\n");
                    if (includeDb) rsb.Append("SM1=\n");
                    rsb.Append("AV0=\n");
                    if (includeDb) rsb.Append("AV1=\nAI=\n");
                }
                if (includeAlsa)
                {
                    rsb.Append($"SCN=  : values={mockScn},0,0,0\n");
                    rsb.Append($"D3D=  : values={(mock3d ? "on" : "off")}\n");
                    rsb.Append($"AISOUND=  : values={mockAiSound}\n");
                    rsb.Append($"AVALSA=  : values={mockAlsaAv}\n");
                    rsb.Append($"SMALSA=  : values={mockAlsaSm}\n");
                }
                else
                {
                    rsb.Append("SCN=\nD3D=\nAISOUND=\nAVALSA=\nSMALSA=\n");
                }
                for (int b = 0; b < 7; b++)
                {
                    rsb.Append(includeDbus ? $"EQ0_{b}=ii {mockEq0[b]} 0\n" : $"EQ0_{b}=\n");
                    if (includeDb) rsb.Append(includeDbus ? "EQ1_" + b + "=ii 50 0\n" : $"EQ1_{b}=\n");
                }
                return rsb.ToString();
            }

            TvDspGuard.ShellRunnerOverride = (cmd, timeoutMs) =>
            {
                executedScripts.Add(cmd);
                if (cmd.Contains("GetSoundMode") || cmd.Contains("GetAutoVolume"))
                {
                    if (failNextRead)
                    {
                        failNextRead = false;
                        return new ShellResult(false, -1, true, "", "", $"timeout({timeoutMs}ms)");
                    }
                    if (emptyAllNextRead)
                    {
                        emptyAllNextRead = false;
                        return new ShellResult(true, 0, false, FormatMockRead(cmd.Contains("SM1="), includeDbus: false, includeAlsa: false), "");
                    }
                    if (emptyDbusNextRead)
                    {
                        emptyDbusNextRead = false;
                        return new ShellResult(true, 0, false, FormatMockRead(cmd.Contains("SM1="), includeDbus: false, includeAlsa: true), "");
                    }
                    if (omitAlsaNextRead)
                    {
                        omitAlsaNextRead = false;
                        return new ShellResult(true, 0, false, FormatMockRead(cmd.Contains("SM1="), includeDbus: true, includeAlsa: false), "");
                    }
                    return new ShellResult(true, 0, false, FormatMockRead(cmd.Contains("SM1=")), "");
                }
                if (timeoutNextWrite)
                {
                    timeoutNextWrite = false;
                    return new ShellResult(false, -1, true, "", "", $"timeout({timeoutMs}ms)");
                }
                if (failNextWrite)
                {
                    failNextWrite = false;
                    return new ShellResult(false, 1, false, "", "busctl err", "exit(1)");
                }
                // Simulate Samsung AVOC semantics: SetSoundMode/SetAutoVolume only update ALSA if value differs from D-Bus cache!
                foreach (var stmt in cmd.Split(';'))
                {
                    string s = stmt.Trim();
                    var mSm = System.Text.RegularExpressions.Regex.Match(s, @"SetSoundMode uu (\d+) 0");
                    if (mSm.Success)
                    {
                        int v = int.Parse(mSm.Groups[1].Value);
                        if (v != mockSm0) { mockSm0 = v; mockAlsaSm = v; }
                    }
                    var mAv = System.Text.RegularExpressions.Regex.Match(s, @"SetAutoVolume uu (\d+) 0");
                    if (mAv.Success)
                    {
                        int v = int.Parse(mAv.Groups[1].Value);
                        if (v != mockAv0)
                        {
                            mockAv0 = v;
                            if (!stickyAlsaAvZero) mockAlsaAv = v;
                        }
                    }
                    var mAi = System.Text.RegularExpressions.Regex.Match(s, @"SetAiAudioSceneBased ii (\d+) 0");
                    if (mAi.Success) mockScn = int.Parse(mAi.Groups[1].Value);
                    var mEq = System.Text.RegularExpressions.Regex.Match(s, @"Set7bandEqualizer iii (\d+) (\d+) 0");
                    if (mEq.Success) mockEq0[int.Parse(mEq.Groups[1].Value)] = int.Parse(mEq.Groups[2].Value);
                }
                return new ShellResult(true, 0, false, "", "");
            };

            var tSim = new DateTime(2026, 12, 10, 1, 6, 13, DateTimeKind.Utc);
            var nightPlan = Trampoline.ComputeEffectiveDsp(nightBaseCfg, tvSpk);

            // Scenario C1: Initial read timeout must NOT mark _engaged=true; retries cleanly after 1000ms
            failNextRead = true;
            var outM1 = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false, tSim, TvDspGuard.StockAiSoundValue, 0, 5);
            var snapFailRead = TvDspGuard.Update(nightBaseCfg, outM1, nightPlan, new MuseSinkSnapshot(false, true), tSim);
            Assert(!snapFailRead.Engaged && snapFailRead.State == "retrying", "Failed read timeout must NOT mark Engaged=true");
            Assert(snapFailRead.RecentEvents != null && snapFailRead.RecentEvents.Any(e => e.Kind == "apply-fail"), "Failed read must log apply-fail event");

            // Within 1000ms retry throttle -> should NOT re-run shell yet
            int scriptsBeforeThrottle = executedScripts.Count;
            var snapThrottled = TvDspGuard.Update(nightBaseCfg, outM1, nightPlan, new MuseSinkSnapshot(false, true), tSim.AddMilliseconds(400));
            Assert(!snapThrottled.Engaged && executedScripts.Count == scriptsBeforeThrottle, "Apply failure must respect 1000ms retry cooldown");

            // Scenario C2: Write timeout at +1100ms must STILL leave Engaged=false
            timeoutNextWrite = true;
            var snapFailWrite = TvDspGuard.Update(nightBaseCfg, outM1, nightPlan, new MuseSinkSnapshot(false, true), tSim.AddMilliseconds(1100));
            Assert(!snapFailWrite.Engaged && snapFailWrite.State == "retrying", "Write timeout must NOT mark Engaged=true");

            // Scenario A: Movie 1 (HW EAC3) succeeds at +2200ms -> Night engaged (SM=1, AV=1, ALSA AV=1)
            var tM1Ok = tSim.AddMilliseconds(2200);
            var snapM1 = TvDspGuard.Update(nightBaseCfg, outM1, nightPlan, new MuseSinkSnapshot(false, true), tM1Ok);
            Assert(snapM1.Engaged && snapM1.NightActive && snapM1.AutoVolActive && mockSm0 == 1 && mockAv0 == 1 && mockAlsaAv == 1,
                $"Movie 1 Night engage failed: engaged={snapM1.Engaged} sm0={mockSm0} av0={mockAv0} alsaAv={mockAlsaAv}");

            // Movie 2 starts (TV Lossless sw-mmpcmsink 6ch, MmpcmOpen false->true); EQ changes from SoftNightEq -> SoftNightBassCut
            var tM2Open = tM1Ok.AddSeconds(60);
            var outM2Pre = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, false, "IAMF", false, 6, false, 0, false, tM2Open, TvDspGuard.StockAiSoundValue, 1, 1);
            var snapM2Open = TvDspGuard.Update(nightBaseCfg, outM2Pre, nightPlan, new MuseSinkSnapshot(true, false), tM2Open, swChannels: 6);
            Assert(snapM2Open.Engaged && TvDspGuard.GetPendingStreamRecheckUtcForTest() == tM2Open.AddMilliseconds(TvDspGuard.StreamSettleDelayMs),
                "MmpcmOpen false->true must schedule +600ms stream settle recheck");
            Assert(snapM2Open.RecentEvents!.Any(e => e.Kind == "stream-transition" && e.Detail.Contains("mmpcm-open")),
                "stream-transition event must be recorded");

            // Simulate avocd finishing Movie 2 stream init at +250ms: ALSA dnse auto vol resets to 0 while D-Bus AV0 stays 1!
            mockAlsaAv = 0;
            // At +300ms (before 600ms settle): no premature recheck yet (probe output still stale ref)
            var snapM2Wait = TvDspGuard.Update(nightBaseCfg, outM2Pre, nightPlan, new MuseSinkSnapshot(true, false), tM2Open.AddMilliseconds(300), swChannels: 6);
            Assert(mockAlsaAv == 0 && TvDspGuard.GetPendingStreamRecheckUtcForTest().HasValue, "Recheck must wait for 600ms settle");

            // At +650ms: settle timer fires -> reads AV0=1, AVALSA=0 -> detects stream-recheck-drift -> bounces SetAutoVolume 0->1 -> heals ALSA AV back to 1!
            var snapM2Healed = TvDspGuard.Update(nightBaseCfg, outM2Pre, nightPlan, new MuseSinkSnapshot(true, false), tM2Open.AddMilliseconds(650), swChannels: 6);
            Assert(mockAlsaAv == 1 && mockAv0 == 1, $"Stream-open settle recheck must bounce-heal ALSA AutoVol back to 1 (got alsaAv={mockAlsaAv}, av0={mockAv0})");
            Assert(!TvDspGuard.GetPendingStreamRecheckUtcForTest().HasValue, "Pending stream recheck cleared after settle check");
            Assert(snapM2Healed.RecentEvents!.Any(e => e.Kind == "stream-recheck-drift" && e.Detail.Contains("alsaAv=0!=1")),
                "stream-recheck-drift event must record alsaAv=0!=1");
            Assert(snapM2Healed.RecentEvents!.Any(e => e.Kind == "apply" && e.Detail.Contains("bounceAv")),
                "Apply event must record bounceAv healing");

            // Scenario C3: Write failure (exit 1) during preset switch to Dialog must NOT commit Dialog targets; retries at +1100ms
            failNextWrite = true;
            var tDlg = tM2Open.AddSeconds(5);
            var outDlg = outM2Pre with { ProbedAtUtc = tDlg };
            var snapDlgFail = TvDspGuard.Update(dialog6Cfg, outDlg, Trampoline.ComputeEffectiveDsp(dialog6Cfg, outDlg), new MuseSinkSnapshot(true, false), tDlg, swChannels: 6);
            Assert(snapDlgFail.NightActive && snapDlgFail.Detail.EndsWith("-retry", StringComparison.Ordinal),
                "Failed preset switch must keep prior engaged state and mark -retry");
            var snapDlgOk = TvDspGuard.Update(dialog6Cfg, outDlg, Trampoline.ComputeEffectiveDsp(dialog6Cfg, outDlg), new MuseSinkSnapshot(true, false), tDlg.AddMilliseconds(1100), swChannels: 6);
            Assert(!snapDlgOk.NightActive && mockSm0 == 5 && mockAv0 == 0 && mockAlsaSm == 5 && mockAlsaAv == 0,
                "Retry after 1000ms must complete Clear Dialog transition cleanly");

            // Scenario D: Bounce anti-thrash backoff (3 consecutive failed ALSA-only bounces pause ALSA-only bounces for 30s, reset on new stream)
            var tBo = tDlg.AddSeconds(10);
            var outNightBo0 = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, false, "IAMF", false, 6, false, 0, false, tBo, TvDspGuard.StockAiSoundValue, 0, 1);
            stickyAlsaAvZero = true;
            TvDspGuard.Update(nightBaseCfg, outNightBo0, nightPlan, new MuseSinkSnapshot(true, false), tBo, swChannels: 6); // initial engage sets AV0=1, ALSA stays 0
            for (int k = 1; k <= 3; k++)
            {
                var tk = tBo.AddSeconds(k * 2);
                var okProbe = outNightBo0 with { ProbedAtUtc = tk };
                TvDspGuard.Update(nightBaseCfg, okProbe, nightPlan, new MuseSinkSnapshot(true, false), tk, swChannels: 6);
            }
            Assert(TvDspGuard.GetRecentEvents().Any(e => e.Kind == "bounce-backoff"), "3 failed bounces must engage bounce-backoff");
            int scriptsBeforeBackoff = executedScripts.Count;
            var tDuringBo = tBo.AddSeconds(8);
            TvDspGuard.Update(nightBaseCfg, outNightBo0 with { ProbedAtUtc = tDuringBo }, nightPlan, new MuseSinkSnapshot(true, false), tDuringBo, swChannels: 6);
            Assert(executedScripts.Count == scriptsBeforeBackoff, "ALSA-only bounce must pause during 30s bounce-backoff");
            stickyAlsaAvZero = false;

            // Scenario F: Restore with ALSA desync bounces cleanly, and failed restore returns false + records restore-fail
            mockAv0 = 0; mockAlsaAv = 1; // D-Bus says stock 0, ALSA stuck at 1
            bool restoreOk = TvDspGuard.RestoreUnconditional(tDuringBo.AddSeconds(1));
            Assert(restoreOk && mockAlsaAv == 0, "RestoreUnconditional must bounce-heal ALSA desync back to DB value");
            Assert(TvDspGuard.GetRecentEvents().Any(e => e.Kind == "restore" && e.Detail.Contains("bounceAv")), "Restore event must record bounceAv");

            failNextRead = true;
            bool restoreFail = TvDspGuard.RestoreUnconditional(tDuringBo.AddSeconds(2));
            Assert(!restoreFail && TvDspGuard.GetRecentEvents().Last().Kind == "restore-fail", "RestoreUnconditional must return false and record restore-fail on read timeout");

            // Scenario F2: echo-exit-0 blindness on dead AVOC D-Bus during RestoreUnconditional MUST fail (avoc-db-unreadable), NEVER fake noop success!
            emptyDbusNextRead = true;
            bool restoreDbusDead = TvDspGuard.RestoreUnconditional(tDuringBo.AddSeconds(3));
            Assert(!restoreDbusDead && TvDspGuard.GetRecentEvents().Last().Kind == "restore-fail" && TvDspGuard.GetRecentEvents().Last().Detail.Contains("avoc-db-unreadable"),
                "RestoreUnconditional must fail with avoc-db-unreadable when busctl returns empty under exit 0");

            // Scenario G: AVOC D-Bus dead (echo exit 0, ALSA present) during initial Apply MUST fail and NOT mark Engaged=true;
            //             plus Restore failure retry during Original (Music) switch & _cachedDbState fallback on partial DB read!
            var tG = tDuringBo.AddSeconds(40);
            var outG = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false, tG, TvDspGuard.StockAiSoundValue, 0, 5);
            emptyDbusNextRead = true;
            var snapGDbusFail = TvDspGuard.Update(nightBaseCfg, outG, nightPlan, new MuseSinkSnapshot(false, true), tG);
            Assert(!snapGDbusFail.Engaged && snapGDbusFail.State == "retrying", "Dead AVOC D-Bus under shell exit 0 must NOT engage");

            // Engage Night cleanly at +1100ms
            var snapGOk = TvDspGuard.Update(nightBaseCfg, outG, nightPlan, new MuseSinkSnapshot(false, true), tG.AddMilliseconds(1100));
            Assert(snapGOk.Engaged && snapGOk.NightActive && mockSm0 == 1 && mockAv0 == 1 && mockAlsaAv == 1, "Scenario G Night engage must succeed after retry");

            // Stream settle recheck with empty output (echo exit 0) -> must detect shell-failed & reschedule retry (not fake stream-recheck-ok!)
            var tRecheck = tG.AddSeconds(5);
            var outRecheckSw = outG with { Dec0Locked = false, Dec0Codec = "IAMF", ProbedAtUtc = tRecheck, AlsaAutoVol = 1, AlsaSoundMode = 1 };
            TvDspGuard.Update(nightBaseCfg, outRecheckSw, nightPlan, new MuseSinkSnapshot(true, false), tRecheck, swChannels: 6);
            emptyAllNextRead = true;
            TvDspGuard.Update(nightBaseCfg, outRecheckSw, nightPlan, new MuseSinkSnapshot(true, false), tRecheck.AddMilliseconds(650), swChannels: 6);
            Assert(TvDspGuard.GetRecentEvents().Last().Kind == "stream-recheck-fail" && TvDspGuard.GetPendingStreamRecheckUtcForTest().HasValue,
                "Empty output under shell exit 0 during stream recheck must fail and reschedule retry");

            // Missing ALSA controls (AVALSA/SMALSA absent while AV0/SM0 match) -> must log stream-recheck-ok alsa=na without wasted apply noop!
            int scriptsBeforeAlsaNa = executedScripts.Count;
            omitAlsaNextRead = true;
            TvDspGuard.Update(nightBaseCfg, outRecheckSw, nightPlan, new MuseSinkSnapshot(true, false), tRecheck.AddMilliseconds(1700), swChannels: 6);
            Assert(executedScripts.Count == scriptsBeforeAlsaNa + 1, "Missing ALSA controls must not trigger wasted ApplyGuardLocked noop");
            Assert(TvDspGuard.GetRecentEvents().Last().Kind == "stream-recheck-ok" && TvDspGuard.GetRecentEvents().Last().Detail.Contains("alsa=na"),
                "Missing ALSA controls must record stream-recheck-ok alsa=na");

            // Switch to Original (Music) while write times out -> must keep restore pending (retrying), respect 1000ms cooldown, and succeed on retry using _cachedDbState fallback even if DB read is empty!
            var tOrigFail = tRecheck.AddSeconds(5);
            var origPlanG = Trampoline.ComputeEffectiveDsp(origCfg, outRecheckSw);
            timeoutNextWrite = true;
            var snapOrigFail = TvDspGuard.Update(origCfg, outRecheckSw, origPlanG, new MuseSinkSnapshot(true, false), tOrigFail, swChannels: 6);
            Assert(snapOrigFail.Engaged && snapOrigFail.State == "retrying" && snapOrigFail.Detail.Contains("restore-retry"),
                $"Failed restore on Original switch must stay retrying: state={snapOrigFail.State} detail={snapOrigFail.Detail} engaged={snapOrigFail.Engaged}");
            int scriptsBeforeOrigRetry = executedScripts.Count;
            TvDspGuard.Update(origCfg, outRecheckSw, origPlanG, new MuseSinkSnapshot(true, false), tOrigFail.AddMilliseconds(400), swChannels: 6);
            Assert(executedScripts.Count == scriptsBeforeOrigRetry, "Failed restore must respect 1000ms retry cooldown");
            // Retry at +1100ms with empty D-Bus read -> falls back to _cachedDbState (SM1=5, AV1=0, AI=1) and restores cleanly!
            emptyDbusNextRead = true;
            var snapOrigRetryOk = TvDspGuard.Update(origCfg, outRecheckSw, origPlanG, new MuseSinkSnapshot(true, false), tOrigFail.AddMilliseconds(1100), swChannels: 6);
            Assert(!snapOrigRetryOk.Engaged && snapOrigRetryOk.State == "bypass" && mockSm0 == 5 && mockAv0 == 0 && mockAlsaAv == 0,
                $"Restore retry with cached DB fallback must restore stock TV DSP: engaged={snapOrigRetryOk.Engaged} sm0={mockSm0} av0={mockAv0} alsaAv={mockAlsaAv}");

            // Scenario H: Partial write failure from standby latches _soundModeForced so switching to KeepTone (targetSm=-1) still restores SoundMode!
            var tH = tOrigFail.AddSeconds(5);
            mockSm0 = 1; mockAlsaSm = 1; // pretend previous failed script partially changed live SM from DB=5 to 1
            failNextWrite = true;
            var snapHPartial = TvDspGuard.Update(nightBaseCfg, outG with { ProbedAtUtc = tH }, nightPlan, new MuseSinkSnapshot(false, true), tH);
            Assert(!snapHPartial.Engaged, "Failed initial Night write must not engage");
            var keepToneNightCfg = new DspConfig { Enabled = true, SoundMode = "night", NightMode = true, TvDspGuardMode = "keep-tone", TvParityGainDb = 6.0, DialogBoostDb = 3.0 };
            var snapHKeep = TvDspGuard.Update(keepToneNightCfg, outG with { ProbedAtUtc = tH.AddMilliseconds(100) }, nightPlan, new MuseSinkSnapshot(false, true), tH.AddMilliseconds(100));
            Assert(snapHKeep.Engaged && mockSm0 == 5 && mockAlsaSm == 5,
                $"Switching to KeepTone after partial write failure must restore SM back to DB=5 (got sm0={mockSm0}, alsaSm={mockAlsaSm})");

            // Scenario F: Full TvDspGuard.Update muted DEC0 pre-roll lifecycle (trailer 12->10 engage, unmute hold, abort-while-muted expiry, YouTube idle SRC=10 stays standby, second trailer 12->10 still triggers)
            TvDspGuard.RestoreUnconditional(tH.AddSeconds(2));
            var tPre = tH.AddSeconds(5);
            var noSinks = new MuseSinkSnapshot(false, false);
            var outIdle12 = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 12, false, "unknown", false, null, true, ProbedAtUtc: tPre);
            var outPre10Muted = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, false, "unknown", false, null, true, ProbedAtUtc: tPre);
            var outPlay10Unmuted = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, ProbedAtUtc: tPre);

            // 1) Baseline SRC=12, MUTE=on -> standby
            var snapPreBase = TvDspGuard.Update(nightBaseCfg, outIdle12, nightPlan, noSinks, tPre);
            Assert(!snapPreBase.Engaged && snapPreBase.State == "standby", $"Pre-roll baseline SRC=12 must be standby, got {snapPreBase.State}");

            // 2) SRC=12 -> 10 while MUTE=on, LOCK=0 -> engages immediately with stream-preroll event
            var snapPreEngage = TvDspGuard.Update(nightBaseCfg, outPre10Muted with { ProbedAtUtc = tPre.AddMilliseconds(50) }, nightPlan, noSinks, tPre.AddMilliseconds(50));
            Assert(snapPreEngage.Engaged && snapPreEngage.State == "active",
                $"12->10 muted pre-roll must engage immediately: state={snapPreEngage.State} detail={snapPreEngage.Detail}");
            Assert(TvDspGuard.GetRecentEvents().Any(e => e.Kind == "stream-preroll" && e.Detail.Contains("12->10")),
                "12->10 muted pre-roll must record stream-preroll event");

            // 3) Unmutes and locks (MUTE=off, LOCK=1) -> stays engaged
            var snapPrePlay = TvDspGuard.Update(nightBaseCfg, outPlay10Unmuted with { ProbedAtUtc = tPre.AddMilliseconds(250) }, nightPlan, noSinks, tPre.AddMilliseconds(250));
            Assert(snapPrePlay.Engaged && snapPrePlay.State == "active", "Unmuted locked playback after pre-roll must stay engaged");

            // 4) Restore to standby via SRC=12 + hysteresis expiry
            TvDspGuard.Update(nightBaseCfg, outIdle12 with { ProbedAtUtc = tPre.AddSeconds(1) }, nightPlan, noSinks, tPre.AddSeconds(1));
            var snapAfterFirstRestore = TvDspGuard.Update(nightBaseCfg, outIdle12 with { ProbedAtUtc = tPre.AddSeconds(3) }, nightPlan, noSinks, tPre.AddSeconds(3));
            Assert(!snapAfterFirstRestore.Engaged && snapAfterFirstRestore.State == "standby",
                $"Must restore to standby after SRC=12 hysteresis: state={snapAfterFirstRestore.State}");

            // 5) Second trailer after restore (SRC=12 -> 10 muted) MUST STILL trigger stream-preroll (_prevMainOutSource survived ClearEngagedStateLocked)
            var tPre2 = tPre.AddSeconds(4);
            var snapPre2 = TvDspGuard.Update(nightBaseCfg, outPre10Muted with { ProbedAtUtc = tPre2 }, nightPlan, noSinks, tPre2);
            Assert(snapPre2.Engaged && snapPre2.State == "active",
                $"Second trailer 12->10 after restore must still engage immediately: state={snapPre2.State} detail={snapPre2.Detail}");

            // 6) Abort-while-muted expiry (> PreRollWindowMs + HysteresisMs) restores stock
            var tPre2ExpireStart = tPre2.AddMilliseconds(TvDspGuard.PreRollWindowMs + 100);
            var snapPre2Hold = TvDspGuard.Update(nightBaseCfg, outPre10Muted with { ProbedAtUtc = tPre2ExpireStart }, nightPlan, noSinks, tPre2ExpireStart);
            Assert(snapPre2Hold.Engaged && snapPre2Hold.Detail == "hysteresis-hold",
                $"Expired pre-roll while still muted should enter hysteresis-hold: state={snapPre2Hold.State} detail={snapPre2Hold.Detail}");
            var tPre2Restore = tPre2ExpireStart.AddMilliseconds(TvDspGuard.HysteresisMs + 100);
            var snapPre2Restored = TvDspGuard.Update(nightBaseCfg, outPre10Muted with { ProbedAtUtc = tPre2Restore }, nightPlan, noSinks, tPre2Restore);
            Assert(!snapPre2Restored.Engaged && snapPre2Restored.State == "standby",
                $"Aborted muted pre-roll must restore stock after PreRollWindowMs + HysteresisMs: state={snapPre2Restored.State}");

            // 7) YouTube idle (SRC=10 baseline, MUTE=on, LOCK=0) stays standby (no 12->10 transition)
            var tYtIdle = tPre2Restore.AddSeconds(1);
            var snapYtIdle = TvDspGuard.Update(nightBaseCfg, outPre10Muted with { ProbedAtUtc = tYtIdle }, nightPlan, noSinks, tYtIdle);
            Assert(!snapYtIdle.Engaged && snapYtIdle.State == "standby",
                $"YouTube idle (SRC=10 baseline, MUTE=on, LOCK=0) must stay standby: state={snapYtIdle.State}");

            // Scenario I: Pre-apply freshSpk != 0 external-output restore branch in TvDspGuard.Update()
            // 1) Engaged on TV speakers -> stale cached fastSpk=0, config switch triggers needApply, pre-apply forceRefresh=true returns spk=2 (eARC) ->
            //    MUST restore stock TV DSP (SM=5, AV=0, ALSA AV=0), clear Engaged=false, transition to standby/standby-external, and NEVER apply new Dialog config!
            var tExt = tYtIdle.AddSeconds(5);
            var outExtTv = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, true, "EAC3", false, 6, false, 1, false, tExt, TvDspGuard.StockAiSoundValue, 0, 5);
            OutputDetector.FastSpeakerSelectionOverride = _ => 0;
            var snapExtEngaged = TvDspGuard.Update(nightBaseCfg, outExtTv, nightPlan, new MuseSinkSnapshot(false, true), tExt);
            Assert(snapExtEngaged.Engaged && mockSm0 == 1 && mockAv0 == 1 && mockAlsaAv == 1,
                $"Scenario I setup Night engage failed: engaged={snapExtEngaged.Engaged} sm0={mockSm0} av0={mockAv0}");

            // Now simulate stale 2s cache still returning 0 (forceRefresh=false) while fresh hardware check returns 2 (forceRefresh=true)
            int preApplyForceRefreshCalls = 0;
            OutputDetector.FastSpeakerSelectionOverride = forceRefresh =>
            {
                if (forceRefresh) { preApplyForceRefreshCalls++; return 2; }
                return 0;
            };
            var tExtSwitch = tExt.AddMilliseconds(500);
            var outExtStale = outExtTv with { ProbedAtUtc = tExtSwitch };
            var snapExtRestored = TvDspGuard.Update(dialog6Cfg, outExtStale, Trampoline.ComputeEffectiveDsp(dialog6Cfg, outExtStale), new MuseSinkSnapshot(false, true), tExtSwitch);
            Assert(preApplyForceRefreshCalls >= 1, "Pre-apply guard must call TryGetFastSpeakerSelection(forceRefresh: true)");
            Assert(!snapExtRestored.Engaged && snapExtRestored.State == "standby" && snapExtRestored.Detail == "standby-external",
                $"Pre-apply freshSpk!=0 must restore and clear Engaged (not leave engaged in standby): engaged={snapExtRestored.Engaged} state={snapExtRestored.State} detail={snapExtRestored.Detail}");
            Assert(mockSm0 == 5 && mockAv0 == 0 && mockAlsaSm == 5 && mockAlsaAv == 0,
                $"Pre-apply freshSpk!=0 must restore stock DB TV DSP: sm0={mockSm0} av0={mockAv0} alsaSm={mockAlsaSm} alsaAv={mockAlsaAv}");
            Assert(TvDspGuard.GetRecentEvents().Last().Kind == "restore" && TvDspGuard.GetRecentEvents().Last().Detail.Contains("standby-external"),
                "Pre-apply freshSpk!=0 must record restore event with standby-external");

            // 2) Engaged + pre-apply freshSpk=2 + write timeout -> must keep _restoreDirty (retrying/standby-external-restore-retry) and succeed on retry
            OutputDetector.FastSpeakerSelectionOverride = _ => 0;
            var tExt2 = tExt.AddSeconds(5);
            var outExtTv2 = outExtTv with { ProbedAtUtc = tExt2 };
            var snapExt2Eng = TvDspGuard.Update(nightBaseCfg, outExtTv2, nightPlan, new MuseSinkSnapshot(false, true), tExt2);
            Assert(snapExt2Eng.Engaged && mockSm0 == 1 && mockAv0 == 1, "Scenario I2 Night engage failed");
            OutputDetector.FastSpeakerSelectionOverride = forceRefresh => forceRefresh ? 2 : 0;
            timeoutNextWrite = true;
            var snapExt2Fail = TvDspGuard.Update(dialog6Cfg, outExtTv2 with { ProbedAtUtc = tExt2.AddMilliseconds(300) }, Trampoline.ComputeEffectiveDsp(dialog6Cfg, outExtTv2), new MuseSinkSnapshot(false, true), tExt2.AddMilliseconds(300));
            Assert(snapExt2Fail.Engaged && snapExt2Fail.State == "retrying" && snapExt2Fail.Detail == "standby-external-restore-retry",
                $"Pre-apply freshSpk!=0 restore failure must stay retrying: engaged={snapExt2Fail.Engaged} state={snapExt2Fail.State} detail={snapExt2Fail.Detail}");
            int scriptsBeforeExtCooldown = executedScripts.Count;
            var snapExt2Cool = TvDspGuard.Update(dialog6Cfg, outExtTv2 with { ProbedAtUtc = tExt2.AddMilliseconds(600) }, Trampoline.ComputeEffectiveDsp(dialog6Cfg, outExtTv2), new MuseSinkSnapshot(false, true), tExt2.AddMilliseconds(600));
            Assert(snapExt2Cool.State == "retrying" && executedScripts.Count == scriptsBeforeExtCooldown,
                "Pre-apply freshSpk!=0 restore failure must respect 1000ms retry cooldown");
            var snapExt2Ok = TvDspGuard.Update(dialog6Cfg, outExtTv2 with { ProbedAtUtc = tExt2.AddMilliseconds(1500) }, Trampoline.ComputeEffectiveDsp(dialog6Cfg, outExtTv2), new MuseSinkSnapshot(false, true), tExt2.AddMilliseconds(1500));
            Assert(!snapExt2Ok.Engaged && snapExt2Ok.State == "standby" && snapExt2Ok.Detail == "standby-external" && mockSm0 == 5 && mockAv0 == 0,
                $"Pre-apply freshSpk!=0 retry must finish restore cleanly: engaged={snapExt2Ok.Engaged} state={snapExt2Ok.State} sm0={mockSm0} av0={mockAv0}");

            // 3) Unengaged + stale cache 0 + pre-apply freshSpk=2 -> must abort BEFORE ApplyGuardLocked with ZERO AVOC calls
            int scriptsBeforeUnengExt = executedScripts.Count;
            var tExt3 = tExt2.AddSeconds(5);
            var snapExt3 = TvDspGuard.Update(nightBaseCfg, outExtTv with { ProbedAtUtc = tExt3 }, nightPlan, new MuseSinkSnapshot(false, true), tExt3);
            Assert(!snapExt3.Engaged && snapExt3.State == "standby" && snapExt3.Detail == "standby-external" && executedScripts.Count == scriptsBeforeUnengExt,
                $"Unengaged pre-apply freshSpk!=0 must abort with 0 AVOC calls: engaged={snapExt3.Engaged} state={snapExt3.State} scriptsDelta={executedScripts.Count - scriptsBeforeUnengExt}");
            OutputDetector.FastSpeakerSelectionOverride = null;

            // 4) Q-Symphony DNSE gating (v1.5.0-beta.1): on SpeakerSelection=8 with DnseScene=1 & Dnse3dOn=true,
            //    neither TvDspGuard.Update() nor unengaged RestoreUnconditional() may touch DNSE 3D or AI sound!
            int scriptsBeforeQsymph = executedScripts.Count;
            var tQsymph = tExt3.AddSeconds(2);
            var outQsymph = new AudioOutputState(true, 8, true, false, true, false, false, true, "PCM", "on", 10, true, "EAC3", false, 6, false, 1, true, tQsymph, TvDspGuard.StockAiSoundValue, 0, 5);
            OutputDetector.FastSpeakerSelectionOverride = _ => 8;
            var snapQsymph = TvDspGuard.Update(nightBaseCfg, outQsymph, Trampoline.ComputeEffectiveDsp(nightBaseCfg, outQsymph), new MuseSinkSnapshot(false, true), tQsymph);
            bool qsymphRestoreOk = TvDspGuard.RestoreUnconditional(tQsymph.AddMilliseconds(100));
            OutputDetector.FastSpeakerSelectionOverride = null;
            Assert(!snapQsymph.Engaged && qsymphRestoreOk && executedScripts.Count == scriptsBeforeQsymph,
                $"Q-Symphony DNSE gating failed: engaged={snapQsymph.Engaged} restoreOk={qsymphRestoreOk} scriptsDelta={executedScripts.Count - scriptsBeforeQsymph}");

            // Scenario J: Failed standby-idle hysteresis restore stays in retrying across 1000ms cooldown (never flickers back to hysteresis-hold),
            // and resuming playback on TV speakers after a failed restore triggers resume-after-restore-fail re-apply!
            var tJ = tExt3.AddSeconds(5);
            var outJActive = outExtTv with { ProbedAtUtc = tJ };
            var outJIdle = outIdle12 with { ProbedAtUtc = tJ };
            var snapJEng = TvDspGuard.Update(nightBaseCfg, outJActive, nightPlan, new MuseSinkSnapshot(false, true), tJ);
            Assert(snapJEng.Engaged && mockSm0 == 1 && mockAv0 == 1, "Scenario J Night engage failed");
            // Stop playback -> hysteresis hold -> expire with restore write timeout
            var snapJHold = TvDspGuard.Update(nightBaseCfg, outJIdle with { ProbedAtUtc = tJ.AddMilliseconds(500) }, nightPlan, noSinks, tJ.AddMilliseconds(500));
            Assert(snapJHold.Engaged && snapJHold.Detail == "hysteresis-hold", $"Scenario J expected hysteresis-hold, got {snapJHold.Detail}");
            timeoutNextWrite = true;
            var tJExpire = tJ.AddMilliseconds(500 + TvDspGuard.HysteresisMs + 100);
            var snapJFail = TvDspGuard.Update(nightBaseCfg, outJIdle with { ProbedAtUtc = tJExpire }, nightPlan, noSinks, tJExpire);
            Assert(snapJFail.Engaged && snapJFail.State == "retrying" && snapJFail.Detail == "standby-idle-restore-retry",
                $"Scenario J failed idle restore must enter retrying: state={snapJFail.State} detail={snapJFail.Detail}");
            // Next tick inside 1000ms cooldown MUST STAY retrying/standby-idle-restore-retry (NOT flicker back to active/hysteresis-hold!)
            int scriptsBeforeJCool = executedScripts.Count;
            var snapJCool = TvDspGuard.Update(nightBaseCfg, outJIdle with { ProbedAtUtc = tJExpire.AddMilliseconds(300) }, nightPlan, noSinks, tJExpire.AddMilliseconds(300));
            Assert(snapJCool.Engaged && snapJCool.State == "retrying" && snapJCool.Detail == "standby-idle-restore-retry" && executedScripts.Count == scriptsBeforeJCool,
                $"Scenario J cooldown must stay retrying without flickering to hysteresis-hold: state={snapJCool.State} detail={snapJCool.Detail} delta={executedScripts.Count - scriptsBeforeJCool}");
            // After 1000ms cooldown -> retry restores cleanly
            var snapJOk = TvDspGuard.Update(nightBaseCfg, outJIdle with { ProbedAtUtc = tJExpire.AddMilliseconds(1100) }, nightPlan, noSinks, tJExpire.AddMilliseconds(1100));
            Assert(!snapJOk.Engaged && snapJOk.State == "standby" && snapJOk.Detail == "standby-idle" && mockSm0 == 5 && mockAv0 == 0,
                $"Scenario J retry must restore stock cleanly: engaged={snapJOk.Engaged} state={snapJOk.State} sm0={mockSm0} av0={mockAv0}");

            // Scenario J2: Resume playback on TV speakers while _restoreDirty is true (after partial/failed restore) must re-apply live AVOC!
            var tJ2 = tJExpire.AddSeconds(5);
            var snapJ2Eng = TvDspGuard.Update(nightBaseCfg, outExtTv with { ProbedAtUtc = tJ2 }, nightPlan, new MuseSinkSnapshot(false, true), tJ2);
            Assert(snapJ2Eng.Engaged && mockSm0 == 1 && mockAv0 == 1, "Scenario J2 Night engage failed");
            TvDspGuard.Update(nightBaseCfg, outIdle12 with { ProbedAtUtc = tJ2.AddMilliseconds(100) }, nightPlan, noSinks, tJ2.AddMilliseconds(100));
            timeoutNextWrite = true;
            var tJ2Fail = tJ2.AddMilliseconds(100 + TvDspGuard.HysteresisMs + 100);
            var snapJ2Fail = TvDspGuard.Update(nightBaseCfg, outIdle12 with { ProbedAtUtc = tJ2Fail }, nightPlan, noSinks, tJ2Fail);
            Assert(snapJ2Fail.State == "retrying", "Scenario J2 expected retrying state");
            // Simulate partial restore having reverted SM0/AV0 back to stock while stale AudioOutputState still reports Night (SCN=0, AV=1, SM=1),
            // then playback resumes immediately on TV speakers -> hadRestoreDirty MUST force resume-after-restore-fail re-apply!
            mockSm0 = 5; mockAlsaSm = 5; mockAv0 = 0; mockAlsaAv = 0;
            var outJ2Clean = outExtTv with { ProbedAtUtc = tJ2Fail.AddMilliseconds(200), DnseScene = 0, AlsaAutoVol = 1, AlsaSoundMode = 1 };
            var snapJ2Resume = TvDspGuard.Update(nightBaseCfg, outJ2Clean, nightPlan, new MuseSinkSnapshot(false, true), tJ2Fail.AddMilliseconds(200));
            Assert(snapJ2Resume.Engaged && snapJ2Resume.State == "active" && mockSm0 == 1 && mockAv0 == 1,
                $"Scenario J2 resume after failed restore must heal partial AVOC restore: engaged={snapJ2Resume.Engaged} sm0={mockSm0} av0={mockAv0}");
            Assert(TvDspGuard.GetRecentEvents().Any(e => e.Kind == "apply" && e.Detail.Contains("resume-after-restore-fail")),
                "Scenario J2 must record apply with reason=resume-after-restore-fail");

            // Scenario E: Event ring buffer strictly caps at MaxEvents (20) with FIFO eviction
            for (int eIdx = 0; eIdx < 25; eIdx++)
            {
                TvDspGuard.RestoreUnconditional(tH.AddSeconds(10 + eIdx));
            }
            var cappedEvents = TvDspGuard.GetRecentEvents();
            Assert(cappedEvents.Length == TvDspGuard.MaxEvents, $"Ring buffer must cap at {TvDspGuard.MaxEvents}, got {cappedEvents.Length}");
            Assert(cappedEvents[0].TsUtc == tH.AddSeconds(15).ToString("o") && cappedEvents[^1].TsUtc == tH.AddSeconds(34).ToString("o"),
                "Ring buffer must retain the 20 newest events in FIFO order");
        }
        finally
        {
            TvDspGuard.ResetForTest();
        }

        // 8. Verify AlsaEventMonitor control classification & AlsaWakeCoalescer burst throttling
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("main out source select") == AlsaWakeKind.Stream, "Classify main out source select as Stream");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("main out mute") == AlsaWakeKind.Stream, "Classify main out mute as Stream");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("dec0 out lock state") == AlsaWakeKind.Stream, "Classify dec0 out lock state as Stream");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("audio info dec0 codec") == AlsaWakeKind.Stream, "Classify audio info dec0 codec as Stream");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("atmos present info") == AlsaWakeKind.Stream, "Classify atmos present info as Stream");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("earc out enable") == AlsaWakeKind.Routing, "Classify earc out enable as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("arc out enable") == AlsaWakeKind.Routing, "Classify arc out enable as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("symphony sound enable") == AlsaWakeKind.Routing, "Classify symphony sound enable as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("wifi speaker connected") == AlsaWakeKind.Routing, "Classify wifi speaker connected as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("bt kernel out buffer enable") == AlsaWakeKind.Routing, "Classify bt kernel out buffer enable as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("pass through out") == AlsaWakeKind.Routing, "Classify pass through out as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("spdif out format") == AlsaWakeKind.Routing, "Classify spdif out format as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("sound mode") == AlsaWakeKind.Dsp, "Classify sound mode as Dsp");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("dnse auto vol") == AlsaWakeKind.Dsp, "Classify dnse auto vol as Dsp");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("dnse 3d sound enable") == AlsaWakeKind.Dsp, "Classify dnse 3d sound enable as Dsp");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("dnse ai sound") == AlsaWakeKind.Dsp, "Classify dnse ai sound as Dsp");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("dnse scene info") == AlsaWakeKind.Telemetry, "Classify dnse scene info as Telemetry");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("mch pcm output channel") == AlsaWakeKind.Telemetry, "Classify mch pcm output channel as Telemetry");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("master playback volume") == AlsaWakeKind.None, "Unmonitored volume control returns None");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("") == AlsaWakeKind.None && NativeAlsa.AlsaEventMonitor.ClassifyControl(null) == AlsaWakeKind.None, "Empty/null control returns None");

        {
            var coal = new AlsaWakeCoalescer();
            var tCoal = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

            // Leading-edge Dsp wake fires probe immediately, NEVER triggers full sink scan
            var dDsp0 = coal.Evaluate(AlsaWakeKind.Dsp, tCoal);
            Assert(dDsp0.ShouldProbe && !dDsp0.ShouldFullSinkScan && !dDsp0.HasPendingDeferred, "Leading Dsp wake probes without full sink scan");

            // Burst of Dsp wakes inside 2000ms window are coalesced (no probe, no sink scan, pending=true)
            var dDspBurst1 = coal.Evaluate(AlsaWakeKind.Dsp, tCoal.AddMilliseconds(250));
            Assert(!dDspBurst1.ShouldProbe && !dDspBurst1.ShouldFullSinkScan && dDspBurst1.HasPendingDeferred, "Dsp burst within window defers probe");
            var dDspBurst2 = coal.Evaluate(AlsaWakeKind.Dsp, tCoal.AddMilliseconds(1500));
            Assert(!dDspBurst2.ShouldProbe && !dDspBurst2.ShouldFullSinkScan && dDspBurst2.HasPendingDeferred, "Dsp burst still within 2000ms defers probe");

            // Trailing-edge coalesced Dsp wake fires once at +2000ms even with AlsaWakeKind.None incoming
            var dDspTrail = coal.Evaluate(AlsaWakeKind.None, tCoal.AddMilliseconds(AlsaWakeCoalescer.DspCoalesceWindowMs));
            Assert(dDspTrail.ShouldProbe && !dDspTrail.ShouldFullSinkScan && !dDspTrail.HasPendingDeferred, "Trailing Dsp wake fires once after 2000ms without sink scan");
            var dDspQuiet = coal.Evaluate(AlsaWakeKind.None, tCoal.AddMilliseconds(AlsaWakeCoalescer.DspCoalesceWindowMs + 250));
            Assert(!dDspQuiet.ShouldProbe && !dDspQuiet.ShouldFullSinkScan && !dDspQuiet.HasPendingDeferred, "No duplicate probe after trailing Dsp wake drains");

            // Stream & Routing events ALWAYS bypass cooldown and trigger BOTH ShouldProbe and ShouldFullSinkScan immediately
            var dRouting = coal.Evaluate(AlsaWakeKind.Routing, tCoal.AddMilliseconds(AlsaWakeCoalescer.DspCoalesceWindowMs + 100));
            Assert(dRouting.ShouldProbe && dRouting.ShouldFullSinkScan && !dRouting.HasPendingDeferred, "Routing bypasses cooldown with immediate probe + sink scan");
            var dStream = coal.Evaluate(AlsaWakeKind.Stream, tCoal.AddMilliseconds(AlsaWakeCoalescer.DspCoalesceWindowMs + 150));
            Assert(dStream.ShouldProbe && dStream.ShouldFullSinkScan && !dStream.HasPendingDeferred, "Stream bypasses cooldown with immediate probe + sink scan");

            // Noisy Telemetry (dnse scene info) when allowTelemetryWake=false (steady-state AI=1) is completely suppressed (0 probes, 0 sink scans)
            var tTel = tCoal.AddSeconds(20);
            var dTelSuppressed = coal.Evaluate(AlsaWakeKind.Telemetry, tTel, allowTelemetryWake: false);
            Assert(!dTelSuppressed.ShouldProbe && !dTelSuppressed.ShouldFullSinkScan && !dTelSuppressed.HasPendingDeferred, "Telemetry suppressed during steady-state AI=1");

            // When allowTelemetryWake=true (e.g. AI=0 or 3D active), Telemetry probes at most once per TelemetryCoalesceWindowMs (5000ms) and NEVER triggers sink scan
            var dTel1 = coal.Evaluate(AlsaWakeKind.Telemetry, tTel, allowTelemetryWake: true);
            Assert(dTel1.ShouldProbe && !dTel1.ShouldFullSinkScan, "Telemetry wake probes when allowed without full sink scan");
            var dTelBurst = coal.Evaluate(AlsaWakeKind.Telemetry, tTel.AddMilliseconds(1000), allowTelemetryWake: true);
            Assert(!dTelBurst.ShouldProbe && !dTelBurst.ShouldFullSinkScan && dTelBurst.HasPendingDeferred, "Telemetry burst defers within 5000ms window");
            var dTelTrail = coal.Evaluate(AlsaWakeKind.None, tTel.AddMilliseconds(AlsaWakeCoalescer.TelemetryCoalesceWindowMs), allowTelemetryWake: true);
            Assert(dTelTrail.ShouldProbe && !dTelTrail.ShouldFullSinkScan && !dTelTrail.HasPendingDeferred, "Telemetry trailing wake fires after 5000ms without sink scan");

            // External probe completion clears pending deferred wakes ONLY when probeStartedUtc >= pending event time
            var tNotifyBase = tTel.AddMilliseconds(AlsaWakeCoalescer.TelemetryCoalesceWindowMs);
            var dStalePending = coal.Evaluate(AlsaWakeKind.Dsp, tNotifyBase.AddMilliseconds(100));
            Assert(!dStalePending.ShouldProbe && dStalePending.HasPendingDeferred, "Dsp event inside cooldown becomes pending");
            // Stale async probe started at +50ms (BEFORE +100ms Dsp event) completes at +200ms -> MUST NOT wipe pending Dsp!
            coal.NotifyProbeCompleted(tNotifyBase.AddMilliseconds(200), probeStartedUtc: tNotifyBase.AddMilliseconds(50));
            var dAfterStaleNotify = coal.Evaluate(AlsaWakeKind.None, tNotifyBase.AddMilliseconds(200 + AlsaWakeCoalescer.DspCoalesceWindowMs));
            Assert(dAfterStaleNotify.ShouldProbe && !dAfterStaleNotify.ShouldFullSinkScan && !dAfterStaleNotify.HasPendingDeferred,
                "Stale async probe completion must preserve newer pending Dsp wake until trailing edge fires");

            // Fresh probe started at +150ms (AFTER +100ms Dsp event) completes at +200ms -> clears pending Dsp cleanly!
            var tFreshBase = tNotifyBase.AddMilliseconds(200 + AlsaWakeCoalescer.DspCoalesceWindowMs);
            coal.Evaluate(AlsaWakeKind.Dsp, tFreshBase.AddMilliseconds(100));
            coal.NotifyProbeCompleted(tFreshBase.AddMilliseconds(200), probeStartedUtc: tFreshBase.AddMilliseconds(150));
            var dAfterNotify = coal.Evaluate(AlsaWakeKind.None, tFreshBase.AddMilliseconds(3000));
            Assert(!dAfterNotify.ShouldProbe && !dAfterNotify.HasPendingDeferred, "Fresh NotifyProbeCompleted clears pending deferred wakes");
        }

        // Real process RunProcessResult / RunShellResult tests (success, non-zero exit, and real timeout)
        string? posixSh = File.Exists("/bin/sh")
            ? "/bin/sh"
            : (File.Exists(@"C:\Program Files\Git\bin\sh.exe") ? @"C:\Program Files\Git\bin\sh.exe" : null);
        if (posixSh != null)
        {
            var plan3dSyntax = TvDspGuard.BuildApplyPlan(
                TvDspGuardMode.Full, targetSm: 1, targetAv: 0, target3d: true, targetEqDeltas: new[] { 4, 0, 1, 5, 6, 3, -1 }, targetAi: 0, targetAiSound: null,
                batchSmDesync with { Live3d = false, AlsaAv = 1, LiveAv = 0 }, soundModeForced: true, autoVolModified: true, aiSceneForced: true, aiSoundForced: true, threeDForced: false, needLiveEq: true);
            foreach (var scriptToCheck in new[] { planAvBounce.Script, planAvOffBounce.Script, planSmBounce.Script, planNormal.Script, planInterlock.Script, plan3dSyntax.Script })
            {
                Assert(!string.IsNullOrWhiteSpace(scriptToCheck), "Generated apply script must be non-empty");
                var syn = OutputDetector.RunProcessResult(posixSh, new[] { "-n", "-c", scriptToCheck }, 3000);
                Assert(syn.Ok, $"Generated apply script failed POSIX sh -n syntax check: {syn.Stderr}\nSCRIPT: {scriptToCheck}");
            }
            var errPropFail = OutputDetector.RunProcessResult(posixSh, new[] { "-c", "err=0; false || err=1; true || err=1; exit $err" }, 3000);
            Assert(!errPropFail.Ok && errPropFail.ExitCode == 1, $"POSIX err=0/exit $err propagation failed: {errPropFail}");
            var errPropOk = OutputDetector.RunProcessResult(posixSh, new[] { "-c", "err=0; true || err=1; exit $err" }, 3000);
            Assert(errPropOk.Ok && errPropOk.ExitCode == 0, $"POSIX err=0/exit $err ok path failed: {errPropOk}");
        }

        if (Compat.IsWindows())
        {
            string cmdExe = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            var rOk = OutputDetector.RunProcessResult(cmdExe, new[] { "/c", "echo PROC_OK" }, 3000);
            Assert(rOk.Ok && rOk.ExitCode == 0 && !rOk.TimedOut && rOk.Stdout.Trim() == "PROC_OK", $"RunProcessResult success failed: {rOk}");
            var rErr = OutputDetector.RunProcessResult(cmdExe, new[] { "/c", "exit /b 7" }, 3000);
            Assert(!rErr.Ok && rErr.ExitCode == 7 && !rErr.TimedOut && rErr.Error == "exit(7)", $"RunProcessResult non-zero failed: {rErr}");
            var rTo = OutputDetector.RunProcessResult(cmdExe, new[] { "/c", "ping -n 6 127.0.0.1 >nul" }, 250);
            Assert(!rTo.Ok && rTo.TimedOut && rTo.Error == "timeout(250ms)", $"RunProcessResult timeout failed: {rTo}");
            var rMissing = OutputDetector.RunShellResult("echo SHOULD_FAIL_NO_BIN_SH", 500);
            Assert(!rMissing.Ok && !rMissing.TimedOut && !string.IsNullOrEmpty(rMissing.Error), "RunShellResult on Windows without /bin/sh must return Ok=false cleanly");
        }

        if (File.Exists("/bin/sh"))
        {
            var shOk = OutputDetector.RunShellResult("echo RUNSHELL_OK", 2000);
            Assert(shOk.Ok && shOk.ExitCode == 0 && !shOk.TimedOut && shOk.Stdout.Trim() == "RUNSHELL_OK", $"OutputDetector.RunShellResult failed: {shOk}");
            var shFail = OutputDetector.RunShellResult("exit 3", 2000);
            Assert(!shFail.Ok && shFail.ExitCode == 3 && !shFail.TimedOut, $"OutputDetector.RunShellResult exit(3) failed: {shFail}");
            var shTo = OutputDetector.RunShellResult("sleep 3", 200);
            Assert(!shTo.Ok && shTo.TimedOut, $"OutputDetector.RunShellResult timeout failed: {shTo}");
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

        // === 1.5.0-beta Cross-Tizen & Breakthrough B Self-Tests ===
        // 1. ELF32 & ELF64 parser synthetic tests
        var elf32 = new byte[64];
        elf32[0] = 0x7f; elf32[1] = (byte)'E'; elf32[2] = (byte)'L'; elf32[3] = (byte)'F';
        elf32[4] = 1; elf32[5] = 1; // ELF32 LE
        elf32[18] = 40; elf32[19] = 0; // EM_ARM
        var parsed32 = ElfInspector.ParseBytes(elf32);
        Assert(parsed32 != null && !parsed32.Is64Bit && parsed32.Machine == ElfMachine.Arm, "ELF32 EM_ARM parse failed");

        var elf64 = new byte[64];
        elf64[0] = 0x7f; elf64[1] = (byte)'E'; elf64[2] = (byte)'L'; elf64[3] = (byte)'F';
        elf64[4] = 2; elf64[5] = 1; // ELF64 LE
        elf64[18] = 183; elf64[19] = 0; // EM_AARCH64
        var parsed64 = ElfInspector.ParseBytes(elf64);
        Assert(parsed64 != null && parsed64.Is64Bit && parsed64.Machine == ElfMachine.AArch64, "ELF64 EM_AARCH64 parse failed");

        // 2. Multi-VMA /proc/<pid>/maps parsing + anonymous .bss coalescing (#83)
        var mapsSample =
            "b6000000-b6030000 r--p 00000000 b3:01 123 /usr/lib/libmmfplayer.so.0.0.0\n" +
            "b6030000-b6160000 r-xp 00030000 b3:01 123 /usr/lib/libmmfplayer.so.0.0.0\n" +
            "b6160000-b6190000 r--p 00160000 b3:01 123 /usr/lib/libmmfplayer.so.0.0.0\n" +
            "b6190000-b61a0000 rw-p 00190000 b3:01 123 /usr/lib/libmmfplayer.so.0.0.0\n" +
            "b61a0000-b61a4000 rw-p 00000000 00:00 0 \n";
        var vmas = ElfInspector.ParseProcMaps(mapsSample);
        Assert(vmas.Count == 5, $"Expected 5 VMAs, got {vmas.Count}");
        var rwVma = vmas[3];
        Assert(rwVma.EffectiveEnd == 0xb61a4000UL, $"Anonymous .bss tail must coalesce to 0xb61a4000, got 0x{rwVma.EffectiveEnd:x}");
        var rodataVma = ElfInspector.FindVmaForSegment(vmas, "libmmfplayer.so", 0x160000UL, false, false);
        Assert(rodataVma != null && rodataVma.Start == 0xb6160000UL, "PT_LOAD[2] r--p .rodata lookup by (Path, FileOffset) failed");

        // 3. Thumb-2 branch encoder (±16 MiB)
        var br = MusePatcher.EncodeThumb2Branch(0x10000UL, 0x10104UL, isLink: true);
        Assert(br.Length == 4, "Thumb-2 BL must be 4 bytes");

        // 4. Breakthrough B exports, probe flag 0x50, AttachProbe 0x10, CodeProbeRetiredStub, Mono 1.0 unity fast-path, & channel-mask matrices (#60, #61, #65, #70)
        Assert(BreakthroughB.GST_PAD_PROBE_TYPE_EXACT == 0x50u, "Breakthrough B probe flag must be 0x50");
        Assert(BreakthroughB.GST_PAD_PROBE_REMOVE == 2u, "GST_PAD_PROBE_REMOVE must be 2 (0 is DROP)");
        Assert(BreakthroughB.TEARDOWN_DRAIN_MS >= 200, "TEARDOWN_DRAIN_MS must be >= 200 ms (> CodeWaitMmpcm 150 ms)");
        Assert(Trampoline.AttachProbe.Length == 112 && Trampoline.AttachProbe[84] == 0x10 && Trampoline.AttachProbe[85] == 0x21,
            "AttachProbe must pass GST_PAD_PROBE_TYPE_BUFFER (0x10 -> 10 21), never 0x04");
        Assert(Trampoline.CodeProbeRetiredStub.Length == 18 &&
            Trampoline.CodeProbeRetiredStub.AsSpan(0, 12).SequenceEqual(Trampoline.CodeProbe.AsSpan(0, 12)) &&
            Trampoline.CodeProbeRetiredStub.AsSpan(12, 4).SequenceEqual(Trampoline.CodeProbeRetirePatch) &&
            Trampoline.CodeProbeRetiredStub[16] == 0x70 && Trampoline.CodeProbeRetiredStub[17] == 0x47,
            "CodeProbeRetiredStub must preserve 12-byte header + nop; movs r0, #2; bx lr");
        Assert(BreakthroughB.RequiredGStreamerExports.Length == 21, "Must require 21 GStreamer exports");
        Assert(BreakthroughB.RequiredGLibExports.Length == 4, "Must require 4 GLib exports");
        Assert(BreakthroughB.ComputeFcIndex(1, 0x4UL) == -1, "Mono 1.0 mask=0x4 must force fcIndex=-1 (no +15 dB boost)");
        Assert(BreakthroughB.ComputeFcIndex(2, 0x3UL) == -1, "Stereo 2.0 must have fcIndex=-1");
        Assert(BreakthroughB.ComputeFcIndex(3, 0x7UL) == 2, "3.0 (0x7) must have fcIndex=2");
        Assert(BreakthroughB.ComputeFcIndex(3, 0x0bUL) == -1, "2.1 (0x0b) has no FC -> fcIndex=-1");
        Assert(BreakthroughB.ComputeFcIndex(4, 0x0fUL) == 2, "3.1 (0x0f) must have fcIndex=2");
        Assert(BreakthroughB.ComputeFcIndex(4, 0x33UL) == -1, "4.0 quad (0x33) has no FC -> fcIndex=-1");
        Assert(BreakthroughB.ComputeFcIndex(6, 0x3fUL) == 2, "5.1 (0x3f) must have fcIndex=2");
        var mx30 = BreakthroughB.BuildFloatTypedMixMatrix(3, 0x7UL, false, 0.0, 6.0);
        Assert(mx30.Contains("(float)"), "Breakthrough B mix-matrix must be (float)-typed for GStreamer < 1.20");
        var mxDown = BreakthroughB.BuildFloatTypedMixMatrix(6, 0x3fUL, true, 0.0, 3.0);
        Assert(mxDown.Contains("(float)") && mxDown.StartsWith("<<"), "Breakthrough B stereo downmix matrix invalid");

        // 5. OutputDetector authoritative SpeakerSelection==0, optical combos 1/9/11/18, buxton2ctl Int32 (#57, #77, #81)
        Assert(OutputDetector.ParseVconfInt("[system] file/private/sound/feature/SpeakerSelection = Int32: 0") == 0, "buxton2ctl Int32 parse failed");
        Assert(OutputDetector.ParseVconfInt("file/private/sound/feature/SpeakerSelection, value = 2 (int)") == 2, "vconftool int parse failed");
        var spk0WithEarc = new AudioOutputState(true, 0, true, false, false, false, false, false);
        Assert(spk0WithEarc.Summary() == "tv-speakers", $"SpeakerSelection==0 must be authoritative tv-speakers even if EarcOn=true, got {spk0WithEarc.Summary()}");
        foreach (int optSel in new[] { 1, 9, 11, 18 })
        {
            var optState = new AudioOutputState(true, optSel, false, false, false, false, false, true);
            Assert(optState.Summary() == "optical", $"SpeakerSelection=={optSel} must classify as optical, got {optState.Summary()}");
        }
        Assert(OutputDetector.IsCardAgnosticAudioSinkPath("/dev/snd/comprC0D7") && OutputDetector.IsCardAgnosticAudioSinkPath("/dev/snd/pcmC1D0p"), "Card-agnostic sink path matcher failed");

        // 6. TvDspGuard Game Mode & PM State gating (#80) + cgroup 300 MiB ring buffer cap (#82)
        Assert(TvDspGuard.ShouldDisengageForPowerOrGameMode(true, 1), "Game Mode must disengage TvDspGuard");
        Assert(TvDspGuard.ShouldDisengageForPowerOrGameMode(false, 4), "pm/state=4 (Standby) must disengage TvDspGuard");
        Assert(TvDspGuard.ShouldDisengageForPowerOrGameMode(false, 5), "pm/state=5 (Sleep) must disengage TvDspGuard");
        Assert(!TvDspGuard.ShouldDisengageForPowerOrGameMode(false, 3), "pm/state=3 (Picture Off) must keep TvDspGuard active");
        var capTest = new DeviceCapabilities { CgroupMemoryLimitBytes = 300L * 1024 * 1024 };
        Assert(capTest.ComputeSafeRingBufferBytes(64 * 1024 * 1024) == 32 * 1024 * 1024, "300 MiB cgroup must cap 64 MiB ring buffer to 32 MiB");

        // 7. System.Text.Json 3.1 mutable DTO round-trip (#73) + extended AppliedPlan fields
        var samplePlan = new MusePatcher.AppliedPlan
        {
            Pid = 1234,
            StartTime = 5678,
            PatchMode = "breakthrough-b",
            FirmwareId = "s95h-tizen9",
            DiscoveryMode = "verified-baseline",
            RegionAddress = 0x701393e0UL,
            RegionLength = Trampoline.REGION_LEN,
            ProbeOffsetInRegion = (int)SemanticPatcher.REL_PROBE_CODE,
            HdrAddress = 0x701395a0UL,
            SwChAddress = 0x7014c430UL,
            SwChOriginalHex = "04D50100",
            MmpcmCaveAddress = 0x7100bd78UL,
            MmpcmCaveLength = 76,
            Entries = new List<MusePatcher.AppliedPatchEntry>
            {
                new MusePatcher.AppliedPatchEntry { Label = "test", Address = 0x1000UL, OriginalHex = "AABBCCDD" }
            }
        };
        var roundTrip = JsonSerializer.Deserialize<MusePatcher.AppliedPlan>(JsonSerializer.Serialize(samplePlan));
        Assert(roundTrip != null && roundTrip.Pid == 1234 && roundTrip.FirmwareId == "s95h-tizen9" &&
            roundTrip.RegionAddress == 0x701393e0UL && roundTrip.MmpcmCaveLength == 76 &&
            roundTrip.SwChOriginalHex == "04D50100" && roundTrip.Entries.Count == 1 && roundTrip.Entries[0].OriginalHex == "AABBCCDD",
            "AppliedPlan JSON 3.1 round-trip failed");

        // 8. SemanticPatcher Thumb-2 encoder/decoder round-trip checks (S90C + S95H verified instruction encodings)
        Assert(Compat.ToHexString(SemanticPatcher.EncodeB16(0x083d5cu, 0x083ceeu)) == "C7E7", "EncodeB16 mmf_check_caps");
        Assert(Compat.ToHexString(SemanticPatcher.EncodeBW(0x041318u, 0x0420d8u)) == "00F0DEBE", "EncodeBW ff_truehd S95H");
        Assert(Compat.ToHexString(SemanticPatcher.EncodeBL(0x0c6766u, 0x1393e0u)) == "72F03BFE", "EncodeBL mmf_hook_3b S95H");
        Assert(Compat.ToHexString(SemanticPatcher.EncodeBLX(0x0b85a4u, 0x022888u)) == "6AF770E9", "EncodeBLX autoplug strstr S95H");
        Assert(Compat.ToHexString(SemanticPatcher.EncodeBccW(0x1394e0u, 0x0c697au, 0u)) == "0DF44B8A", "EncodeBccW EQ Code3A S95H");
        Assert(Compat.ToHexString(SemanticPatcher.EncodeBccW(0x1394eau, 0x0c5fc2u, 1u)) == "4CF46A8D", "EncodeBccW NE Code3A S95H");
        Assert(Compat.ToHexString(SemanticPatcher.EncodeLdrSp16(0u, 0x1cu)) == "0798", "EncodeLdrSp16 S90C [sp,#0x1c]");
        Assert(Compat.ToHexString(SemanticPatcher.EncodeLdrSp16(0u, 0x24u)) == "0998", "EncodeLdrSp16 S95H [sp,#0x24]");
        byte[] encBcc = SemanticPatcher.EncodeBccW(0x1394e0u, 0x0c697au, 0u);
        Assert(SemanticPatcher.TryDecodeBccW(encBcc, 0u, 0x1394e0u, out uint decCond, out uint decTgt) && decCond == 0u && decTgt == 0x0c697au, "DecodeBccW round-trip");
        byte[] encBlx = SemanticPatcher.EncodeBLX(0x0b85a4u, 0x022888u);
        Assert(SemanticPatcher.TryDecodeBLX(encBlx, 0u, 0x0b85a4u, out uint decBlx) && decBlx == 0x022888u, "DecodeBLX round-trip");

        // 9. Read-only 'mch pcm output channel' telemetry parsing & fingerprint isolation (never triggers DSP reload)
        var parsedMch6 = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 2\nEARC|  : values=on\nMCHPCM|; Item #0 '6CH_OUTPUT'; Item #1 '8CH_OUTPUT';  : values=0");
        var parsedMch8 = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 2\nEARC|  : values=on\nMCHPCM|; Item #0 '6CH_OUTPUT'; Item #1 '8CH_OUTPUT';  : values=1");
        var parsedMchAbsent = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 2\nEARC|  : values=on");
        Assert(parsedMch6.MchPcmOutCh == "6CH_OUTPUT", $"Expected 6CH_OUTPUT, got {parsedMch6.MchPcmOutCh}");
        Assert(parsedMch8.MchPcmOutCh == "8CH_OUTPUT", $"Expected 8CH_OUTPUT, got {parsedMch8.MchPcmOutCh}");
        Assert(parsedMchAbsent.MchPcmOutCh == "n/a", $"Expected n/a when absent, got {parsedMchAbsent.MchPcmOutCh}");
        Assert(parsedMch6.Fingerprint() == parsedMch8.Fingerprint(), "MchPcmOutCh must be excluded from Fingerprint() so it never triggers DSP reloads");
        Assert(parsedMch6.TelemetryFingerprint() != parsedMch8.TelemetryFingerprint(), "MchPcmOutCh must be included in TelemetryFingerprint()");

        // 10. SemanticPatcher fail-closed on malformed buffers & multi-PT_LOAD (r-xp + separate r--p .rodata + tail cave length check)
        var badBufPlan = SemanticPatcher.DiscoverFromBuffers("a", new byte[16], "00", "b", new byte[16], "00", "c", new byte[16], "00");
        Assert(!badBufPlan.Ok && badBufPlan.Error.StartsWith("semantic-mismatch:", StringComparison.Ordinal), "Malformed ELF buffers must fail closed");
        var sepCodeMaps = ElfInspector.ParseProcMaps(
            "70000000-70010000 r-xp 00000000 fd:00 1 /usr/lib/libmmfplayer.so.0.0.0\n" +
            "70020000-70030000 r--p 00010000 fd:00 1 /usr/lib/libmmfplayer.so.0.0.0\n" +
            "70030000-70032000 rw-p 00020000 fd:00 1 /usr/lib/libmmfplayer.so.0.0.0\n");
        var sepCodeSegs = new List<ElfSegmentInfo>
        {
            new ElfSegmentInfo { Flags = 5u, Offset = 0x0u, VAddr = 0x0u, FileSz = 0xf200u, MemSz = 0xf200u },
            new ElfSegmentInfo { Flags = 4u, Offset = 0x10000u, VAddr = 0x20000u, FileSz = 0x8000u, MemSz = 0x8000u },
            new ElfSegmentInfo { Flags = 6u, Offset = 0x20000u, VAddr = 0x30000u, FileSz = 0x1000u, MemSz = 0x1200u }
        };
        Assert(SemanticPatcher.TryMapFileOffsetToRuntimeAddr(sepCodeMaps, "libmmfplayer.so", sepCodeSegs, 0x10300u, out uint roAddr, 2u) && roAddr == 0x70020300u,
            "Multi-PT_LOAD separate r--p (.rodata mmf_s24le) must map into r--p VMA");
        Assert(SemanticPatcher.TryMapFileOffsetToRuntimeAddr(sepCodeMaps, "libmmfplayer.so", sepCodeSegs, 0xf300u, out uint caveAddr, 0x900u) && caveAddr == 0x7000f300u,
            "Tail r-xp cave inside mapped page must resolve");
        Assert(!SemanticPatcher.TryMapFileOffsetToRuntimeAddr(sepCodeMaps, "libmmfplayer.so", sepCodeSegs, 0xf800u, out _, 0x900u),
            "Tail r-xp cave overflowing VMA end must fail closed");
        // Missing r--p VMA must NOT falsely fall back into r-xp VMA
        var rxOnlyMaps = ElfInspector.ParseProcMaps("70000000-70020000 r-xp 00000000 fd:00 1 /usr/lib/libmmfplayer.so.0.0.0\n");
        Assert(!SemanticPatcher.TryMapFileOffsetToRuntimeAddr(rxOnlyMaps, "libmmfplayer.so", sepCodeSegs, 0x10300u, out _, 2u),
            "Missing r--p VMA for .rodata offset must fail closed instead of falling back to r-xp");

        // Full RELRO split PT_LOAD[rw] (exact S90C/S95H /proc/maps layout: r--p @ 0x139000 + rw-p @ 0x13c000)
        var relroMaps = ElfInspector.ParseProcMaps(
            "adf99000-ae0d3000 r-xp 00000000 b3:19 81241 /usr/lib/libmmfplayer.so.0.0.0\n" +
            "ae0d3000-ae0e2000 ---p 0013a000 b3:19 81241 /usr/lib/libmmfplayer.so.0.0.0\n" +
            "ae0e2000-ae0e5000 r--p 00139000 b3:19 81241 /usr/lib/libmmfplayer.so.0.0.0\n" +
            "ae0e5000-ae0e6000 rw-p 0013c000 b3:19 81241 /usr/lib/libmmfplayer.so.0.0.0\n");
        var relroSegs = new List<ElfSegmentInfo>
        {
            new ElfSegmentInfo { Flags = 5u, Offset = 0x0u, VAddr = 0x0u, FileSz = 0x1393dcu, MemSz = 0x1393dcu },
            new ElfSegmentInfo { Flags = 6u, Offset = 0x139da8u, VAddr = 0x149da8u, FileSz = 0x2478u, MemSz = 0x2688u }
        };
        Assert(SemanticPatcher.TryMapRwVAddrToRuntimeAddr(relroMaps, "libmmfplayer.so", relroSegs, 0x14c430u, 4u, out uint relroSwCh) && relroSwCh == 0xae0e5430u,
            $"Full RELRO split PT_LOAD[rw] must map swCh vaddr 0x14c430 -> 0xae0e5430 (got 0x{relroSwCh:x})");

        // 11. VerifyStockReport serialization, atomic PersistVerifyStockReport round-trip & .NET 6+ PosixSignalRegistration resolution
        if (Environment.Version.Major >= 6)
        {
            var psr = AudioBridge.Program.ResolvePosixSignalTypes();
            Assert(psr.RegType != null && psr.SigEnum != null && psr.CtxType != null,
                "PosixSignalRegistration reflection must resolve on .NET 6+ (System.Runtime.InteropServices / System.Private.CoreLib)");
        }
        string tmpVerifyPath = Path.Combine(Path.GetTempPath(), $"vab-verify-test-{Compat.ProcessId}-{DateTime.UtcNow.Ticks}.json");
        try
        {
            var sampleReport = new AudioBridge.Program.VerifyStockReport(
                Ok: true,
                MusePid: 4242,
                FirmwareDiskOk: true,
                FirmwareDetail: "s95h-tizen9:verified-baseline",
                AllRxpStock: true,
                MappedCount: 1,
                Entries: new List<RxpVerifyEntry> { new RxpVerifyEntry("/usr/lib/libmmfplayer.so.0.0.0[r-xp@0x0]", 1024, "aaa", "aaa", true) },
                Source: "watcher-stop",
                Timestamp: "2026-12-15T12:00:00.0000000Z");
            Assert(AudioBridge.Program.PersistVerifyStockReport(sampleReport, tmpVerifyPath), "PersistVerifyStockReport must succeed on explicit path");
            string rawVerify = File.ReadAllText(tmpVerifyPath).Trim();
            using var verifyDoc = JsonDocument.Parse(rawVerify);
            var vr = verifyDoc.RootElement;
            Assert(vr.GetProperty("ok").GetBoolean(), "VerifyStockReport ok");
            Assert(vr.GetProperty("musePid").GetInt32() == 4242, "VerifyStockReport musePid");
            Assert(vr.GetProperty("firmwareDiskOk").GetBoolean(), "VerifyStockReport firmwareDiskOk");
            Assert(vr.GetProperty("allRxpStock").GetBoolean(), "VerifyStockReport allRxpStock");
            Assert(vr.GetProperty("mappedCount").GetInt32() == 1, "VerifyStockReport mappedCount");
            Assert(vr.GetProperty("source").GetString() == "watcher-stop", "VerifyStockReport source");
            Assert(vr.GetProperty("timestamp").GetString() == "2026-12-15T12:00:00.0000000Z", "VerifyStockReport timestamp");
            Assert(!File.Exists($"{tmpVerifyPath}.{Compat.ProcessId}.tmp"), "PersistVerifyStockReport must not leave per-PID .tmp behind");
        }
        finally
        {
            try { if (File.Exists(tmpVerifyPath)) File.Delete(tmpVerifyPath); } catch { }
            try { if (File.Exists($"{tmpVerifyPath}.{Compat.ProcessId}.tmp")) File.Delete($"{tmpVerifyPath}.{Compat.ProcessId}.tmp"); } catch { }
        }

        // 12. HdmiPassthrough foundation self-tests (KoElfParser, CtaEdidRewriter, KoHollower, HdmiPassthroughController)
        RunHdmiPassthroughSelfTests(Assert);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            ok = true,
            selfTest = "PASS",
            version = "1.5.3-beta.1-hdmi",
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
        public int EarcPortIndex = 2; // 0-based (HDMI 3 on S90C)
        public bool ThrowOnIoctl;
        public int ForceFinitErrno;
        public int ForceHpdErrno;
        public int DiscoveryCalls;
        public int FinitCalls;
        public int DeleteCalls;
        public int GetWrites;
        public int PutWrites;
        public int IoctlCalls;
        public int PersistCalls;
        public int CleanCalls;
        public readonly HashSet<string> LoadedModules = new(StringComparer.Ordinal);
        public readonly List<string> Events = new();
        public readonly List<int> HpdRequestedPorts = new();
        public readonly List<int> HpdPulsedPorts = new();
        public readonly List<int> HpdSkippedEarcPorts = new();

        public HdmiDiscoveryPlan RunDiscovery() { DiscoveryCalls++; Events.Add("discover"); return Plan; }
        public string? FindHdmiSwitchVideoDevice() => VideoDev;
        public bool TryGetSdpHdmiPmPaths(out string getPath, out string putPath)
        {
            if (HasPmPaths) { getPath = "/mock/sdp-hdmi/get"; putPath = "/mock/sdp-hdmi/put"; return true; }
            getPath = ""; putPath = ""; return false;
        }
        public int? GetPmState() => PmState;
        public int? GetSourceType() => SourceType;
        public bool IsModuleLoaded(string modName) => LoadedModules.Contains(modName);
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
                // Decode target portIndex from emitted ARM `mov r0, #portIndex` (0xE3A0000x) before bl tztv_hdmi_soc_switch_request_hpd_toggle_w_time
                int targetPort = -1;
                var parsed = KoElfParser.ParseBytes(koBytes, out _);
                if (parsed != null)
                {
                    var textSec = parsed.FindSection(".text");
                    if (textSec != null)
                    {
                        var text = parsed.GetSectionSpan(textSec);
                        var rels = parsed.GetRelocationsForSection(textSec.Index);
                        var blRel = rels.FirstOrDefault(r => r.SymName == "tztv_hdmi_soc_switch_request_hpd_toggle_w_time");
                        if (blRel != null && blRel.Offset >= 8)
                        {
                            uint movR0 = BinaryPrimitives.ReadUInt32LittleEndian(text.Slice((int)blRel.Offset - 8, 4));
                            if ((movR0 & 0xFFFFFF00u) == 0xE3A00000u) targetPort = (int)(movR0 & 0xFFu);
                        }
                    }
                }
                if (targetPort >= 0) HpdRequestedPorts.Add(targetPort);
                if (targetPort == EarcPortIndex && Plan.HasEarcPortGuard)
                {
                    HpdSkippedEarcPorts.Add(targetPort);
                    errno = 13; // -EACCES: eARC port dynamically excluded in ring 0!
                    return -1;
                }
                if (targetPort >= 0) HpdPulsedPorts.Add(targetPort);
                errno = 2; // -ENOENT one-shot success
                return -1;
            }
            // One-shot modules return -ENOENT (2) on success
            errno = 2;
            return -1;
        }
        public int DeleteModule(string modName, out int errno)
        {
            DeleteCalls++;
            Events.Add("rmmod:" + modName);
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
        public void SleepMs(int ms) { }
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
        public void DeleteStateFileAndKmodDir()
        {
            CleanCalls++;
            PersistedExists = false;
            PersistedEdid = false;
            PersistedLoopback = false;
            PersistedPort = null;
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
        // Verify vab_hpd.ko includes earc_port_on_board -EACCES (mvn r0, #12 = 0xE3E0000C) guard
        var hpdText = parsedHpd.GetSectionSpan(parsedHpd.FindSection(".text"));
        bool foundHpdEacces = false;
        for (int wi = 0; wi + 4 <= hpdText.Length; wi += 4)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(hpdText.Slice(wi, 4)) == 0xE3E0000Cu) { foundHpdEacces = true; break; }
        }
        Assert(foundHpdEacces, "vab_hpd.ko MUST emit -EACCES (mvn r0, #12) guard for earc_port_on_board");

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
        var earcOut = new AudioOutputState(true, 2, true, false, false, false, false, true, "MAT", "on", 10);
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

        // Switch to HDMI 4 (source_type=16) for FIRST time after enabling on TV app:
        // MUST fire ONE guarded 1.5s auto-HPD pulse on HDMI 4 (portIdx=3), engage loopback (2 balanced get/put pairs),
        // AND persist current activePort=4 (not stale previous tick null)!
        int getsBeforeLp = sys1.GetWrites, putsBeforeLp = sys1.PutWrites;
        sys1.SourceType = 16;
        var sLpOn = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13));
        Assert(sLpOn.State == "loopback-active" && sLpOn.LoopbackActive && sLpOn.ActivePort == 4 &&
               sys1.PersistedPort == 4 &&
               sys1.HpdPulsedPorts.SequenceEqual(new[] { 3 }) &&
               sys1.GetWrites == getsBeforeLp + 2 && sys1.PutWrites == putsBeforeLp + 2,
            $"Expected auto-HPD + loopback-active + PersistedPort=4 on first HDMI4 entry, got {sLpOn.State} lp={sLpOn.LoopbackActive} pp={sys1.PersistedPort} hpd={string.Join(",", sys1.HpdPulsedPorts)} get={sys1.GetWrites - getsBeforeLp}");

        // Staying on HDMI 4 must NOT re-pulse HPD!
        var sLpStay = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13.5));
        Assert(sLpStay.LoopbackActive && sys1.HpdPulsedPorts.SequenceEqual(new[] { 3 }), "Subsequent ticks on HDMI 4 must NOT re-pulse HPD");

        // Switch to HDMI 1 (source_type=13) -> fires ONE guarded HPD pulse on portIdx=0!
        sys1.SourceType = 13;
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13.6));
        Assert(sys1.HpdPulsedPorts.SequenceEqual(new[] { 3, 0 }), "First entry to HDMI 1 must fire one-time HPD pulse");

        // Switch to HDMI 3 (source_type=15, earc_port_on_board=2) -> ring-0 returns -EACCES, NEVER pulses HPD, marked handled!
        sys1.SourceType = 15;
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13.7));
        int hpdReqAfterEarc1 = sys1.HpdRequestedPorts.Count;
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13.8));
        Assert(sys1.HpdPulsedPorts.SequenceEqual(new[] { 3, 0 }) && sys1.HpdSkippedEarcPorts.SequenceEqual(new[] { 2 }) &&
               sys1.HpdRequestedPorts.Count == hpdReqAfterEarc1,
            "eARC port (HDMI 3) must be dynamically excluded (-EACCES) without pulsing HPD or retrying every tick");

        // Switch back to HDMI 4 (already refreshed -> 0 extra HPD pulses)
        sys1.SourceType = 16;
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(13.9));
        Assert(sys1.HpdPulsedPorts.SequenceEqual(new[] { 3, 0 }), "Returning to already-refreshed HDMI 4 must NOT re-pulse HPD");

        // Layer-0A mmpcmsink becomes active -> loopback MUST disengage immediately!
        var sAppTakes = ctrl.Update(cfgOn, earcOut, activeMmpcm, "sw-mmpcmsink", t0.AddSeconds(14));
        Assert(sAppTakes.State == "armed-idle" && !sAppTakes.LoopbackActive && sys1.GetWrites == sys1.PutWrites, "mmpcmActive must disengage loopback immediately");

        // Back to idle on HDMI 4 -> re-engages loopback, then standby (pm=4) -> MUST NOT touch MMIO while pmState != 1!
        ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(15));
        int finitsBeforeStandby = sys1.FinitCalls;
        sys1.PmState = 4;
        var sStandby = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(16));
        Assert(sStandby.State == "standby-wait" && sys1.FinitCalls == finitsBeforeStandby,
            "Standby (pm!=1) must NOT invoke vab_lp MMIO while sdp-hdmi may be clock-gated");

        // Wake back up (pm=1, during wake-settle) -> safely disengages deferred loopback with get/put!
        sys1.PmState = 1;
        var sWake = ctrl.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(17));
        Assert(sWake.State == "standby-wait" && sWake.Reason == "wake-settle" && !sWake.LoopbackActive &&
               sys1.FinitCalls == finitsBeforeStandby + 1 && sys1.GetWrites == sys1.PutWrites,
            "Wake (pm=1) must safely disengage deferred loopback inside sdp-hdmi/get..put");

        // Exception inside IoctlEdidDataReload -> sdp-hdmi/put MUST still execute in finally!
        sys1.ThrowOnIoctl = true;
        int getsBefore = sys1.GetWrites, putsBefore = sys1.PutWrites;
        bool threw = false;
        try { ctrl.TriggerGuardedEdidReload(4); } catch (IOException) { threw = true; }
        Assert(threw && sys1.GetWrites == getsBefore + 1 && sys1.PutWrites == putsBefore + 1,
            "try/finally MUST guarantee sdp-hdmi/put even when VIDIOC_S_CTRL throws");
        sys1.ThrowOnIoctl = false;

        // Toggle OFF while on HDMI 4 -> full rollback (rmmod vab_edid + balanced EDID reload + HPD pulse on HDMI 4 + cleanup)
        int hpdBeforeOff = sys1.Events.Count(ev => ev == "finit:vab_hpd");
        var sOff = ctrl.Update(new DspConfig { Enabled = true, HdmiPassthrough = false }, earcOut, idleSinks, "idle", t0.AddSeconds(18));
        int hpdAfterOff = sys1.Events.Count(ev => ev == "finit:vab_hpd");
        Assert(sOff.State == "disabled" && !sOff.EdidHooked && !sOff.LoopbackActive && !sys1.IsModuleLoaded(KoHollower.ModNameEdid) &&
               sys1.GetWrites == sys1.PutWrites && hpdAfterOff == hpdBeforeOff + 1,
            "Toggle OFF must cleanly rmmod vab_edid, fire HPD on active HDMI port, and keep get/put balanced");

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
        var sBusy1 = ctrlErr.Update(cfgNoEdid, earcOut, idleSinks, "idle", t0.AddSeconds(11));
        int finitsAfterBusy1 = sysErr.FinitCalls;
        var sBusy2 = ctrlErr.Update(cfgNoEdid, earcOut, idleSinks, "idle", t0.AddSeconds(12)); // within 5s cooldown
        Assert(sBusy1.State == "armed-idle" && sBusy1.Reason == "earc-sm-halted" && sysErr.FinitCalls == finitsAfterBusy1 && sBusy2.Reason == "earc-sm-halted",
            $"Transient EBUSY must surface reason and respect 5s cooldown, got {sBusy1.State}/{sBusy1.Reason}");
        sysErr.ForceFinitErrno = 1; // EPERM (permanent)
        var sPerm = ctrlErr.Update(cfgNoEdid, earcOut, idleSinks, "idle", t0.AddSeconds(17)); // after 5s cooldown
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
        var sHpdEinval = ctrlHpdFatal.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(12));
        Assert(sHpdEinval.State == "preflight-blocked" && sHpdEinval.FailClosedReason == "hpd-guard-mismatch",
            $"Fatal EINVAL on vab_hpd must fail-closed, got {sHpdEinval.State}/{sHpdEinval.FailClosedReason}");

        var sysHpdTrans = new MockHdmiSysOps { PmState = 1, SourceType = -1 };
        var ctrlHpdTrans = new HdmiPassthroughController(sysHpdTrans);
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0);
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(11));
        sysHpdTrans.SourceType = 16;
        sysHpdTrans.ForceHpdErrno = 5; // transient EIO
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(12));   // attempt 1
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(12.5)); // inside 5s cooldown -> 0 calls
        Assert(sysHpdTrans.Events.Count(ev => ev == "finit:vab_hpd") == 1, "Transient vab_hpd EIO must respect 5s cooldown");
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(18));   // attempt 2
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(24));   // attempt 3 -> caps & marks handled
        ctrlHpdTrans.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(40));   // no 4th attempt!
        Assert(sysHpdTrans.Events.Count(ev => ev == "finit:vab_hpd") == 3,
            $"Transient vab_hpd EIO must cap retries at 3, got {sysHpdTrans.Events.Count(ev => ev == "finit:vab_hpd")}");

        // E8: KoHollower.BuildHpdModule MUST refuse to emit unguarded vab_hpd without HasEarcPortGuard
        bool hpdUnguardedThrew = false;
        try
        {
            var noGuardPlan = new HdmiDiscoveryPlan
            {
                Ok = true, Vermagic = mockSys.Plan.Vermagic, ThisModuleSize = 0x200, ThisModuleNameOffset = 0x0c,
                ThisModuleInitOffset = 0xd8, ThisModuleExitOffset = 0x1d8, HasHpdToggleSym = true, HasEarcPortGuard = false
            };
            KoHollower.BuildHpdModule(noGuardPlan, 0, 1500);
        }
        catch (InvalidOperationException) { hpdUnguardedThrew = true; }
        Assert(hpdUnguardedThrew, "KoHollower.BuildHpdModule must refuse to emit unguarded HPD module without HasEarcPortGuard");

        // E6: Re-enabling HdmiPassthrough after disable MUST reset _hpdRefreshedPorts so HDMI 4 pulses once again
        var sysRe = new MockHdmiSysOps { PmState = 1, SourceType = -1 };
        var ctrlRe = new HdmiPassthroughController(sysRe);
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0);
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(11)); // EDID hooked on TV app
        sysRe.SourceType = 16; // HDMI 4
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(12)); // pulses HDMI 4 (#1)
        Assert(sysRe.HpdPulsedPorts.Count == 1 && sysRe.HpdPulsedPorts[0] == 3, "First enable+entry pulses HDMI 4 once");
        sysRe.SourceType = -1;
        ctrlRe.Update(new DspConfig { Enabled = true, HdmiPassthrough = false }, earcOut, idleSinks, "idle", t0.AddSeconds(13)); // disable -> clears _hpdRefreshedPorts
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(14));
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(25)); // re-armed on TV app
        sysRe.SourceType = 16;
        ctrlRe.Update(cfgOn, earcOut, idleSinks, "idle", t0.AddSeconds(26)); // pulses HDMI 4 again (#2)
        Assert(sysRe.HpdPulsedPorts.Count == 2 && sysRe.HpdPulsedPorts[1] == 3, "Re-enable after disable must reset _hpdRefreshedPorts");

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

    private static void RunMultiSocDiscoveryTests(Action<bool, string> Assert)
    {
        const string vm = "5.4.77, release SMP preempt mod_unload ARMv7 ";
        var cmac = BuildSyntheticKo("cmac", vm, new uint[] { 0xE12FFF1Eu },
            new() { ("init_module", 0, 4, true, 1), ("cleanup_module", 0, 4, true, 1) },
            new(), includeThisModule: true);

        // Minimal synthetic tztv_hdmi_switch_api.ko with WriteEDID calling tztv_hdmi_soc_switch_set_edid
        var apiWords = new uint[]
        {
            0xE12FFF1Eu, // 0x00: tztv_hdmi_switch_get_audio_cap
            // 0x04..0x48: WriteEDID (size 0x44)
            0xE92D41F0u, // 0x04: push {r4..r8, lr}
            0xE1A08000u, // 0x08: mov r8, r0
            0xE1A07001u, // 0x0c: mov r7, r1
            0xE1A04002u, // 0x10: mov r4, r2
            0xE1A02004u, // 0x14: mov r2, r4  <- hook site!
            0xE1A01007u, // 0x18: mov r1, r7
            0xE1A00008u, // 0x1c: mov r0, r8
            0xEBFFFFFEu, // 0x20: bl tztv_hdmi_soc_switch_set_edid
            0xE8BD81F0u, // 0x24: pop {r4..r8, pc}
            0,0,0,0,0,0,0,0
        };
        var api = BuildSyntheticKo("tztv_hdmi_switch_api", vm, apiWords,
            new() { ("tztv_hdmi_switch_get_audio_cap", 0, 4, true, 1), ("WriteEDID", 4, 0x44, false, 1) },
            new() { (0x20u, KoElfImage.R_ARM_CALL, "tztv_hdmi_soc_switch_set_edid") },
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

        var rhealPlan = HdmiKernelDiscovery.DiscoverFromImages(cmac, rhealSdp, api);
        Assert(rhealPlan.Ok, $"RheaL discovery failed: {rhealPlan.FailClosedReason}");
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

        // 1b. Negative fail-closed: RheaL without g_dbg_is_earc_with_alsa_sw_dependency (or loopback flag) read in SM -> sdp-rheal-alsa-dep-mismatch
        var rhealNoDepWords = new List<uint>(rhealWords);
        int smWordIdx = (int)(rhealSyms.First(s => s.Item1 == "sdp_hdmi_earctx_state_machine").Item2 / 4);
        rhealNoDepWords[smWordIdx + 6] = 0xE1A00000u; // nop out ldrb [r4, #0x511]
        var rhealNoDepPlan = HdmiKernelDiscovery.DiscoverFromImages(cmac,
            BuildSyntheticKo("sdp_hdmi", vm, rhealNoDepWords.ToArray(), rhealSyms, rhealRels, exportedSyms: new[] { "tztv_hdmi_stc_earc_arc_loopback_ctrl" }), api);
        Assert(!rhealNoDepPlan.Ok && rhealNoDepPlan.FailClosedReason == "sdp-rheal-alsa-dep-mismatch",
            $"RheaL missing alsa_sw_dep in SM must fail closed with sdp-rheal-alsa-dep-mismatch, got {rhealNoDepPlan.FailClosedReason}");

        // 1c. Negative fail-closed: movw overwriting r0 before ldr [r0, #0x428] MUST invalidate r0 (no stale ctx tracking!)
        var rhealMovwClobber = new List<uint>(rhealWords);
        int rSetIdx = (int)(rhealSyms.First(s => s.Item1 == "sdp_hdmi_earctx_set_state").Item2 / 4);
        rhealMovwClobber[rSetIdx + 2] = 0xE3010234u; // movw r0, #0x1234 clobbers ctx in r0!
        var rhealClobberPlan = HdmiKernelDiscovery.DiscoverFromImages(cmac,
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

        var rheamPlan = HdmiKernelDiscovery.DiscoverFromImages(cmac, rheamSdp, api);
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
        var badTopoPlan = HdmiKernelDiscovery.DiscoverFromImages(cmac, badTopoSdp, api);
        Assert(!badTopoPlan.Ok && badTopoPlan.FailClosedReason == "sdp-ctx-topology-mismatch",
            $"Mismatched p_hrx hop must fail closed with sdp-ctx-topology-mismatch, got ok={badTopoPlan.Ok} reason={badTopoPlan.FailClosedReason}");

        // 4. Negative fail-closed: missing state_machine_thread_sem call -> MUST fail closed (sdp-sem-offset-mismatch)!
        var noSemRels = rheamRels.Where(r => r.Item3 != "down_interruptible").ToList();
        var noSemSdp = BuildSyntheticKo("sdp_hdmi", vm, rheamWords.ToArray(), rheamSyms, noSemRels,
            exportedSyms: new[] { "tztv_hdmi_stc_earc_arc_loopback_ctrl" });
        var noSemPlan = HdmiKernelDiscovery.DiscoverFromImages(cmac, noSemSdp, api);
        Assert(!noSemPlan.Ok && noSemPlan.FailClosedReason == "sdp-sem-offset-mismatch",
            $"Missing state_machine_thread_sem must fail closed with sdp-sem-offset-mismatch, got ok={noSemPlan.Ok} reason={noSemPlan.FailClosedReason}");

        // 5. Negative fail-closed: RheaL with direct semPtrHopOff < 0 (missing ->p_hrx hop) -> MUST fail closed (sdp-sem-topology-mismatch)!
        var rhealBadSemWords = new List<uint>(rhealWords);
        int rSwiIdx = (int)(rhealSyms.First(s => s.Item1 == "sdp_swi_toggle_port_hpd_w_time").Item2 / 4);
        rhealBadSemWords[rSwiIdx + 2] = 0xE1A03004u; // mov r3, r4 (direct instead of ldr r3, [r4, #0x18])
        var rhealBadSemPlan = HdmiKernelDiscovery.DiscoverFromImages(cmac,
            BuildSyntheticKo("sdp_hdmi", vm, rhealBadSemWords.ToArray(), rhealSyms, rhealRels, exportedSyms: new[] { "tztv_hdmi_stc_earc_arc_loopback_ctrl" }), api);
        Assert(!rhealBadSemPlan.Ok && rhealBadSemPlan.FailClosedReason == "sdp-sem-topology-mismatch",
            $"RheaL direct sem without ->p_hrx hop must fail closed with sdp-sem-topology-mismatch, got {rhealBadSemPlan.FailClosedReason}");
    }
}
