// AC-3 elementary stream, 3/2+LFE at 48 kHz (ETSI TS 102 366).
// This encoder is stateful. Make one instance per continuous PCM stream.
using System;
using System.Runtime.CompilerServices;

namespace AudioBridge.Experiments;

internal sealed class Ac3Encoder
{
    public const int FrameSamples = 1536, SampleRate = 48000, Channels = 6;
    const int Blocks = 6, FullBins = 217, LfeBins = 7, FullChannels = 5;
    const int AllBins = FullChannels * FullBins + LfeBins;
    readonly int frameSizeCode;
    public int FrameBytes { get; }
    static readonly int[] ChannelMap = { 0, 2, 1, 4, 5, 3 }; // AC-3 L,C,R,Ls,Rs,LFE
    static readonly float[] Window = MakeWindow();
    static readonly int[] Reverse = new int[128];
    static readonly float[] Cos = new float[64], Sin = new float[64],
                            RotateC = new float[128], RotateS = new float[128];
    static readonly int[] ForwardCrc = new int[256], ReverseCrc = new int[256];
    static readonly int[] First = new int[16];

    static Ac3Encoder()
    {
        for (int i = 0; i < 128; i++)
        {
            Reverse[i] = (Reverse[i >> 1] >> 1) | ((i & 1) << 6);
            double a = 2 * Math.PI * i / 128;
            if (i < 64)
            {
                Cos[i] = (float)Math.Cos(a);
                Sin[i] = (float)Math.Sin(a);
            }
            double phase = a / 4 + Math.PI / 2048;
            RotateC[i] = (float)Math.Cos(phase);
            RotateS[i] = (float)Math.Sin(phase);
        }
        for (int i = 0; i < 256; i++)
        {
            int f = i << 8, r = i;
            for (int k = 0; k < 8; k++)
            {
                f = ((f << 1) & 65535) ^ ((f & 32768) != 0 ? 0x8005 : 0);
                r = (r >> 1) ^ ((r & 1) != 0 ? 0xc002 : 0);
            }
            ForwardCrc[i] = f;
            ReverseCrc[i] = r;
        }
        for (int k = 1; k < Allocation.Length; k++)
            if (Allocation[k] != Allocation[k-1])
                First[Allocation[k]] = Origin + 8 * k;
    }

    // Long transform only. A 256-sample delay remains at the end of each stream.
    readonly float[] previous, windowed = new float[512],
                     real = new float[128], imaginary = new float[128];
    readonly float[] coefficients, peak;
    readonly int[] exponents, psd, keys;
    readonly float[] scales;
    readonly Word[] plan;
    readonly int[] power = new int[50];
    // Trial offsets are 1..1023, BAP transitions span indices 1..55.
    // Keep one bucket below the first reachable threshold and saturate the top.
    const int Origin = 1024 - 8;
    readonly int[] suffix = new int[Origin + 8 * 55];
    int overhead;

    // 48 kHz column of the AC-3 frame size table, in bytes.
    public Ac3Encoder(int bitrateKbps)
    {
        (FrameBytes, frameSizeCode) = bitrateKbps switch
        {
            448 => (1792, 30),
            640 => (2560, 36),
            _ => throw new ArgumentOutOfRangeException(nameof(bitrateKbps))
        };
        previous = new float[Channels * 256];
        coefficients = new float[Blocks * AllBins];
        peak = new float[AllBins];
        exponents = new int[AllBins];
        psd = new int[AllBins];
        keys = new int[AllBins];
        scales = new float[AllBins];
        plan = new Word[AllBins];
    }

    /// <summary>
    /// Encode 32 ms of normalized, planar FL FR FC LFE SL SR samples.
    /// The caller supplies band-limited LFE and owns both buffers.
    /// </summary>
    public void EncodeInto(float[][] samples, byte[] destination)
    {
        if (destination == null || destination.Length != FrameBytes)
            throw new ArgumentException($"Expected {FrameBytes} output bytes", nameof(destination));
        if (samples == null || samples.Length != Channels)
            throw new ArgumentException($"Expected {Channels} PCM planes", nameof(samples));
        foreach (var channel in samples)
            if (channel == null || channel.Length != FrameSamples)
                throw new ArgumentException("Expected 1536 samples per plane", nameof(samples));

        Array.Clear(peak, 0, AllBins);
        Array.Clear(suffix, 0, suffix.Length);
        for (int ch = 0; ch < Channels; ch++)
        {
            int start = ch * FullBins;
            int count = ch < FullChannels ? FullBins : LfeBins;
            for (int b = 0; b < Blocks; b++)
                Transform(samples[ChannelMap[ch]], ch, b, start, count);
            MakeExponents(start, count);
            MakeMask(start, count);
        }

        // All six blocks reuse one set of exponents and allocation parameters.
        // Header field lengths only depend on this encoder's fixed profile.
        var bits = new Writer(destination);
        if (overhead == 0)
        {
            Header(ref bits);
            BlockHeader(ref bits, true, 0);
            for (int b = 1; b < Blocks; b++) BlockHeader(ref bits, false, 0);
            overhead = bits.Position + 18; // auxdatae, crcrsv, crc2
            bits.Rewind();
        }
        int total = 0;
        for (int k = suffix.Length - 1; k >= 0; k--)
            suffix[k] = total += suffix[k];
        int budget = (FrameBytes * 8 - overhead) / Blocks;
        int offset = 0;
        for (int step = 512; step != 0; step >>= 1)
            if (BitCost(offset + step) <= budget)
                offset += step;
        int cost = offset == 0 ? 0 : BitCost(offset);
        int words = PlanWords(offset);
        Header(ref bits);
        for (int b = 0; b < Blocks; b++)
        {
            BlockHeader(ref bits, b == 0, offset);
            Mantissas(ref bits, b, words);
        }
        if (bits.Position != overhead - 18 + Blocks * cost || bits.Position > FrameBytes * 8 - 18)
            throw new InvalidOperationException("AC-3 bit allocation mismatch");
        bits.Flush();
        Checksums(bits.Data);
    }

    static float[] MakeWindow()
    {
        // Kaiser-Bessel-derived, alpha=5. I0(x) = sum (x²/4)^k / (k!)².
        double[] sum = new double[257];
        for (int i = 0; i <= 256; i++)
        {
            double u = (i - 128) / 128.0;
            double square = 6.25 * Math.PI * Math.PI * (1 - u * u);
            double v = i == 0 ? 1 : sum[i-1] + 1;
            double term = 1;
            for (int k = 1; k <= 40; k++)
            {
                term *= square / (k * k);
                v += term;
            }
            sum[i] = v;
        }
        float[] w = new float[512];
        for (int i = 0; i < 256; i++)
            w[i] = w[511-i] = (float)Math.Sqrt(sum[i] / sum[256]);
        return w;
    }

    void Transform(float[] channel, int ch, int b, int start, int count)
    {
        var w = windowed;
        var last = previous;
        int overlap = ch * 256, input = b * 256;
        for (int i = 0; i < 256; i++)
        {
            float s = channel[input+i];
            if (!(s >= -1f && s <= 1f))
                s = float.IsFinite(s) ? (s < 0 ? -1f : 1f) : 0f;
            w[i] = last[overlap+i] * Window[i];
            w[i+256] = s * Window[i+256];
            last[overlap+i] = s;
        }

        // Fold the MDCT into DCT-IV and rotate both halves together. In
        // bit-reversed order i and i+64 are adjacent. Their first FFT
        // butterfly has unit twiddle, so it needs no further multiplication.
        var re = real;
        var im = imaginary;
        for (int i = 0; i < 64; i++)
        {
            int p = i * 2;
            float x = -w[383-p] - w[384+p], y = w[127-p] - w[128+p];
            float r0 = x * RotateC[i] + y * RotateS[i];
            float s0 = x * RotateS[i] - y * RotateC[i];
            x = w[p] - w[255-p];
            y = -w[256+p] - w[511-p];
            float r1 = x * RotateC[i+64] + y * RotateS[i+64];
            float s1 = x * RotateS[i+64] - y * RotateC[i+64];
            int j = Reverse[i];
            re[j] = r0 + r1;
            im[j] = s0 + s1;
            re[j+1] = r0 - r1;
            im[j+1] = s0 - s1;
        }
        for (int half = 2, stride = 32; half <= 64; half *= 2, stride >>= 1)
        {
            for (int first = 0; first < 128; first += 2 * half)
            {
                int angle = 0;
                for (int i = first; i < first + half; i++, angle += stride)
                {
                    int j = i + half;
                    float u = re[j], v = im[j], r = re[i], s = im[i];
                    float x = u * Cos[angle] - v * Sin[angle];
                    float y = u * Sin[angle] + v * Cos[angle];
                    re[j] = r - x;
                    im[j] = s - y;
                    re[i] = r + x;
                    im[i] = s + y;
                }
            }
        }
        int dest = b * AllBins + start;
        // Even bins advance from the front of the transform, odd bins from
        // the back. Both channel types have an odd number of bins.
        for (int i = 0, j = 0; i < count; i += 2, j++)
        {
            float v = (re[j] * RotateC[j] - im[j] * RotateS[j]) * (-1f / 256);
            coefficients[dest+i] = v;
            if (Math.Abs(v) > peak[start+i]) peak[start+i] = Math.Abs(v);
        }
        for (int i = 1, j = 127; i < count; i += 2, j--)
        {
            float v = (re[j] * RotateS[j] + im[j] * RotateC[j]) * (-1f / 256);
            coefficients[dest+i] = v;
            if (Math.Abs(v) > peak[start+i]) peak[start+i] = Math.Abs(v);
        }
    }

    void MakeExponents(int start, int count)
    {
        int end = start + count;
        for (int i = start; i < end; i++)
        {
            // ceil(log2(peak)) via IEEE exponent, with a small guard for exact powers of two.
            int e = 126 - (BitConverter.SingleToInt32Bits(peak[i]) >> 23);
            int limit = i == start ? 15 : Math.Min(24, exponents[i-1] + 2);
            exponents[i] = Math.Clamp(e, 0, limit);
        }
        for (int i = end-2; i >= start; i--)
            exponents[i] = Math.Min(exponents[i], exponents[i+1] + 2);
        for (int i = start; i < end; i++)
            psd[i] = 3072 - 128 * exponents[i];
    }

    // Bit allocation, TS 102 366 §6.2: 48 kHz, no coupling or delta allocation.
    // Codes sdecay/fdecay/sgain/dbpb/floor/fgain = 2/1/1/3/7/4.
    void MakeMask(int start, int count)
    {
        int bands = 0;
        while (Band[bands] < count)
        {
            int i = start + Band[bands];
            int end = start + Math.Min(count, Band[bands+1]);
            int p = psd[i++];
            for (; i < end; i++)
            {
                int index = Math.Min(255, Math.Abs(p - psd[i]) / 2);
                p = Math.Max(p, psd[i]) + LogAdd[index];
            }
            power[bands++] = p;
        }
        int low = 0, fast = 0, slow = 0;
        bool decay = false;
        for (int b = 0; b < bands; b++)
        {
            int p = power[b];
            if (b >= 22) low = 0;
            else if (b >= 20) low = Math.Max(0, low-128);
            else if (b+1 < bands)
            {
                if (power[b+1] == p+256) low = b < 7 ? 384 : 320;
                else if (power[b+1] < p) low = Math.Max(0, low-64);
            }
            int excite;
            if (!decay && b < 7)
            {
                fast = p - 640;
                slow = p - 1240;
                excite = fast - low;
                decay = b >= 2 && b+1 < bands && power[b+1] >= p;
            }
            else
            {
                fast = Math.Max(fast - 83, p - 640);
                slow = Math.Max(slow - 19, p - 1240);
                excite = Math.Max(fast - low, slow);
            }
            int threshold = Math.Max(Hearing[b], excite + Math.Max(0, 2816 - p) / 4);
            int end = start + Math.Min(count, Band[b+1]);
            for (int i = start + Band[b]; i < end; i++)
            {
                // psd is divisible by 32. Subtracting the rounded-down mask
                // therefore rounds the difference up. Zero mask saturates BAP.
                // index = floor((psd-threshold-4*240+31+4*offset)/32).
                int key = Origin + ((psd[i] - threshold - 4*240 + 31) >> 2);
                keys[i] = key;
                suffix[Math.Clamp(key, 0, suffix.Length-1)]++;
            }
        }
    }

    // Count each allocation class from its two boundaries. Groups can
    // straddle channel boundaries and round up only once per block.
    int BitCost(int offset)
    {
        int higher = 0, cost = 0;
        for (int n = 15; n != 0; n--)
        {
            int current = suffix[First[n] - offset];
            int amount = current - higher;
            higher = current;
            if (n == 1 || n == 2) amount = (amount+2)/3;
            else if (n == 4) amount = (amount+1)/2;
            cost += amount * Width[n];
        }
        return cost;
    }

    void Header(ref Writer w)
    {
        w.Put(16, 0x0b77);
        w.Put(16, 0);
        w.Put(8, frameSizeCode);
        w.Put(8, 8 << 3); // bsid=8, bsmod=0
        w.Put(8, 0xe1); // 3/2, -3 dB center and surround downmix, LFE
        w.Put(5, 31);
        w.Put(8, 0);
    }

    void BlockHeader(ref Writer w, bool first, int offset)
    {
        w.Put(2 * FullChannels + 1, 0); // long blocks, no dither or compression
        if (!first)
        {
            w.Put(16, 0); // reuse coupling, exponents, bit allocation and SNR
            return;
        }
        w.Put(2, 2);
        w.Put(11, 0x2ab); // 01 01 01 01 01 1 (D15)
        for (int c = 0; c < FullChannels; c++) w.Put(6, (FullBins - 73) / 3);
        for (int c = 0; c < Channels; c++)
        {
            int start = c * FullBins, end = start + (c < FullChannels ? FullBins : LfeBins);
            w.Put(4, exponents[start]);
            for (int i = start+1; i < end; i += 3)
            {
                int digit = 0;
                for (int j = i; j < i+3; j++)
                    digit = digit * 5 + 2 + exponents[j] - exponents[j-1];
                w.Put(7, digit);
            }
            if (c < FullChannels) w.Put(2, 0);
        }
        w.Put(1, 1);
        w.Put(2, 2); w.Put(2, 1); w.Put(2, 1); w.Put(2, 3); w.Put(3, 7);
        w.Put(1, 1); w.Put(6, offset >> 4);
        for (int c = 0; c < Channels; c++)
        {
            w.Put(4, offset & 15);
            w.Put(3, 4);
        }
        w.Put(2, 0);
    }

    // Each entry describes one emitted word in bitstream order. Even the
    // 5.1 profile has only 1092 bins. A missing group member is digit zero.
    struct Word
    {
        public short Bin, Second, Third;
        public byte Bits, Radix;
    }

    int PlanWords(int offset)
    {
        if (offset == 0) return 0;
        Span<int> open = stackalloc int[5];
        open.Fill(-1);
        int words = 0;
        for (int i = 0; i < AllBins; i++)
        {
            int n = Allocation[Math.Clamp((keys[i] - Origin + offset) >> 3, 0, 63)];
            if (n == 0) continue;
            scales[i] = 1 << exponents[i];
            if (n == 1 || n == 2 || n == 4)
            {
                if (open[n] >= 0)
                {
                    ref Word group = ref plan[open[n]];
                    if (group.Second < 0) group.Second = (short)i;
                    else group.Third = (short)i;
                    if (n == 4 || group.Third >= 0) open[n] = -1;
                    continue;
                }
                open[n] = words;
            }
            plan[words++] = new Word {
                Bin = (short)i, Second = -1, Third = -1,
                Bits = (byte)Width[n], Radix = (byte)(n <= 5 ? Levels[n] : 0)
            };
        }
        return words;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Digit(float v, int radix)
        => Math.Clamp((int)((v+1) * (0.5f * radix)), 0, radix-1);

    void Mantissas(ref Writer w, int block, int words)
    {
        int start = block * AllBins;
        for (int i = 0; i < words; i++)
        {
            ref Word word = ref plan[i];
            int bin = word.Bin, width = word.Bits, radix = word.Radix;
            float v = coefficients[start + bin] * scales[bin];
            int value;
            if (radix == 0)
            {
                int bias = 1 << (width-1);
                value = Math.Clamp((int)MathF.Round(v * bias), -bias, bias-1);
            }
            else
            {
                value = Digit(v, radix);
                // Levels 3 and 5 pack triples, 11 packs pairs.
                if (radix <= 5 || radix == 11)
                {
                    int j = word.Second;
                    value *= radix;
                    if (j >= 0) value += Digit(coefficients[start+j] * scales[j], radix);
                    if (radix != 11)
                    {
                        j = word.Third;
                        value *= radix;
                        if (j >= 0) value += Digit(coefficients[start+j] * scales[j], radix);
                    }
                }
            }
            w.Put(width, value);
        }
    }

    struct Writer
    {
        public readonly byte[] Data;
        public Writer(byte[] data) { Data = data; Position = 0; cache = 0; }
        public int Position;
        uint cache;
        public void Rewind() { Position = 0; cache = 0; }
        public void Flush()
        {
            int pending = Position & 7;
            if (pending != 0) Data[Position >> 3] = (byte)(cache << (8-pending));
            // Pad unused bits, auxdata and crcrsv even on a recycled buffer.
            int used = (Position+7) >> 3;
            Array.Clear(Data, used, Data.Length-used);
        }
        // All fields are at most 16 bits. Keep the low 0..7 bits for the
        // next field, masking the high bits of negative quantized samples.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Put(int width, int value)
        {
            int pos = Position, length = (pos & 7) + width;
            uint v = (cache << width) | ((uint)value & ((1u << width)-1));
            cache = v;
            Position = pos + width;
            if (length >= 8)
            {
                int index = pos >> 3;
                Data[index] = (byte)(v >> (length-8));
                if (length >= 16) Data[index+1] = (byte)(v >> (length-16));
            }
        }
    }

    static void Checksums(byte[] data)
    {
        // CRC-16, x^16+x^15+x^2+1. The first checksum precedes its data.
        int crc = 0;
        int firstEnd = data.Length * 5 / 8;
        for (int i = firstEnd-1; i >= 2; i--)
            crc = (crc >> 8) ^ ReverseCrc[crc & 255] ^ (data[i] << 8);
        data[2] = (byte)(crc >> 8);
        data[3] = (byte)crc;
        crc = 0;
        for (int i = firstEnd; i < data.Length-2; i++)
            crc = ((crc << 8) & 65535) ^ ForwardCrc[(crc >> 8) ^ data[i]];
        if (crc == 0x0b77)
        {
            data[data.Length-3] |= 1;
            crc ^= 0x8005;
        }
        data[data.Length-2] = (byte)(crc >> 8);
        data[data.Length-1] = (byte)crc;
    }

    static readonly int[] Width = { 0,5,7,3,7,4,5,6,7,8,9,10,11,12,14,16 };
    static readonly int[] Levels = { 0,3,5,7,11,15 };
    // Standardized TS 102 366 tables, 48 kHz column, cross-checked against
    // FFmpeg n7.1 libavcodec/ac3.c and libavcodec/ac3tab.c.
    static readonly int[] Band = {
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 31, 34, 37,
        40, 43, 46, 49, 55, 61, 67, 73, 79, 85, 97, 109, 121, 133, 157, 181,
        205, 229, 253
    };
    static readonly int[] Hearing = {
        1232, 1232, 1088, 1024, 992, 960, 944, 944, 928, 928, 928, 928, 928, 912, 912, 912,
        896, 896, 880, 880, 864, 864, 848, 848, 832, 832, 816, 800, 784, 768, 752, 752,
        752, 752, 768, 784, 832, 912, 992, 1056, 1120, 1168, 1184, 1120, 1088, 1088, 1312, 2048,
        2112, 2112
    };
    static readonly int[] Allocation = {
        0, 1, 1, 1, 1, 1, 2, 2, 3, 3, 3, 4, 4, 5, 5, 6,
        6, 6, 6, 7, 7, 7, 7, 8, 8, 8, 8, 9, 9, 9, 9, 10,
        10, 10, 10, 11, 11, 11, 11, 12, 12, 12, 12, 13, 13, 13, 13, 14,
        14, 14, 14, 14, 14, 14, 14, 15, 15, 15, 15, 15, 15, 15, 15, 15
    };
    static readonly int[] LogAdd = {
        64, 63, 62, 61, 60, 59, 58, 57, 56, 55, 54, 53, 52, 52, 51, 50,
        49, 48, 47, 47, 46, 45, 44, 44, 43, 42, 41, 41, 40, 39, 38, 38,
        37, 36, 36, 35, 35, 34, 33, 33, 32, 32, 31, 30, 30, 29, 29, 28,
        28, 27, 27, 26, 26, 25, 25, 24, 24, 23, 23, 22, 22, 21, 21, 21,
        20, 20, 19, 19, 19, 18, 18, 18, 17, 17, 17, 16, 16, 16, 15, 15,
        15, 14, 14, 14, 13, 13, 13, 13, 12, 12, 12, 12, 11, 11, 11, 11,
        10, 10, 10, 10, 10, 9, 9, 9, 9, 9, 8, 8, 8, 8, 8, 8,
        7, 7, 7, 7, 7, 7, 6, 6, 6, 6, 6, 6, 6, 6, 5, 5,
        5, 5, 5, 5, 5, 5, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4,
        4, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 2,
        2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
        2, 2, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
        1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
    };
}
