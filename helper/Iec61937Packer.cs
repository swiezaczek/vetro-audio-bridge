using System.Buffers.Binary;

namespace AudioBridge;

public enum Iec61937Codec : uint
{
    Unknown = 0,
    TrueHdMat = 1,
    DtsHdHbr = 2,
}

/// <summary>
/// Zero-allocation (Span&lt;byte&gt;, 0 B GC in hot loop) IEC-61937 HBR packetizer for Samsung PontusM:
/// 1) Dolby TrueHD-in-MAT 2.0 (Pc=0x0016, Pd=0xEFF0, 61,440 B frames, BE16 for V2b TDSP0 or LE16 for S/PDIF/eARC)
/// 2) DTS-HD MA / DTS:X HBR (Pc=0x0411, 12-byte DTS-HD header + Core 0x7FFE8001 + ExSS 0x64582025, 32,768 B burst)
/// 3) IEC-61937 Pause Burst generator (Pc=0x0003) for glitch-free pause/seek transitions.
/// </summary>
public sealed class Iec61937Packer
{
    public const int MatFrameBytes       = 61440; // 0xF000 (exact 1/30 of PontusM 0x1c2000 ring)
    public const int MatPayloadBytes     = 61424; // 0xEFF0 (Pd in bytes, matches FFmpeg spdifenc.c)
    public const int MatMiddleOffset     = 30708; // offset within MAT payload (frame offset 30716)
    public const int MatEndOffset        = 61408; // offset within MAT payload (frame offset 61416)
    public const int DtsHdHbrBurstBytes  = 32768; // 0x8000 (8x HBR 768 kHz, subtype 4)

    public const ushort IecPa = 0xF872;
    public const ushort IecPb = 0x4E1F;
    public const ushort IecPcPause = 0x0003;
    public const ushort IecPcTrueHdMat = 0x0016;
    public const ushort IecPcDtsHdBase = 0x0011;

    // Exact FFmpeg spdifenc.c MAT 2.0 framing markers (BE16 canonical byte order)
    private static readonly byte[] MatStartCode =
    {
        0x07, 0x9E, 0x00, 0x03, 0x84, 0x01, 0x01, 0x01, 0x80, 0x00,
        0x56, 0xA5, 0x3B, 0xF4, 0x81, 0x83, 0x49, 0x80, 0x77, 0xE0
    };

    private static readonly byte[] MatMiddleCode =
    {
        0xC3, 0xC1, 0x42, 0x49, 0x3B, 0xFA, 0x82, 0x83, 0x49, 0x80, 0x77, 0xE0
    };

    private static readonly byte[] MatEndCode =
    {
        0xC3, 0xC2, 0xC0, 0xC4, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x97, 0x11
    };

    // Exact IEC-61937-5 / FFmpeg 12-byte DTS-HD sync header prefix (followed by 2-byte BE payload length)
    private static readonly byte[] DtsHdSyncPrefix =
    {
        0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFE, 0xFE
    };

    // TrueHD MAT 2.0 stateful accumulator (zero allocations after construction)
    private readonly byte[] _matBuf = new byte[MatFrameBytes];
    private int _matPos;             // write cursor inside MAT payload [0 .. MatPayloadBytes]
    private int _matAuCount;         // AUs accumulated in current MAT frame
    private ushort _prevInputTiming; // previous TrueHD input_timing field
    private int _prevAuLen;          // byte length of previous TrueHD AU for accurate input_timing delta pacing
    private bool _hasPrevTiming;
    private int _detectedSampleRate = 48000;
    private int _ausPerMatFrame = 24; // 24 @ 48 kHz, 48 @ 96 kHz, 96 @ 192 kHz

    // DTS-HD HBR accumulator
    private readonly byte[] _dtsBuf = new byte[DtsHdHbrBurstBytes];

    public int DetectedSampleRate => _detectedSampleRate;
    public int AusPerMatFrame => _ausPerMatFrame;

    public void Reset()
    {
        _matPos = 0;
        _matAuCount = 0;
        _prevInputTiming = 0;
        _prevAuLen = 0;
        _hasPrevTiming = false;
        _detectedSampleRate = 48000;
        _ausPerMatFrame = 24;
    }

    /// <summary>
    /// Inspects a TrueHD Access Unit for major sync (0xF8726FBA) and extracts exact sample rate (48000/96000/192000/44100/88200/176400).
    /// Returns true if a major sync was found.
    /// </summary>
    public static bool TryParseTrueHdMajorSync(ReadOnlySpan<byte> au, out int sampleRate, out int auLengthBytes)
    {
        sampleRate = 0;
        auLengthBytes = 0;
        if (au.Length < 12) return false;
        auLengthBytes = (((au[0] & 0x0F) << 8) | au[1]) * 2;
        if (au[4] != 0xF8 || au[5] != 0x72 || au[6] != 0x6F || au[7] != 0xBA)
            return false;
        // Format info byte at au[8]: high nibble = ratebits (0=48k, 1=96k, 2=192k, 8=44.1k, 9=88.2k, 10=176.4k)
        int rateBits = (au[8] >> 4) & 0x0F;
        sampleRate = rateBits switch
        {
            0 => 48000,
            1 => 96000,
            2 => 192000,
            8 => 44100,
            9 => 88200,
            10 => 176400,
            _ => 0
        };
        return sampleRate > 0;
    }

    /// <summary>
    /// Feeds one complete TrueHD Access Unit (starting with 4-byte AU header: length + input_timing) into the MAT 2.0 packer.
    /// When a complete 61,440 B MAT frame is ready, writes it into <paramref name="outFrame"/> (must be >= 61,440 B)
    /// in either BE16 (for PontusM TDSP0 V2b) or LE16 (standard FFmpeg S/PDIF byte order) and returns true.
    /// Zero heap allocations.
    /// </summary>
    public bool FeedTrueHdAccessUnit(ReadOnlySpan<byte> au, Span<byte> outFrame, bool bigEndian16)
    {
        if (au.Length < 4 || au.Length > 4096) return false;
        if (outFrame.Length < MatFrameBytes)
            throw new ArgumentException("outFrame must be at least 61440 bytes", nameof(outFrame));

        if (TryParseTrueHdMajorSync(au, out int sr, out _))
        {
            _detectedSampleRate = sr;
            _ausPerMatFrame = sr switch
            {
                >= 176400 => 96,
                >= 88200 => 48,
                _ => 24
            };
        }

        ushort inputTiming = BinaryPrimitives.ReadUInt16BigEndian(au.Slice(2, 2));
        bool emitted = false;

        int halfCount = _ausPerMatFrame / 2;
        if (_matAuCount == 0)
        {
            BeginNewMatFrame();
        }
        else if (_matAuCount == halfCount)
        {
            if (_matPos <= MatMiddleOffset)
            {
                // Place exact MAT middle code at payload offset 30708 (frame offset 30716)
                MatMiddleCode.AsSpan().CopyTo(_matBuf.AsSpan(8 + MatMiddleOffset, MatMiddleCode.Length));
                _matPos = MatMiddleOffset + MatMiddleCode.Length;
            }
        }
        else if (_hasPrevTiming)
        {
            // FFmpeg spdifenc.c pacing: 64 bytes per tick at 48 kHz (32 @ 96 kHz, 16 @ 192 kHz)
            int ticks = (ushort)(inputTiming - _prevInputTiming);
            int bytesPerTick = _detectedSampleRate >= 176400 ? 16 : (_detectedSampleRate >= 88200 ? 32 : 64);
            int desiredDelta = ticks * bytesPerTick;
            // Clamp unreasonable timing jumps (discont/seek) to tight packing
            if (desiredDelta > 0 && desiredDelta < 4096)
            {
                int pad = desiredDelta - _prevAuLen;
                if (pad > 0)
                {
                    int avail = GetCurrentHalfRemaining();
                    if (pad > avail) pad = avail;
                    if (pad > 0) _matPos += pad;
                }
            }
        }
        _prevInputTiming = inputTiming;
        _prevAuLen = au.Length;
        _hasPrevTiming = true;

        int maxWriteEnd = _matAuCount < halfCount ? MatMiddleOffset : MatEndOffset;
        int copyLen = au.Length;
        if (_matPos + copyLen > maxWriteEnd)
        {
            // If first half overflowed slightly, spill across middle code into second half cleanly
            if (_matAuCount < halfCount && _matPos <= MatMiddleOffset)
            {
                MatMiddleCode.AsSpan().CopyTo(_matBuf.AsSpan(8 + MatMiddleOffset, MatMiddleCode.Length));
                _matPos = MatMiddleOffset + MatMiddleCode.Length;
                maxWriteEnd = MatEndOffset;
            }
            if (_matPos + copyLen > maxWriteEnd)
                copyLen = Math.Max(0, maxWriteEnd - _matPos);
        }

        if (copyLen > 0)
        {
            au.Slice(0, copyLen).CopyTo(_matBuf.AsSpan(8 + _matPos, copyLen));
            _matPos += copyLen;
        }
        _matAuCount++;

        if (_matAuCount >= _ausPerMatFrame)
        {
            FinalizeMatFrame(outFrame, bigEndian16);
            _matAuCount = 0;
            _matPos = 0;
            emitted = true;
        }
        return emitted;
    }

    /// <summary>
    /// Flushes any partially accumulated TrueHD MAT frame (e.g. at EOS) into <paramref name="outFrame"/>.
    /// </summary>
    public bool FlushMatFrame(Span<byte> outFrame, bool bigEndian16)
    {
        if (_matAuCount == 0) return false;
        if (outFrame.Length < MatFrameBytes)
            throw new ArgumentException("outFrame must be at least 61440 bytes", nameof(outFrame));
        FinalizeMatFrame(outFrame, bigEndian16);
        _matAuCount = 0;
        _matPos = 0;
        return true;
    }

    private void BeginNewMatFrame()
    {
        Array.Clear(_matBuf, 0, MatFrameBytes);
        // IEC-61937 8-byte preamble in BE16 order
        BinaryPrimitives.WriteUInt16BigEndian(_matBuf.AsSpan(0, 2), IecPa);
        BinaryPrimitives.WriteUInt16BigEndian(_matBuf.AsSpan(2, 2), IecPb);
        BinaryPrimitives.WriteUInt16BigEndian(_matBuf.AsSpan(4, 2), IecPcTrueHdMat);
        BinaryPrimitives.WriteUInt16BigEndian(_matBuf.AsSpan(6, 2), MatPayloadBytes);
        // 20-byte MAT 2.0 start header at payload offset 0 (frame offset 8)
        MatStartCode.AsSpan().CopyTo(_matBuf.AsSpan(8, MatStartCode.Length));
        _matPos = MatStartCode.Length;
    }

    private int GetCurrentHalfRemaining()
    {
        int halfCount = _ausPerMatFrame / 2;
        int limit = _matAuCount < halfCount ? MatMiddleOffset : MatEndOffset;
        return Math.Max(0, limit - _matPos);
    }

    private void FinalizeMatFrame(Span<byte> outFrame, bool bigEndian16)
    {
        // Ensure MAT middle code is always present at payload offset 30708
        if (_matPos <= MatMiddleOffset)
            MatMiddleCode.AsSpan().CopyTo(_matBuf.AsSpan(8 + MatMiddleOffset, MatMiddleCode.Length));
        // Always write 16-byte MAT end code at payload offset 61408 (frame offset 61416..61431)
        MatEndCode.AsSpan().CopyTo(_matBuf.AsSpan(8 + MatEndOffset, MatEndCode.Length));

        if (bigEndian16)
        {
            _matBuf.AsSpan(0, MatFrameBytes).CopyTo(outFrame);
        }
        else
        {
            Swap16Copy(_matBuf.AsSpan(0, MatFrameBytes), outFrame.Slice(0, MatFrameBytes));
        }
    }

    /// <summary>
    /// Parses a DTS / DTS-HD MA / DTS:X frame (Core 0x7FFE8001 and/or ExSS 0x64582025) to extract total frame bytes.
    /// </summary>
    public static bool TryParseDtsHdFrame(ReadOnlySpan<byte> es, out int coreBytes, out int exssBytes, out int totalBytes)
    {
        coreBytes = 0;
        exssBytes = 0;
        totalBytes = 0;
        if (es.Length < 12) return false;

        int pos = 0;
        uint sync = BinaryPrimitives.ReadUInt32BigEndian(es.Slice(0, 4));
        if (sync == 0x7FFE8001u)
        {
            // DCA Core header: FSIZE is 14 bits at bit offset 46..59 (bytes 5..7)
            // byte[5] bits 1..0, byte[6] bits 7..0, byte[7] bits 7..4 -> 14-bit value + 1 = core frame bytes
            int fsize = (((es[5] & 0x03) << 12) | (es[6] << 4) | ((es[7] >> 4) & 0x0F)) + 1;
            if (fsize < 96 || fsize > es.Length)
                return false;
            coreBytes = fsize;
            pos = fsize;
        }

        if (pos + 10 <= es.Length && BinaryPrimitives.ReadUInt32BigEndian(es.Slice(pos, 4)) == 0x64582025u)
        {
            // ExSS header (ETSI TS 102 114):
            // byte[5] bit 5 = bBlownUpHeader (1 => 20-bit nExtSSSize, 0 => 16-bit nExtSSSize)
            bool blownUp = (es[pos + 5] & 0x20) != 0;
            int nExtSize;
            if (blownUp)
            {
                // Header bits: sync(32)+user(8)+idx(2)+blownup(1)+hdrsize(12)+extsssize(20)
                // hdrsize is bits 43..54, extsssize is bits 55..74
                uint w = BinaryPrimitives.ReadUInt32BigEndian(es.Slice(pos + 6, 4));
                nExtSize = (int)(((w >> 5) & 0xFFFFFu) + 1u);
            }
            else
            {
                // hdrsize(8) bits 43..50, extsssize(16) bits 51..66
                uint w = BinaryPrimitives.ReadUInt32BigEndian(es.Slice(pos + 6, 4));
                nExtSize = (int)(((w >> 13) & 0xFFFFu) + 1u);
            }
            if (nExtSize >= 16 && pos + nExtSize <= es.Length)
            {
                exssBytes = nExtSize;
                pos += nExtSize;
            }
            else
            {
                exssBytes = es.Length - pos;
                pos = es.Length;
            }
        }

        if (pos == 0) return false;
        totalBytes = pos;
        return true;
    }

    /// <summary>
    /// Packs a DTS-HD MA / DTS:X frame (Core + ExSS) into an IEC-61937 HBR burst (Pc=0x0411, 32,768 B burst period
    /// or caller-specified 4-byte-aligned burst size >= 32,768 B, e.g. 32,768 B or 61,440 B).
    /// Zero heap allocations.
    /// </summary>
    public int PackDtsHdHbr(ReadOnlySpan<byte> dtsFrame, Span<byte> outBurst, bool bigEndian16, int burstBytes = DtsHdHbrBurstBytes)
    {
        if (dtsFrame.Length == 0) return 0;
        if (burstBytes < DtsHdHbrBurstBytes || (burstBytes & 3) != 0 || outBurst.Length < burstBytes)
            throw new ArgumentException("outBurst too small or unaligned", nameof(outBurst));

        int maxPayload = DtsHdHbrBurstBytes - 8 - 12; // 32748 B max per IEC-61937 HBR burst
        int frameLen = Math.Min(dtsFrame.Length, maxPayload);
        int paddedFrameLen = (frameLen + 1) & ~1;
        int pdBytes = 12 + paddedFrameLen;

        // Subtype 4 (bits 12..8 = 4) for 768 kHz HBR 8x (32768 B period)
        ushort pc = (ushort)(IecPcDtsHdBase | (4 << 8)); // 0x0411

        Array.Clear(_dtsBuf, 0, DtsHdHbrBurstBytes);
        BinaryPrimitives.WriteUInt16BigEndian(_dtsBuf.AsSpan(0, 2), IecPa);
        BinaryPrimitives.WriteUInt16BigEndian(_dtsBuf.AsSpan(2, 2), IecPb);
        BinaryPrimitives.WriteUInt16BigEndian(_dtsBuf.AsSpan(4, 2), pc);
        BinaryPrimitives.WriteUInt16BigEndian(_dtsBuf.AsSpan(6, 2), (ushort)pdBytes);

        // 12-byte DTS-HD sync header: 01 00 00 00 00 00 00 00 FE FE <len_be16>
        DtsHdSyncPrefix.AsSpan().CopyTo(_dtsBuf.AsSpan(8, 10));
        BinaryPrimitives.WriteUInt16BigEndian(_dtsBuf.AsSpan(18, 2), (ushort)frameLen);
        dtsFrame.Slice(0, frameLen).CopyTo(_dtsBuf.AsSpan(20, frameLen));

        if (bigEndian16)
        {
            _dtsBuf.AsSpan(0, DtsHdHbrBurstBytes).CopyTo(outBurst);
        }
        else
        {
            Swap16Copy(_dtsBuf.AsSpan(0, DtsHdHbrBurstBytes), outBurst.Slice(0, DtsHdHbrBurstBytes));
        }
        if (burstBytes > DtsHdHbrBurstBytes)
            outBurst.Slice(DtsHdHbrBurstBytes, burstBytes - DtsHdHbrBurstBytes).Clear();

        return burstBytes;
    }

    /// <summary>
    /// Generates an IEC-61937 Pause Burst (Pc=0x0003) frame of <paramref name="frameBytes"/> (e.g. 61,440 B or 32,768 B)
    /// to prevent AVR/soundbar pops on pause/seek/underrun. Zero heap allocations.
    /// </summary>
    public static void WritePauseBurst(Span<byte> outFrame, bool bigEndian16, int frameBytes = MatFrameBytes)
    {
        if (frameBytes < 16 || (frameBytes & 3) != 0 || outFrame.Length < frameBytes)
            throw new ArgumentException("Invalid pause burst buffer", nameof(outFrame));

        outFrame.Slice(0, frameBytes).Clear();
        if (bigEndian16)
        {
            BinaryPrimitives.WriteUInt16BigEndian(outFrame.Slice(0, 2), IecPa);
            BinaryPrimitives.WriteUInt16BigEndian(outFrame.Slice(2, 2), IecPb);
            BinaryPrimitives.WriteUInt16BigEndian(outFrame.Slice(4, 2), IecPcPause);
            BinaryPrimitives.WriteUInt16BigEndian(outFrame.Slice(6, 2), 0x0020); // 32 bits = 4 zero bytes
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(outFrame.Slice(0, 2), IecPa);
            BinaryPrimitives.WriteUInt16LittleEndian(outFrame.Slice(2, 2), IecPb);
            BinaryPrimitives.WriteUInt16LittleEndian(outFrame.Slice(4, 2), IecPcPause);
            BinaryPrimitives.WriteUInt16LittleEndian(outFrame.Slice(6, 2), 0x0020);
        }
    }

    public static void Swap16Copy(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int n = src.Length & ~1;
        for (int i = 0; i < n; i += 2)
        {
            dst[i] = src[i + 1];
            dst[i + 1] = src[i];
        }
    }
}
