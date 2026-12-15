using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace AudioBridge;

internal enum ElfMachine : ushort
{
    Unknown = 0,
    Arm = 40,       // EM_ARM (armv7l)
    AArch64 = 183,  // EM_AARCH64 (aarch64)
    X86 = 3,        // EM_386
    X86_64 = 62     // EM_X86_64
}

internal sealed class ElfProgramHeader
{
    public uint Type { get; set; }
    public uint Flags { get; set; }
    public ulong Offset { get; set; }
    public ulong VAddr { get; set; }
    public ulong FileSz { get; set; }
    public ulong MemSz { get; set; }
    public ulong Align { get; set; }

    public bool IsLoad => Type == 1;       // PT_LOAD
    public bool IsDynamic => Type == 2;    // PT_DYNAMIC
    public bool IsExec => (Flags & 1) != 0;
    public bool IsWrite => (Flags & 2) != 0;
    public bool IsRead => (Flags & 4) != 0;
}

internal sealed class ElfInfo
{
    public bool Is64Bit { get; set; }
    public bool IsLittleEndian { get; set; }
    public ElfMachine Machine { get; set; }
    public ulong ShOff { get; set; }
    public ushort ShEntSize { get; set; }
    public ushort ShNum { get; set; }
    public List<ElfProgramHeader> ProgramHeaders { get; set; } = new();
    public Dictionary<string, ulong> ExportedSymbols { get; set; } = new(StringComparer.Ordinal);
}

internal sealed class ProcVma
{
    public ulong Start { get; set; }
    public ulong End { get; set; }
    public string Perms { get; set; } = "";
    public ulong FileOffset { get; set; }
    public string Path { get; set; } = "";
    public ulong CoalescedBssEnd { get; set; }

    public ulong Size => End > Start ? End - Start : 0;
    public ulong EffectiveEnd => CoalescedBssEnd > End ? CoalescedBssEnd : End;
    public bool IsRead => Perms.Length >= 1 && Perms[0] == 'r';
    public bool IsWrite => Perms.Length >= 2 && Perms[1] == 'w';
    public bool IsExec => Perms.Length >= 3 && Perms[2] == 'x';
}

internal sealed class CodecAvailability
{
    public string LibAvCodecPath { get; set; } = "";
    public bool HasTrueHd { get; set; }
    public bool HasDca { get; set; }
    public bool HasDcaXll { get; set; }
    public bool HasAc3 { get; set; }
    public bool HasEac3 { get; set; }
    public bool Probed { get; set; }
}

internal static class ElfInspector
{
    private const uint SHT_DYNSYM = 11;
    private const ushort SHN_UNDEF = 0;
    private const byte STT_GNU_IFUNC = 10;

    // Targeted zero-LOH ELF symbol resolver: reads only ELF header + Phdrs + .dynsym/.dynstr (skips .text)
    // and matches requested ASCII names in raw bytes so 7,500+ unused GStreamer/GLib symbols allocate 0 strings!
    public static Dictionary<string, ulong> ResolveSymbolsFromFile(
        string path,
        IReadOnlyList<ProcVma> maps,
        string libPathOrPrefix,
        string[] targetSymbols)
    {
        var resolved = new Dictionary<string, ulong>(targetSymbols.Length, StringComparer.Ordinal);
        if (string.IsNullOrEmpty(path) || targetSymbols.Length == 0 || maps.Count == 0 || !File.Exists(path))
            return resolved;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long fileLen = fs.Length;
            if (fileLen < 64) return resolved;

            byte[] ehdr = new byte[64];
            if (ReadExactAt(fs, 0, ehdr, 64) < 52) return resolved;
            if (ehdr[0] != 0x7f || ehdr[1] != (byte)'E' || ehdr[2] != (byte)'L' || ehdr[3] != (byte)'F') return resolved;
            byte elfClass = ehdr[4];
            if ((elfClass != 1 && elfClass != 2) || ehdr[5] != 1) return resolved;
            bool is64 = elfClass == 2;

            var info = new ElfInfo
            {
                Is64Bit = is64,
                IsLittleEndian = true,
                Machine = (ElfMachine)BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(18, 2))
            };
            ulong phOff;
            ushort phEntSize, phNum;
            if (is64)
            {
                phOff = BinaryPrimitives.ReadUInt64LittleEndian(ehdr.AsSpan(32, 8));
                info.ShOff = BinaryPrimitives.ReadUInt64LittleEndian(ehdr.AsSpan(40, 8));
                phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(54, 2));
                phNum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(56, 2));
                info.ShEntSize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(58, 2));
                info.ShNum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(60, 2));
            }
            else
            {
                phOff = BinaryPrimitives.ReadUInt32LittleEndian(ehdr.AsSpan(28, 4));
                info.ShOff = BinaryPrimitives.ReadUInt32LittleEndian(ehdr.AsSpan(32, 4));
                phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(42, 2));
                phNum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(44, 2));
                info.ShEntSize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(46, 2));
                info.ShNum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.AsSpan(48, 2));
            }

            if (phNum > 0 && phEntSize >= (is64 ? 56 : 32) && phOff + (ulong)phNum * phEntSize <= (ulong)fileLen)
            {
                int phBytes = phNum * phEntSize;
                byte[] phBuf = new byte[phBytes];
                if (ReadExactAt(fs, (long)phOff, phBuf, phBytes) == phBytes)
                {
                    for (int i = 0; i < phNum; i++)
                    {
                        int o = i * phEntSize;
                        var ph = new ElfProgramHeader();
                        if (is64)
                        {
                            ph.Type = BinaryPrimitives.ReadUInt32LittleEndian(phBuf.AsSpan(o, 4));
                            ph.Flags = BinaryPrimitives.ReadUInt32LittleEndian(phBuf.AsSpan(o + 4, 4));
                            ph.Offset = BinaryPrimitives.ReadUInt64LittleEndian(phBuf.AsSpan(o + 8, 8));
                            ph.VAddr = BinaryPrimitives.ReadUInt64LittleEndian(phBuf.AsSpan(o + 16, 8));
                            ph.FileSz = BinaryPrimitives.ReadUInt64LittleEndian(phBuf.AsSpan(o + 32, 8));
                            ph.MemSz = BinaryPrimitives.ReadUInt64LittleEndian(phBuf.AsSpan(o + 40, 8));
                            ph.Align = BinaryPrimitives.ReadUInt64LittleEndian(phBuf.AsSpan(o + 48, 8));
                        }
                        else
                        {
                            ph.Type = BinaryPrimitives.ReadUInt32LittleEndian(phBuf.AsSpan(o, 4));
                            ph.Offset = BinaryPrimitives.ReadUInt32LittleEndian(phBuf.AsSpan(o + 4, 4));
                            ph.VAddr = BinaryPrimitives.ReadUInt32LittleEndian(phBuf.AsSpan(o + 8, 4));
                            ph.FileSz = BinaryPrimitives.ReadUInt32LittleEndian(phBuf.AsSpan(o + 16, 4));
                            ph.MemSz = BinaryPrimitives.ReadUInt32LittleEndian(phBuf.AsSpan(o + 20, 4));
                            ph.Flags = BinaryPrimitives.ReadUInt32LittleEndian(phBuf.AsSpan(o + 24, 4));
                            ph.Align = BinaryPrimitives.ReadUInt32LittleEndian(phBuf.AsSpan(o + 28, 4));
                        }
                        info.ProgramHeaders.Add(ph);
                    }
                }
            }

            if (info.ShOff == 0 || info.ShNum == 0 || info.ShEntSize < (is64 ? 64 : 40)) return resolved;
            ulong shTotal = (ulong)info.ShNum * info.ShEntSize;
            if (info.ShOff + shTotal > (ulong)fileLen || shTotal > 65536) return resolved;

            byte[] shBuf = new byte[(int)shTotal];
            if (ReadExactAt(fs, (long)info.ShOff, shBuf, shBuf.Length) != shBuf.Length) return resolved;

            ulong symOff = 0, symSize = 0, symEntSize = 0, strOff = 0, strSize = 0;
            for (int i = 0; i < info.ShNum; i++)
            {
                int o = i * info.ShEntSize;
                uint shType = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 4, 4));
                if (shType != SHT_DYNSYM) continue;
                uint shLink;
                if (is64)
                {
                    symOff = BinaryPrimitives.ReadUInt64LittleEndian(shBuf.AsSpan(o + 24, 8));
                    symSize = BinaryPrimitives.ReadUInt64LittleEndian(shBuf.AsSpan(o + 32, 8));
                    shLink = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 40, 4));
                    symEntSize = BinaryPrimitives.ReadUInt64LittleEndian(shBuf.AsSpan(o + 56, 8));
                }
                else
                {
                    symOff = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 16, 4));
                    symSize = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 20, 4));
                    shLink = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 24, 4));
                    symEntSize = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 36, 4));
                }
                if (shLink >= info.ShNum || symEntSize == 0) continue;
                int so = (int)shLink * info.ShEntSize;
                strOff = is64
                    ? BinaryPrimitives.ReadUInt64LittleEndian(shBuf.AsSpan(so + 24, 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(so + 16, 4));
                strSize = is64
                    ? BinaryPrimitives.ReadUInt64LittleEndian(shBuf.AsSpan(so + 32, 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(so + 20, 4));
                break;
            }
            if (symSize == 0 || strSize == 0 || symEntSize == 0) return resolved;
            if (symOff + symSize > (ulong)fileLen || strOff + strSize > (ulong)fileLen) return resolved;
            if (strSize > 2 * 1024 * 1024) return resolved;

            byte[][] targetBytes = new byte[targetSymbols.Length][];
            for (int t = 0; t < targetSymbols.Length; t++)
                targetBytes[t] = Encoding.ASCII.GetBytes(targetSymbols[t]);

            // Read .dynstr once (typically 40-120 KB) and stream .dynsym in 16 KiB chunks (0 LOH)
            byte[] strBuf = new byte[(int)strSize];
            if (ReadExactAt(fs, (long)strOff, strBuf, strBuf.Length) != strBuf.Length) return resolved;

            int entSz = (int)symEntSize;
            int chunkEnts = Math.Max(1, 16384 / entSz);
            byte[] symBuf = new byte[chunkEnts * entSz];
            ulong totalEnts = symSize / symEntSize;
            ulong doneEnts = 0;
            while (doneEnts < totalEnts && resolved.Count < targetSymbols.Length)
            {
                int batch = (int)Math.Min((ulong)chunkEnts, totalEnts - doneEnts);
                int wantBytes = batch * entSz;
                if (ReadExactAt(fs, (long)(symOff + doneEnts * symEntSize), symBuf, wantBytes) != wantBytes) break;
                for (int i = 0; i < batch; i++)
                {
                    int o = i * entSz;
                    uint stName;
                    byte stInfo;
                    ushort stShndx;
                    ulong stValue;
                    if (is64)
                    {
                        stName = BinaryPrimitives.ReadUInt32LittleEndian(symBuf.AsSpan(o, 4));
                        stInfo = symBuf[o + 4];
                        stShndx = BinaryPrimitives.ReadUInt16LittleEndian(symBuf.AsSpan(o + 6, 2));
                        stValue = BinaryPrimitives.ReadUInt64LittleEndian(symBuf.AsSpan(o + 8, 8));
                    }
                    else
                    {
                        stName = BinaryPrimitives.ReadUInt32LittleEndian(symBuf.AsSpan(o, 4));
                        stValue = BinaryPrimitives.ReadUInt32LittleEndian(symBuf.AsSpan(o + 4, 4));
                        stInfo = symBuf[o + 12];
                        stShndx = BinaryPrimitives.ReadUInt16LittleEndian(symBuf.AsSpan(o + 14, 2));
                    }
                    if (stShndx == SHN_UNDEF || stValue == 0 || (stInfo & 0xf) == STT_GNU_IFUNC) continue;
                    if (stName >= (uint)strBuf.Length) continue;

                    for (int t = 0; t < targetSymbols.Length; t++)
                    {
                        string symName = targetSymbols[t];
                        if (resolved.ContainsKey(symName)) continue;
                        byte[] tb = targetBytes[t];
                        int endIdx = (int)stName + tb.Length;
                        if (endIdx < strBuf.Length && strBuf[endIdx] == 0 &&
                            strBuf.AsSpan((int)stName, tb.Length).SequenceEqual(tb))
                        {
                            info.ExportedSymbols[symName] = stValue;
                            ulong? rtAddr = ResolveSymbolRuntimeAddress(info, maps, libPathOrPrefix, symName);
                            if (rtAddr.HasValue && rtAddr.Value != 0)
                                resolved[symName] = rtAddr.Value;
                            break;
                        }
                    }
                }
                doneEnts += (ulong)batch;
            }
        }
        catch { }
        return resolved;
    }

    private static int ReadExactAt(FileStream fs, long offset, byte[] buf, int count)
    {
        fs.Seek(offset, SeekOrigin.Begin);
        int total = 0;
        while (total < count)
        {
            int n = fs.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    internal static bool TryParseElfHeader(ReadOnlySpan<byte> hdr, out bool is64Bit, out ElfMachine machine)
    {
        is64Bit = false;
        machine = ElfMachine.Unknown;
        if (hdr.Length < 20) return false;
        if (hdr[0] != 0x7f || hdr[1] != (byte)'E' || hdr[2] != (byte)'L' || hdr[3] != (byte)'F')
            return false;
        byte elfClass = hdr[4];
        byte elfData = hdr[5];
        if ((elfClass != 1 && elfClass != 2) || (elfData != 1 && elfData != 2))
            return false;
        is64Bit = elfClass == 2;
        bool le = elfData == 1;
        ushort mach = le
            ? BinaryPrimitives.ReadUInt16LittleEndian(hdr.Slice(18, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(hdr.Slice(18, 2));
        machine = (ElfMachine)mach;
        return true;
    }

    public static ElfMachine ReadExeMachine(int pid)
    {
        if (!Compat.IsLinux() || pid <= 0) return ElfMachine.Unknown;
        try
        {
            using var fs = new FileStream($"/proc/{pid}/exe", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> hdr = stackalloc byte[64];
            int n = fs.Read(hdr);
            if (n < 20) return ElfMachine.Unknown;
            return TryParseElfHeader(hdr.Slice(0, n), out _, out var mach) ? mach : ElfMachine.Unknown;
        }
        catch
        {
            return ElfMachine.Unknown;
        }
    }

    public static ulong? ResolveSymbolRuntimeAddress(ElfInfo info, IReadOnlyList<ProcVma> maps, string libPathOrPrefix, string symbolName)
    {
        if (!info.ExportedSymbols.TryGetValue(symbolName, out ulong stValue)) return null;
        ulong cleanVaddr = info.Machine == ElfMachine.Arm ? (stValue & ~1UL) : stValue;
        ulong thumbBit = info.Machine == ElfMachine.Arm ? (stValue & 1UL) : 0UL;

        foreach (var ph in info.ProgramHeaders)
        {
            if (!ph.IsLoad) continue;
            if (cleanVaddr >= ph.VAddr && cleanVaddr < ph.VAddr + ph.MemSz)
            {
                ulong pageOff = ph.Offset & ~0xfffUL;
                var vma = FindVmaForSegment(maps, libPathOrPrefix, pageOff, ph.IsExec, ph.IsWrite);
                if (vma != null)
                {
                    ulong fileOff = (cleanVaddr - ph.VAddr) + ph.Offset;
                    ulong delta = fileOff - vma.FileOffset;
                    return (vma.Start + delta) | thumbBit;
                }
            }
        }
        return null;
    }

    private static bool TryParseHexUInt64(ReadOnlySpan<byte> hex, out ulong value)
    {
        value = 0;
        if (hex.IsEmpty || hex.Length > 16) return false;
        ulong acc = 0;
        for (int i = 0; i < hex.Length; i++)
        {
            byte b = hex[i];
            uint d;
            if (b >= (byte)'0' && b <= (byte)'9') d = (uint)(b - (byte)'0');
            else if (b >= (byte)'a' && b <= (byte)'f') d = (uint)(b - (byte)'a' + 10);
            else if (b >= (byte)'A' && b <= (byte)'F') d = (uint)(b - (byte)'A' + 10);
            else return false;
            acc = (acc << 4) | d;
        }
        value = acc;
        return true;
    }

    private static bool IsAsciiSpace(byte b) => b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r';

    private static ReadOnlySpan<byte> NextToken(ReadOnlySpan<byte> line, ref int idx)
    {
        int len = line.Length;
        while (idx < len && IsAsciiSpace(line[idx])) idx++;
        int start = idx;
        while (idx < len && !IsAsciiSpace(line[idx])) idx++;
        return line.Slice(start, idx - start);
    }

    private static bool IsRwPrivatePerms(ReadOnlySpan<byte> perms) =>
        perms.Length == 4 && perms[0] == (byte)'r' && perms[1] == (byte)'w' && perms[2] == (byte)'-' && perms[3] == (byte)'p';

    private static string InternPerms(ReadOnlySpan<byte> perms)
    {
        if (perms.Length == 4 && perms[3] == (byte)'p')
        {
            byte p0 = perms[0], p1 = perms[1], p2 = perms[2];
            if (p0 == (byte)'r' && p1 == (byte)'-' && p2 == (byte)'x') return "r-xp";
            if (p0 == (byte)'r' && p1 == (byte)'-' && p2 == (byte)'-') return "r--p";
            if (p0 == (byte)'r' && p1 == (byte)'w' && p2 == (byte)'-') return "rw-p";
            if (p0 == (byte)'-' && p1 == (byte)'-' && p2 == (byte)'-') return "---p";
            if (p0 == (byte)'r' && p1 == (byte)'w' && p2 == (byte)'x') return "rwxp";
        }
        return Encoding.ASCII.GetString(perms);
    }

    private static void ParseProcMapLine(
        ReadOnlySpan<byte> line,
        ReadOnlySpan<byte> pathFilterUtf8,
        ref ProcVma? prevNamedRw,
        List<ProcVma> list)
    {
        int len = line.Length;
        while (len > 0 && IsAsciiSpace(line[len - 1])) len--;
        if (len == 0) { prevNamedRw = null; return; }
        line = line.Slice(0, len);

        int idx = 0;
        var rangeTok = NextToken(line, ref idx);
        var permsTok = NextToken(line, ref idx);
        var offTok = NextToken(line, ref idx);
        var devTok = NextToken(line, ref idx);
        var inodeTok = NextToken(line, ref idx);
        if (rangeTok.IsEmpty || permsTok.IsEmpty || offTok.IsEmpty || devTok.IsEmpty || inodeTok.IsEmpty)
        {
            prevNamedRw = null;
            return;
        }

        while (idx < line.Length && IsAsciiSpace(line[idx])) idx++;
        ReadOnlySpan<byte> pathTok = idx < line.Length ? line.Slice(idx) : ReadOnlySpan<byte>.Empty;
        bool hasFilter = !pathFilterUtf8.IsEmpty;
        bool isAnonRw = pathTok.IsEmpty && IsRwPrivatePerms(permsTok);

        if (hasFilter)
        {
            if (isAnonRw)
            {
                if (prevNamedRw != null)
                {
                    int d0 = rangeTok.IndexOf((byte)'-');
                    if (d0 > 0 &&
                        TryParseHexUInt64(rangeTok.Slice(0, d0), out ulong aStart) &&
                        TryParseHexUInt64(rangeTok.Slice(d0 + 1), out ulong aEnd) &&
                        aStart == prevNamedRw.EffectiveEnd)
                    {
                        prevNamedRw.CoalescedBssEnd = aEnd;
                        return;
                    }
                }
                prevNamedRw = null;
                return;
            }
            if (pathTok.IsEmpty || pathTok.IndexOf(pathFilterUtf8) < 0)
            {
                prevNamedRw = null;
                return;
            }
        }

        int dash = rangeTok.IndexOf((byte)'-');
        if (dash <= 0) { prevNamedRw = null; return; }
        if (!TryParseHexUInt64(rangeTok.Slice(0, dash), out ulong start)) { prevNamedRw = null; return; }
        if (!TryParseHexUInt64(rangeTok.Slice(dash + 1), out ulong end)) { prevNamedRw = null; return; }
        if (!TryParseHexUInt64(offTok, out ulong fileOff)) { prevNamedRw = null; return; }

        string perms = InternPerms(permsTok);
        string path = pathTok.IsEmpty ? "" : Encoding.UTF8.GetString(pathTok);
        var vma = new ProcVma
        {
            Start = start,
            End = end,
            Perms = perms,
            FileOffset = fileOff,
            Path = path,
            CoalescedBssEnd = end
        };

        // #83: Coalesce immediately-following anonymous rw-p VMA (.bss tail pages)
        if (path.Length == 0 && perms == "rw-p")
        {
            if (prevNamedRw != null && start == prevNamedRw.EffectiveEnd)
            {
                prevNamedRw.CoalescedBssEnd = end;
            }
            else
            {
                prevNamedRw = null;
            }
        }
        else if (path.Length > 0 && perms == "rw-p")
        {
            prevNamedRw = vma;
        }
        else
        {
            prevNamedRw = null;
        }

        list.Add(vma);
    }

    internal static List<ProcVma> ReadProcMapsFromStream(Stream stream, string? pathFilter = null, int initialBufferSize = 16384)
    {
        var list = new List<ProcVma>(string.IsNullOrEmpty(pathFilter) ? 64 : 8);
        byte[] filterBytes = string.IsNullOrEmpty(pathFilter) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(pathFilter);
        int bufCap = Math.Max(64, initialBufferSize);
        byte[] buf = ArrayPool<byte>.Shared.Rent(bufCap);
        ProcVma? prevNamedRw = null;
        try
        {
            int carry = 0;
            while (true)
            {
                if (carry == buf.Length)
                {
                    if (buf.Length >= 1024 * 1024)
                    {
                        // Defensive cap against malformed stream with >1 MiB single line
                        ParseProcMapLine(buf.AsSpan(0, carry), filterBytes, ref prevNamedRw, list);
                        carry = 0;
                    }
                    else
                    {
                        byte[] bigger = ArrayPool<byte>.Shared.Rent(buf.Length * 2);
                        Buffer.BlockCopy(buf, 0, bigger, 0, carry);
                        ArrayPool<byte>.Shared.Return(buf);
                        buf = bigger;
                    }
                }
                int n = stream.Read(buf, carry, buf.Length - carry);
                if (n <= 0) break;
                int total = carry + n;
                int lineStart = 0;
                while (lineStart < total)
                {
                    int relNl = buf.AsSpan(lineStart, total - lineStart).IndexOf((byte)'\n');
                    if (relNl < 0) break;
                    ParseProcMapLine(buf.AsSpan(lineStart, relNl), filterBytes, ref prevNamedRw, list);
                    lineStart += relNl + 1;
                }
                carry = total - lineStart;
                if (carry > 0 && lineStart > 0)
                {
                    Buffer.BlockCopy(buf, lineStart, buf, 0, carry);
                }
            }
            if (carry > 0)
            {
                ParseProcMapLine(buf.AsSpan(0, carry), filterBytes, ref prevNamedRw, list);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
        return list;
    }

    public static List<ProcVma> ParseProcMaps(string mapsText, string? pathFilter = null)
    {
        if (string.IsNullOrEmpty(mapsText)) return new List<ProcVma>();
        byte[] bytes = Encoding.UTF8.GetBytes(mapsText);
        using var ms = new MemoryStream(bytes, writable: false);
        return ReadProcMapsFromStream(ms, pathFilter);
    }

    // [D1]: Zero-LOH streaming /proc/<pid>/maps parser via FileStream + ArrayPool<byte> with optional pathFilter
    public static List<ProcVma> ReadProcMaps(int pid, string? pathFilter = null)
    {
        if (!Compat.IsLinux() || pid <= 0) return new List<ProcVma>();
        try
        {
            using var fs = new FileStream($"/proc/{pid}/maps", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096);
            return ReadProcMapsFromStream(fs, pathFilter);
        }
        catch
        {
            return new List<ProcVma>();
        }
    }

    public static bool MatchesLibPrefix(string vmaPath, string libPrefix)
    {
        if (string.IsNullOrEmpty(vmaPath) || string.IsNullOrEmpty(libPrefix)) return false;
        string fileName = Path.GetFileName(vmaPath);
        if (fileName.StartsWith(libPrefix, StringComparison.Ordinal)) return true;
        return vmaPath.EndsWith("/" + libPrefix, StringComparison.Ordinal) || vmaPath.Equals(libPrefix, StringComparison.Ordinal);
    }

    public static ProcVma? FindVmaForSegment(IReadOnlyList<ProcVma> maps, string libPrefix, ulong pageAlignedOffset, bool wantExec, bool wantWrite)
    {
        foreach (var m in maps)
        {
            if (!MatchesLibPrefix(m.Path, libPrefix)) continue;
            if (m.FileOffset != pageAlignedOffset) continue;
            if (m.IsExec == wantExec && m.IsWrite == wantWrite) return m;
        }
        foreach (var m in maps)
        {
            if (!MatchesLibPrefix(m.Path, libPrefix)) continue;
            if (m.IsExec == wantExec && m.IsWrite == wantWrite) return m;
        }
        return null;
    }

    // #75: Per-codec libavcodec.so* availability probe (truehd, dca, ac3, eac3) — 64 KiB streaming scan (0 LOH)
    public static CodecAvailability ProbeLibAvCodec(IReadOnlyList<ProcVma> maps, string? explicitPath = null)
    {
        var result = new CodecAvailability();
        string? path = explicitPath;
        if (string.IsNullOrEmpty(path))
        {
            var vma = maps.FirstOrDefault(m => MatchesLibPrefix(m.Path, "libavcodec.so"));
            if (vma != null) path = vma.Path;
        }
        if (string.IsNullOrEmpty(path) && Compat.IsLinux())
        {
            string[] dirs = { "/usr/lib", "/usr/lib64" };
            foreach (var d in dirs)
            {
                if (!Directory.Exists(d)) continue;
                var match = Directory.GetFiles(d, "libavcodec.so*").OrderBy(x => x.Length).FirstOrDefault();
                if (!string.IsNullOrEmpty(match)) { path = match; break; }
            }
        }
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return result;

        result.LibAvCodecPath = path;
        try
        {
            const int chunkSize = 65536;
            const int overlap = 64;
            byte[] buf = new byte[chunkSize + overlap];
            bool sawXll = false;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, chunkSize);
            int carry = 0;
            while (true)
            {
                int n = fs.Read(buf, carry, chunkSize);
                if (n <= 0) break;
                int total = carry + n;
                ReadOnlySpan<byte> span = buf.AsSpan(0, total);
                if (!result.HasTrueHd && (ContainsAsciiToken(span, "truehd\0") || ContainsAsciiToken(span, "ff_truehd_decoder")))
                    result.HasTrueHd = true;
                if (!result.HasDca && (ContainsAsciiToken(span, "dca\0") || ContainsAsciiToken(span, "ff_dca_decoder")))
                    result.HasDca = true;
                if (!sawXll && (ContainsAsciiToken(span, "XLL") || ContainsAsciiToken(span, "xll")))
                    sawXll = true;
                if (!result.HasAc3 && (ContainsAsciiToken(span, "ac3\0") || ContainsAsciiToken(span, "ff_ac3_decoder")))
                    result.HasAc3 = true;
                if (!result.HasEac3 && (ContainsAsciiToken(span, "eac3\0") || ContainsAsciiToken(span, "ff_eac3_decoder")))
                    result.HasEac3 = true;
                if (result.HasTrueHd && result.HasDca && sawXll && result.HasAc3 && result.HasEac3)
                    break;
                carry = Math.Min(overlap, total);
                Buffer.BlockCopy(buf, total - carry, buf, 0, carry);
            }
            result.Probed = true;
            result.HasDcaXll = result.HasDca && sawXll;
        }
        catch
        {
            // fail-closed
        }
        return result;
    }

    public static bool ContainsAsciiToken(ReadOnlySpan<byte> haystack, string asciiToken)
    {
        var needle = Encoding.ASCII.GetBytes(asciiToken);
        return haystack.IndexOf(needle) >= 0;
    }
}
