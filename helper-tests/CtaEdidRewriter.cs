using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace AudioBridge;

internal sealed class EdidRewriteResult
{
    public bool Modified { get; set; }
    public bool Valid { get; set; }
    public string PathUsed { get; set; } = ""; // "lossless-2.1" | "compact-2.0" | "already-patched" | "noop-*"
    public ushort ProductId { get; set; }
    public byte OrigDtdOff { get; set; }
    public byte NewDtdOff { get; set; }
    public int OrigFreePad { get; set; }
    public int NewFreePad { get; set; }
    public int AdbOffset { get; set; }
    public int OrigAdbLen { get; set; }
    public int NewAdbLen { get; set; }
    public int VsdbTrimBytes { get; set; }
    public bool OverwroteLpcm2Ch { get; set; }
    public byte ChecksumSumAfter { get; set; }
}

internal static class CtaEdidRewriter
{
    // Target SADs: DTS 6ch (3D 07 C0), DTS-HD MA 8ch (5F 7E 03), DTS:X 8ch (5F 7E 01)
    public static readonly byte[] SadDts   = { 0x3D, 0x07, 0xC0 };
    public static readonly byte[] SadDtsHd = { 0x5F, 0x7E, 0x03 };
    public static readonly byte[] SadDtsX  = { 0x5F, 0x7E, 0x01 };

    public static byte[]? LoadEdidFile(string path)
    {
        if (!File.Exists(path)) return null;
        byte[] raw = File.ReadAllBytes(path);
        if (raw.Length >= 256 && raw[0] == 0x00 && raw[1] == 0xFF && raw[2] == 0xFF)
            return raw;
        // Samsung /lib/firmware/hdmiedid/4K_1/* stores uppercase ASCII hex (e.g. 1024 chars = 512 bytes)
        string txt = Encoding.ASCII.GetString(raw).Trim();
        var hex = new StringBuilder(txt.Length);
        for (int i = 0; i < txt.Length; i++)
        {
            char c = txt[i];
            if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))
                hex.Append(c);
        }
        if (hex.Length < 512 || (hex.Length & 1) != 0) return null;
        return Compat.FromHexString(hex.ToString());
    }

    // Pure managed reference implementation mirroring the exact ARMv7 vab_edid_rewrite_cta algorithm.
    public static EdidRewriteResult RewriteBlock1InPlace(byte[] edid)
    {
        var res = new EdidRewriteResult();
        if (edid == null || edid.Length < 256)
        {
            res.PathUsed = "noop-short-buffer";
            return res;
        }

        res.ProductId = BinaryPrimitives.ReadUInt16LittleEndian(edid.AsSpan(10, 2));
        Span<byte> b1 = edid.AsSpan(128, 128);
        if (b1[0] != 0x02 || b1[1] != 0x03)
        {
            res.PathUsed = "noop-not-cta861";
            return res;
        }
        byte dtdOff = b1[2];
        res.OrigDtdOff = dtdOff;
        res.NewDtdOff = dtdOff;
        if (dtdOff < 4 || dtdOff > 127)
        {
            res.PathUsed = "noop-bad-dtd-off";
            return res;
        }

        int adbOff = 0;
        int adbLen = 0;
        int vsdbOff = 0;
        int vsdbLen = 0;

        int pos = 4;
        while (pos < dtdOff)
        {
            byte hdr = b1[pos];
            int tag = (hdr >> 5) & 7;
            int blen = hdr & 0x1F;
            if (pos + 1 + blen > dtdOff)
            {
                res.PathUsed = "noop-corrupt-dbc";
                return res;
            }
            if (tag == 1 && adbOff == 0)
            {
                if (blen % 3 != 0)
                {
                    res.PathUsed = "noop-bad-adb-len";
                    return res;
                }
                adbOff = pos;
                adbLen = blen;
            }
            else if (tag == 3 && vsdbOff == 0 && blen >= 10 &&
                     b1[pos + 1] == 0x03 && b1[pos + 2] == 0x0C && b1[pos + 3] == 0x00)
            {
                vsdbOff = pos;
                vsdbLen = blen;
            }
            pos += 1 + blen;
        }
        if (pos != dtdOff)
        {
            res.PathUsed = "noop-dbc-misaligned";
            return res;
        }
        if (adbOff == 0)
        {
            res.PathUsed = "noop-no-adb";
            return res;
        }

        res.AdbOffset = adbOff;
        res.OrigAdbLen = adbLen;
        res.NewAdbLen = adbLen;

        bool hasDts = false;
        bool hasDtsHd = false;
        bool hasLpcmMch = false;
        int lpcm2Off = 0;

        for (int i = 0; i < adbLen; i += 3)
        {
            byte s0 = b1[adbOff + 1 + i];
            int fmt = (s0 >> 3) & 0x0F;
            int chM1 = s0 & 0x07;
            if (fmt == 7) hasDts = true;
            else if (fmt == 11) hasDtsHd = true;
            else if (fmt == 1)
            {
                if (chM1 >= 5) hasLpcmMch = true;
                else if (chM1 <= 1 && lpcm2Off == 0) lpcm2Off = adbOff + 1 + i;
            }
        }

        if (hasDts && hasDtsHd)
        {
            res.Valid = ComputeChecksumSum(b1) == 0;
            res.PathUsed = "already-patched";
            res.ChecksumSumAfter = ComputeChecksumSum(b1);
            return res;
        }

        // Walk 18-byte DTDs from dtdOff
        int endOfDtds = dtdOff;
        while (endOfDtds + 18 <= 127)
        {
            if (b1[endOfDtds] == 0 && b1[endOfDtds + 1] == 0) break;
            endOfDtds += 18;
        }
        for (int z = endOfDtds; z < 127; z++)
        {
            if (b1[z] != 0)
            {
                res.PathUsed = "noop-nonzero-tail";
                return res;
            }
        }
        int freePad = 127 - endOfDtds;
        res.OrigFreePad = freePad;
        res.NewFreePad = freePad;

        Span<byte> addBuf = stackalloc byte[9];
        int needBytes = 0;
        if (!hasDts)
        {
            SadDts.CopyTo(addBuf.Slice(needBytes, 3));
            needBytes += 3;
        }
        if (!hasDtsHd)
        {
            SadDtsHd.CopyTo(addBuf.Slice(needBytes, 3));
            needBytes += 3;
            SadDtsX.CopyTo(addBuf.Slice(needBytes, 3));
            needBytes += 3;
        }

        bool useOverwrite = false;
        int extraBytes = needBytes;

        if (freePad >= needBytes && adbLen + needBytes <= 31)
        {
            // Path A: Lossless insertion (e.g. HDMI 2.1FS with 10 free bytes)
            res.PathUsed = "lossless-2.1";
        }
        else
        {
            // Path B: Overwrite redundant 2ch LPCM if multi-channel LPCM is present, then trim VSDB HDMI_VIC if still short
            if (hasLpcmMch && lpcm2Off != 0 && needBytes >= 3)
            {
                useOverwrite = true;
                extraBytes = needBytes - 3;
            }
            if (adbLen + extraBytes > 31)
            {
                res.PathUsed = "noop-adb-overflow";
                return res;
            }
            if (freePad < extraBytes)
            {
                int deficit = extraBytes - freePad;
                if (vsdbOff == 0 || vsdbLen < 10)
                {
                    res.PathUsed = "noop-no-space-no-vsdb";
                    return res;
                }
                byte flags7 = b1[vsdbOff + 8];
                if ((flags7 & 0x20) == 0)
                {
                    res.PathUsed = "noop-vsdb-no-video";
                    return res;
                }
                int vicHdrRel = 10;
                if ((flags7 & 0x80) != 0) vicHdrRel += 2;
                if ((flags7 & 0x40) != 0) vicHdrRel += 2;
                if (vicHdrRel > vsdbLen)
                {
                    res.PathUsed = "noop-vsdb-truncated";
                    return res;
                }
                byte vicHdr = b1[vsdbOff + vicHdrRel];
                int vicLen = (vicHdr >> 5) & 7;
                if (vicLen < deficit || vicHdrRel + vicLen > vsdbLen)
                {
                    res.PathUsed = "noop-vsdb-short-vic";
                    return res;
                }

                int trimStart = vsdbOff + vicHdrRel + 1 + (vicLen - deficit);
                int trimEnd = trimStart + deficit;
                for (int i = trimEnd; i < endOfDtds; i++)
                    b1[i - deficit] = b1[i];
                for (int i = endOfDtds - deficit; i < endOfDtds; i++)
                    b1[i] = 0;

                b1[vsdbOff] = (byte)((3 << 5) | (vsdbLen - deficit));
                b1[vsdbOff + vicHdrRel] = (byte)(((vicLen - deficit) << 5) | (vicHdr & 0x1F));

                dtdOff = (byte)(dtdOff - deficit);
                endOfDtds -= deficit;
                freePad += deficit;
                if (vsdbOff < adbOff)
                {
                    adbOff -= deficit;
                    if (lpcm2Off > trimStart) lpcm2Off -= deficit;
                }
                res.VsdbTrimBytes = deficit;
            }
            res.PathUsed = "compact-2.0";
        }

        if (useOverwrite)
        {
            b1[lpcm2Off]     = addBuf[0];
            b1[lpcm2Off + 1] = addBuf[1];
            b1[lpcm2Off + 2] = addBuf[2];
            res.OverwroteLpcm2Ch = true;
        }

        int srcStart = useOverwrite ? 3 : 0;
        if (extraBytes > 0)
        {
            int adbEnd = adbOff + 1 + adbLen;
            for (int i = endOfDtds - 1; i >= adbEnd; i--)
                b1[i + extraBytes] = b1[i];
            for (int i = 0; i < extraBytes; i++)
                b1[adbEnd + i] = addBuf[srcStart + i];
            adbLen += extraBytes;
            b1[adbOff] = (byte)((1 << 5) | adbLen);
            dtdOff = (byte)(dtdOff + extraBytes);
            endOfDtds += extraBytes;
            freePad -= extraBytes;
        }

        b1[2] = dtdOff;
        int sum = 0;
        for (int i = 0; i < 127; i++) sum += b1[i];
        b1[127] = (byte)((-sum) & 0xFF);

        res.Modified = true;
        res.Valid = ComputeChecksumSum(b1) == 0;
        res.NewDtdOff = dtdOff;
        res.NewFreePad = freePad;
        res.NewAdbLen = adbLen;
        res.ChecksumSumAfter = ComputeChecksumSum(b1);
        return res;
    }

    public static byte ComputeChecksumSum(ReadOnlySpan<byte> block128)
    {
        int sum = 0;
        for (int i = 0; i < 128; i++) sum += block128[i];
        return (byte)(sum & 0xFF);
    }
}
