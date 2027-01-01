// Offline test only. No sound device, Tizen APIs, media files or network required.
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace AudioBridge.Experiments;

internal static class Verify
{
    const int N = Ac3Encoder.FrameSamples;
    const int Frames = 80;
    const int Delay = 256; // input overlap in samples
    static readonly int[] Frequencies = { 421, 823, 2461, 63, 4673, 10331 };

    static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidDataException(detail);
    }

    static void Reject(Action operation)
    {
        try { operation(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Bad input accepted");
    }

    static double Tone(int ch, int i) =>
        0.4 * Math.Sin(2 * Math.PI * Frequencies[ch] * i / Ac3Encoder.SampleRate);

    // Independent bitwise CRC-16, with the checksum included in each region.
    static int Crc(ReadOnlySpan<byte> region)
    {
        int value = 0;
        foreach (byte b in region)
        {
            value ^= b << 8;
            for (int bit = 0; bit < 8; bit++)
                value = ((value << 1) & 65535) ^ ((value & 32768) != 0 ? 0x8005 : 0);
        }
        return value;
    }

    static byte[] Encode(int kbps)
    {
        var encoder = new Ac3Encoder(kbps);
        int size = kbps == 448 ? 1792 : 2560;
        Check(encoder.FrameBytes == size, "Frame length");
        var dst = new byte[size];
        var pcm = new float[6][];
        for (int ch = 0; ch < 6; ch++) pcm[ch] = new float[N];

        Reject(() => encoder.EncodeInto(pcm, new byte[size - 1]));
        Reject(() => encoder.EncodeInto(new float[2][], dst));
        pcm[5] = new float[N - 1];
        Reject(() => encoder.EncodeInto(pcm, dst));
        pcm[5] = new float[N];

        using var stream = new MemoryStream(Frames * size);
        var random = new Random(37);
        for (int frame = 0; frame < Frames; frame++)
        {
            for (int ch = 0; ch < 6; ch++)
                for (int i = 0; i < N; i++)
                    pcm[ch][i] = (float)(frame < 32 ? Tone(ch, frame * N + i) :
                        frame < 40 ? 0 : random.NextDouble() * 2 - 1);
            // Exercise the reused-buffer path including trailing padding.
            Array.Fill(dst, (byte)0xff);
            encoder.EncodeInto(pcm, dst);
            Check(dst[0] == 0x0b && dst[1] == 0x77, "Sync word");
            Check(dst[4] == (kbps == 448 ? 30 : 36) && dst[5] == 64 && dst[6] == 0xe1,
                "Expected AC-3, 48 kHz, 3/2 + LFE");
            int split = size * 5 / 8;
            Check(Crc(dst.AsSpan(2, split - 2)) == 0 && Crc(dst.AsSpan(split)) == 0,
                $"CRC error in frame {frame}");
            stream.Write(dst, 0, size);
        }
        return stream.ToArray();
    }

    static async Task VerifyDecode(string ffmpeg, byte[] ac3)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = "-nostdin -v error -xerror -err_detect crccheck+explode -f ac3 -i pipe:0 -f f32le pipe:1",
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
        }) ?? throw new InvalidOperationException("Could not start FFmpeg");
        using var decoded = new MemoryStream();
        var drain = process.StandardOutput.BaseStream.CopyToAsync(decoded);
        using (var input = process.StandardInput.BaseStream)
            await input.WriteAsync(ac3, 0, ac3.Length);
        await drain;
        process.WaitForExit();
        Check(process.ExitCode == 0, "FFmpeg failed");
        Check(decoded.Length == Frames * N * 6 * sizeof(float), "Unexpected decoded sample count");
        byte[] bytes = decoded.GetBuffer();
        for (int ch = 0; ch < 6; ch++)
        {
            double error = 0, power = 0;
            for (int i = N; i < 30 * N; i++)
            {
                double expected = Tone(ch, i);
                double actual = BitConverter.ToSingle(bytes, ((i + Delay) * 6 + ch) * sizeof(float));
                double diff = expected - actual;
                error += diff * diff;
                power += expected * expected;
            }
            Check(error < power * 0.001, $"Channel {ch} signal, gain or alignment mismatch");
        }
        for (int i = 34 * N * 6; i < 39 * N * 6; i++)
            Check(BitConverter.ToSingle(bytes, i * sizeof(float)) == 0, "Nonzero silence");
    }

    static async Task Main()
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Test expects little endian floats");
        string ffmpeg = Environment.GetEnvironmentVariable("FFMPEG") ?? "ffmpeg";
        Reject(() => new Ac3Encoder(123));
        foreach (int rate in new[] { 448, 640 })
        {
            var stream = Encode(rate);
            await VerifyDecode(ffmpeg, stream);
            Console.WriteLine($"PASS {rate} kbit/s, {Frames} frames, CRC, FFmpeg, six channels, silence");
        }
    }
}
