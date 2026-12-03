using System;
using System.Collections.Generic;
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
                string? outPath = GetArgValue(args, "--out");
                return RunDumpPcm(dumpTarget, trackOrd, outCh, stereo, gainDb, outPath);
            }

            if (HasFlag(args, "--daemon"))
            {
                int port = int.TryParse(GetArgValue(args, "--port"), out int p) ? p : 18103;
                int idleTimeout = int.TryParse(GetArgValue(args, "--idle-timeout"), out int it) ? it : 60;

                NativeInterop.EnsureInitialized();
                var server = new DaemonServer(port, idleTimeout);
                RegisterEmergencyAlsaHooks(server);
                return server.Run();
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
            Console.WriteLine("{\"ok\":true,\"selfTest\":\"passed\"}");
            return 0;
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
                int baseOut = 0;
                for (int b = 0; b < blocks; b++) baseOut += resampler.ConvertAndPack(planes, blockSamples, 0.0).sampleCount;

                // Positive compensation (+1200 over 48000 -> should stretch output)
                bool posOk = resampler.SetCompensation(1200, 48000);
                int posRc = resampler.LastCompensationRc;
                int posOut = 0;
                for (int b = 0; b < blocks; b++) posOut += resampler.ConvertAndPack(planes, blockSamples, 0.0).sampleCount;

                // Negative compensation (-1200 over 48000 -> should compress output)
                bool negOk = resampler.SetCompensation(-1200, 48000);
                int negRc = resampler.LastCompensationRc;
                int negOut = 0;
                for (int b = 0; b < blocks; b++) negOut += resampler.ConvertAndPack(planes, blockSamples, 0.0).sampleCount;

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

        private static int RunDumpPcm(string target, int trackOrd, int? outCh, bool stereo, double gainDb, string? outPath)
        {
            using var dec = new AudioDecoder();
            using var resampler = new Resampler();
            dec.Open(target);
            var track = dec.SelectTrack(null, trackOrd);
            int targetCh = outCh ?? ((!stereo && track.Channels > 6) ? 8 : 6);
            long totalSamples = 0;

            using Stream outStream = !string.IsNullOrEmpty(outPath)
                ? new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read, 65536)
                : Console.OpenStandardOutput();
            while (dec.DecodeNext(resampler, stereo, targetCh, gainDb, 0.0, (buf, bytes, samples, pts, ptsEnd) =>
            {
                outStream.Write(buf, 0, bytes);
                totalSamples += samples;
            })) { }
            outStream.Flush();

            Console.Error.WriteLine($"[DUMP-PCM] codec={track.CodecName} sr={track.SampleRate} ch={track.Channels} -> outCh={targetCh} outSamples={totalSamples}");
            return 0;
        }

        private static void RegisterEmergencyAlsaHooks(DaemonServer server)
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { if (AlsaControl.IsRouteActive) AlsaControl.Restore(); };
            AppDomain.CurrentDomain.UnhandledException += (_, _) => { if (AlsaControl.IsRouteActive) AlsaControl.Restore(); };
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = false;
                server.RequestShutdown();
                if (AlsaControl.IsRouteActive) AlsaControl.Restore();
            };
            try
            {
                PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
                {
                    ctx.Cancel = true;
                    server.RequestShutdown();
                    if (AlsaControl.IsRouteActive) AlsaControl.Restore();
                });
                PosixSignalRegistration.Create(PosixSignal.SIGINT, ctx =>
                {
                    ctx.Cancel = true;
                    server.RequestShutdown();
                    if (AlsaControl.IsRouteActive) AlsaControl.Restore();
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
    }
}
