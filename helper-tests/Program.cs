using System;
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

public static partial class TestRunner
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
        Assert(Trampoline.OFF_3B_CODE + (uint)Trampoline.Code3B.Length <= Trampoline.OFF_SETARGDUP_CODE, "Code3B/CodeSetArgDup overlap");
        Assert(Trampoline.OFF_SETARGDUP_CODE + (uint)Trampoline.CodeSetArgDup.Length <= Trampoline.OFF_AUTOPLUG_AC3_CODE, "CodeSetArgDup/CodeAutoplugAc3 overlap");
        Assert(Trampoline.OFF_AUTOPLUG_AC3_CODE + (uint)Trampoline.CodeAutoplugAc3.Length <= Trampoline.OFF_3A_CODE, "CodeAutoplugAc3/Code3A overlap");
        Assert(Trampoline.OFF_3A_CODE + (uint)Trampoline.Code3A.Length <= Trampoline.OFF_WAIT_MMPCM_CODE, "Code3A overlap");
        Assert(Trampoline.OFF_WAIT_MMPCM_CODE + (uint)Trampoline.CodeWaitMmpcm.Length <= Trampoline.OFF_INI_CODE, "CodeWaitMmpcm overlap");
        Assert(Trampoline.OFF_INI_CODE + (uint)Trampoline.CodeIni.Length <= Trampoline.OFF_TRACKCAP_CODE, "CodeIni overlap");
        Assert(Trampoline.OFF_TRACKCAP_CODE + (uint)Trampoline.CodeTrackCap.Length <= Trampoline.OFF_TRACKINFOCAP_CODE, "CodeTrackCap overlap");
        Assert(Trampoline.OFF_TRACKINFOCAP_CODE + (uint)Trampoline.CodeTrackInfoCap.Length <= Trampoline.OFF_HDR, "CodeTrackInfoCap overlap");
        Assert(Trampoline.OFF_HDR + (uint)Trampoline.HDR_LEN <= Trampoline.OFF_3B_HELPER_CODE, "HDR/Code3BHelper overlap");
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
        Assert(TvDspGuard.NativeDriftCheckIntervalMs == 15000 && OutputDetector.FastSpeakerSelectionCacheMs == 3500, "Native polling cadence constants");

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
        Assert(BitConverter.ToUInt32(hdrNoSplit, 0x0c) == 3u, "Fallback staticProps == 3 when audiobuffersplit plugin is absent");
        Assert(BitConverter.ToUInt32(hdr, 0x0c) == 4u, "staticProps == 4 (slot9, slot15 dithering=0, slot16, slot7 output-buffer-duration=8/375)");
        Assert(ReadCString(hdr, hdrAddr + 0x58u) == "output-buffer-duration", "[M3] HDR+0x58 holds output-buffer-duration");
        Assert(ReadCString(hdr, hdrAddr + 0x6fu) == "8/375", "[M3] HDR+0x6f holds 8/375");
        Assert(ReadCString(hdr, BitConverter.ToUInt32(hdr, 0x84)) == "false", "[M2] HDR+0x84 falsePtr points to false");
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
        // Verify PropTable contains slot 15 dithering=0 and [M3] slot 7 output-buffer-duration=8/375
        bool foundDitherZero = false;
        bool foundSplitDur = false;
        for (int pIdx = 0; pIdx < 4; pIdx++)
        {
            int pOff = 0x90 + pIdx * 12;
            uint slot = BitConverter.ToUInt32(hdr, pOff);
            string pName = ReadCString(hdr, BitConverter.ToUInt32(hdr, pOff + 4));
            string pVal  = ReadCString(hdr, BitConverter.ToUInt32(hdr, pOff + 8));
            if (slot == 15 && pName == "dithering" && pVal == "0") foundDitherZero = true;
            if (slot == 7 && pName == "output-buffer-duration" && pVal == "8/375") foundSplitDur = true;
        }
        Assert(foundDitherZero, "Option 2a must explicitly set slot 15 dithering=0");
        Assert(foundSplitDur, "[M3] PropTable must set slot 7 output-buffer-duration=8/375 (exact 1024/2048/4096 frames)");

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
        Assert(region.AsSpan((int)(Trampoline.OFF_SETARGDUP_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeSetArgDup.Length)
            .SequenceEqual(Trampoline.CodeSetArgDup), "CodeSetArgDup embedded at [M6] offset 0x139478");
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
        Assert(Trampoline.Code3BHelper.Length == 266 &&
               Trampoline.Code3BHelper.AsSpan(0x54, 14).SequenceEqual(Compat.FromHexString("062E18BF082E05D1D5F8007100BF")),
            "Code3BHelper defers 6ch/8ch mix-matrix to CodeProbe (loads HDR+0x100 emptyMxPtr '<>' initially)");
        Assert(region.AsSpan((int)(Trampoline.OFF_ATTACH_PROBE_CODE - Trampoline.OFF_3B_CODE), Trampoline.AttachProbe.Length)
            .SequenceEqual(Trampoline.AttachProbe), "AttachProbe embedded in InitRegion");
        Assert(region.AsSpan((int)(Trampoline.OFF_PROBE_CODE - Trampoline.OFF_3B_CODE), Trampoline.CodeProbe.Length)
            .SequenceEqual(Trampoline.CodeProbe), "CodeProbe embedded in InitRegion");

        // 6e. Wave 3B [M5] Thumb-2 MOV.W imm32 encoder/decoder + dynamic queue2 sizing + [M7] HDR payload dedup
        foreach (uint mib in new uint[] { 5, 8, 12, 15, 16, 24, 32, 48, 64, 96, 128 })
        {
            uint val = mib << 20;
            foreach (uint rd in new uint[] { 0, 2, 3, 6, 7, 12 })
            {
                Assert(SemanticPatcher.TryEncodeThumb2MovWImm(rd, val, out byte[] insn), $"[M5] encode {mib} MiB r{rd}");
                Assert(SemanticPatcher.TryDecodeThumb2MovWImm(insn, out uint decRd, out uint decVal), $"[M5] decode {mib} MiB r{rd}");
                Assert(decRd == rd && decVal == val, $"[M5] round-trip mismatch {mib} MiB r{rd}: got r{decRd} 0x{decVal:x}");
            }
        }
        Assert(SemanticPatcher.TryEncodeThumb2MovWImm(3, 0x00500000u, out var enc5r3) && Compat.ToHexString(enc5r3) == "4FF4A003", "[M5] 5 MiB r3 exact stock match");
        Assert(SemanticPatcher.TryEncodeThumb2MovWImm(3, 0x00F00000u, out var enc15r3) && Compat.ToHexString(enc15r3) == "4FF47003", "[M5] 15 MiB r3 exact stock match");
        Assert(SemanticPatcher.TryEncodeThumb2MovWImm(3, 0x02000000u, out var enc32r3) && Compat.ToHexString(enc32r3) == "4FF00073", "[M5] 32 MiB r3 exact match");
        Assert(SemanticPatcher.TryEncodeThumb2MovWImm(7, 0x02000000u, out var enc32r7) && Compat.ToHexString(enc32r7) == "4FF00077", "[M5] 32 MiB r7 exact match");
        Assert(SemanticPatcher.TryEncodeThumb2MovWImm(6, 0x02000000u, out var enc32r6) && Compat.ToHexString(enc32r6) == "4FF00076", "[M5] 32 MiB r6 exact match");
        Assert(SemanticPatcher.TryEncodeThumb2MovWImm(3, 0x04000000u, out var enc64r3) && Compat.ToHexString(enc64r3) == "4FF08063", "[M5] 64 MiB r3 exact match");
        Assert(SemanticPatcher.SelectQueue2TargetBytes(64u << 20, vodTuningEnabled: false) == 0u, "[M5] VodBufferTuning=false -> 0 (stock)");
        Assert(SemanticPatcher.SelectQueue2TargetBytes(32u << 20, vodTuningEnabled: true) == (32u << 20), "[M5] 32 MiB cgroup cap preserved");
        var q2p5m = patches.First(p => p.Label == "mmf_q2_5m_1");
        var q2cap = patches.First(p => p.Label == "mmf_q2_cap_3");
        Assert(SemanticPatcher.ResolveQueue2PatchBytes(q2p5m, vodTuningEnabled: false, 0u).SequenceEqual(q2p5m.Expected), "[M5] VodBufferTuning=false keeps 5m stock");
        Assert(SemanticPatcher.ResolveQueue2PatchBytes(q2cap, vodTuningEnabled: false, 0u).SequenceEqual(q2cap.Expected), "[M5] VodBufferTuning=false keeps cap stock");
        Assert(SemanticPatcher.ResolveQueue2PatchBytes(q2p5m, vodTuningEnabled: true, 32u << 20).SequenceEqual(enc32r3), "[M5] 32 MiB cgroup cap patches 5m_1 to 4FF00073");
        Assert(SemanticPatcher.ResolveQueue2PatchBytes(q2cap, vodTuningEnabled: true, 32u << 20).SequenceEqual(enc32r6), "[M5] 32 MiB cgroup cap patches cap_3 to 4FF00076");
        Assert(MusePatcher.IsSameRegisterQueue2MovW(enc32r3, q2p5m.Expected) && MusePatcher.IsSameRegisterQueue2MovW(enc64r3, q2p5m.Expected), "[M5] same-register mov.w accepted on reattach");
        Assert(!MusePatcher.IsSameRegisterQueue2MovW(enc32r7, q2p5m.Expected), "[M5] wrong-register mov.w rejected");

        byte[] hdrSeq2 = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, livingCinemaCfg, pLiving, mmpcmReady: true, hdrSeq: 2u);
        byte[] hdrSeq8 = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, livingCinemaCfg, pLiving, mmpcmReady: true, hdrSeq: 8u);
        Assert(MusePatcher.HdrPayloadEquals(hdrSeq2, hdrSeq8), "[M7] HdrPayloadEquals ignores hdrSeq (+0x8c..+0x8f)");
        var tvDspOnlyChange = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "living-room", TvParityGainDb = 6.0, DialogBoostDb = 0.0, LimiterEnabled = true, TvDspGuardMode = "keep-tone" };
        byte[] hdrGuardDiff = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, tvDspOnlyChange, Trampoline.ComputeEffectiveDsp(tvDspOnlyChange, tvSpk), mmpcmReady: true, hdrSeq: 10u);
        Assert(MusePatcher.HdrPayloadEquals(hdrSeq2, hdrGuardDiff), "[M7] TvDspGuardMode-only change produces identical HDR payload (skip write & hdrSeq bump)");
        byte[] hdrMmpcmDiff = Trampoline.BuildHdr(mmfBase, hdrAddr, syms, livingCinemaCfg, pLiving, mmpcmReady: false, hdrSeq: 12u);
        Assert(!MusePatcher.HdrPayloadEquals(hdrSeq2, hdrMmpcmDiff), "[M7] mmpcmReady change detected");
        Assert(!MusePatcher.HdrPayloadEquals(hdrSeq2, hdrOrig), "[M7] DSP plan change detected");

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

        // Q-Symphony & stale ALSA flag fixes (v1.5.0-beta.1 + Phase 1):
        // 1) Authoritative SpeakerSelection == 0 beats stale SYMPH/WIFISYMPH/EARC/ARC/WIFI/BT flags
        var parsedTvStale = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection: Int32: 0\nSYMPH|  : values=on\nWIFISYMPH|  : values=on\nEARC|  : values=on\nARC|  : values=on\nWIFI|  : values=1\nBT|  : values=on");
        Assert(parsedTvStale.Ok && parsedTvStale.SpeakerSelection == 0 && !parsedTvStale.ExternalSpeaker && parsedTvStale.IsStandaloneTvSpeakers && parsedTvStale.Summary() == "tv-speakers",
            $"SpeakerSelection=0 with stale ALSA flags must be tv-speakers standalone, got summary={parsedTvStale.Summary()} ext={parsedTvStale.ExternalSpeaker}");
        var tvStaleDspCfg = new DspConfig { Enabled = true, SoundMode = "cinema", TvParityGainDb = 6.0, Ac3DialogBoost = true };
        var tvStalePlan = Trampoline.ComputeEffectiveDsp(tvStaleDspCfg, parsedTvStale);
        Assert(Math.Abs(tvStalePlan.BaseGainDb - 6.0) < 0.01, $"SpeakerSelection=0 with stale ALSA flags must still apply TV Parity Gain 6.0 dB, got {tvStalePlan.BaseGainDb}");
        Assert(Trampoline.ComputeForceSwAc3(tvStaleDspCfg, parsedTvStale), "SpeakerSelection=0 with stale ALSA flags must allow ComputeForceSwAc3");

        // 2) Optical Q-Symphony (9/18 + SYMPH=on), Wi-Fi Q-Symphony (10/16 or WIFISYMPH=on), Soundframe HDMI (17),
        //    and ARC-only Q-Symphony must NOT force SW AC3; wired eARC Q-Symphony (8/12 + EARC=on + PT=off + keep-dsp) DOES!
        var keepDspAc3Cfg = new DspConfig { Enabled = true, SoundMode = "dialog", DialogBoostDb = 6.0, Ac3DialogBoost = true, EarcDspMode = "keep-dsp" };
        var bitExactAc3Cfg = new DspConfig { Enabled = true, SoundMode = "dialog", DialogBoostDb = 6.0, Ac3DialogBoost = true, EarcDspMode = "bit-exact" };
        var eac3KeepCfg = new DspConfig { Enabled = true, SoundMode = "dialog", DialogBoostDb = 6.0, Ac3DialogBoost = true, Eac3DialogBoost = true, EarcDspMode = "keep-dsp" };
        foreach (int qSpk in new[] { 9, 10, 16, 17, 18 })
        {
            var pQ = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {qSpk}\nSYMPH|  : values=on\nEARC|  : values=on\nPT|  : values=off");
            Assert(!Trampoline.ComputeForceSwAc3(keepDspAc3Cfg, pQ), $"SpeakerSelection={qSpk} + stale EARC=on must NOT force SW AC3");
            Assert(!Trampoline.ComputeForceSwEac3(eac3KeepCfg, pQ), $"SpeakerSelection={qSpk} must NEVER force SW E-AC-3");
        }
        foreach (int wiredQSpk in new[] { 8, 12 })
        {
            var pWiredEarc = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {wiredQSpk}\nSYMPH|  : values=on\nEARC|  : values=on\nPT|  : values=off");
            var pWiredEarcPt = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {wiredQSpk}\nSYMPH|  : values=on\nEARC|  : values=on\nPT|  : values=on");
            var pWiredArcOnly = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {wiredQSpk}\nSYMPH|  : values=on\nEARC|  : values=off\nARC|  : values=on\nPT|  : values=off");
            Assert(Trampoline.ComputeForceSwAc3(keepDspAc3Cfg, pWiredEarc), $"Wired eARC Q-Symphony SpeakerSelection={wiredQSpk} + keep-dsp MUST allow ComputeForceSwAc3");
            Assert(!Trampoline.ComputeForceSwAc3(bitExactAc3Cfg, pWiredEarc), $"Wired eARC Q-Symphony SpeakerSelection={wiredQSpk} + bit-exact must NOT force SW AC3");
            Assert(!Trampoline.ComputeForceSwAc3(keepDspAc3Cfg, pWiredEarcPt), $"Wired eARC Q-Symphony SpeakerSelection={wiredQSpk} + Pass-Through must NOT force SW AC3");
            Assert(!Trampoline.ComputeForceSwAc3(keepDspAc3Cfg, pWiredArcOnly), $"ARC-only Q-Symphony SpeakerSelection={wiredQSpk} must NOT force SW AC3");
            Assert(!Trampoline.ComputeForceSwEac3(eac3KeepCfg, pWiredEarc), $"Wired eARC Q-Symphony SpeakerSelection={wiredQSpk} must NEVER force SW E-AC-3");
        }
        var pRealEarc = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 2\nEARC|  : values=on\nPT|  : values=off");
        Assert(Trampoline.ComputeForceSwAc3(keepDspAc3Cfg, pRealEarc), "Real eARC (SpeakerSelection=2 + EARC=on) with keep-dsp MUST allow ComputeForceSwAc3");

        // 3) All 3 Q-Symphony transports (HDMI, Optical, Wi-Fi), WIFISYMPH fallback, Pass-Through rules, EffectiveDsp reason labels & telemetry isolation
        foreach (int wSpk in new[] { 10, 16 })
        {
            var pWifiSymph = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {wSpk}\nPT|  : values=on");
            Assert(pWifiSymph.Summary() == "wifi-symphony" && pWifiSymph.IsQsymphonyOutput && !pWifiSymph.IsDigitalPassThroughOutput && !pWifiSymph.IsEffectivePassThrough,
                $"Wi-Fi Q-Symphony SpeakerSelection={wSpk} must NOT report Pass-Through");
        }
        var pWifiSymphFlagOnly = OutputDetector.Parse("WIFISYMPH|  : values=on\nEARC|  : values=on\nPT|  : values=on");
        Assert(pWifiSymphFlagOnly.Ok && pWifiSymphFlagOnly.SpeakerSelection == null && pWifiSymphFlagOnly.WifiSymphonyTv &&
            pWifiSymphFlagOnly.Summary() == "wifi-symphony" && pWifiSymphFlagOnly.IsQsymphonyOutput &&
            !pWifiSymphFlagOnly.IsDigitalPassThroughOutput && !pWifiSymphFlagOnly.IsEffectivePassThrough &&
            !Trampoline.ComputeForceSwAc3(keepDspAc3Cfg, pWifiSymphFlagOnly),
            "WIFISYMPH=on with null SpeakerSelection must report wifi-symphony without Pass-Through or ForceSwAc3");
        var pWiredBeatsStaleWifi = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 8\nWIFISYMPH|  : values=on\nEARC|  : values=on");
        Assert(pWiredBeatsStaleWifi.Summary() == "symphony", "Explicit SpeakerSelection=8 must stay symphony even if WIFISYMPH is stale on");
        foreach (int optQSpk in new[] { 9, 18 })
        {
            var pOptSymph = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {optQSpk}\nSYMPH|  : values=on\nPT|  : values=off");
            var pOptSymphPt = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {optQSpk}\nSYMPH|  : values=on\nPT|  : values=on");
            var pOptPlain = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {optQSpk}\nSYMPH|  : values=off\nPT|  : values=off");
            Assert(pOptSymph.Summary() == "optical-symphony" && pOptSymph.IsQsymphonyOutput && pOptSymph.IsDigitalPassThroughOutput && !pOptSymph.IsEffectivePassThrough,
                $"SpeakerSelection={optQSpk} + SYMPH=on must report optical-symphony");
            Assert(pOptSymphPt.Summary() == "optical-symphony" && pOptSymphPt.IsEffectivePassThrough,
                $"SpeakerSelection={optQSpk} + SYMPH=on + PT=on must report Pass-Through");
            Assert(pOptPlain.Summary() == "optical" && !pOptPlain.IsQsymphonyOutput,
                $"SpeakerSelection={optQSpk} + SYMPH=off must stay plain optical");
        }
        var pHdmiSymphPt = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 8\nPT|  : values=on");
        Assert(pHdmiSymphPt.Summary() == "symphony" && pHdmiSymphPt.IsQsymphonyOutput && pHdmiSymphPt.IsDigitalPassThroughOutput && pHdmiSymphPt.IsEffectivePassThrough,
            "HDMI Q-Symphony SpeakerSelection=8 with PT=on MUST report Pass-Through");

        // ComputeEffectiveDsp reason strings & BaseGainDb == 0 across all 3 Q-Symphony transports
        var forceDspAc3Cfg = new DspConfig { Enabled = true, SoundMode = "dialog", DialogBoostDb = 6.0, Ac3DialogBoost = true, EarcDspMode = "force-dsp" };
        var pHdmiSymph = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 8\nSYMPH|  : values=on\nEARC|  : values=on\nPT|  : values=off");
        var pOptSymphClean = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 9\nSYMPH|  : values=on\nPT|  : values=off");
        var pOptSymphPtClean = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 9\nSYMPH|  : values=on\nPT|  : values=on");
        var pWifiSymphClean = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 10\nWIFISYMPH|  : values=on\nPT|  : values=off");
        Assert(Trampoline.ComputeEffectiveDsp(bitExactAc3Cfg, pHdmiSymph).Reason == "symphony-bit-exact", "HDMI Q-Symphony bit-exact reason");
        Assert(Trampoline.ComputeEffectiveDsp(bitExactAc3Cfg, pWifiSymphClean).Reason == "wifi-symphony-bit-exact", "Wi-Fi Q-Symphony bit-exact reason");
        Assert(Trampoline.ComputeEffectiveDsp(bitExactAc3Cfg, pOptSymphClean).Reason == "optical-symphony-bit-exact", "Optical Q-Symphony bit-exact reason");
        var planHdmiKeep = Trampoline.ComputeEffectiveDsp(keepDspAc3Cfg, pHdmiSymph);
        var planWifiKeep = Trampoline.ComputeEffectiveDsp(keepDspAc3Cfg, pWifiSymphClean);
        var planOptKeep = Trampoline.ComputeEffectiveDsp(keepDspAc3Cfg, pOptSymphClean);
        var planHdmiForce = Trampoline.ComputeEffectiveDsp(forceDspAc3Cfg, pHdmiSymph);
        Assert(planHdmiKeep.EnableDsp && planHdmiKeep.Reason == "symphony-keep-dsp" && Math.Abs(planHdmiKeep.BaseGainDb) < 1e-6 && planHdmiKeep.ForceSwAc3, "HDMI Q-Symphony keep-dsp plan");
        Assert(planWifiKeep.EnableDsp && planWifiKeep.Reason == "wifi-symphony-keep-dsp" && Math.Abs(planWifiKeep.BaseGainDb) < 1e-6 && !planWifiKeep.ForceSwAc3, "Wi-Fi Q-Symphony keep-dsp plan");
        Assert(planOptKeep.EnableDsp && planOptKeep.Reason == "optical-symphony-keep-dsp" && Math.Abs(planOptKeep.BaseGainDb) < 1e-6 && !planOptKeep.ForceSwAc3, "Optical Q-Symphony keep-dsp plan");
        Assert(planHdmiForce.EnableDsp && planHdmiForce.Reason == "symphony-force-dsp" && Math.Abs(planHdmiForce.BaseGainDb) < 1e-6 && planHdmiForce.ForceSwAc3, "HDMI Q-Symphony force-dsp plan");
        Assert(Trampoline.ComputeEffectiveDsp(keepDspAc3Cfg, pHdmiSymphPt).Reason == "symphony-passthrough-bypass", "HDMI Q-Symphony Pass-Through reason");
        Assert(Trampoline.ComputeEffectiveDsp(keepDspAc3Cfg, pOptSymphPtClean).Reason == "symphony-passthrough-bypass", "Optical Q-Symphony Pass-Through reason");

        // Read-only Q-Symphony ALSA telemetry parsing & Fingerprint() vs TelemetryFingerprint() isolation
        var pQTel1 = OutputDetector.Parse(
            "SPK|file/private/sound/feature/SpeakerSelection, value = 8\nSYMPH|  : values=on\nEARC|  : values=on\n" +
            "SYMPHMODE|  : values=2\nSYMPHSTEREO|  : values=1\nSYMPHDSP|  : values=25071717\nSYMPHSB|  : values=512\n" +
            "MAINDELAY|  : values=113\nSPDIFDELAY|  : values=43\nOBJGAIN|  : values=10,20,30,40");
        var pQTel2 = OutputDetector.Parse(
            "SPK|file/private/sound/feature/SpeakerSelection, value = 8\nSYMPH|  : values=on\nEARC|  : values=on\n" +
            "SYMPHMODE|  : values=3\nSYMPHSTEREO|  : values=0\nSYMPHDSP|  : values=25071717\nSYMPHSB|  : values=512\n" +
            "MAINDELAY|  : values=120\nSPDIFDELAY|  : values=43\nOBJGAIN|  : values=10,25,30,40");
        Assert(pQTel1.SymphonyMode == 2 && pQTel1.SymphonyStereoMode == 1 && pQTel1.SymphonyDspVersion == 25071717 &&
            pQTel1.SymphonySoundbarInfo == 512 && pQTel1.MainOutDelayMs == 113 && pQTel1.SpdifOutDelayMs == 43 &&
            pQTel1.SoundObjectGain == "10,20,30,40", "Q-Symphony telemetry parsing failed");
        Assert(pQTel1.Fingerprint() == pQTel2.Fingerprint(), "Q-Symphony telemetry fields must NOT trigger UpdateLiveHdr Fingerprint() changes");
        Assert(pQTel1.TelemetryFingerprint() != pQTel2.TelemetryFingerprint(), "Q-Symphony telemetry fields MUST update TelemetryFingerprint()");
        Assert(pQTel1.NonSceneTelemetryFingerprint() != pQTel2.NonSceneTelemetryFingerprint(), "Q-Symphony telemetry fields MUST update NonSceneTelemetryFingerprint()");
        var pQTelSceneOnly = pQTel1 with { DnseScene = 42 };
        Assert(pQTel1.TelemetryFingerprint() != pQTelSceneOnly.TelemetryFingerprint() && pQTel1.NonSceneTelemetryFingerprint() == pQTelSceneOnly.NonSceneTelemetryFingerprint(),
            "DnseScene-only change must still be classified as scene-only by NonSceneTelemetryFingerprint()");
        var pWifiFpOff = OutputDetector.Parse("EARC|  : values=off\nWIFISYMPH|  : values=off");
        var pWifiFpOn = OutputDetector.Parse("EARC|  : values=off\nWIFISYMPH|  : values=on");
        Assert(pWifiFpOff.Fingerprint() != pWifiFpOn.Fingerprint(), "WifiSymphonyTv routing change MUST update Fingerprint()");

        // Explicit non-Q-Symphony routes MUST beat stale WifiSymphonyTv / SymphonyOn flags, and IsQsymphonyRouting MUST match IsQsymphonyOutput 1-to-1
        var pEarcStaleWifi = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 2\nEARC|  : values=on\nWIFISYMPH|  : values=on\nPT|  : values=off");
        var pEarcStaleWifiPt = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 2\nEARC|  : values=on\nWIFISYMPH|  : values=on\nPT|  : values=on");
        Assert(pEarcStaleWifi.Summary() == "earc" && !pEarcStaleWifi.IsQsymphonyOutput && Trampoline.ComputeForceSwAc3(keepDspAc3Cfg, pEarcStaleWifi),
            $"SpeakerSelection=2 + EARC=on + stale WIFISYMPH=on must stay earc with ForceSwAc3 enabled, got {pEarcStaleWifi.Summary()}");
        Assert(pEarcStaleWifiPt.Summary() == "earc" && pEarcStaleWifiPt.IsEffectivePassThrough,
            "SpeakerSelection=2 + EARC=on + PT=on + stale WIFISYMPH=on must preserve eARC Pass-Through");
        var pBtStaleSymph = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 5\nSYMPH|  : values=on\nWIFISYMPH|  : values=on\nEARC|  : values=on\nPT|  : values=on");
        Assert(pBtStaleSymph.Summary() == "bluetooth" && !pBtStaleSymph.IsQsymphonyOutput && !pBtStaleSymph.IsEffectivePassThrough && !Trampoline.ComputeForceSwAc3(keepDspAc3Cfg, pBtStaleSymph),
            $"SpeakerSelection=5 (BT) must beat stale SYMPH/WIFISYMPH/EARC/PT, got {pBtStaleSymph.Summary()}");
        foreach (var (nonQSpk, nonQName) in new (int, string)[] { (1, "optical"), (3, "sound-share"), (6, "bluetooth"), (11, "optical"), (13, "headphones"), (14, "line-out"), (15, "usb-headset"), (19, "auracast") })
        {
            var pNonQ = OutputDetector.Parse($"SPK|file/private/sound/feature/SpeakerSelection, value = {nonQSpk}\nSYMPH|  : values=on\nWIFISYMPH|  : values=on");
            Assert(pNonQ.Summary() == nonQName && !pNonQ.IsQsymphonyOutput && !AudioOutputState.IsQsymphonyRouting(nonQSpk, true, true),
                $"SpeakerSelection={nonQSpk} must stay '{nonQName}' despite stale Q-Symphony flags, got '{pNonQ.Summary()}'");
        }
        var pSpk4WifiQ = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 4\nWIFISYMPH|  : values=on");
        var pSpk4StaleHdmi = OutputDetector.Parse("SPK|file/private/sound/feature/SpeakerSelection, value = 4\nSYMPH|  : values=on\nWIFISYMPH|  : values=off");
        Assert(pSpk4WifiQ.Summary() == "wifi-symphony" && pSpk4WifiQ.IsQsymphonyOutput, "SpeakerSelection=4 + WIFISYMPH=on reports wifi-symphony");
        Assert(pSpk4StaleHdmi.Summary() == "wifi-speaker" && !pSpk4StaleHdmi.IsQsymphonyOutput, "SpeakerSelection=4 + stale SYMPH=on stays wifi-speaker");
        foreach (int? testSpk in new int?[] { null, 0, 1, 2, 3, 4, 5, 6, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20 })
        {
            foreach (bool sFlag in new[] { false, true })
            {
                foreach (bool wFlag in new[] { false, true })
                {
                    var probeState = new AudioOutputState(true, testSpk, false, false, sFlag, false, false, testSpk != 0, WifiSymphonyTv: wFlag);
                    Assert(probeState.IsQsymphonyOutput == AudioOutputState.IsQsymphonyRouting(testSpk, sFlag, wFlag),
                        $"IsQsymphonyRouting mismatch for spk={testSpk} symph={sFlag} wifiSymph={wFlag}: summary={probeState.Summary()}");
                }
            }
        }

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

        // Row 4: Night — SM=1 + AI=0 + AV=1 (deep) / AV=0 (gentle) + Soft Night EQ (0..9 dB un-clamped) vs Soft Night Bass-Cut (SW MCH, 5 kHz = 0)
        var nightBaseCfg = new DspConfig { Enabled = true, SoundMode = "night", NightStyle = "deep", NightMode = true, TvParityGainDb = 6.0, DialogBoostDb = 3.0, ExtraDialog = false };
        var eqNightBase = TvDspGuard.ComputeTargetEqDeltasDb(nightBaseCfg, allow7BandEq: true);
        Assert(eqNightBase != null && eqNightBase.SequenceEqual(new[] { -10, -8, 0, 7, 7, 2, -7 }), "Night HW/2.0/4.0 Soft Night deltas @ 3 dB [-10,-8,0,+7,+7,+2,-7]");
        Assert(TvDspGuard.ComputeTargetEqValues(eqNightBase!, TvDspGuardMode.Full).SequenceEqual(new[] { 0, 10, 50, 85, 85, 60, 15 }), "Night HW/2.0/4.0 Soft Night EQ @ 3 dB [0,10,50,85,85,60,15]");
        var night5Cfg = new DspConfig { Enabled = true, SoundMode = "night", NightStyle = "deep", NightMode = true, TvParityGainDb = 6.0, DialogBoostDb = 5.0, ExtraDialog = false };
        var eqNight5 = TvDspGuard.ComputeTargetEqDeltasDb(night5Cfg, allow7BandEq: true);
        Assert(eqNight5 != null && eqNight5.SequenceEqual(new[] { -10, -8, -1, 8, 8, 3, -6 }), "Night HW/2.0/4.0 un-clamped Dialog Boost @ 5 dB [-10,-8,-1,+8,+8,+3,-6]");
        var night9Cfg = new DspConfig { Enabled = true, SoundMode = "night", NightStyle = "deep", NightMode = true, TvParityGainDb = 6.0, DialogBoostDb = 9.0, ExtraDialog = false };
        var eqNight9 = TvDspGuard.ComputeTargetEqDeltasDb(night9Cfg, allow7BandEq: true);
        Assert(eqNight9 != null && eqNight9.SequenceEqual(new[] { -10, -9, -2, 10, 10, 6, -5 }), "Night HW/2.0/4.0 un-clamped Dialog Boost @ 9 dB [-10,-9,-2,+10,+10,+6,-5]");
        var eqNightSw = TvDspGuard.ComputeTargetEqDeltasDb(night5Cfg, allow7BandEq: false);
        Assert(eqNightSw != null && eqNightSw.SequenceEqual(new[] { -10, -8, 0, 0, 0, 0, -7 }), "Night SW MCH Soft Night Bass-Cut deltas [-10,-8,0,0,0,0,-7]");
        Assert(TvDspGuard.ComputeTargetEqValues(eqNightSw!, TvDspGuardMode.Full).SequenceEqual(new[] { 0, 10, 50, 50, 50, 50, 15 }), "Night SW MCH Soft Night Bass-Cut EQ [0,10,50,50,50,50,15]");
        Assert(TvDspGuard.ComputeTargetSoundMode(night5Cfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Night HW uses SM=1");
        Assert(TvDspGuard.ComputeTargetSoundMode(night5Cfg, TvDspGuardMode.Full, allow7BandEq: false) == 1, "Night SW MCH uses SM=1");
        Assert(TvDspGuard.ComputeTargetAutoVolume(night5Cfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Night Deep HW uses AV=1");
        Assert(TvDspGuard.ComputeTargetAutoVolume(night5Cfg, TvDspGuardMode.Full, allow7BandEq: false) == 1, "Night Deep SW MCH uses AV=1");
        Assert(TvDspGuard.ComputeTargetAiScene(night5Cfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Night forces AI=0");
        var nightSpatialCfg = new DspConfig { Enabled = true, SoundMode = "night", NightStyle = "spatial", NightMode = true, TvParityGainDb = 6.0, DialogBoostDb = 5.0, ExtraDialog = false };
        Assert(TvDspGuard.ComputeTargetSoundMode(nightSpatialCfg, TvDspGuardMode.Full, allow7BandEq: true) == 5, "Night Spatial HW uses SM=5 Amplify");
        Assert(TvDspGuard.ComputeTargetSoundMode(nightSpatialCfg, TvDspGuardMode.Full, allow7BandEq: false) == 5, "Night Spatial SW MCH uses SM=5 Amplify");
        Assert(TvDspGuard.ComputeTargetAiScene(nightSpatialCfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Night Spatial HW keeps AI=1");
        Assert(TvDspGuard.ComputeTargetAiScene(nightSpatialCfg, TvDspGuardMode.Full, allow7BandEq: false) == 1, "Night Spatial SW MCH keeps AI=1");
        Assert(TvDspGuard.ComputeTargetAutoVolume(nightSpatialCfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Night Spatial HW uses AV=1 AGC");
        Assert(TvDspGuard.ComputeTargetAutoVolume(nightSpatialCfg, TvDspGuardMode.Full, allow7BandEq: false) == 1, "Night Spatial SW MCH uses AV=1 AGC");
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(nightSpatialCfg, TvDspGuardMode.Full, allow7BandEq: true, targetAi: 1) == TvDspGuard.VocalAiSoundValue, "Night Spatial HW uses numid=172 VocalAiSoundValue");
        Assert(TvDspGuard.ComputeTargetAiSoundFilter(nightSpatialCfg, TvDspGuardMode.Full, allow7BandEq: false, targetAi: 1) == null, "Night Spatial SW MCH skips numid=172 (uses discrete FC)");
        Assert(TvDspGuard.ComputeTargetEqDeltasDb(nightSpatialCfg, allow7BandEq: true) == null, "Night Spatial HW skips 7-band EQ (SM=5 ignores it)");
        Assert(TvDspGuard.ComputeTargetEqDeltasDb(nightSpatialCfg, allow7BandEq: false) == null, "Night Spatial SW MCH skips 7-band EQ");
        Assert(!TvDspGuard.ComputeTarget3dSound(nightSpatialCfg, TvDspGuardMode.Full, 1), "Hard Interlock: Night Spatial AI=1 keeps 3D=off");
        var pNightSpatial = Trampoline.ComputeEffectiveDsp(nightSpatialCfg, tvSpk);
        Assert(pNightSpatial.EnableDsp && Math.Abs(pNightSpatial.BaseGainDb - 6.0) < 1e-6 && Math.Abs(pNightSpatial.DialogBoostDb - 5.0) < 1e-6 && pNightSpatial.Reason == "tv-speakers-night-spatial-dsp", "Night Spatial SW gets +6 dB parity + 5 dB FC + limiter");
        var nightGentleCfg = new DspConfig { Enabled = true, SoundMode = "night", NightStyle = "gentle", NightMode = true, TvParityGainDb = 6.0, DialogBoostDb = 5.0, ExtraDialog = false };
        Assert(TvDspGuard.ComputeTargetSoundMode(nightGentleCfg, TvDspGuardMode.Full, allow7BandEq: true) == 1, "Night Gentle HW uses SM=1");
        Assert(TvDspGuard.ComputeTargetAutoVolume(nightGentleCfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Night Gentle HW uses AV=0 (no AGC collapse)");
        Assert(TvDspGuard.ComputeTargetAutoVolume(nightGentleCfg, TvDspGuardMode.Full, allow7BandEq: false) == 0, "Night Gentle SW MCH uses AV=0");
        Assert(TvDspGuard.ComputeTargetAiScene(nightGentleCfg, TvDspGuardMode.Full, allow7BandEq: true) == 0, "Night Gentle forces AI=0");
        var pNightGentle = Trampoline.ComputeEffectiveDsp(nightGentleCfg, tvSpk);
        Assert(pNightGentle.EnableDsp && Math.Abs(pNightGentle.BaseGainDb - 6.0) < 1e-6 && Math.Abs(pNightGentle.DialogBoostDb - 5.0) < 1e-6 && pNightGentle.Reason == "tv-speakers-night-gentle-dsp", "Night Gentle SW gets +6 dB parity + 5 dB FC + limiter");
        var nightZeroCfg = new DspConfig { Enabled = true, SoundMode = "night", NightMode = true, DialogBoostDb = 0.0, ExtraDialog = false };
        var eqNightZero = TvDspGuard.ComputeTargetEqDeltasDb(nightZeroCfg, allow7BandEq: true);
        Assert(eqNightZero != null && TvDspGuard.ComputeTargetEqValues(eqNightZero, TvDspGuardMode.Full).SequenceEqual(new[] { 0, 10, 50, 50, 50, 50, 15 }), "Night 0 dB EQ [0,10,50,50,50,50,15]");
        var badNightStyleCfg = new DspConfig { NightStyle = "bogus" };
        badNightStyleCfg.Clamp();
        Assert(badNightStyleCfg.NightStyle == "deep", "Invalid NightStyle clamps to deep");

        // Verify NightVolumeGuard.ComputeExitVolume calibrated against Samsung 100-step dB LUT
        Assert(NightVolumeGuard.VolumeToRelativeQuarterDb(1) == -264, "Samsung LUT vol=1 is -66.00 dB");
        Assert(NightVolumeGuard.VolumeToRelativeQuarterDb(11) == -124, "Samsung LUT vol=11 is -31.00 dB");
        Assert(NightVolumeGuard.VolumeToRelativeQuarterDb(22) == -86, "Samsung LUT vol=22 is -21.50 dB");
        Assert(NightVolumeGuard.VolumeToRelativeQuarterDb(30) == -70, "Samsung LUT vol=30 is -17.50 dB");
        Assert(NightVolumeGuard.VolumeToRelativeQuarterDb(100) == 0, "Samsung LUT vol=100 is 0.00 dB");
        Assert(NightVolumeGuard.ComputeExitVolume(-5, "full") == 0, "Negative volume clamps to 0");
        Assert(NightVolumeGuard.ComputeExitVolume(0, "full") == 0, "Soft-mute 0 must NEVER raise 0 -> 1 (full)");
        Assert(NightVolumeGuard.ComputeExitVolume(0, "gentle") == 0, "Soft-mute 0 must NEVER raise 0 -> 1 (gentle)");
        Assert(NightVolumeGuard.ComputeExitVolume(1, "full") == 1, "Volume 1 stays 1 (never mutes 1 -> 0)");
        Assert(NightVolumeGuard.ComputeExitVolume(1, "gentle") == 1, "Volume 1 stays 1 (gentle)");
        Assert(NightVolumeGuard.ComputeExitVolume(2, "full") == 1, "Volume 2 steps down to 1");
        Assert(NightVolumeGuard.ComputeExitVolume(5, "full") == 3, "Volume 5 steps down to 3 (-8.0 dB full)");
        Assert(NightVolumeGuard.ComputeExitVolume(5, "gentle") == 3, "Volume 5 steps down to 3 (-8.0 dB gentle)");
        Assert(NightVolumeGuard.ComputeExitVolume(10, "full") == 6, "Volume 10 steps down to 6 (-10.0 dB full)");
        Assert(NightVolumeGuard.ComputeExitVolume(10, "gentle") == 7, "Volume 10 steps down to 7 (-7.0 dB gentle)");
        Assert(NightVolumeGuard.ComputeExitVolume(15, "full") == 8, "Volume 15 steps down to 8 (-10.0 dB full)");
        Assert(NightVolumeGuard.ComputeExitVolume(15, "gentle") == 9, "Volume 15 steps down to 9 (-8.0 dB gentle)");
        Assert(NightVolumeGuard.ComputeExitVolume(20, "full") == 10, "Volume 20 steps down to 10 (-10.5 dB full)");
        Assert(NightVolumeGuard.ComputeExitVolume(20, "gentle") == 12, "Volume 20 steps down to 12 (-7.5 dB gentle)");
        Assert(NightVolumeGuard.ComputeExitVolume(22, "full") == 11, "Volume 22 steps down to 11 (-9.5 dB exact full)");
        Assert(NightVolumeGuard.ComputeExitVolume(22, "gentle") == 13, "Volume 22 steps down to 13 (-7.5 dB exact gentle)");
        Assert(NightVolumeGuard.ComputeExitVolume(30, "full") == 15, "Volume 30 steps down to 15 (-9.5 dB exact full)");
        Assert(NightVolumeGuard.ComputeExitVolume(30, "gentle") == 17, "Volume 30 steps down to 17 (-7.5 dB exact gentle)");
        Assert(NightVolumeGuard.ComputeExitVolume(40, "full") == 17, "Volume 40 steps down to 17 (-10.0 dB full)");
        Assert(NightVolumeGuard.ComputeExitVolume(40, "gentle") == 20, "Volume 40 steps down to 20 (-7.5 dB exact gentle)");
        int prevFull = 0, prevGentle = 0;
        for (int v = 0; v <= 100; v++)
        {
            int vf = NightVolumeGuard.ComputeExitVolume(v, "full");
            int vg = NightVolumeGuard.ComputeExitVolume(v, "gentle");
            Assert(vf <= v && vg <= v, $"Downward-only violated at vol={v}: full={vf}, gentle={vg}");
            if (v == 0) Assert(vf == 0 && vg == 0, "vol=0 invariant");
            if (v >= 1) Assert(vf >= 1 && vg >= 1, $"vol={v} floor >= 1 violated");
            if (v >= 2) Assert(vf < v && vg < v, $"vol={v} must step strictly downward");
            Assert(vf <= vg, $"full exit ({vf}) must drop at least as much as gentle ({vg}) at vol={v}");
            Assert(vf >= prevFull && vg >= prevGentle, $"monotonicity violated at vol={v}: full {prevFull}->{vf}, gentle {prevGentle}->{vg}");
            prevFull = vf;
            prevGentle = vg;
        }
        // Verify minVolume (pre-Night entry volume baseline) prevents one-way ratchet on rapid Cinema <-> Night toggles
        Assert(NightVolumeGuard.ComputeExitVolume(20, "full", minVolume: 20) == 20, "Unraised volume (20 <= 20) must NOT step down");
        Assert(NightVolumeGuard.ComputeExitVolume(15, "full", minVolume: 20) == 15, "Lowered volume (15 <= 20) must NOT step down");
        Assert(NightVolumeGuard.ComputeExitVolume(13, "full", minVolume: 10) == 10, "Slightly raised volume (13, floor 10) must clamp to floor 10 instead of dropping to 5");
        Assert(NightVolumeGuard.ComputeExitVolume(20, "full", minVolume: 10) == 10, "Raised volume (20, floor 10) steps down to 10");
        Assert(NightVolumeGuard.ComputeExitVolume(40, "full", minVolume: 10) == 17, "High raised volume (40, floor 10) steps down -9.5 dB to 17");
        Assert(NightVolumeGuard.ComputeExitVolume(18, "gentle", minVolume: 10) == 11, "Gentle raised volume (18, floor 10) steps down -7.5 dB to 11");
        Assert(NightVolumeGuard.ComputeExitVolume(0, "full", minVolume: 10) == 0, "Soft-mute 0 stays 0 even with minVolume");
        Assert(NightVolumeGuard.ComputeExitVolume(1, "full", minVolume: 10) == 1, "Vol 1 stays 1 even with minVolume");
        // Verify native BuildApplyPlan (buildScript: false) marks HasWork=true when SM/AV changes (fixes false 'noop' event log)
        {
            var batchCin = TvDspGuard.ParseAvocBatch("SM0=ui 5 0\nSM1=ui 5 0\nAV0=ui 0 0\nAV1=ui 0 0\nAI=ui 1 0\nSCN=values=1\nD3D=values=off\nAISOUND=values=0,0,0,0,0,0,0,0\nAVALSA=values=0\nSMALSA=values=5");
            var nativePlan = TvDspGuard.BuildApplyPlan(
                TvDspGuardMode.Full, targetSm: 1, targetAv: 1, target3d: false,
                targetEqDeltas: new[] { -10, -8, 0, 0, 0, 0, -7 }, targetAi: 0, targetAiSound: null,
                batchCin, soundModeForced: true, autoVolModified: true, aiSceneForced: true, aiSoundForced: false, threeDForced: false,
                needLiveEq: true, eqPreviouslyActive: false, buildScript: false);
            Assert(nativePlan.HasWork && nativePlan.Script.Length == 0, "Native ApplyCommandPlan must have HasWork=true with empty Script");
        }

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
            var snapNightDeep = TvDspGuard.Update(night5Cfg, hwDdOut, Trampoline.ComputeEffectiveDsp(night5Cfg, hwDdOut), new MuseSinkSnapshot(false, true));
            Assert(snapNightDeep.Engaged && snapNightDeep.NightActive && snapNightDeep.AutoVolActive && snapNightDeep.EqActive && !snapNightDeep.AiBoostActive, "Night Deep HW sets NightActive=true, AutoVolActive=true, EqActive=true");
            var snapNightSpatialHw = TvDspGuard.Update(nightSpatialCfg, hwDdOut, Trampoline.ComputeEffectiveDsp(nightSpatialCfg, hwDdOut), new MuseSinkSnapshot(false, true));
            Assert(snapNightSpatialHw.Engaged && snapNightSpatialHw.NightActive && snapNightSpatialHw.AutoVolActive && snapNightSpatialHw.AiBoostActive && !snapNightSpatialHw.EqActive && !snapNightSpatialHw.ThreeDActive, "Night Spatial HW sets NightActive=true, AutoVolActive=true, AiBoostActive=true, EqActive=false, ThreeDActive=false");
            var snapNightSpatialSw = TvDspGuard.Update(nightSpatialCfg, tvSw6ch, Trampoline.ComputeEffectiveDsp(nightSpatialCfg, tvSw6ch), new MuseSinkSnapshot(true, false), swChannels: 6);
            Assert(snapNightSpatialSw.Engaged && snapNightSpatialSw.NightActive && snapNightSpatialSw.AutoVolActive && !snapNightSpatialSw.AiBoostActive && !snapNightSpatialSw.EqActive && !snapNightSpatialSw.ThreeDActive, "Night Spatial SW 5.1 sets NightActive=true, AutoVolActive=true, AiBoostActive=false (discrete FC), EqActive=false");
            var snapNightGentle = TvDspGuard.Update(nightGentleCfg, hwDdOut, Trampoline.ComputeEffectiveDsp(nightGentleCfg, hwDdOut), new MuseSinkSnapshot(false, true));
            Assert(snapNightGentle.Engaged && !snapNightGentle.NightActive && !snapNightGentle.AutoVolActive && snapNightGentle.EqActive, "Night Gentle HW sets NightActive=false, AutoVolActive=false, EqActive=true");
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
        var trNightHold1 = TvDspGuard.EvaluateTransition(true, "night", TvDspGuardMode.Full, true, true, 12, false, new MuseSinkSnapshot(false, false), true, t0, t0.AddMilliseconds(1850));
        Assert(trNightHold1 == ("hold", "active", "hysteresis-hold"), "Night mode holds past 1.8s pause/menu window");
        var trNightHold2 = TvDspGuard.EvaluateTransition(true, "night", TvDspGuardMode.Full, true, true, 12, false, new MuseSinkSnapshot(false, false), true, t0, t0.AddMilliseconds(14000));
        Assert(trNightHold2 == ("hold", "active", "hysteresis-hold"), "Night mode holds up to NightHysteresisMs (15s)");
        var trNightExpire = TvDspGuard.EvaluateTransition(true, "night", TvDspGuardMode.Full, true, true, 12, false, new MuseSinkSnapshot(false, false), true, t0, t0.AddMilliseconds(TvDspGuard.NightHysteresisMs + 50));
        Assert(trNightExpire == ("restore-now", "standby", "standby-idle"), "Night mode restores cleanly after 15s hysteresis expires");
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

        // KeepTone mode skips unused 7-band EQ writes when live/DB SoundMode != 1 (e.g. SM=5 Amplify ignores 7-band EQ),
        // while still applying 7-band EQ when user is in Standard (SM=1)
        var planKeepToneAmp = TvDspGuard.BuildApplyPlan(
            TvDspGuardMode.KeepTone, targetSm: -1, targetAv: 1, target3d: false, targetEqDeltas: eqNight5, targetAi: 0, targetAiSound: null,
            batchNormal with { LiveSm = 5, DbSm = 5, AlsaSm = 5 }, soundModeForced: false, autoVolModified: false, aiSceneForced: false, aiSoundForced: false, threeDForced: false, needLiveEq: true, eqPreviouslyActive: false);
        Assert(planKeepToneAmp.AppliedBands == null && !planKeepToneAmp.Script.Contains("Set7bandEqualizer"),
            $"KeepTone on SM=5 Amplify must skip unused 7-band EQ writes: {planKeepToneAmp.Script}");
        var planKeepToneStd = TvDspGuard.BuildApplyPlan(
            TvDspGuardMode.KeepTone, targetSm: -1, targetAv: 1, target3d: false, targetEqDeltas: eqNight5, targetAi: 0, targetAiSound: null,
            batchNormal with { LiveSm = 1, DbSm = 1, AlsaSm = 1 }, soundModeForced: false, autoVolModified: false, aiSceneForced: false, aiSoundForced: false, threeDForced: false, needLiveEq: true, eqPreviouslyActive: false);
        Assert(planKeepToneStd.AppliedBands != null && planKeepToneStd.Script.Contains("Set7bandEqualizer"),
            "KeepTone on SM=1 Standard must still apply 7-band EQ relative to DB");
        var batchFullToKeepTone = batchNormal with
        {
            LiveSm = 1,
            DbSm = 5,
            AlsaSm = 1,
            LiveEq = new[] { 0, 10, 50, 85, 85, 60, 15 },
            EqLiveOk = new[] { true, true, true, true, true, true, true },
            DbEq = new[] { 50, 50, 50, 50, 50, 50, 50 },
            EqDbOk = new[] { true, true, true, true, true, true, true }
        };
        var planFullToKeepToneAmp = TvDspGuard.BuildApplyPlan(
            TvDspGuardMode.KeepTone, targetSm: -1, targetAv: 1, target3d: false, targetEqDeltas: eqNight5, targetAi: 0, targetAiSound: null,
            batchFullToKeepTone, soundModeForced: true, autoVolModified: true, aiSceneForced: true, aiSoundForced: false, threeDForced: false, needLiveEq: true, eqPreviouslyActive: true);
        Assert(planFullToKeepToneAmp.AppliedBands == null &&
               planFullToKeepToneAmp.Script.Contains("SetSoundMode uu 5 0") &&
               planFullToKeepToneAmp.Script.Contains("Set7bandEqualizer iii 0 50 0") &&
               !planFullToKeepToneAmp.Script.Contains("Set7bandEqualizer iii 0 0 0"),
            $"Full(SM=1)->KeepTone(DB SM=5) must restore SM=5, restore modified EQ to DB, and skip unused Night EQ writes: {planFullToKeepToneAmp.Script}");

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
            Assert(snapHKeep.Engaged && mockSm0 == 5 && mockAlsaSm == 5 && !snapHKeep.EqActive && !snapHKeep.Detail.Contains("-eq"),
                $"Switching to KeepTone after partial write failure must restore SM back to DB=5 and skip unused EQ (got sm0={mockSm0}, alsaSm={mockAlsaSm}, eq={snapHKeep.EqActive}, detail={snapHKeep.Detail})");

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

            // 4) Restore to standby via SRC=12 + Night hysteresis expiry
            TvDspGuard.Update(nightBaseCfg, outIdle12 with { ProbedAtUtc = tPre.AddSeconds(1) }, nightPlan, noSinks, tPre.AddSeconds(1));
            var tAfterFirstRestore = tPre.AddSeconds(1).AddMilliseconds(TvDspGuard.NightHysteresisMs + 100);
            var snapAfterFirstRestore = TvDspGuard.Update(nightBaseCfg, outIdle12 with { ProbedAtUtc = tAfterFirstRestore }, nightPlan, noSinks, tAfterFirstRestore);
            Assert(!snapAfterFirstRestore.Engaged && snapAfterFirstRestore.State == "standby",
                $"Must restore to standby after SRC=12 hysteresis: state={snapAfterFirstRestore.State}");

            // 5) Second trailer after restore (SRC=12 -> 10 muted) MUST STILL trigger stream-preroll (_prevMainOutSource survived ClearEngagedStateLocked)
            var tPre2 = tAfterFirstRestore.AddSeconds(1);
            var snapPre2 = TvDspGuard.Update(nightBaseCfg, outPre10Muted with { ProbedAtUtc = tPre2 }, nightPlan, noSinks, tPre2);
            Assert(snapPre2.Engaged && snapPre2.State == "active",
                $"Second trailer 12->10 after restore must still engage immediately: state={snapPre2.State} detail={snapPre2.Detail}");

            // 6) Abort-while-muted expiry (> PreRollWindowMs + NightHysteresisMs) restores stock
            var tPre2ExpireStart = tPre2.AddMilliseconds(TvDspGuard.PreRollWindowMs + 100);
            var snapPre2Hold = TvDspGuard.Update(nightBaseCfg, outPre10Muted with { ProbedAtUtc = tPre2ExpireStart }, nightPlan, noSinks, tPre2ExpireStart);
            Assert(snapPre2Hold.Engaged && snapPre2Hold.Detail == "hysteresis-hold",
                $"Expired pre-roll while still muted should enter hysteresis-hold: state={snapPre2Hold.State} detail={snapPre2Hold.Detail}");
            var tPre2Restore = tPre2ExpireStart.AddMilliseconds(TvDspGuard.NightHysteresisMs + 100);
            var snapPre2Restored = TvDspGuard.Update(nightBaseCfg, outPre10Muted with { ProbedAtUtc = tPre2Restore }, nightPlan, noSinks, tPre2Restore);
            Assert(!snapPre2Restored.Engaged && snapPre2Restored.State == "standby",
                $"Aborted muted pre-roll must restore stock after PreRollWindowMs + NightHysteresisMs: state={snapPre2Restored.State}");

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

            // 4) Q-Symphony DNSE gating (v1.5.0-beta.1 + Phase 1): across ALL Q-Symphony SpeakerSelection values
            //    (8, 9, 10, 12, 16, 17, 18) and WifiSymphonyTv=true (SpeakerSelection=null), neither TvDspGuard.Update()
            //    nor unengaged RestoreUnconditional() may engage or touch DNSE 3D / AI sound!
            int scriptsBeforeQsymph = executedScripts.Count;
            var tQsymph = tExt3.AddSeconds(2);
            foreach (int? qSpkVal in new int?[] { 8, 9, 10, 12, 16, 17, 18, null })
            {
                bool isWifiFlag = qSpkVal == null;
                var outQsymph = new AudioOutputState(
                    true, qSpkVal, qSpkVal is 8 or 12 or 17, false, !isWifiFlag, isWifiFlag, false, true,
                    "PCM", "off", 10, true, "EAC3", false, 6, false, 1, true, tQsymph, TvDspGuard.StockAiSoundValue, 0, 5,
                    WifiSymphonyTv: isWifiFlag);
                OutputDetector.FastSpeakerSelectionOverride = _ => qSpkVal;
                var snapQsymph = TvDspGuard.Update(nightBaseCfg, outQsymph, Trampoline.ComputeEffectiveDsp(nightBaseCfg, outQsymph), new MuseSinkSnapshot(false, true), tQsymph);
                bool qsymphRestoreOk = qSpkVal.HasValue ? TvDspGuard.RestoreUnconditional(tQsymph.AddMilliseconds(100)) : true;
                OutputDetector.FastSpeakerSelectionOverride = null;
                Assert(!snapQsymph.Engaged && snapQsymph.State == "standby" && snapQsymph.Detail == "standby-external" &&
                    qsymphRestoreOk && executedScripts.Count == scriptsBeforeQsymph,
                    $"Q-Symphony DNSE gating failed (spk={qSpkVal?.ToString() ?? "null/wifi"}): engaged={snapQsymph.Engaged} state={snapQsymph.State} detail={snapQsymph.Detail} restoreOk={qsymphRestoreOk} scriptsDelta={executedScripts.Count - scriptsBeforeQsymph}");
                tQsymph = tQsymph.AddMilliseconds(250);
            }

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
            var tJExpire = tJ.AddMilliseconds(500 + TvDspGuard.NightHysteresisMs + 100);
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
            var tJ2Fail = tJ2.AddMilliseconds(100 + TvDspGuard.NightHysteresisMs + 100);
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

            // Scenario K: Stale mainOutMuted=true (YouTube OPUS pre-roll where sdp_alsa.ko omits mute=0 notify)
            // must NOT trigger false standby-idle restore when live ALSA recheck reports SRC=10 && mute=0;
            // genuine mute=1 or non-DEC0 SRC=12 must still restore cleanly.
            try
            {
                var tK = tJ2Fail.AddSeconds(10);
                var outKPlaying = outExtTv with { ProbedAtUtc = tK, MainOutSource = 10, Dec0Locked = false, MainOutMuted = false, Dec0Codec = "OPUS" };
                var outKMutedStale = outKPlaying with { MainOutMuted = true };
                TvDspGuard.LivePlaybackRecheckOverride = () => (true, 10, false, false);
                var snapKEng = TvDspGuard.Update(nightBaseCfg, outKPlaying, nightPlan, noSinks, tK);
                Assert(snapKEng.Engaged && mockSm0 == 1 && mockAv0 == 1, "Scenario K Night engage failed");
                var snapKHold = TvDspGuard.Update(nightBaseCfg, outKMutedStale, nightPlan, noSinks, tK.AddMilliseconds(200));
                Assert(snapKHold.Engaged && TvDspGuard.IsInHysteresisHold && snapKHold.Detail == "hysteresis-hold",
                    $"Scenario K expected hysteresis-hold, got {snapKHold.Detail}");
                int scriptsBeforeKCancel = executedScripts.Count;
                var tKExpire = tK.AddMilliseconds(200 + TvDspGuard.NightHysteresisMs + 100);
                var snapKCancel = TvDspGuard.Update(nightBaseCfg, outKMutedStale, nightPlan, noSinks, tKExpire);
                Assert(snapKCancel.Engaged && snapKCancel.State == "active" && !TvDspGuard.IsInHysteresisHold &&
                       mockSm0 == 1 && mockAv0 == 1 && executedScripts.Count == scriptsBeforeKCancel,
                    $"Scenario K stale mute=1 with live mute=0 must cancel restore: engaged={snapKCancel.Engaged} state={snapKCancel.State} hold={TvDspGuard.IsInHysteresisHold} sm0={mockSm0} av0={mockAv0} delta={executedScripts.Count - scriptsBeforeKCancel}");
                Assert(TvDspGuard.GetRecentEvents().Any(e => e.Kind == "restore-cancelled" && e.Detail.Contains("src=10 mute=0 lock=0")),
                    "Scenario K must record restore-cancelled event");

                // Genuine pause (live mute=1, lock=0) must restore normally after hysteresis expires
                TvDspGuard.LivePlaybackRecheckOverride = () => (true, 10, true, false);
                var tK2 = tKExpire.AddSeconds(2);
                TvDspGuard.Update(nightBaseCfg, outKMutedStale, nightPlan, noSinks, tK2);
                var tK2Expire = tK2.AddMilliseconds(TvDspGuard.NightHysteresisMs + 100);
                var snapKRestore = TvDspGuard.Update(nightBaseCfg, outKMutedStale, nightPlan, noSinks, tK2Expire);
                Assert(!snapKRestore.Engaged && snapKRestore.State == "standby" && snapKRestore.Detail == "standby-idle" && mockSm0 == 5 && mockAv0 == 0,
                    $"Scenario K genuine mute=1 must restore stock: engaged={snapKRestore.Engaged} state={snapKRestore.State} sm0={mockSm0} av0={mockAv0}");

                // Non-DEC0 source (SRC=12) must restore normally even if unmuted
                TvDspGuard.LivePlaybackRecheckOverride = () => (true, 12, false, false);
                var tK3 = tK2Expire.AddSeconds(2);
                TvDspGuard.Update(nightBaseCfg, outKPlaying with { ProbedAtUtc = tK3 }, nightPlan, noSinks, tK3);
                TvDspGuard.Update(nightBaseCfg, outKMutedStale with { ProbedAtUtc = tK3.AddMilliseconds(100) }, nightPlan, noSinks, tK3.AddMilliseconds(100));
                var tK3Expire = tK3.AddMilliseconds(100 + TvDspGuard.NightHysteresisMs + 100);
                var snapKSrc12 = TvDspGuard.Update(nightBaseCfg, outKMutedStale with { ProbedAtUtc = tK3Expire }, nightPlan, noSinks, tK3Expire);
                Assert(!snapKSrc12.Engaged && snapKSrc12.State == "standby" && mockSm0 == 5 && mockAv0 == 0,
                    $"Scenario K non-DEC0 SRC=12 must restore stock: engaged={snapKSrc12.Engaged} sm0={mockSm0} av0={mockAv0}");
                // Verify Cinema (1.8 s hysteresis) also cancels stale mute=1 restore
                var cinemaCfg = new DspConfig { Enabled = true, SoundMode = "cinema", CinemaStyle = "living-room", TvDspGuardMode = "full" };
                var cinemaPlan = Trampoline.ComputeEffectiveDsp(cinemaCfg, outKPlaying);
                TvDspGuard.LivePlaybackRecheckOverride = () => (true, 10, false, false);
                var tK4 = tK3Expire.AddSeconds(2);
                TvDspGuard.Update(cinemaCfg, outKPlaying with { ProbedAtUtc = tK4 }, cinemaPlan, noSinks, tK4);
                TvDspGuard.Update(cinemaCfg, outKMutedStale with { ProbedAtUtc = tK4.AddMilliseconds(100) }, cinemaPlan, noSinks, tK4.AddMilliseconds(100));
                var tK4Expire = tK4.AddMilliseconds(100 + TvDspGuard.HysteresisMs + 100);
                var snapKCinema = TvDspGuard.Update(cinemaCfg, outKMutedStale with { ProbedAtUtc = tK4Expire }, cinemaPlan, noSinks, tK4Expire);
                Assert(snapKCinema.Engaged && snapKCinema.State == "active" && !TvDspGuard.IsInHysteresisHold && mockSm0 == 1,
                    $"Scenario K cinema stale mute=1 must cancel restore: engaged={snapKCinema.Engaged} state={snapKCinema.State} sm0={mockSm0}");
            }
            finally
            {
                TvDspGuard.LivePlaybackRecheckOverride = null;
            }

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
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("wifi symphony tv enable") == AlsaWakeKind.Routing, "Classify wifi symphony tv enable as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("wifi speaker connected") == AlsaWakeKind.Routing, "Classify wifi speaker connected as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("bt kernel out buffer enable") == AlsaWakeKind.Routing, "Classify bt kernel out buffer enable as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("pass through out") == AlsaWakeKind.Routing, "Classify pass through out as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("spdif out format") == AlsaWakeKind.Routing, "Classify spdif out format as Routing");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("sound mode") == AlsaWakeKind.Dsp, "Classify sound mode as Dsp");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("dnse auto vol") == AlsaWakeKind.Dsp, "Classify dnse auto vol as Dsp");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("dnse 3d sound enable") == AlsaWakeKind.Dsp, "Classify dnse 3d sound enable as Dsp");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("dnse ai sound") == AlsaWakeKind.Dsp, "Classify dnse ai sound as Dsp");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("dnse scene info") == AlsaWakeKind.SceneTelemetry, "[QS1] Classify dnse scene info as SceneTelemetry");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("mch pcm output channel") == AlsaWakeKind.Telemetry, "Classify mch pcm output channel as Telemetry");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("symphony sound mode") == AlsaWakeKind.Telemetry, "Classify symphony sound mode as Telemetry");
        Assert(NativeAlsa.AlsaEventMonitor.ClassifyControl("symphony stereo mode") == AlsaWakeKind.Telemetry, "Classify symphony stereo mode as Telemetry");

        // [QS1] Verify SceneTelemetry (dnse scene info) is completely suppressed on Q-Symphony/external outputs (allowSceneTelemetryWake=false),
        // while Telemetry (symphony sound mode) coalesces with deadline-driven GetNextDeferredWaitMs (no 250ms spin)
        {
            var qsCoal = new AlsaWakeCoalescer();
            var tQs = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            qsCoal.NotifyProbeCompleted(tQs);
            var dSceneOnQs = qsCoal.Evaluate(AlsaWakeKind.SceneTelemetry, tQs.AddSeconds(10), allowTelemetryWake: true, allowSceneTelemetryWake: false);
            Assert(!dSceneOnQs.ShouldProbe && !dSceneOnQs.HasPendingDeferred,
                "[QS1] dnse scene info (SceneTelemetry) must NEVER wake Q-Symphony/external outputs");
            var dSymMode = qsCoal.Evaluate(AlsaWakeKind.Telemetry, tQs.AddMilliseconds(1000), allowTelemetryWake: true, allowSceneTelemetryWake: false);
            Assert(!dSymMode.ShouldProbe && dSymMode.HasPendingDeferred && !qsCoal.HasPendingDsp,
                "[QS1] symphony sound mode must defer within 5000 ms window without setting HasPendingDsp");
            int remMs = qsCoal.GetNextDeferredWaitMs(tQs.AddMilliseconds(1000));
            Assert(remMs >= 3900 && remMs <= 4100, $"[QS1] GetNextDeferredWaitMs should return ~4000 ms (not 250 ms), got {remMs}");
        }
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
        Assert(ElfInspector.TryParseElfHeader(elf32, out bool is64_32, out var mach32) && !is64_32 && mach32 == ElfMachine.Arm, "ELF32 EM_ARM parse failed");

        var elf64 = new byte[64];
        elf64[0] = 0x7f; elf64[1] = (byte)'E'; elf64[2] = (byte)'L'; elf64[3] = (byte)'F';
        elf64[4] = 2; elf64[5] = 1; // ELF64 LE
        elf64[18] = 183; elf64[19] = 0; // EM_AARCH64
        Assert(ElfInspector.TryParseElfHeader(elf64, out bool is64_64, out var mach64) && is64_64 && mach64 == ElfMachine.AArch64, "ELF64 EM_AARCH64 parse failed");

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
            var psr = Program.ResolvePosixSignalTypes();
            Assert(psr.RegType != null && psr.SigEnum != null && psr.CtxType != null,
                "PosixSignalRegistration reflection must resolve on .NET 6+ (System.Runtime.InteropServices / System.Private.CoreLib)");
        }
        string tmpVerifyPath = Path.Combine(Path.GetTempPath(), $"vab-verify-test-{Compat.ProcessId}-{DateTime.UtcNow.Ticks}.json");
        try
        {
            var sampleReport = new Program.VerifyStockReport(
                Ok: true,
                MusePid: 4242,
                FirmwareDiskOk: true,
                FirmwareDetail: "s95h-tizen9:verified-baseline",
                AllRxpStock: true,
                MappedCount: 1,
                Entries: new List<RxpVerifyEntry> { new RxpVerifyEntry("/usr/lib/libmmfplayer.so.0.0.0[r-xp@0x0]", 1024, "aaa", "aaa", true) },
                Source: "watcher-stop",
                Timestamp: "2026-12-15T12:00:00.0000000Z");
            Assert(Program.PersistVerifyStockReport(sampleReport, tmpVerifyPath), "PersistVerifyStockReport must succeed on explicit path");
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

        // === Wave 1 Resource Optimization Tests ([D1], [D2], [D7]) ===
        // 12. [D1] Streaming ReadProcMapsFromStream: tiny 64 B chunks (split lines), pathFilter + anonymous .bss coalescing
        {
            string multiMaps =
                "00010000-00020000 r-xp 00000000 b3:01 10 /usr/bin/muse-server\n" +
                "b6000000-b6030000 r--p 00000000 b3:01 123 /usr/lib/libmmfplayer.so.0.0.0\n" +
                "b6030000-b6160000 r-xp 00030000 b3:01 123 /usr/lib/libmmfplayer.so.0.0.0\n" +
                "b6190000-b61a0000 rw-p 00190000 b3:01 123 /usr/lib/libmmfplayer.so.0.0.0\n" +
                "b61a0000-b61a4000 rw-p 00000000 00:00 0\n" +
                "b61a4000-b61a8000 rw-p 00000000 00:00 0\n" +
                "b6200000-b620c000 r-xp 00000000 b3:01 456 /usr/lib/gstreamer-1.0/libgstmmpcmsink.so\n" +
                "b620c000-b620d000 rw-p 0000c000 b3:01 456 /usr/lib/gstreamer-1.0/libgstmmpcmsink.so"; // no trailing newline
            byte[] mapBytes = Encoding.UTF8.GetBytes(multiMaps);

            using (var msFull = new MemoryStream(mapBytes, writable: false))
            {
                var full = ElfInspector.ReadProcMapsFromStream(msFull, pathFilter: null, initialBufferSize: 64);
                Assert(full.Count == 8, $"[D1] expected 8 unfiltered VMAs with 64B chunks, got {full.Count}");
                Assert(full[3].EffectiveEnd == 0xb61a8000UL, $"[D1] chained .bss must coalesce to 0xb61a8000, got 0x{full[3].EffectiveEnd:x}");
                Assert(full[7].Path == "/usr/lib/gstreamer-1.0/libgstmmpcmsink.so" && full[7].Perms == "rw-p", "[D1] trailing line without newline must parse");
            }
            using (var msMmf = new MemoryStream(mapBytes, writable: false))
            {
                var mmfOnly = ElfInspector.ReadProcMapsFromStream(msMmf, pathFilter: "libmmfplayer.so", initialBufferSize: 64);
                Assert(mmfOnly.Count == 3, $"[D1] expected 3 libmmfplayer.so VMAs, got {mmfOnly.Count}");
                Assert(mmfOnly[2].Perms == "rw-p" && mmfOnly[2].EffectiveEnd == 0xb61a8000UL,
                    $"[D1] filtered libmmfplayer.so must preserve .bss coalescing (0x{mmfOnly[2].EffectiveEnd:x})");
            }
            using (var msMmpcm = new MemoryStream(mapBytes, writable: false))
            {
                var mmpcmOnly = ElfInspector.ReadProcMapsFromStream(msMmpcm, pathFilter: "libgstmmpcmsink.so", initialBufferSize: 64);
                Assert(mmpcmOnly.Count == 2 && mmpcmOnly[0].IsExec && mmpcmOnly[1].IsWrite, "[D1] filtered libgstmmpcmsink.so failed");
            }
            using (var msMiss = new MemoryStream(mapBytes, writable: false))
            {
                var miss = ElfInspector.ReadProcMapsFromStream(msMiss, pathFilter: "libnonexistent.so", initialBufferSize: 64);
                Assert(miss.Count == 0, "[D1] non-matching pathFilter must return 0 VMAs");
            }
        }

        // 13. [D2] Streaming VerifySegmentStreams: exact stock, retired-probe-18B (in-chunk & straddling chunk boundary), stray mutation, corrupted stub
        {
            byte[] disk = new byte[256];
            for (int i = 0; i < disk.Length; i++) disk[i] = (byte)((i * 37 + 13) & 0xff);
            string expectedDiskSha = Compat.Sha256HexLower(disk);

            // 13a. Exact stock match
            byte[] memExact = (byte[])disk.Clone();
            using (var ds = new MemoryStream(disk, writable: false))
            {
                bool ok = MusePatcher.VerifySegmentStreams(
                    ds,
                    (pos, buf, count) => { Buffer.BlockCopy(memExact, pos, buf, 0, count); return true; },
                    disk.Length, true, 58, Trampoline.CodeProbeRetiredStub,
                    out string dSha, out string mSha, out bool exact, out bool retired, chunkSize: 64);
                Assert(ok && exact && !retired && dSha == expectedDiskSha && mSha == expectedDiskSha, "[D2] exact stock match failed");
            }

            // 13b. Retired probe stub STRADDLING a 64 B chunk boundary (probeRel=58..76 crosses offset 64!)
            byte[] memStraddle = (byte[])disk.Clone();
            Buffer.BlockCopy(Trampoline.CodeProbeRetiredStub, 0, memStraddle, 58, Trampoline.CodeProbeRetiredStub.Length);
            using (var ds = new MemoryStream(disk, writable: false))
            {
                bool ok = MusePatcher.VerifySegmentStreams(
                    ds,
                    (pos, buf, count) => { Buffer.BlockCopy(memStraddle, pos, buf, 0, count); return true; },
                    disk.Length, true, 58, Trampoline.CodeProbeRetiredStub,
                    out string dSha, out string mSha, out bool exact, out bool retired, chunkSize: 64);
                Assert(ok && !exact && retired && dSha == expectedDiskSha && mSha == Compat.Sha256HexLower(memStraddle),
                    "[D2] chunk-boundary-straddling retired-probe-18B must pass");
            }

            // 13c. Retired probe stub + 1 stray byte mutated outside the 18B window -> MUST fail!
            byte[] memStray = (byte[])memStraddle.Clone();
            memStray[200] ^= 0x01;
            using (var ds = new MemoryStream(disk, writable: false))
            {
                bool ok = MusePatcher.VerifySegmentStreams(
                    ds,
                    (pos, buf, count) => { Buffer.BlockCopy(memStray, pos, buf, 0, count); return true; },
                    disk.Length, true, 58, Trampoline.CodeProbeRetiredStub,
                    out _, out _, out bool exact, out bool retired, chunkSize: 64);
                Assert(ok && !exact && !retired, "[D2] stray byte outside retired-probe-18B must FAIL verification");
            }

            // 13d. Corrupted 1 byte inside the 18B stub -> MUST fail!
            byte[] memBadStub = (byte[])memStraddle.Clone();
            memBadStub[65] ^= 0xff;
            using (var ds = new MemoryStream(disk, writable: false))
            {
                bool ok = MusePatcher.VerifySegmentStreams(
                    ds,
                    (pos, buf, count) => { Buffer.BlockCopy(memBadStub, pos, buf, 0, count); return true; },
                    disk.Length, true, 58, Trampoline.CodeProbeRetiredStub,
                    out _, out _, out bool exact, out bool retired, chunkSize: 64);
                Assert(ok && !exact && !retired, "[D2] corrupted byte inside retired-probe-18B must FAIL verification");
            }

            // 13e. allowRetiredStub == false -> stub diff MUST fail!
            using (var ds = new MemoryStream(disk, writable: false))
            {
                bool ok = MusePatcher.VerifySegmentStreams(
                    ds,
                    (pos, buf, count) => { Buffer.BlockCopy(memStraddle, pos, buf, 0, count); return true; },
                    disk.Length, false, 58, Trampoline.CodeProbeRetiredStub,
                    out _, out _, out bool exact, out bool retired, chunkSize: 64);
                Assert(ok && !exact && !retired, "[D2] retired-probe-18B must NOT match when allowRetiredStub=false");
            }
        }

        // 14. [D7] OutputDetector FastSpeakerSelectionCacheMs >= 3000 & libcapi NEVER invoked on transient vconf error or in --watch mode
        {
            Assert(OutputDetector.FastSpeakerSelectionCacheMs >= 3000,
                $"[D7] FastSpeakerSelectionCacheMs must be >= 3000 (> 2500 ms idle tick), got {OutputDetector.FastSpeakerSelectionCacheMs}");

            // 14a. Transient vconf failure (returns null, library still present) MUST NEVER invoke capi
            bool vconfUnavail = false, capiUnavail = false;
            int capiCalls = 0;
            int? r1 = OutputDetector.TryReadSpeakerSelectionCore(
                () => null,
                () => { capiCalls++; return 0; },
                ref vconfUnavail, ref capiUnavail, disableCapiFallback: false);
            Assert(!r1.HasValue && !vconfUnavail && capiCalls == 0,
                "[D7] transient vconf failure must NEVER load/call libcapi-media-sound-manager-tv.so.0");

            // 14b. --watch mode (disableCapiFallback=true) MUST NEVER invoke capi even if libvconf throws DllNotFoundException!
            bool vconfUnavail2 = false, capiUnavail2 = false;
            int capiCalls2 = 0;
            int? r2 = OutputDetector.TryReadSpeakerSelectionCore(
                () => throw new DllNotFoundException("libvconf.so.0"),
                () => { capiCalls2++; return 0; },
                ref vconfUnavail2, ref capiUnavail2, disableCapiFallback: true);
            Assert(!r2.HasValue && vconfUnavail2 && capiCalls2 == 0,
                "[D7] --watch mode must NEVER load/call libcapi even when libvconf.so.0 is missing");

            // 14c. Non-watch mode when libvconf is genuinely missing (DllNotFoundException) MAY fall back to capi
            bool vconfUnavail3 = false, capiUnavail3 = false;
            int capiCalls3 = 0;
            int? r3 = OutputDetector.TryReadSpeakerSelectionCore(
                () => throw new DllNotFoundException("libvconf.so.0"),
                () => { capiCalls3++; return 2; },
                ref vconfUnavail3, ref capiUnavail3, disableCapiFallback: false);
            Assert(r3 == 2 && vconfUnavail3 && capiCalls3 == 1,
                "[D7] non-watch fallback to capi should still work when libvconf is genuinely unavailable");
        }

        // 15. [SG3] WatchShutdownScope (SIGABRT / ALC.Default.Unloading race fix) — moved out of prod Program.cs into helper-tests
        {
            string? capturedWhy = null;
            Program.WatchShutdownScope liveScope;
            using (liveScope = new Program.WatchShutdownScope(why => capturedWhy = why, registerProcessHooks: true))
            {
                if (Environment.Version.Major >= 6)
                {
                    Assert(liveScope.PosixRegistrationCount >= 1,
                        $"Expected >= 1 PosixSignalRegistration on .NET 6+, got {liveScope.PosixRegistrationCount}");
                }
                liveScope.RequestStop("SIGTERM");
                Assert(liveScope.IsCancellationRequested && capturedWhy == "SIGTERM", "WatchShutdownScope.RequestStop must cancel token");
                liveScope.MarkTeardownComplete();
            }
            // Post-Dispose HandleProcessShutdown / RequestStop / IsCancellationRequested must NEVER throw ObjectDisposedException
            Assert(liveScope.IsCancellationRequested, "IsCancellationRequested must remain true after Dispose without throwing");
            liveScope.HandleProcessShutdown("ALCUnloading", waitTimeoutMs: 500);
            liveScope.HandleProcessShutdown("ProcessExit", waitTimeoutMs: 500);
            liveScope.RequestStop("SIGTERM-late");

            // Exercise .NET Core 3.1 fallback barrier: HandleProcessShutdown cancels token and waits until MarkTeardownComplete unblocks it
            using var barrierScope = new Program.WatchShutdownScope(registerProcessHooks: false);
            using var shutdownEntered = new ManualResetEventSlim(false);
            Exception? bgEx = null;
            var bg = new Thread(() =>
            {
                try
                {
                    shutdownEntered.Set();
                    barrierScope.HandleProcessShutdown("ALCUnloading", waitTimeoutMs: 3000);
                }
                catch (Exception ex) { bgEx = ex; }
            }) { IsBackground = true };
            bg.Start();
            Assert(shutdownEntered.Wait(2000), "shutdown barrier thread did not start");
            Assert(barrierScope.WaitHandle.WaitOne(2000), "HandleProcessShutdown must cancel WaitHandle");
            barrierScope.MarkTeardownComplete();
            Assert(bg.Join(2000), "HandleProcessShutdown must unblock promptly on MarkTeardownComplete");
            Assert(bgEx == null, $"HandleProcessShutdown threw unexpectedly: {bgEx}");

            // Stress concurrent HandleProcessShutdown vs MarkTeardownComplete + Dispose race (zero ObjectDisposedException / zero hang)
            for (int iter = 0; iter < 25; iter++)
            {
                var raceScope = new Program.WatchShutdownScope(registerProcessHooks: false);
                Exception? raceEx = null;
                var tRace = new Thread(() =>
                {
                    try { raceScope.HandleProcessShutdown("ALCUnloading", waitTimeoutMs: 1000); }
                    catch (Exception ex) { raceEx = ex; }
                }) { IsBackground = true };
                tRace.Start();
                if ((iter & 1) == 0) Thread.Yield();
                raceScope.MarkTeardownComplete();
                raceScope.Dispose();
                Assert(tRace.Join(2000), $"WatchShutdownScope race iter {iter} hung");
                Assert(raceEx == null, $"WatchShutdownScope race iter {iter} threw: {raceEx}");
            }
        }

        // 16. HdmiPassthrough foundation self-tests (KoElfParser, CtaEdidRewriter, KoHollower, HdmiPassthroughController, PontusM/RheaL/RheaM)
        RunHdmiPassthroughSelfTests(Assert);

        // === Krok 3A Host Unit Tests ([D4], [D8], [D9], [D10], [CM2]) ===
        // 17. [D4] NativeAvoc remote D-Bus error vs transport disconnect classification
        {
            Assert(!NativeAvoc.ShouldResetBusOnError(-22, "org.freedesktop.DBus.Error.UnknownMethod"),
                "[D4] UnknownMethod on healthy D-Bus socket must NOT reset/reconnect bus");
            Assert(!NativeAvoc.ShouldResetBusOnError(-1, "org.freedesktop.DBus.Error.InvalidArgs"),
                "[D4] InvalidArgs on healthy D-Bus socket must NOT reset/reconnect bus");
            Assert(NativeAvoc.ShouldResetBusOnError(-110, "org.freedesktop.DBus.Error.NoReply"),
                "[D4] NoReply must reset bus");
            Assert(NativeAvoc.ShouldResetBusOnError(-104, "org.freedesktop.DBus.Error.Disconnected"),
                "[D4] Disconnected must reset bus");
            Assert(NativeAvoc.ShouldResetBusOnError(-32, null),
                "[D4] Negative transport errno (-EPIPE) without remote error name must reset bus");
            Assert(NativeAvoc.IsUnknownMethodError("org.freedesktop.DBus.Error.UnknownMethod"),
                "[D4] IsUnknownMethodError must detect .UnknownMethod");
            Assert(!NativeAvoc.IsUnknownMethodError("org.freedesktop.DBus.Error.NoReply") && !NativeAvoc.IsUnknownMethodError(null),
                "[D4] IsUnknownMethodError must reject non-UnknownMethod errors");
        }

        // 18. [D8] MusePatcher zero-alloc /proc/<pid>/stat & /proc/<pid>/comm byte parsers
        {
            Assert(MusePatcher.ParseProcStatState(Encoding.ASCII.GetBytes("1234 (muse-server) S 1 1234")) == 'S', "[D8] normal stat S");
            Assert(MusePatcher.ParseProcStatState(Encoding.ASCII.GetBytes("1234 (muse-server) T 1 1234")) == 'T', "[D8] stopped stat T");
            Assert(MusePatcher.ParseProcStatState(Encoding.ASCII.GetBytes("1234 (weird (comm) name) t 1 2")) == 't', "[D8] nested-paren comm stat t");
            Assert(MusePatcher.ParseProcStatState(Encoding.ASCII.GetBytes("1234 (muse-server) Z 1")) == 'Z', "[D8] zombie stat Z");
            Assert(MusePatcher.ParseProcStatState(Encoding.ASCII.GetBytes("truncated")) == '\0', "[D8] malformed stat returns NUL");
            byte[] targetComm = Encoding.ASCII.GetBytes("muse-server");
            Assert(MusePatcher.MatchesCommName(Encoding.ASCII.GetBytes("muse-server\n"), targetComm), "[D8] comm LF trim match");
            Assert(MusePatcher.MatchesCommName(Encoding.ASCII.GetBytes("muse-server\r\n"), targetComm), "[D8] comm CRLF trim match");
            Assert(!MusePatcher.MatchesCommName(Encoding.ASCII.GetBytes("muse-server2\n"), targetComm), "[D8] comm rejects suffix mismatch");
            Assert(!MusePatcher.MatchesCommName(ReadOnlySpan<byte>.Empty, targetComm), "[D8] comm rejects empty");
        }

        // 19. [D9] TvDspGuard BuildApplyPlan(buildScript: false) tracks HasWork with zero StringBuilder script allocation
        {
            var stDiff = new AvocBatchState(
                Sm0Ok: true, LiveSm: 5, Sm1Ok: true, DbSm: 5,
                Av0Ok: true, LiveAv: 0, Av1Ok: true, DbAv: 0,
                AiOk: true, DbAi: 1, LiveScene: 1,
                EqLiveOk: new[] { true, true, true, true, true, true, true },
                LiveEq: new[] { 50, 50, 50, 50, 50, 50, 50 },
                EqDbOk: new[] { true, true, true, true, true, true, true },
                DbEq: new[] { 50, 50, 50, 50, 50, 50, 50 },
                D3dOk: true, Live3d: false, AiSoundOk: true, LiveAiSound: TvDspGuard.StockAiSoundValue,
                AlsaAvOk: true, AlsaAv: 0, AlsaSmOk: true, AlsaSm: 5, ShellOk: true);
            var pWithScript = TvDspGuard.BuildApplyPlan(
                TvDspGuardMode.Full, targetSm: 1, targetAv: 1, target3d: false, targetEqDeltas: null, targetAi: 0, targetAiSound: null,
                stDiff, false, false, false, false, false, false, eqPreviouslyActive: false, buildScript: true);
            var pNative = TvDspGuard.BuildApplyPlan(
                TvDspGuardMode.Full, targetSm: 1, targetAv: 1, target3d: false, targetEqDeltas: null, targetAi: 0, targetAiSound: null,
                stDiff, false, false, false, false, false, false, eqPreviouslyActive: false, buildScript: false);
            Assert(pWithScript.HasWork && pWithScript.Script.Length > 0, "[D9] buildScript=true must emit shell script");
            Assert(pNative.HasWork && pNative.Script.Length == 0 &&
                   pNative.TouchedSm == pWithScript.TouchedSm &&
                   pNative.TouchedAi == pWithScript.TouchedAi &&
                   pNative.SoundModeForced == pWithScript.SoundModeForced &&
                   pNative.AutoVolModified == pWithScript.AutoVolModified,
                "[D9] buildScript=false must report HasWork=true & identical metadata with empty Script");

            var stMatch = stDiff with { LiveSm = 1, AlsaSm = 1, LiveAv = 1, AlsaAv = 1, LiveScene = 0 };
            var pNoop = TvDspGuard.BuildApplyPlan(
                TvDspGuardMode.Full, targetSm: 1, targetAv: 1, target3d: false, targetEqDeltas: null, targetAi: 0, targetAiSound: null,
                stMatch, true, true, true, false, false, false, eqPreviouslyActive: false, buildScript: false);
            Assert(!pNoop.HasWork && pNoop.Script.Length == 0, "[D9] already-matching state must report HasWork=false");
        }

        // 20. [D10] ElfInspector.ProbeLibAvCodec skips SHF_EXECINSTR (.text), caches by (path, len, mtime), & falls back on raw non-ELF
        {
            string tmpElf = Path.Combine(Path.GetTempPath(), $"vab-d10-elf-{Compat.ProcessId}-{DateTime.UtcNow.Ticks}.so");
            string tmpRaw = Path.Combine(Path.GetTempPath(), $"vab-d10-raw-{Compat.ProcessId}-{DateTime.UtcNow.Ticks}.bin");
            try
            {
                // Build synthetic ELF32 LE with .text (SHF_EXECINSTR=0x6 containing "truehd\0") and .rodata (SHF_ALLOC=0x2 containing ac3/eac3/dca/XLL)
                byte[] textPayload = Encoding.ASCII.GetBytes("truehd\0ff_truehd_decoder\0");
                byte[] roPayload = Encoding.ASCII.GetBytes("ac3\0eac3\0dca\0XLL\0");
                const int textOff = 64;
                const int roOff = 128;
                const int shOff = 192;
                byte[] elf = new byte[shOff + 3 * 40];
                elf[0] = 0x7f; elf[1] = (byte)'E'; elf[2] = (byte)'L'; elf[3] = (byte)'F';
                elf[4] = 1; elf[5] = 1; // ELF32 LE
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(32, 4), shOff);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(46, 2), 40);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(48, 2), 3);
                Buffer.BlockCopy(textPayload, 0, elf, textOff, textPayload.Length);
                Buffer.BlockCopy(roPayload, 0, elf, roOff, roPayload.Length);
                // Section 1: .text (SHT_PROGBITS=1, SHF_ALLOC|SHF_EXECINSTR=6)
                int s1 = shOff + 40;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s1 + 4, 4), 1);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s1 + 8, 4), 6);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s1 + 16, 4), textOff);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s1 + 20, 4), (uint)textPayload.Length);
                // Section 2: .rodata (SHT_PROGBITS=1, SHF_ALLOC=2)
                int s2 = shOff + 80;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s2 + 4, 4), 1);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s2 + 8, 4), 2);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s2 + 16, 4), roOff);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(s2 + 20, 4), (uint)roPayload.Length);
                File.WriteAllBytes(tmpElf, elf);

                ElfInspector.ClearProbeLibAvCodecCacheForTest();
                var c1 = ElfInspector.ProbeLibAvCodec(Array.Empty<ProcVma>(), tmpElf);
                Assert(c1.Probed && !c1.HasTrueHd && c1.HasAc3 && c1.HasEac3 && c1.HasDca && c1.HasDcaXll,
                    $"[D10] ELF section filter must skip SHF_EXECINSTR (.text) while scanning .rodata (truehd={c1.HasTrueHd} ac3={c1.HasAc3} dcaXll={c1.HasDcaXll})");
                Assert(ElfInspector.CodecProbeDiskScanCountForTest == 1, "[D10] first probe must scan disk once");

                var c2 = ElfInspector.ProbeLibAvCodec(Array.Empty<ProcVma>(), tmpElf);
                Assert(ReferenceEquals(c1, c2) && ElfInspector.CodecProbeDiskScanCountForTest == 1,
                    "[D10] second probe on unchanged file must hit (path, len, mtime) cache with 0 disk scans");

                // Non-ELF raw fallback must scan entire file
                File.WriteAllBytes(tmpRaw, Encoding.ASCII.GetBytes("truehd\0dca\0XLL\0ac3\0eac3\0"));
                var cRaw = ElfInspector.ProbeLibAvCodec(Array.Empty<ProcVma>(), tmpRaw);
                Assert(cRaw.Probed && cRaw.HasTrueHd && cRaw.HasDcaXll && cRaw.HasAc3 && cRaw.HasEac3 && ElfInspector.CodecProbeDiskScanCountForTest == 2,
                    "[D10] non-ELF file must fall back to full scan");
            }
            finally
            {
                ElfInspector.ClearProbeLibAvCodecCacheForTest();
                try { if (File.Exists(tmpElf)) File.Delete(tmpElf); } catch { }
                try { if (File.Exists(tmpRaw)) File.Delete(tmpRaw); } catch { }
            }
        }

        // 21. [CM2] Unified deadline-driven ComputeLoopWaitMs & TvDspGuard.GetNextWaitMs (eliminates 4 Hz 250 ms spin)
        {
            var tBase = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);
            // Idle with Night 15s hysteresis -> sleeps 2500 ms (not 250 ms!)
            Assert(Program.ComputeLoopWaitMs(tBase, true, false, false, null, guardWaitMs: 15000, hdmiWaitMs: null, deferredAlsaWaitMs: null) == 2500,
                "[CM2] 15 s Night hysteresis must sleep 2500 ms idle cap (not 250 ms)");
            // Exact deadline hit when hysteresis < 2500 ms (e.g. 600 ms remaining)
            Assert(Program.ComputeLoopWaitMs(tBase, true, false, false, null, guardWaitMs: 600, hdmiWaitMs: null, deferredAlsaWaitMs: null) == 600,
                "[CM2] 600 ms guard deadline must sleep exact 600 ms");
            // 1.5 s pending HTTP boost -> sleeps 1200 ms instead of 250 ms
            Assert(Program.ComputeLoopWaitMs(tBase, true, true, false, tBase.AddMilliseconds(1200), null, null, null) == 1200,
                "[CM2] pendingHttpBoostUtc +1200 ms must sleep 1200 ms");
            // 10 s HDMI wake-settle -> sleeps 2500 ms idle cap, then exact 400 ms near end
            Assert(Program.ComputeLoopWaitMs(tBase, true, false, false, null, null, hdmiWaitMs: 9500, deferredAlsaWaitMs: null) == 2500,
                "[CM2] 9.5 s HDMI wake-settle must sleep 2500 ms idle cap");
            Assert(Program.ComputeLoopWaitMs(tBase, true, false, false, null, null, hdmiWaitMs: 400, deferredAlsaWaitMs: null) == 400,
                "[CM2] 400 ms HDMI wake-settle tail must sleep exact 400 ms");
            // Urgent fast-poll (probeTask/HasPendingDsp/starting) stays at 250 ms
            Assert(Program.ComputeLoopWaitMs(tBase, true, false, urgentFastPoll: true, null, 15000, 9500, 4000) == 250,
                "[CM2] urgentFastPoll must still use 250 ms");

            // Exercise live TvDspGuard.GetNextWaitMs during Night 15 s hysteresis hold
            TvDspGuard.ResetForTest();
            var nightHoldCfg = new DspConfig { Enabled = true, SoundMode = "night", NightMode = true, TvDspGuardMode = "full" };
            var tvPlayOut = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, Dec0Locked: true, MainOutMuted: false);
            var tvIdleOut = new AudioOutputState(true, 0, false, false, false, false, false, false, "PCM", "off", 10, Dec0Locked: false, MainOutMuted: true);
            TvDspGuard.Update(nightHoldCfg, tvPlayOut, Trampoline.ComputeEffectiveDsp(nightHoldCfg, tvPlayOut), new MuseSinkSnapshot(true, false), nowUtc: tBase);
            TvDspGuard.Update(nightHoldCfg, tvIdleOut, Trampoline.ComputeEffectiveDsp(nightHoldCfg, tvIdleOut), new MuseSinkSnapshot(false, false), nowUtc: tBase.AddSeconds(1));
            int? wHold = TvDspGuard.GetNextWaitMs(tBase.AddSeconds(1));
            Assert(wHold.HasValue && wHold.Value >= 14900 && wHold.Value <= 15000,
                $"[CM2] TvDspGuard.GetNextWaitMs during Night hold must be ~15000 ms, got {wHold}");
            TvDspGuard.ResetForTest();
        }

        // 22. Hardware 3D Spatial Audio (V2b MS12_MAT, V14 eARC HBR/PCM, V3 CA=0x2F, IEC-61937 0-alloc, AlsaKernelDiscovery & KoHollower)
        RunSpatialTests(Assert);

        // 23. Tier-2 Compact Single-Page HDR (1,184 B / 2,374 B region for 2024 S85D T-PTMDAKUC-0090) + EncodeThumb2AddWImm12 + 4-byte cave fallback
        {
            // 23a. EncodeThumb2AddWImm12 exact & boundary encodings + out-of-range guards
            Assert(Compat.ToHexString(SemanticPatcher.EncodeThumb2AddWImm12(9u, 7u, 0x4e0u)) == "07F2E049", "EncodeThumb2AddWImm12 Tier-1 +0x4e0");
            Assert(Compat.ToHexString(SemanticPatcher.EncodeThumb2AddWImm12(9u, 7u, 0x464u)) == "07F26449", "EncodeThumb2AddWImm12 Tier-2 +0x464");
            Assert(Compat.ToHexString(SemanticPatcher.EncodeThumb2AddWImm12(0u, 0u, 0x000u)) == "00F20000", "EncodeThumb2AddWImm12 min 0x000");
            Assert(Compat.ToHexString(SemanticPatcher.EncodeThumb2AddWImm12(14u, 12u, 0xFFFu)) == "0CF6FF7E", "EncodeThumb2AddWImm12 max 0xFFF");
            foreach (var (badRd, badRn, badImm) in new (uint, uint, uint)[] { (9u, 7u, 0x1000u), (13u, 7u, 0x100u), (15u, 7u, 0x100u), (9u, 16u, 0x100u) })
            {
                bool threw = false;
                try { _ = SemanticPatcher.EncodeThumb2AddWImm12(badRd, badRn, badImm); }
                catch (ArgumentOutOfRangeException) { threw = true; }
                Assert(threw, $"EncodeThumb2AddWImm12({badRd},{badRn},0x{badImm:x}) must throw ArgumentOutOfRangeException");
            }

            // 23b. Tier-2 Compact HDR geometry & full DSP matrix verification
            Assert(Trampoline.COMPACT_HDR_LEN == 1184 && Trampoline.COMPACT_HDR_CREATE_TABLE_OFF == 0x464 && Trampoline.COMPACT_REGION_LEN == 2374,
                "Compact HDR/Region constants");
            var compactPlan = new ResolvedFirmwarePlan
            {
                Ok = true,
                FirmwareId = "semantic-a9aaaf97",
                DiscoveryMode = "semantic-dynamic",
                RegionStart = 0x139440u,
                HdrOffset = 0x139600u,
                HdrLength = Trampoline.COMPACT_HDR_LEN,
                HdrCreateTableOff = Trampoline.COMPACT_HDR_CREATE_TABLE_OFF,
                ProbeOffset = 0x139c1cu,
                RegionLength = Trampoline.COMPACT_REGION_LEN,
                SwChannelsVaddr = 0x14c430u
            };
            Assert(compactPlan.Helper3BOffsetInRegion == 0x660 &&
                   compactPlan.AttachProbeOffsetInRegion == 0x76c &&
                   compactPlan.ProbeOffsetInRegion == 0x7dc &&
                   compactPlan.ProbeOffsetInRegion + Trampoline.CodeProbe.Length == Trampoline.COMPACT_REGION_LEN,
                "Compact ResolvedFirmwarePlan relative offsets");

            const uint cMmfBase = 0xae07c000u;
            uint cHdrAddr = cMmfBase + compactPlan.HdrOffset;

            string ReadCompactCString(byte[] hdrBuf, uint ptr, out int endExclusive)
            {
                int off = checked((int)(ptr - cHdrAddr));
                Assert(off >= 0 && off < hdrBuf.Length, $"Compact HDR string ptr 0x{ptr:x} outside [0x{cHdrAddr:x}, +0x{hdrBuf.Length:x})");
                int nul = Array.IndexOf(hdrBuf, (byte)0, off);
                Assert(nul >= off && nul < hdrBuf.Length, $"Compact HDR string @ +0x{off:x} missing NUL terminator");
                endExclusive = nul + 1;
                if (off >= 0x120)
                {
                    Assert(endExclusive <= Trampoline.COMPACT_HDR_CREATE_TABLE_OFF,
                        $"Compact HDR StringPool entry @ +0x{off:x}..+0x{endExclusive:x} overflowed into CreateTable @ +0x{Trampoline.COMPACT_HDR_CREATE_TABLE_OFF:x}");
                }
                return Encoding.ASCII.GetString(hdrBuf, off, nul - off);
            }

            void VerifyCompactHdrInvariants(byte[] cHdr, DspConfig testCfg, bool expectSplit)
            {
                Assert(cHdr.Length == Trampoline.COMPACT_HDR_LEN, $"Expected {Trampoline.COMPACT_HDR_LEN} B compact HDR, got {cHdr.Length}");
                Assert(ReadCompactCString(cHdr, cHdrAddr + 0x48u, out _) == "mmpcmsink", "Compact +0x48 mmpcmsink");
                Assert(ReadCompactCString(cHdr, cHdrAddr + 0x4du, out _) == "sink", "Compact +0x4d inline sink");
                Assert(ReadCompactCString(cHdr, cHdrAddr + 0x52u, out _) == "0", "Compact +0x52 inline 0");
                Assert(ReadCompactCString(cHdr, cHdrAddr + 0x58u, out _) == "output-buffer-duration", "Compact +0x58 output-buffer-duration");
                Assert(ReadCompactCString(cHdr, cHdrAddr + 0x6fu, out _) == "8/375", "Compact +0x6f 8/375");
                Assert(ReadCompactCString(cHdr, cHdrAddr + 0x75u, out _) == "<>", "Compact +0x75 inline <>");
                Assert(BitConverter.ToUInt32(cHdr, 0xfc) == ((cMmfBase + compactPlan.ProbeOffset) | 1u),
                    $"Compact HDR+0xfc probeFnAddr expected 0x{(cMmfBase + compactPlan.ProbeOffset) | 1u:x}, got 0x{BitConverter.ToUInt32(cHdr, 0xfc):x}");

                Assert(BitConverter.ToUInt32(cHdr, 0x10) == syms.FnStrdup && BitConverter.ToUInt32(cHdr, 0x14) == syms.FnFree, "Compact +0x10/+0x14 fn ptrs");
                int[] strPtrFields = { 0x18, 0x1c, 0x20, 0x24, 0x28, 0x2c, 0x30, 0x34, 0x84, 0xe0, 0xe4, 0xe8, 0xec, 0xf0, 0xf4, 0x100, 0x10c, 0x110, 0x114, 0x118, 0x11c };
                foreach (int pf in strPtrFields)
                {
                    uint p = BitConverter.ToUInt32(cHdr, pf);
                    if (pf == 0x18 && testCfg.FastRenderingMs <= 0) { Assert(p == 0u, "Compact frValPtr == 0 when FR=0"); continue; }
                    Assert(p != 0u, $"Compact HDR+0x{pf:x} unexpectedly 0");
                    _ = ReadCompactCString(cHdr, p, out _);
                }

                double volBaseVal = double.Parse(ReadCompactCString(cHdr, BitConverter.ToUInt32(cHdr, 0x2c), out _), System.Globalization.CultureInfo.InvariantCulture);
                Assert(Math.Abs(volBaseVal - 1.0) < 1e-6, $"Compact volBasePtr must parse to 1.0, got {volBaseVal}");

                uint createsCnt = BitConverter.ToUInt32(cHdr, 0x08);
                uint propsCnt = BitConverter.ToUInt32(cHdr, 0x0c);
                if (!testCfg.Enabled)
                {
                    Assert(createsCnt == 0u && BitConverter.ToUInt32(cHdr, 0x04) == 0u, "Compact disabled creates=0, runCode3B=0");
                    return;
                }
                Assert(createsCnt == (expectSplit ? 5u : 4u), $"Compact creates expected {(expectSplit ? 5 : 4)}, got {createsCnt}");
                Assert(propsCnt == (expectSplit ? 4u : 3u), $"Compact props expected {(expectSplit ? 4 : 3)}, got {propsCnt}");

                var elemNames = new HashSet<string>(StringComparer.Ordinal);
                var expectedFactories = expectSplit
                    ? new[] { "audiobuffersplit", "volume", "rglimiter", "audioconvert", "capsfilter" }
                    : new[] { "volume", "rglimiter", "audioconvert", "capsfilter" };
                for (int ci = 0; ci < (int)createsCnt; ci++)
                {
                    int cOff = Trampoline.COMPACT_HDR_CREATE_TABLE_OFF + ci * 12;
                    string fac = ReadCompactCString(cHdr, BitConverter.ToUInt32(cHdr, cOff + 4), out _);
                    string nm = ReadCompactCString(cHdr, BitConverter.ToUInt32(cHdr, cOff + 8), out _);
                    Assert(fac == expectedFactories[ci], $"Compact CreateTable[{ci}] factory expected {expectedFactories[ci]}, got {fac}");
                    Assert(!string.IsNullOrEmpty(nm) && elemNames.Add(nm), $"Compact CreateTable[{ci}] element name '{nm}' must be non-empty & unique");
                }
                for (int pi = 0; pi < (int)propsCnt; pi++)
                {
                    int pOff = 0x90 + pi * 12;
                    _ = ReadCompactCString(cHdr, BitConverter.ToUInt32(cHdr, pOff + 4), out _);
                    _ = ReadCompactCString(cHdr, BitConverter.ToUInt32(cHdr, pOff + 8), out _);
                }
            }

            var cMaxDownCfg = new DspConfig
            {
                Enabled = true, SoundMode = "dialog", TvParityGainDb = 9.0, DialogBoostDb = 9.0, ExtraDialog = true,
                LimiterEnabled = true, OutputMode = "stereo-downmix", FastRenderingMs = 80, EarcDspMode = "keep-dsp"
            };
            var opticalOut = new AudioOutputState(true, 1, false, false, false, false, false, true, "PCM", "off", 10);
            byte[] cHdrMaxAuto  = Trampoline.BuildHdr(cMmfBase, cHdrAddr, syms, maxStrCfg, pMaxStr, mmpcmReady: true, hdrSeq: 2u, fwPlan: compactPlan, spatialRingReady: true, spatialAttachFnAddr: 0xb5c51021u, spatialTapFnAddr: 0xb5c51281u);
            byte[] cHdrNoSplit  = Trampoline.BuildHdr(cMmfBase, cHdrAddr, syms, maxStrCfg, pMaxStr, mmpcmReady: true, hdrSeq: 4u, audioBufferSplitAvailable: false, fwPlan: compactPlan);
            byte[] cHdrMaxDown  = Trampoline.BuildHdr(cMmfBase, cHdrAddr, syms, cMaxDownCfg, Trampoline.ComputeEffectiveDsp(cMaxDownCfg, opticalOut), mmpcmReady: true, hdrSeq: 6u, fwPlan: compactPlan);
            byte[] cHdrOrigAuto = Trampoline.BuildHdr(cMmfBase, cHdrAddr, syms, origCfg, pOrig, mmpcmReady: true, hdrSeq: 8u, fwPlan: compactPlan);
            byte[] cHdrFrZero   = Trampoline.BuildHdr(cMmfBase, cHdrAddr, syms, frZeroCfg, pLiving, mmpcmReady: true, hdrSeq: 10u, fwPlan: compactPlan);
            byte[] cHdrDisabled = Trampoline.BuildHdr(cMmfBase, cHdrAddr, syms, disCfg, pDis, mmpcmReady: true, hdrSeq: 12u, fwPlan: compactPlan);

            VerifyCompactHdrInvariants(cHdrMaxAuto, maxStrCfg, expectSplit: true);
            VerifyCompactHdrInvariants(cHdrNoSplit, maxStrCfg, expectSplit: false);
            VerifyCompactHdrInvariants(cHdrMaxDown, cMaxDownCfg, expectSplit: true);
            VerifyCompactHdrInvariants(cHdrOrigAuto, origCfg, expectSplit: true);
            VerifyCompactHdrInvariants(cHdrFrZero, frZeroCfg, expectSplit: true);
            VerifyCompactHdrInvariants(cHdrDisabled, disCfg, expectSplit: true);

            // UpdateLiveHdr stability invariant: CreateTable (+0x464..+0x49f), fixed prefix (+0x120..+0x1f8), and 55-B slot9 pad6/downmix window (+0x1f9..+0x22f) stay aligned across live DSP & outputMode updates
            Assert(cHdrMaxAuto.AsSpan(Trampoline.COMPACT_HDR_CREATE_TABLE_OFF, 60)
                .SequenceEqual(cHdrOrigAuto.AsSpan(Trampoline.COMPACT_HDR_CREATE_TABLE_OFF, 60)),
                "Compact CreateTable must stay byte-identical across live DSP changes");
            Assert(cHdrMaxAuto.AsSpan(Trampoline.COMPACT_HDR_CREATE_TABLE_OFF, 60)
                .SequenceEqual(cHdrMaxDown.AsSpan(Trampoline.COMPACT_HDR_CREATE_TABLE_OFF, 60)),
                "Compact CreateTable must stay byte-identical across auto-mch <-> stereo-downmix switch");
            Assert(cHdrMaxAuto.AsSpan(0x120, 0x1f9 - 0x120).SequenceEqual(cHdrMaxDown.AsSpan(0x120, 0x1f9 - 0x120)) &&
                   cHdrMaxAuto[0x22f] == 0 && cHdrMaxDown[0x22f] == 0 && cHdrDisabled[0x22f] == 0 &&
                   ReadCompactCString(cHdrMaxAuto, cHdrAddr + 0x1f9u, out int endAuto55) == "audio/x-raw,format=F32LE,layout=interleaved,channels=6" &&
                   ReadCompactCString(cHdrMaxDown, cHdrAddr + 0x1f9u, out int endDown55) == "audio/x-raw,format=F32LE,layout=interleaved,channels=2" &&
                   endAuto55 == 0x230 && endDown55 == 0x230,
                "Compact StringPool fixed prefix +0x120..+0x22f must maintain exact 55-B NUL-framed slot9 window across live outputMode switches");

            // Self-consistent ResolvedFirmwarePlan defaults when ProbeOffset / RegionStart / RegionLength are omitted
            var minimalCompactPlan = new ResolvedFirmwarePlan
            {
                HdrLength = Trampoline.COMPACT_HDR_LEN,
                HdrCreateTableOff = Trampoline.COMPACT_HDR_CREATE_TABLE_OFF
            };
            Assert(minimalCompactPlan.Helper3BOffsetInRegion == 0x660 &&
                   minimalCompactPlan.AttachProbeOffsetInRegion == 0x76c &&
                   minimalCompactPlan.ProbeOffsetInRegion == 0x7dc &&
                   minimalCompactPlan.RegionLength == Trampoline.COMPACT_REGION_LEN,
                "Minimal Tier-2 ResolvedFirmwarePlan must derive ProbeOffsetInRegion=0x7dc & RegionLength=2374 from HdrLength");
            byte[] minCompactHdr = Trampoline.BuildHdr(cMmfBase, cHdrAddr, syms, origCfg, pOrig, mmpcmReady: true, hdrSeq: 2u, fwPlan: minimalCompactPlan);
            Assert(minCompactHdr.Length == Trampoline.COMPACT_HDR_LEN &&
                   BitConverter.ToUInt32(minCompactHdr, 0xfc) == ((cHdrAddr - SemanticPatcher.REL_HDR + 0x7dcu) | 1u) &&
                   minimalCompactPlan.BuildInitRegion(minCompactHdr).Length == Trampoline.COMPACT_REGION_LEN,
                "Minimal Tier-2 ResolvedFirmwarePlan BuildHdr/BuildInitRegion must place CodeProbe at +0x7dc");

            // HdrPayloadEquals on 1,184 B Compact HDR
            byte[] cHdrOrigSeq99 = Trampoline.BuildHdr(cMmfBase, cHdrAddr, syms, origCfg, pOrig, mmpcmReady: true, hdrSeq: 98u, fwPlan: compactPlan);
            Assert(MusePatcher.HdrPayloadEquals(cHdrOrigAuto, cHdrOrigSeq99), "HdrPayloadEquals must accept matching 1,184 B Compact HDR with different hdrSeq");
            Assert(!MusePatcher.HdrPayloadEquals(cHdrOrigAuto, cHdrMaxAuto), "HdrPayloadEquals must detect Compact HDR payload changes");
            Assert(!MusePatcher.HdrPayloadEquals(cHdrOrigAuto, hdrOrig), "HdrPayloadEquals must reject 1,184 B vs 1,312 B length mismatch");
            Assert(!MusePatcher.HdrPayloadEquals(new byte[128], new byte[128]), "HdrPayloadEquals must reject buffers < 0x120");

            // BuildInitRegion with Compact HDR + wrong-size HDR rejection + AppliedPlan HdrLength round-trip + UpdateLiveHdr TryReconstructPlanFromApplied guard
            byte[] cInitRegion = compactPlan.BuildInitRegion(cHdrMaxAuto);
            Assert(cInitRegion.Length == Trampoline.COMPACT_REGION_LEN, "Compact BuildInitRegion length == 2374");
            Assert(cInitRegion.AsSpan(compactPlan.Helper3BOffsetInRegion, Trampoline.Code3BHelper.Length).SequenceEqual(Trampoline.Code3BHelper), "Compact Code3BHelper @ 0x660");
            Assert(cInitRegion.AsSpan(compactPlan.AttachProbeOffsetInRegion, Trampoline.AttachProbe.Length).SequenceEqual(Trampoline.AttachProbe), "Compact AttachProbe @ 0x76c");
            Assert(cInitRegion.AsSpan(compactPlan.ProbeOffsetInRegion, Trampoline.CodeProbe.Length).SequenceEqual(Trampoline.CodeProbe), "Compact CodeProbe @ 0x7dc");
            bool wrongHdrThrew = false;
            try { _ = compactPlan.BuildInitRegion(hdrOrig); }
            catch (ArgumentException) { wrongHdrThrew = true; }
            Assert(wrongHdrThrew, "Compact BuildInitRegion must reject 1,312 B HDR");

            var cSavedPlan = new MusePatcher.AppliedPlan
            {
                Pid = 991, StartTime = 123, FirmwareId = "semantic-a9aaaf97", DiscoveryMode = "semantic-dynamic",
                RegionAddress = cMmfBase + 0x139440UL, RegionLength = Trampoline.COMPACT_REGION_LEN, ProbeOffsetInRegion = 0x7dc,
                HdrAddress = cHdrAddr, HdrLength = Trampoline.COMPACT_HDR_LEN, SwChAddress = cMmfBase + 0x14c430UL
            };
            var cRoundTrip = JsonSerializer.Deserialize<MusePatcher.AppliedPlan>(JsonSerializer.Serialize(cSavedPlan));
            Assert(cRoundTrip != null && cRoundTrip.HdrLength == Trampoline.COMPACT_HDR_LEN && cRoundTrip.RegionLength == Trampoline.COMPACT_REGION_LEN && cRoundTrip.ProbeOffsetInRegion == 0x7dc,
                "AppliedPlan Compact HdrLength/RegionLength JSON round-trip");
            Assert(MusePatcher.TryReconstructPlanFromApplied(cRoundTrip, 991, 123, cMmfBase, cHdrAddr, out var reconPlan) &&
                   !reconPlan.Ok &&
                   reconPlan.HdrLength == Trampoline.COMPACT_HDR_LEN &&
                   reconPlan.HdrCreateTableOff == Trampoline.COMPACT_HDR_CREATE_TABLE_OFF &&
                   reconPlan.ProbeOffset == 0x139c1cu &&
                   reconPlan.ProbeOffsetInRegion == 0x7dc &&
                   reconPlan.RegionLength == Trampoline.COMPACT_REGION_LEN &&
                   reconPlan.SwChannelsVaddr == 0x14c430u,
                "TryReconstructPlanFromApplied must preserve exact Tier-2 1,184 B geometry so UpdateLiveHdr never overwrites Code3BHelper");
            byte[] reconHdr = Trampoline.BuildHdr(cMmfBase, cHdrAddr, syms, maxStrCfg, pMaxStr, mmpcmReady: true, hdrSeq: 14u, fwPlan: reconPlan);
            Assert(reconHdr.Length == Trampoline.COMPACT_HDR_LEN &&
                   BitConverter.ToUInt32(reconHdr, 0xfc) == ((cMmfBase + 0x139c1cu) | 1u),
                "Reconstructed Tier-2 plan BuildHdr must emit 1,184 B HDR and exact 0x139c1c|1 probeFnAddr");
            Assert(!MusePatcher.TryReconstructPlanFromApplied(null, 991, 123, cMmfBase, cHdrAddr, out _) &&
                   !MusePatcher.TryReconstructPlanFromApplied(cRoundTrip, 992, 123, cMmfBase, cHdrAddr, out _) &&
                   !MusePatcher.TryReconstructPlanFromApplied(cRoundTrip, 991, 999, cMmfBase, cHdrAddr, out _) &&
                   !MusePatcher.TryReconstructPlanFromApplied(cRoundTrip, 991, 123, cMmfBase, cHdrAddr + 16u, out _) &&
                   !MusePatcher.TryReconstructPlanFromApplied(new MusePatcher.AppliedPlan { Pid = 991, StartTime = 123, RegionAddress = cMmfBase + 0x139440UL, HdrAddress = cHdrAddr, HdrLength = 0 }, 991, 123, cMmfBase, cHdrAddr, out _),
                "TryReconstructPlanFromApplied must fail closed on missing/mismatched AppliedPlan");

            // DeviceCapabilities Fingerprint refresh on OtaBlocked -> tv-dsp-only transition
            var failCaps = DeviceCapabilities.CreateDefault();
            failCaps.PatchMode = "breakthrough-b";
            failCaps.Fingerprint = failCaps.BuildFingerprintSummary();
            Assert(failCaps.Fingerprint.Contains("mode=breakthrough-b;"), "Initial fingerprint mode=breakthrough-b");
            failCaps.PatchMode = "tv-dsp-only";
            failCaps.FailClosedReason = "semantic-mismatch:mmf-rxp-cave-not-found";
            failCaps.Fingerprint = failCaps.BuildFingerprintSummary();
            Assert(failCaps.Fingerprint.Contains("mode=tv-dsp-only;") && !failCaps.Fingerprint.Contains("mode=breakthrough-b;"),
                "Fail-closed tv-dsp-only transition must refresh Fingerprint to mode=tv-dsp-only");

            // 23c. Offline multi-firmware discovery (S90C, S95H, 2024 S85D T-PTMDAKUC-0090) + 4-byte cave alignment fallback + S85D sdp_alsa.ko
            const string s95hMmf = @"E:\tmp\s95h-issue1\rootfs\usr\lib\libmmfplayer.so.0.0.0";
            const string s95hFf  = @"E:\tmp\s95h-issue1\rootfs\usr\lib\gstreamer-1.0\libgstffmpeg.so";
            const string s95hMmp = @"E:\tmp\s95h-issue1\rootfs\usr\lib\gstreamer-1.0\libgstmmpcmsink.so";
            if (File.Exists(s95hMmf) && File.Exists(s95hFf) && File.Exists(s95hMmp))
            {
                var p95 = SemanticPatcher.DiscoverFromFiles(s95hMmf, s95hFf, s95hMmp);
                Assert(p95.Ok && p95.FirmwareId == "s95h-tizen9" && p95.HdrLength == Trampoline.HDR_LEN &&
                       p95.RegionLength == Trampoline.REGION_LEN && p95.AllPatches.Count == 37 && p95.DegradedOptional.Count == 0,
                    $"S95H Tier-1 regression check failed: ok={p95.Ok} err={p95.Error} hdr={p95.HdrLength}");
            }

            const string s85dMmf  = @"E:\tmp\s85d_issue4\extracted\usr\lib\libmmfplayer.so.0.0.0";
            const string s85dFf   = @"E:\tmp\s85d_issue4\extracted\usr\lib\gstreamer-1.0\libgstffmpeg.so";
            const string s85dMmp  = @"E:\tmp\s85d_issue4\extracted\usr\lib\gstreamer-1.0\libgstmmpcmsink.so";
            const string s85dAlsa = @"E:\tmp\s85d_issue4\extracted\lib\modules\5.4.249\kernel\soc\sdp_alsa.ko";
            if (File.Exists(s85dMmf) && File.Exists(s85dFf) && File.Exists(s85dMmp))
            {
                byte[] mmf85 = File.ReadAllBytes(s85dMmf);
                byte[] ff85  = File.ReadAllBytes(s85dFf);
                byte[] mmp85 = File.ReadAllBytes(s85dMmp);
                string mmf85Sha = Compat.Sha256HexLower(mmf85);
                string ff85Sha  = Compat.Sha256HexLower(ff85);
                string mmp85Sha = Compat.Sha256HexLower(mmp85);

                var p85 = SemanticPatcher.DiscoverFromBuffers(s85dMmf, mmf85, mmf85Sha, s85dFf, ff85, ff85Sha, s85dMmp, mmp85, mmp85Sha);
                Assert(p85.Ok && p85.FirmwareId == "semantic-a9aaaf97" && p85.DiscoveryMode == "semantic-dynamic",
                    $"S85D discovery failed: ok={p85.Ok} err={p85.Error} id={p85.FirmwareId}");
                Assert(p85.RegionStart == 0x139440u && p85.HdrOffset == 0x139600u && p85.HdrLength == Trampoline.COMPACT_HDR_LEN &&
                       p85.HdrCreateTableOff == Trampoline.COMPACT_HDR_CREATE_TABLE_OFF && p85.ProbeOffset == 0x139c1cu &&
                       p85.RegionLength == Trampoline.COMPACT_REGION_LEN && p85.AllPatches.Count == 37 && p85.DegradedOptional.Count == 0,
                    $"S85D Tier-2 layout mismatch: reg=0x{p85.RegionStart:x} len={p85.RegionLength} hdr={p85.HdrLength} patches={p85.AllPatches.Count}");
                Assert(Compat.ToHexString(p85.Code3B.AsSpan(0x56, 4).ToArray()) == "07F26449", "S85D Code3B+0x56 must encode addw sb, r7, #0x464");
                Assert(SemanticPatcher.TryDecodeBL(p85.Code3B, 0x9cu, p85.RegionStart + 0x9cu, out uint blHelperTgt) &&
                       blHelperTgt == p85.RegionStart + (uint)p85.Helper3BOffsetInRegion,
                    $"S85D Code3B+0x9c BL target 0x{blHelperTgt:x} != 0x{p85.RegionStart + (uint)p85.Helper3BOffsetInRegion:x}");

                // 4-byte cave alignment fallback: shrink S85D cave tail so 16-byte-aligned 0x139440..0x139d86 fails,
                // leaving exact 2,374 B at 4-byte-aligned 0x13943c..0x139d82!
                byte[] mmf4Align = (byte[])mmf85.Clone();
                for (int k = 0x13943c + Trampoline.COMPACT_REGION_LEN; k < 0x139da8; k++) mmf4Align[k] = 0xCC;
                var p85Align4 = SemanticPatcher.DiscoverFromBuffers("s85d-align4", mmf4Align, "align4", s85dFf, ff85, ff85Sha, s85dMmp, mmp85, mmp85Sha);
                Assert(p85Align4.Ok && p85Align4.RegionStart == 0x13943cu && p85Align4.HdrOffset == 0x1395fcu &&
                       p85Align4.ProbeOffset == 0x139c18u && p85Align4.RegionLength == Trampoline.COMPACT_REGION_LEN && p85Align4.AllPatches.Count == 37,
                    $"4-byte cave alignment fallback failed: ok={p85Align4.Ok} err={p85Align4.Error} reg=0x{p85Align4.RegionStart:x}");

                // 1 byte too tight (2,373 B < 2,374 B) -> MUST fail closed with mmf-rxp-cave-not-found!
                mmf4Align[0x13943c + Trampoline.COMPACT_REGION_LEN - 1] = 0xCC;
                var p85TooSmall = SemanticPatcher.DiscoverFromBuffers("s85d-tight", mmf4Align, "tight", s85dFf, ff85, ff85Sha, s85dMmp, mmp85, mmp85Sha);
                Assert(!p85TooSmall.Ok && p85TooSmall.Error == "semantic-mismatch:mmf-rxp-cave-not-found",
                    $"2,373 B cave must fail closed, got ok={p85TooSmall.Ok} err={p85TooSmall.Error}");
            }

            if (File.Exists(s85dAlsa) && File.Exists(@"E:\tmp\hdmi_ref\cmac.ko") && File.Exists(@"E:\tmp\hdmi_ref\sdp_hdmi.ko"))
            {
                var pAlsa85 = AlsaKernelDiscovery.DiscoverFromFiles(@"E:\tmp\hdmi_ref\cmac.ko", s85dAlsa, @"E:\tmp\hdmi_ref\sdp_hdmi.ko", computeSha256: true);
                Assert(pAlsa85.Ok && pAlsa85.AnchorSymOff == 0x1f478u && pAlsa85.SpdifOutFormatGetOff == 0x6a68u &&
                       pAlsa85.SpdifBypassRelOff == 0xa0u && pAlsa85.PrevSpdifBypassRelOff == 0x28u &&
                       pAlsa85.HasDebugfsExports && pAlsa85.HasCopyUserExports,
                    $"2024 S85D sdp_alsa.ko discovery failed: ok={pAlsa85.Ok} reason={pAlsa85.FailClosedReason}");
                byte[] sp85Ko = KoHollower.BuildSpatialRingModule(pAlsa85);
                Assert(sp85Ko.Length > 2000 && sp85Ko.Length < 32768, $"S85D vab_spatial.ko unexpected size: {sp85Ko.Length}");
            }
        }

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
}
