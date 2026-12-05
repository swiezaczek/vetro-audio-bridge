using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace VetroAudioBridge
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length == 0 || HasFlag(args, "--self-test"))
            {
                return RunSelfTest();
            }

            if (HasFlag(args, "--check-platform"))
            {
                var report = NativeInterop.InitializeAndCheck();
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    ok = report.Supported,
                    supported = report.Supported,
                    dec1MixerPresent = report.Dec1MixerPresent,
                    libraries = report.Libraries,
                    missingSymbols = report.MissingSymbols,
                    error = report.Error
                }));
                return report.Supported ? 0 : 2;
            }

            if (HasFlag(args, "--test-swr-comp"))
            {
                return RunTestSwrCompensation();
            }

            string? probeTarget = GetArgValue(args, "--probe");
            if (!string.IsNullOrEmpty(probeTarget))
            {
                return RunProbe(probeTarget);
            }

            string? dumpTarget = GetArgValue(args, "--dump-pcm");
            if (!string.IsNullOrEmpty(dumpTarget))
            {
                int trackOrd = int.TryParse(GetArgValue(args, "--track"), out int t) ? t : 0;
                int? outCh = int.TryParse(GetArgValue(args, "--out-channels"), out int c) ? c : null;
                bool stereo = HasFlag(args, "--stereo-downmix");
                double gainDb = double.TryParse(GetArgValue(args, "--gain-db"), NumberStyles.Float, CultureInfo.InvariantCulture, out double g) ? g : 0.0;
                int batchFrames = int.TryParse(GetArgValue(args, "--batch"), out int bf) ? Math.Max(0, bf) : 0;
                string? outPath = GetArgValue(args, "--out");
                return RunDumpPcm(dumpTarget, trackOrd, outCh, stereo, gainDb, batchFrames, outPath);
            }

            if (HasFlag(args, "--daemon"))
            {
                int port = int.TryParse(GetArgValue(args, "--port"), out int p) ? p : 18103;
                int idleTimeout = int.TryParse(GetArgValue(args, "--idle-timeout"), out int it) ? it : 60;
                int parentPid = int.TryParse(GetArgValue(args, "--parent-pid"), out int pp) ? pp : 0;
                long parentStartTicks = long.TryParse(GetArgValue(args, "--parent-start-ticks"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long pst) ? pst : 0;
                string? stateDir = GetArgValue(args, "--state-dir");
                bool debugEnabled = HasFlag(args, "--debug");

                DebugLog.Initialize(stateDir, debugEnabled);
                try
                {
                    NativeInterop.EnsureInitialized();
                    var server = new DaemonServer(port, idleTimeout, parentPid, parentStartTicks);
                    RegisterEmergencyAlsaHooks(server);
                    DebugLog.RecordEvent("daemon", "start", new
                    {
                        port,
                        idleTimeout,
                        parentPid,
                        parentStartTicks,
                        debugEnabled,
                        intPtrSize = IntPtr.Size,
                        pid = Environment.ProcessId
                    });
                    return server.Run();
                }
                catch (Exception ex)
                {
                    DebugLog.WriteCrashLog("daemon-init", ex);
                    DebugLog.Flush();
                    throw;
                }
            }

            Console.Error.WriteLine("Usage: audio-bridge [--self-test | --check-platform | --probe <url> | --dump-pcm <url> [--track N] [--out-channels 6|8] [--stereo-downmix] [--gain-db X] | --daemon --port 18103]");
            return 1;
        }

        private static int RunSelfTest()
        {
            // Verify pure C# math: S32->S24LE bit-exact shift and soft-limiter bounds
            int zero = 0 >> 8;
            int pos = 0x12345600 >> 8;
            int neg = unchecked((int)0x80000000) >> 8;
            if (zero != 0 || pos != 0x123456 || neg != -8388608)
            {
                Console.Error.WriteLine("Self-test failed: S32->S24 arithmetic");
                return 1;
            }
            int limited = Resampler.ApplyGainAndSoftLimiter(int.MaxValue, 10.0);
            if (limited > 8388607 || limited <= 7400000)
            {
                Console.Error.WriteLine("Self-test failed: soft-limiter range=" + limited);
                return 1;
            }
            // Verify fixed-point linear gain packing matches floating-point reference within <= 1 LSB
            double[] testGainsDb = { 6.0, 8.0, 10.0, 18.0, 24.0 };
            int[] testSamples = { 0, 256, -256, 12345678, -12345678, 100000000, -100000000 };
            foreach (double gdb in testGainsDb)
            {
                double glin = Math.Pow(10.0, gdb / 20.0);
                long q32 = Resampler.ComputeLinearGainQ32(glin);
                double kneeRawD = (0.8912509381337456 / glin) * 2147483648.0;
                int kneeRaw = kneeRawD >= int.MaxValue ? int.MaxValue : (int)kneeRawD;
                foreach (int s in testSamples)
                {
                    if (s <= -kneeRaw || s >= kneeRaw) continue;
                    int fp = Resampler.ScaleLinearFixedPoint(s, q32);
                    int rf = Resampler.ApplyGainAndSoftLimiter(s, glin);
                    if (Math.Abs(fp - rf) > 1)
                    {
                        Console.Error.WriteLine($"Self-test failed: fixed-point gain mismatch gdb={gdb} s={s} fp={fp} rf={rf}");
                        return 1;
                    }
                }
            }
            var (eligDts, _) = AudioDecoder.EvaluateEligibility("dts", 48000);
            var (eligFlac96, _) = AudioDecoder.EvaluateEligibility("flac", 96000);
            var (eligFlac48, _) = AudioDecoder.EvaluateEligibility("flac", 48000);
            var (eligAc3, _) = AudioDecoder.EvaluateEligibility("ac3", 48000);
            if (!eligDts || !eligFlac96 || eligFlac48 || eligAc3)
            {
                Console.Error.WriteLine("Self-test failed: eligibility matrix");
                return 1;
            }
            // Verify PcmHistoryRing wrap-around, eviction, staging, replay byte integrity, format invalidation, and release
            var ring = new PcmHistoryRing(65536);
            byte[] chunk = new byte[9216]; // 512 samples * 6ch * 3B (~10.67 ms)
            for (int c = 0; c < 12; c++)
            {
                Array.Fill(chunk, (byte)(c + 1));
                ring.Append(chunk, 0, chunk.Length, c * 10.0, (c + 1) * 10.0, 6, false);
            }
            // 65536 / 9216 = 7 chunks retained (c = 5..11 -> 50..120 ms)
            if (ring.Count != 7 || Math.Abs(ring.OldestPtsMs - 50.0) > 0.01 || Math.Abs(ring.NewestEndPtsMs - 120.0) > 0.01)
            {
                Console.Error.WriteLine($"Self-test failed: PcmHistoryRing wrap/evict count={ring.Count} oldest={ring.OldestPtsMs} newest={ring.NewestEndPtsMs}");
                return 1;
            }
            if (!ring.TryStageReplay(85.0, 6, false))
            {
                Console.Error.WriteLine("Self-test failed: PcmHistoryRing TryStageReplay(85)");
                return 1;
            }
            int replayed = 0;
            byte expectedFill = 8; // chunk c=7 (70..80 ms) ends at 80 > 70; first chunk with end > 85-15=70 is c=7 (fill=8)
            while (ring.TryDequeueReplay(out byte[] rbuf, out int rlen, out double rpts, out double rend))
            {
                if (rlen != chunk.Length || rbuf[0] != expectedFill || rbuf[rlen - 1] != expectedFill)
                {
                    Console.Error.WriteLine($"Self-test failed: PcmHistoryRing byte mismatch fill={rbuf[0]} expected={expectedFill}");
                    return 1;
                }
                expectedFill++;
                replayed++;
            }
            if (replayed != 5 || ring.HasReplayPending)
            {
                Console.Error.WriteLine($"Self-test failed: PcmHistoryRing replayed={replayed}");
                return 1;
            }
            if (ring.Covers(85.0, 8, false) || ring.Covers(85.0, 6, true))
            {
                Console.Error.WriteLine("Self-test failed: PcmHistoryRing format guard");
                return 1;
            }
            ring.Release();
            if (ring.Count != 0 || ring.UsedBytes != 0)
            {
                Console.Error.WriteLine("Self-test failed: PcmHistoryRing release");
                return 1;
            }

            // 1. Bit-exact gate: 256 frames x 6ch at 0/0/Off matches raw >> 8 byte-for-byte
            const int beFrames = 256;
            const int ch6 = 6;
            int[] beIn = new int[beFrames * ch6];
            for (int f = 0; f < beFrames; f++)
            {
                for (int c = 0; c < ch6; c++)
                {
                    double val = Math.Sin(2.0 * Math.PI * 440.0 * f / 48000.0 + c) * 0.25;
                    beIn[f * ch6 + c] = (int)Math.Round(val * 2147483647.0);
                }
            }
            double env = 0.0, curGain = 1.0;
            byte[] beOut = Resampler.ProcessS32BufferForTest(beIn, beFrames, ch6, 0x60F, false, ch6, new DspParams(0.0, 0.0, NightModeLevel.Off), ref env, ref curGain);
            for (int i = 0; i < beIn.Length; i++)
            {
                int expected = beIn[i] >> 8;
                int actual = ReadS24Sample(beOut, i * 3);
                if (actual != expected)
                {
                    Console.Error.WriteLine($"Self-test failed: bit-exact mismatch idx={i} expected={expected} actual={actual}");
                    return 1;
                }
            }

            // 2. Center isolation (ch=2) at +6 dB & 2.0 stereo no-op
            const int dbFrames = 256;
            int[] dbIn = new int[dbFrames * ch6];
            double ampNeg20 = Math.Pow(10.0, -20.0 / 20.0);
            for (int f = 0; f < dbFrames; f++)
            {
                double phase = 2.0 * Math.PI * 1000.0 * f / 48000.0;
                int s = (int)Math.Round(Math.Sin(phase) * ampNeg20 * 2147483647.0);
                for (int c = 0; c < ch6; c++) dbIn[f * ch6 + c] = s;
            }
            env = 0.0; curGain = 1.0;
            byte[] dbOut = Resampler.ProcessS32BufferForTest(dbIn, dbFrames, ch6, 0x60F, false, ch6, new DspParams(0.0, 6.0, NightModeLevel.Off), ref env, ref curGain);
            double maxInCh2 = 0.0, maxOutCh2 = 0.0;
            for (int f = 0; f < dbFrames; f++)
            {
                for (int c = 0; c < ch6; c++)
                {
                    int idx = f * ch6 + c;
                    int raw24 = dbIn[idx] >> 8;
                    int out24 = ReadS24Sample(dbOut, idx * 3);
                    if (c == 2)
                    {
                        maxInCh2 = Math.Max(maxInCh2, Math.Abs(raw24));
                        maxOutCh2 = Math.Max(maxOutCh2, Math.Abs(out24));
                    }
                    else if (Math.Abs(out24 - raw24) > 1)
                    {
                        Console.Error.WriteLine($"Self-test failed: DialogBoost leaked to ch={c} raw={raw24} out={out24}");
                        return 1;
                    }
                }
            }
            double centerRatio = maxOutCh2 / Math.Max(1.0, maxInCh2);
            if (centerRatio < 1.97 || centerRatio > 2.02)
            {
                Console.Error.WriteLine($"Self-test failed: Center boost ratio={centerRatio}");
                return 1;
            }
            // 2.0 source layout (0x3) with DialogBoost 9 dB -> no-op
            env = 0.0; curGain = 1.0;
            byte[] stereoNoop = Resampler.ProcessS32BufferForTest(dbIn, 64, ch6, 0x3, false, ch6, new DspParams(0.0, 9.0, NightModeLevel.Off), ref env, ref curGain);
            for (int i = 0; i < 64 * ch6; i++)
            {
                if (Math.Abs(ReadS24Sample(stereoNoop, i * 3) - (dbIn[i] >> 8)) > 1)
                {
                    Console.Error.WriteLine("Self-test failed: 2.0 layout must not boost Center");
                    return 1;
                }
            }

            // 3A. Night Mode DRC quiet boost: Strong > Light > Off on -36 dBFS
            const int qFrames = 2560;
            int[] qIn = new int[qFrames * ch6];
            double ampNeg36 = Math.Pow(10.0, -36.0 / 20.0);
            for (int f = 0; f < qFrames; f++)
            {
                int s = (int)Math.Round(Math.Sin(2.0 * Math.PI * 500.0 * f / 48000.0) * ampNeg36 * 2147483647.0);
                for (int c = 0; c < ch6; c++) qIn[f * ch6 + c] = s;
            }
            double eOff = 0.0, gOff = 1.0, eLight = 0.0, gLight = 1.0, eStrong = 0.0, gStrong = 1.0;
            byte[] qOutOff = Resampler.ProcessS32BufferForTest(qIn, qFrames, ch6, 0x60F, false, ch6, new DspParams(0.0, 0.0, NightModeLevel.Off), ref eOff, ref gOff);
            byte[] qOutLight = Resampler.ProcessS32BufferForTest(qIn, qFrames, ch6, 0x60F, false, ch6, new DspParams(0.0, 0.0, NightModeLevel.Light), ref eLight, ref gLight);
            byte[] qOutStrong = Resampler.ProcessS32BufferForTest(qIn, qFrames, ch6, 0x60F, false, ch6, new DspParams(0.0, 0.0, NightModeLevel.Strong), ref eStrong, ref gStrong);
            double rmsOff = ComputeTailRms(qOutOff, ch6, qFrames - 512, qFrames);
            double rmsLight = ComputeTailRms(qOutLight, ch6, qFrames - 512, qFrames);
            double rmsStrong = ComputeTailRms(qOutStrong, ch6, qFrames - 512, qFrames);
            if (!(rmsStrong > rmsLight * 1.1 && rmsLight > rmsOff * 1.2))
            {
                Console.Error.WriteLine($"Self-test failed: Night Mode quiet ordering off={rmsOff} light={rmsLight} strong={rmsStrong}");
                return 1;
            }

            // 3B. Night Mode anti-clipping ceiling on -3 dBFS peak + 10 dB gain
            const int hiFrames = 512;
            int[] hiIn = new int[hiFrames * ch6];
            double ampNeg3 = Math.Pow(10.0, -3.0 / 20.0);
            for (int f = 0; f < hiFrames; f++)
            {
                int s = (int)Math.Round(Math.Sin(2.0 * Math.PI * 300.0 * f / 48000.0) * ampNeg3 * 2147483647.0);
                for (int c = 0; c < ch6; c++) hiIn[f * ch6 + c] = s;
            }
            double eHiL = 0.0, gHiL = 1.0, eHiS = 0.0, gHiS = 1.0;
            byte[] hiOutLight = Resampler.ProcessS32BufferForTest(hiIn, hiFrames, ch6, 0x60F, false, ch6, new DspParams(10.0, 0.0, NightModeLevel.Light), ref eHiL, ref gHiL);
            byte[] hiOutStrong = Resampler.ProcessS32BufferForTest(hiIn, hiFrames, ch6, 0x60F, false, ch6, new DspParams(10.0, 0.0, NightModeLevel.Strong), ref eHiS, ref gHiS);
            int maxLightCeil = (int)Math.Ceiling(8388607.0 * 0.8912509381337456) + 1;
            int maxStrongCeil = (int)Math.Ceiling(8388607.0 * 0.7079457843841379) + 1;
            for (int i = 0; i < hiFrames * ch6; i++)
            {
                int vL = Math.Abs(ReadS24Sample(hiOutLight, i * 3));
                int vS = Math.Abs(ReadS24Sample(hiOutStrong, i * 3));
                if (vL > maxLightCeil || vS > maxStrongCeil)
                {
                    Console.Error.WriteLine($"Self-test failed: Night Mode ceiling exceeded vL={vL}/{maxLightCeil} vS={vS}/{maxStrongCeil}");
                    return 1;
                }
            }

            // 3C. Silence noise gate at -60 dBFS in Strong -> no amplification
            const int silFrames = 1024;
            int[] silIn = new int[silFrames * ch6];
            double ampNeg60 = Math.Pow(10.0, -60.0 / 20.0);
            for (int f = 0; f < silFrames; f++)
            {
                int s = (int)Math.Round(Math.Sin(2.0 * Math.PI * 200.0 * f / 48000.0) * ampNeg60 * 2147483647.0);
                for (int c = 0; c < ch6; c++) silIn[f * ch6 + c] = s;
            }
            double eSil = 0.0, gSil = 1.0;
            byte[] silOut = Resampler.ProcessS32BufferForTest(silIn, silFrames, ch6, 0x60F, false, ch6, new DspParams(0.0, 0.0, NightModeLevel.Strong), ref eSil, ref gSil);
            for (int i = 0; i < silFrames * ch6; i++)
            {
                if (Math.Abs(ReadS24Sample(silOut, i * 3) - (silIn[i] >> 8)) > 4)
                {
                    Console.Error.WriteLine("Self-test failed: -60 dBFS silence was amplified in Night Mode");
                    return 1;
                }
            }

            // 3D. Click-free ramp across Off -> Strong -> Off transition on continuous -36 dBFS sine
            double rEnv = 0.0, rGain = 1.0;
            int[] qSeg1 = new int[512 * ch6];
            int[] qSeg2 = new int[1024 * ch6];
            int[] qSeg3 = new int[1024 * ch6];
            Array.Copy(qIn, 0, qSeg1, 0, qSeg1.Length);
            Array.Copy(qIn, 512 * ch6, qSeg2, 0, qSeg2.Length);
            Array.Copy(qIn, 1536 * ch6, qSeg3, 0, qSeg3.Length);
            byte[] seg1 = Resampler.ProcessS32BufferForTest(qSeg1, 512, ch6, 0x60F, false, ch6, new DspParams(0.0, 0.0, NightModeLevel.Off), ref rEnv, ref rGain);
            byte[] seg2 = Resampler.ProcessS32BufferForTest(qSeg2, 1024, ch6, 0x60F, false, ch6, new DspParams(0.0, 0.0, NightModeLevel.Strong), ref rEnv, ref rGain);
            byte[] seg3 = Resampler.ProcessS32BufferForTest(qSeg3, 1024, ch6, 0x60F, false, ch6, new DspParams(0.0, 0.0, NightModeLevel.Off), ref rEnv, ref rGain);
            int maxStep = 0;
            foreach (byte[] seg in new[] { seg1, seg2, seg3 })
            {
                int framesInSeg = seg.Length / (ch6 * 3);
                for (int f = 1; f < framesInSeg; f++)
                {
                    int prev = ReadS24Sample(seg, (f - 1) * ch6 * 3);
                    int curr = ReadS24Sample(seg, f * ch6 * 3);
                    int step = Math.Abs(curr - prev);
                    if (step > maxStep) maxStep = step;
                }
            }
            int boundaryStep12 = Math.Abs(ReadS24Sample(seg2, 0) - ReadS24Sample(seg1, seg1.Length - ch6 * 3));
            int boundaryStep23 = Math.Abs(ReadS24Sample(seg3, 0) - ReadS24Sample(seg2, seg2.Length - ch6 * 3));
            if (maxStep > 60000 || boundaryStep12 > 60000 || boundaryStep23 > 60000)
            {
                Console.Error.WriteLine($"Self-test failed: click detected across transition maxStep={maxStep} b12={boundaryStep12} b23={boundaryStep23}");
                return 1;
            }

            // 4. ResolveEffectiveDsp 3x2 matrix
            var mBitNoEarc = PlaybackSession.ResolveEffectiveDsp(8.0, 0.0, 0.0, 6.0, NightModeLevel.Light, EarcDspMode.BitExact, false);
            var mBitEarc = PlaybackSession.ResolveEffectiveDsp(8.0, 2.0, 0.0, 6.0, NightModeLevel.Strong, EarcDspMode.BitExact, true);
            var mKeepEarc = PlaybackSession.ResolveEffectiveDsp(8.0, 2.0, 0.0, 6.0, NightModeLevel.Light, EarcDspMode.KeepDsp, true);
            var mOffEarc = PlaybackSession.ResolveEffectiveDsp(8.0, 2.0, 0.0, 6.0, NightModeLevel.Strong, EarcDspMode.Off, true);
            if (Math.Abs(mBitNoEarc.GainDb - 8.0) > 0.01 || mBitNoEarc.DialogBoostDb != 6.0 ||
                !mBitEarc.IsBitExact ||
                mKeepEarc.GainDb != 0.0 || mKeepEarc.DialogBoostDb != 6.0 || mKeepEarc.NightMode != NightModeLevel.Light ||
                Math.Abs(mOffEarc.GainDb - 10.0) > 0.01 || mOffEarc.DialogBoostDb != 6.0 || mOffEarc.NightMode != NightModeLevel.Strong)
            {
                Console.Error.WriteLine("Self-test failed: ResolveEffectiveDsp matrix mismatch");
                return 1;
            }

            // 5. DRC Q32 fast-path vs pure-double reference equivalence across quiet, mid, center-boost, and clipped peaks (<= 2 LSB)
            {
                const int eqFrames = 512;
                const int eqCh = 8;
                int[] eqIn = new int[eqFrames * eqCh];
                for (int f = 0; f < eqFrames; f++)
                {
                    // Mix quiet, mid, and loud peak segments so both blockBelowKnee and peak paths execute
                    double amp = f < 192 ? 0.02 : (f < 320 ? 0.12 : 0.75);
                    int s = (int)Math.Round(Math.Sin(2.0 * Math.PI * 330.0 * f / 48000.0) * amp * 2147483647.0);
                    for (int c = 0; c < eqCh; c++) eqIn[f * eqCh + c] = s;
                }
                var eqDsp = new DspParams(10.0, 6.0, NightModeLevel.Light);
                double fastEnv = 0.0, fastGain = 1.0;
                byte[] fastOut = Resampler.ProcessS32BufferForTest(eqIn, eqFrames, eqCh, 0x63F, false, eqCh, eqDsp, ref fastEnv, ref fastGain);
                double refEnv = 0.0, refGain = 1.0;
                double baseLin = Math.Pow(10.0, 10.0 / 20.0);
                double centerLin = Math.Pow(10.0, 6.0 / 20.0);
                double ceil = 0.8912509381337456;
                int maxDiff = 0;
                for (int b = 0; b < eqFrames; b += 64)
                {
                    int bCnt = Math.Min(64, eqFrames - b);
                    int maxAbs = 0;
                    for (int i = b * eqCh; i < (b + bCnt) * eqCh; i++)
                    {
                        int a = eqIn[i] < 0 ? (eqIn[i] == int.MinValue ? int.MaxValue : -eqIn[i]) : eqIn[i];
                        if (a > maxAbs) maxAbs = a;
                    }
                    double pk = maxAbs / 2147483648.0;
                    refEnv += (pk > refEnv ? 0.35 : 0.008) * (pk - refEnv);
                    double tgt = Resampler.ComputeDrcGain(refEnv, NightModeLevel.Light);
                    double step = (tgt - refGain) / bCnt;
                    for (int f = 0; f < bCnt; f++)
                    {
                        double fg = baseLin * (refGain + step * (f + 0.5));
                        for (int c = 0; c < eqCh; c++)
                        {
                            int idx = (b + f) * eqCh + c;
                            int refV = Resampler.ApplyGainAndSoftLimiter(eqIn[idx], c == 2 ? fg * centerLin : fg, ceil);
                            int actV = ReadS24Sample(fastOut, idx * 3);
                            int diff = Math.Abs(actV - refV);
                            if (diff > maxDiff) maxDiff = diff;
                        }
                    }
                    refGain = tgt;
                }
                if (maxDiff > 2)
                {
                    Console.Error.WriteLine($"Self-test failed: DRC Q32 fast-path diff={maxDiff} > 2 LSB");
                    return 1;
                }
            }

            // 6. Buffered DaemonServer.ReadHttpRequest edge cases (single read, split CRLF/body, query string, empty)
            {
                string req1 = "POST /internal/session/sync?alsa=1 HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 19\r\n\r\n{\"videoTimeMs\":123}";
                byte[] req1Bytes = System.Text.Encoding.UTF8.GetBytes(req1);
                using (var ms1 = new MemoryStream(req1Bytes))
                {
                    var (m, p, q, b) = DaemonServer.ReadHttpRequest(ms1);
                    if (m != "POST" || p != "/internal/session/sync" || q != "alsa=1" || b != "{\"videoTimeMs\":123}")
                    {
                        Console.Error.WriteLine($"Self-test failed: ReadHttpRequest single m={m} p={p} q={q} b={b}");
                        return 1;
                    }
                }
                using (var fs = new ChunkedReadStream(req1Bytes, 3))
                {
                    var (m, p, q, b) = DaemonServer.ReadHttpRequest(fs);
                    if (m != "POST" || p != "/internal/session/sync" || q != "alsa=1" || b != "{\"videoTimeMs\":123}")
                    {
                        Console.Error.WriteLine($"Self-test failed: ReadHttpRequest chunked m={m} p={p} q={q} b={b}");
                        return 1;
                    }
                }
                using (var msEmpty = new MemoryStream(Array.Empty<byte>()))
                {
                    var (m, _, _, _) = DaemonServer.ReadHttpRequest(msEmpty);
                    if (!string.IsNullOrEmpty(m))
                    {
                        Console.Error.WriteLine("Self-test failed: ReadHttpRequest empty stream");
                        return 1;
                    }
                }
            }

            // 6b. Resampler PackStaged PTS interpolation under swr_set_compensation stretch/compress
            {
                // Simulate 200 TrueHD 1024-sample emits while swr stretches +2.5% (1050 out samples per 20.833ms media).
                // Media PTS must stay locked to actual input media time without accumulating +2.5% drift.
                double stageStart = 10000.0;
                double mediaCursor = 10000.0;
                int staged = 0;
                double lastEmitEnd = 10000.0;
                for (int step = 0; step < 200; step++)
                {
                    // 25 TrueHD frames = 20.833333 ms media, stretched to 1050 output samples
                    mediaCursor += 1000.0 / 48.0;
                    staged += 1050;
                    var (_, emitEnd, nextStart) = Resampler.ComputeStagedSplitPtsForTest(stageStart, mediaCursor, staged, 1024);
                    lastEmitEnd = emitEnd;
                    stageStart = nextStart;
                    staged -= 1024;
                    if (emitEnd > mediaCursor + 0.01)
                    {
                        Console.Error.WriteLine($"Self-test failed: PackStaged PTS overshot mediaCursor ({emitEnd:F3} > {mediaCursor:F3})");
                        return 1;
                    }
                }
                double expectedRemMs = staged * (1000.0 / 48.0) / 1050.0;
                double ptsErrMs = Math.Abs((mediaCursor - expectedRemMs) - lastEmitEnd);
                if (ptsErrMs > 1.0)
                {
                    Console.Error.WriteLine($"Self-test failed: PackStaged PTS drift under compensation err={ptsErrMs:F3}ms");
                    return 1;
                }
                if (PpiAudioOut.PreStartFramesForChannels(8) != 7168 || PpiAudioOut.PreStartFramesForChannels(6) != 7168)
                {
                    Console.Error.WriteLine("Self-test failed: PreStartFramesForChannels mismatch");
                    return 1;
                }
                if (PlaybackSession.DesiredOutChannelsFor(8, false) != 8 ||
                    PlaybackSession.DesiredOutChannelsFor(8, true) != 6 ||
                    PlaybackSession.DesiredOutChannelsFor(6, false) != 6 ||
                    PlaybackSession.DesiredOutChannelsFor(6, true) != 6 ||
                    !PlaybackSession.NeedsAudioOutReopenForChannels(true, 8, 6) ||
                    !PlaybackSession.NeedsAudioOutReopenForChannels(true, 6, 8) ||
                    PlaybackSession.NeedsAudioOutReopenForChannels(true, 6, 6) ||
                    PlaybackSession.NeedsAudioOutReopenForChannels(false, 8, 6) ||
                    !PlaybackSession.NeedsAudioOutReopenForOutputModeChange(true, 6, 6, true) ||
                    PlaybackSession.NeedsAudioOutReopenForOutputModeChange(true, 6, 6, false) ||
                    PlaybackSession.NeedsAudioOutReopenForOutputModeChange(false, 6, 6, true))
                {
                    Console.Error.WriteLine("Self-test failed: DesiredOutChannels / AudioOut reopen check mismatch");
                    return 1;
                }
                // Verify UpdateConfig rejects disposed sessions cleanly instead of touching native handles
                using (var disposedSess = new PlaybackSession("selftest-disposed"))
                {
                    disposedSess.Dispose();
                    bool threwDisposed = false;
                    try { disposedSess.UpdateConfig("stereo-downmix", null); }
                    catch (ObjectDisposedException) { threwDisposed = true; }
                    if (!threwDisposed)
                    {
                        Console.Error.WriteLine("Self-test failed: UpdateConfig on disposed session did not throw ObjectDisposedException");
                        return 1;
                    }
                }
            }

            // 7. Performance check: 1.0 s of 8ch (48000 frames) with full DSP active
            const int perfFrames = 48000;
            const int ch8 = 8;
            int[] perfIn = new int[perfFrames * ch8];
            for (int f = 0; f < perfFrames; f++)
            {
                int s = (int)Math.Round(Math.Sin(2.0 * Math.PI * 220.0 * f / 48000.0) * 0.1 * 2147483647.0);
                for (int c = 0; c < ch8; c++) perfIn[f * ch8 + c] = s;
            }
            double pEnv = 0.0, pGain = 1.0;
            var sw = Stopwatch.StartNew();
            byte[] perfOut = Resampler.ProcessS32BufferForTest(perfIn, perfFrames, ch8, 0x63F, false, ch8, new DspParams(8.0, 6.0, NightModeLevel.Strong), ref pEnv, ref pGain);
            sw.Stop();
            if (perfOut.Length != perfFrames * ch8 * 3)
            {
                Console.Error.WriteLine("Self-test failed: perf output size");
                return 1;
            }

            // 8. DebugLog redaction, URL fingerprint, JSONL rotation & atomic session summary round-trip
            {
                string debridUrl = "https://cdn.real-debrid.com/d/SECRET_TOKEN_123/movie_remux.mkv?apikey=ABC999&sig=xyz";
                string fpJson = JsonSerializer.Serialize(DebugLog.RedactUrlFingerprint(debridUrl));
                if (fpJson.Contains("SECRET_TOKEN_123") || fpJson.Contains("ABC999") || !fpJson.Contains(".mkv") || !fpJson.Contains("\"remote\""))
                {
                    Console.Error.WriteLine("Self-test failed: RedactUrlFingerprint leaked or misclassified: " + fpJson);
                    return 1;
                }
                string rawSecret = "GET http://192.168.1.10:8103/open?token=secret42\nAuthorization: Bearer xyz123\nhost=127.0.0.1 mac=aa:bb:cc:dd:ee:ff /plugins/audio-bridge/s/0123456789abcdef0123456789abcdef/api/ui";
                string red = DebugLog.RedactString(rawSecret);
                if (red.Contains("secret42") || red.Contains("xyz123") || red.Contains("192.168.1.10") ||
                    red.Contains("aa:bb:cc:dd:ee:ff") || red.Contains("0123456789abcdef") ||
                    !red.Contains("127.0.0.1") || !red.Contains("[REDACTED_URL]"))
                {
                    Console.Error.WriteLine("Self-test failed: RedactString mismatch: " + red);
                    return 1;
                }

                string tmpDbgDir = Path.Combine(Path.GetTempPath(), "vab-dbg-test-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                try
                {
                    DebugLog.Initialize(tmpDbgDir, true);
                    DebugLog.RecordEvent("test", "evt1", new { url = debridUrl });
                    DebugLog.PersistLastSessionSummary(new { ok = true, note = "192.168.1.10" });
                    DebugLog.Flush();
                    string evFile = Path.Combine(tmpDbgDir, "daemon-events.jsonl");
                    string sumFile = Path.Combine(tmpDbgDir, "last-session-debug.json");
                    if (!File.Exists(evFile) || !File.Exists(sumFile))
                    {
                        Console.Error.WriteLine("Self-test failed: DebugLog did not persist files");
                        return 1;
                    }
                    string evTxt = File.ReadAllText(evFile);
                    string sumTxt = File.ReadAllText(sumFile);
                    if (evTxt.Contains("SECRET_TOKEN_123") || sumTxt.Contains("192.168.1.10") || !sumTxt.Contains("192.168.X.X"))
                    {
                        Console.Error.WriteLine("Self-test failed: DebugLog persisted unredacted data");
                        return 1;
                    }
                }
                finally
                {
                    DebugLog.Initialize(null, false);
                    try { if (Directory.Exists(tmpDbgDir)) Directory.Delete(tmpDbgDir, true); } catch { }
                }
            }

            // 9. TV DSP Guard mode parsing, AVOC reply parsers, vconf parsers, and fail-closed speaker gate
            {
                if (AlsaControl.ParseTvDspGuardMode(null) != TvDspGuardMode.Full ||
                    AlsaControl.ParseTvDspGuardMode("full") != TvDspGuardMode.Full ||
                    AlsaControl.ParseTvDspGuardMode("keep-tone") != TvDspGuardMode.KeepTone ||
                    AlsaControl.ParseTvDspGuardMode("off") != TvDspGuardMode.Off ||
                    AlsaControl.FormatTvDspGuardMode(TvDspGuardMode.Full) != "full" ||
                    AlsaControl.FormatTvDspGuardMode(TvDspGuardMode.KeepTone) != "keep-tone" ||
                    AlsaControl.FormatTvDspGuardMode(TvDspGuardMode.Off) != "off")
                {
                    Console.Error.WriteLine("Self-test failed: TvDspGuardMode parse/format");
                    return 1;
                }
                if (!AlsaControl.ShouldForceStandardMode(TvDspGuardMode.Full, false) ||
                    !AlsaControl.ShouldForceStandardMode(TvDspGuardMode.Full, true) ||
                    AlsaControl.ShouldForceStandardMode(TvDspGuardMode.KeepTone, false) ||
                    !AlsaControl.ShouldForceStandardMode(TvDspGuardMode.KeepTone, true) ||
                    AlsaControl.ShouldForceStandardMode(TvDspGuardMode.Off, true))
                {
                    Console.Error.WriteLine("Self-test failed: ShouldForceStandardMode matrix");
                    return 1;
                }
                if (!AlsaControl.TryParseAvocIntReply("ui 5 0\n", out int smVal, out int smRc) || smVal != 5 || smRc != 0 ||
                    !AlsaControl.TryParseAvocIntReply("ii 1 0\n", out int aiVal, out int aiRc) || aiVal != 1 || aiRc != 0 ||
                    !AlsaControl.TryParseAvocIntReply("uu 0 0\n", out int avVal, out int avRc) || avVal != 0 || avRc != 0 ||
                    !AlsaControl.TryParseAvocIntReply("i 1\n", out int chkVal, out _) || chkVal != 1 ||
                    AlsaControl.TryParseAvocIntReply("ii 1 -1\n", out _, out _) ||
                    AlsaControl.TryParseAvocIntReply("Call failed: timeout", out _, out _))
                {
                    Console.Error.WriteLine("Self-test failed: TryParseAvocIntReply");
                    return 1;
                }
                if (!AlsaControl.ParseVconfIntValue("file/private/sound/feature/SpeakerSelection, value = 0 (Int32)\n", out int spk0) || spk0 != 0 ||
                    !AlsaControl.ParseVconfIntValue("file/private/sound/feature/SpeakerSelection, value = 2 (Int32)\n", out int spk2) || spk2 != 2 ||
                    AlsaControl.ParseVconfIntValue("key not found", out _))
                {
                    Console.Error.WriteLine("Self-test failed: vconf parser");
                    return 1;
                }
                if (!AlsaControl.TryParseDnseSceneFirstValue("1,141557760,543,0", out int sc1) || sc1 != 1 ||
                    !AlsaControl.TryParseDnseSceneFirstValue("0,141557760,543,0", out int sc0) || sc0 != 0 ||
                    !AlsaControl.TryParseDnseSceneFirstValue(" 1 , 2 ", out int scSp) || scSp != 1 ||
                    !AlsaControl.TryParseDnseSceneFirstValue("0", out int scSolo) || scSolo != 0 ||
                    AlsaControl.TryParseDnseSceneFirstValue("abc,1", out _) ||
                    AlsaControl.TryParseDnseSceneFirstValue("unknown", out _) ||
                    AlsaControl.TryParseDnseSceneFirstValue("", out _))
                {
                    Console.Error.WriteLine("Self-test failed: TryParseDnseSceneFirstValue");
                    return 1;
                }
                if (!AlsaControl.EvaluateAlsaSpeakerFallback("off", "off", "off", "0", "off", "off") ||
                    AlsaControl.EvaluateAlsaSpeakerFallback("on", "off", "off", "0", "off", "off") ||
                    AlsaControl.EvaluateAlsaSpeakerFallback("off", "on", "off", "0", "off", "off") ||
                    AlsaControl.EvaluateAlsaSpeakerFallback("off", "off", "on", "0", "off", "off") ||
                    AlsaControl.EvaluateAlsaSpeakerFallback("off", "off", "off", "1", "off", "off") ||
                    AlsaControl.EvaluateAlsaSpeakerFallback("off", "off", "off", "0", "on", "off") ||
                    AlsaControl.EvaluateAlsaSpeakerFallback("off", "off", "off", "0", "off", "on") ||
                    AlsaControl.EvaluateAlsaSpeakerFallback("unknown", "off", "off", "0", "off", "off") ||
                    AlsaControl.EvaluateAlsaSpeakerFallback("off", "off", "off", "unknown", "off", "off"))
                {
                    Console.Error.WriteLine("Self-test failed: EvaluateAlsaSpeakerFallback fail-closed gate");
                    return 1;
                }
                if (AlsaControl.ComputeExternalAudioActive(false, false, -1) ||
                    AlsaControl.ComputeExternalAudioActive(false, false, 0) ||
                    !AlsaControl.ComputeExternalAudioActive(true, false, 0) ||
                    !AlsaControl.ComputeExternalAudioActive(false, true, 0) ||
                    !AlsaControl.ComputeExternalAudioActive(false, false, 1) ||
                    !AlsaControl.ComputeExternalAudioActive(false, false, 2))
                {
                    Console.Error.WriteLine("Self-test failed: ComputeExternalAudioActive matrix");
                    return 1;
                }
            }

            // 10. Parent proc stat parsing & active DEC1 3s dead-man's switch watchdog budget
            {
                if (DaemonServer.ComputeSessionWatchdogMs(true) != 3000 ||
                    DaemonServer.ComputeSessionWatchdogMs(false) != 12000)
                {
                    Console.Error.WriteLine("Self-test failed: ComputeSessionWatchdogMs");
                    return 1;
                }
                string statNormal = "4321 (node) S 1 4321 4321 0 -1 4194560 1 0 0 0 1 0 0 0 20 0 4 0 987654 1234 56 0 0 0 0 0 0 0 0 0 0 0 0 0 17 0 0 0 0 0 0";
                string statWeird = "4321 (node (worker) 1) Z 1 4321 4321 0 -1 4194560 1 0 0 0 1 0 0 0 20 0 4 0 112233 1234 56 0 0 0 0 0 0 0 0 0 0 0 0 0 17 0 0 0 0 0 0";
                if (!DaemonServer.TryParseProcStat(statNormal, out char st1, out long tk1) || st1 != 'S' || tk1 != 987654 ||
                    !DaemonServer.TryParseProcStat(statWeird, out char st2, out long tk2) || st2 != 'Z' || tk2 != 112233 ||
                    DaemonServer.TryParseProcStat("4321 (broken", out _, out _) ||
                    DaemonServer.TryParseProcStat("4321 (short) S 1 2", out _, out _))
                {
                    Console.Error.WriteLine("Self-test failed: TryParseProcStat");
                    return 1;
                }
            }

            // 11. TrueHD major sync check, PcmHistoryRing 3 MB capacity & hit lookup, AlsaControl warmup/dirty/route invariants
            {
                byte[] syncBa = new byte[] { 0x00, 0x00, 0x00, 0x00, 0xF8, 0x72, 0x6F, 0xBA, 0x11 };
                byte[] syncBb = new byte[] { 0x12, 0x34, 0x56, 0x78, 0xF8, 0x72, 0x6F, 0xBB };
                byte[] minorSync = new byte[] { 0x00, 0x00, 0x00, 0x00, 0xF8, 0x72, 0x6F, 0xBC, 0x00 };
                byte[] tooShort = new byte[] { 0x00, 0x00, 0x00, 0x00, 0xF8, 0x72, 0x6F };
                if (!AudioDecoder.HasTrueHdMajorSync(syncBa) ||
                    !AudioDecoder.HasTrueHdMajorSync(syncBb) ||
                    AudioDecoder.HasTrueHdMajorSync(minorSync) ||
                    AudioDecoder.HasTrueHdMajorSync(tooShort) ||
                    AudioDecoder.HasTrueHdMajorSync(ReadOnlySpan<byte>.Empty))
                {
                    Console.Error.WriteLine("Self-test failed: HasTrueHdMajorSync");
                    return 1;
                }

                int ringDefaultCap = PcmHistoryRing.DefaultCapacityBytes;
                if (ringDefaultCap != 3 * 1024 * 1024)
                {
                    Console.Error.WriteLine("Self-test failed: PcmHistoryRing.DefaultCapacityBytes != 3 MB");
                    return 1;
                }
                var bigRing = new PcmHistoryRing();
                byte[] bigChunk = new byte[18432]; // 1024 samples * 6ch * 3B
                for (int i = 0; i < 150; i++)
                {
                    Array.Fill(bigChunk, (byte)(i & 0xFF));
                    bigRing.Append(bigChunk, 0, bigChunk.Length, i * 21.33, (i + 1) * 21.33, 6, false);
                }
                // 150 * 18432 = 2,764,800 B (> 2 MB, fits inside 3 MB) -> all 150 chunks retained
                if (bigRing.Count != 150 || bigRing.UsedBytes != 150 * 18432 ||
                    !bigRing.Covers(10.0, 6, false) || !bigRing.Covers(3100.0, 6, false) ||
                    !bigRing.TryStageReplay(1500.0, 6, false))
                {
                    Console.Error.WriteLine($"Self-test failed: 3MB PcmHistoryRing count={bigRing.Count} used={bigRing.UsedBytes}");
                    return 1;
                }
                bigRing.Release();

                if (!OperatingSystem.IsLinux())
                {
                    if (AlsaControl.HasOutputRouteChangedFast())
                    {
                        Console.Error.WriteLine("Self-test failed: HasOutputRouteChangedFast must return false on non-Linux");
                        return 1;
                    }
                    AlsaControl.CancelTvDspWarmup();
                    AlsaControl.WarmupForSessionAsync(TvDspGuardMode.Full, true).GetAwaiter().GetResult();
                    AlsaControl.CancelTvDspWarmup();
                    if (AlsaControl.IsTvDspDirty)
                    {
                        Console.Error.WriteLine("Self-test failed: IsTvDspDirty should remain false after cancelled warmup");
                        return 1;
                    }
                    AlsaControl.Restore();
                    if (AlsaControl.IsTvDspDirty)
                    {
                        Console.Error.WriteLine("Self-test failed: IsTvDspDirty should be false after Restore");
                        return 1;
                    }
                }
                else
                {
                    // On Linux TV hardware, --self-test runs during /health checkPlatform() and must never mutate ALSA/AVOC state.
                    AlsaControl.CancelTvDspWarmup();
                    if (AlsaControl.IsTvDspDirty)
                    {
                        Console.Error.WriteLine("Self-test failed: IsTvDspDirty should be false initially");
                        return 1;
                    }
                }
            }

            Console.WriteLine(JsonSerializer.Serialize(new
            {
                ok = true,
                selfTest = "passed",
                centerRatio = Math.Round(centerRatio, 3),
                rmsOff = Math.Round(rmsOff, 1),
                rmsLight = Math.Round(rmsLight, 1),
                rmsStrong = Math.Round(rmsStrong, 1),
                dsp1s8chMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2)
            }));
            return 0;
        }

        private static int ReadS24Sample(byte[] buf, int offset)
        {
            int raw = buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16);
            if ((raw & 0x800000) != 0) raw |= unchecked((int)0xFF000000);
            return raw;
        }

        private static double ComputeTailRms(byte[] buf, int channels, int startFrame, int endFrame)
        {
            double sumSq = 0.0;
            long count = 0;
            for (int f = startFrame; f < endFrame; f++)
            {
                int v = ReadS24Sample(buf, f * channels * 3);
                sumSq += (double)v * v;
                count++;
            }
            return count > 0 ? Math.Sqrt(sumSq / count) : 0.0;
        }

        private static unsafe int RunTestSwrCompensation()
        {
            NativeInterop.EnsureInitialized();
            using var resampler = new Resampler();
            resampler.Configure(48000, NativeInterop.AV_SAMPLE_FMT_S32P, 0x60F, 6, false, 6);

            const int blockSamples = 512;
            const int blocks = 94; // ~1.0 s (48,128 samples)
            IntPtr* planes = stackalloc IntPtr[6];
            for (int c = 0; c < 6; c++) planes[c] = Marshal.AllocHGlobal(blockSamples * 4);
            try
            {
                for (int c = 0; c < 6; c++)
                {
                    int* p = (int*)planes[c];
                    for (int i = 0; i < blockSamples; i++) p[i] = 0;
                }

                // Baseline (0 compensation)
                var noDsp = new DspParams(0.0, 0.0, NightModeLevel.Off);
                int baseOut = 0;
                for (int b = 0; b < blocks; b++) baseOut += resampler.ConvertAndPack(planes, blockSamples, noDsp).sampleCount;

                // Positive compensation (+1200 over 48000 -> should stretch output)
                bool posOk = resampler.SetCompensation(1200, 48000);
                int posRc = resampler.LastCompensationRc;
                int posOut = 0;
                for (int b = 0; b < blocks; b++) posOut += resampler.ConvertAndPack(planes, blockSamples, noDsp).sampleCount;

                // Negative compensation (-1200 over 48000 -> should compress output)
                bool negOk = resampler.SetCompensation(-1200, 48000);
                int negRc = resampler.LastCompensationRc;
                int negOut = 0;
                for (int b = 0; b < blocks; b++) negOut += resampler.ConvertAndPack(planes, blockSamples, noDsp).sampleCount;

                // Reset back to 0
                bool zeroOk = resampler.SetCompensation(0, 0);
                int zeroRc = resampler.LastCompensationRc;
                int inTotal = blockSamples * blocks;
                bool pass = posOk && negOk && zeroOk && posOut > inTotal + 400 && negOut < inTotal - 400;
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    ok = pass,
                    inTotal,
                    baseOut,
                    posOk,
                    posRc,
                    posOut,
                    negOk,
                    negRc,
                    negOut,
                    zeroOk,
                    zeroRc
                }));
                return pass ? 0 : 2;
            }
            finally
            {
                for (int c = 0; c < 6; c++) Marshal.FreeHGlobal(planes[c]);
            }
        }

        private static int RunProbe(string target)
        {
            try
            {
                using var dec = new AudioDecoder();
                dec.Open(target);
                var list = new List<object>();
                foreach (var t in dec.Tracks) list.Add(PlaybackSession.FormatTrack(t));
                Console.WriteLine(JsonSerializer.Serialize(new { ok = true, tracks = list }));
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = ex.Message }));
                return 2;
            }
        }

        private static int RunDumpPcm(string target, int trackOrd, int? outCh, bool stereo, double gainDb, int batchFrames, string? outPath)
        {
            using var dec = new AudioDecoder();
            using var resampler = new Resampler();
            dec.Open(target);
            var track = dec.SelectTrack(null, trackOrd);
            int targetCh = outCh ?? ((!stereo && track.Channels > 6) ? 8 : 6);
            long totalSamples = 0;
            long chunks = 0;

            using Stream outStream = !string.IsNullOrEmpty(outPath)
                ? new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536)
                : Console.OpenStandardOutput();
            while (dec.DecodeNext(resampler, stereo, targetCh, new DspParams(gainDb, 0.0, NightModeLevel.Off), 0.0, (buf, bytes, samples, pts, ptsEnd) =>
            {
                outStream.Write(buf, 0, bytes);
                totalSamples += samples;
                chunks++;
            }, minBatchSamples: batchFrames)) { }
            outStream.Flush();

            Console.Error.WriteLine($"[DUMP-PCM] codec={track.CodecName} sr={track.SampleRate} ch={track.Channels} -> outCh={targetCh} outSamples={totalSamples} chunks={chunks} batch={batchFrames}");
            return 0;
        }

        private static void RegisterEmergencyAlsaHooks(DaemonServer server)
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                DebugLog.RecordEvent("daemon", "process_exit");
                DebugLog.Flush();
                if (AlsaControl.IsRouteActive || AlsaControl.IsTvDspGuardEngaged || AlsaControl.IsTvDspDirty) AlsaControl.Restore();
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                DebugLog.WriteCrashLog("UnhandledException", e.ExceptionObject as Exception, e.ExceptionObject?.ToString());
                DebugLog.Flush();
                if (AlsaControl.IsRouteActive || AlsaControl.IsTvDspGuardEngaged || AlsaControl.IsTvDspDirty) AlsaControl.Restore();
            };
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = false;
                DebugLog.RecordEvent("daemon", "cancel_key");
                DebugLog.Flush();
                server.RequestShutdown();
                if (AlsaControl.IsRouteActive || AlsaControl.IsTvDspGuardEngaged || AlsaControl.IsTvDspDirty) AlsaControl.Restore();
            };
            try
            {
                PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    DebugLog.RecordEvent("daemon", "sigterm");
                    DebugLog.Flush();
                    server.RequestShutdown();
                    if (AlsaControl.IsRouteActive || AlsaControl.IsTvDspGuardEngaged || AlsaControl.IsTvDspDirty) AlsaControl.Restore();
                });
                PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
                {
                    ctx.Cancel = true;
                    DebugLog.RecordEvent("daemon", "sigint");
                    DebugLog.Flush();
                    server.RequestShutdown();
                    if (AlsaControl.IsRouteActive || AlsaControl.IsTvDspGuardEngaged || AlsaControl.IsTvDspDirty) AlsaControl.Restore();
                });
            }
            catch
            {
                // Ignore on non-POSIX hosts
            }
        }

        private static bool HasFlag(string[] args, string flag)
        {
            foreach (var a in args)
            {
                if (string.Equals(a, flag, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static string? GetArgValue(string[] args, string key)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], key, StringComparison.Ordinal)) return args[i + 1];
            }
            return null;
        }

        private sealed class ChunkedReadStream : Stream
        {
            private readonly byte[] _data;
            private readonly int _maxChunk;
            private int _pos;

            public ChunkedReadStream(byte[] data, int maxChunk)
            {
                _data = data;
                _maxChunk = Math.Max(1, maxChunk);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _data.Length;
            public override long Position { get => _pos; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_pos >= _data.Length) return 0;
                int n = Math.Min(Math.Min(count, _maxChunk), _data.Length - _pos);
                Buffer.BlockCopy(_data, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
