using System.Buffers.Binary;
using System.Globalization;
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
    public ulong Entry { get; set; }
    public ulong ShOff { get; set; }
    public ushort ShEntSize { get; set; }
    public ushort ShNum { get; set; }
    public ushort ShStrNdx { get; set; }
    public List<ElfProgramHeader> ProgramHeaders { get; set; } = new();
    public List<string> NeededLibraries { get; set; } = new();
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
    private const uint PT_LOAD = 1;
    private const uint PT_DYNAMIC = 2;
    private const uint SHT_DYNSYM = 11;
    private const ushort SHN_UNDEF = 0;
    private const byte STT_GNU_IFUNC = 10;

    private const ulong DT_NULL = 0;
    private const ulong DT_NEEDED = 1;
    private const ulong DT_STRTAB = 5;
    private const ulong DT_SYMTAB = 6;
    private const ulong DT_STRSZ = 10;
    private const ulong DT_SYMENT = 11;
    private const ulong DT_HASH = 4;
    private const ulong DT_GNU_HASH = 0x6ffffef5UL;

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

    public static ElfInfo? ParseFile(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            var data = File.ReadAllBytes(path);
            return ParseBytes(data);
        }
        catch
        {
            return null;
        }
    }

    public static ElfMachine ReadExeMachine(int pid)
    {
        if (!Compat.IsLinux() || pid <= 0) return ElfMachine.Unknown;
        try
        {
            using var fs = new FileStream($"/proc/{pid}/exe", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var hdr = new byte[64];
            int n = fs.Read(hdr, 0, hdr.Length);
            if (n < 20) return ElfMachine.Unknown;
            if (hdr[0] != 0x7f || hdr[1] != (byte)'E' || hdr[2] != (byte)'L' || hdr[3] != (byte)'F')
                return ElfMachine.Unknown;
            bool le = hdr[5] == 1;
            ushort mach = le
                ? BinaryPrimitives.ReadUInt16LittleEndian(hdr.AsSpan(18, 2))
                : BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(18, 2));
            return (ElfMachine)mach;
        }
        catch
        {
            return ElfMachine.Unknown;
        }
    }

    public static ElfInfo? ParseBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < 52) return null;
        if (data[0] != 0x7f || data[1] != (byte)'E' || data[2] != (byte)'L' || data[3] != (byte)'F')
            return null;

        byte elfClass = data[4];
        byte elfData = data[5];
        if ((elfClass != 1 && elfClass != 2) || elfData != 1) return null; // ELF32/64 little-endian only
        bool is64 = elfClass == 2;
        if (is64 && data.Length < 64) return null;

        var info = new ElfInfo
        {
            Is64Bit = is64,
            IsLittleEndian = true,
            Machine = (ElfMachine)BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(18, 2))
        };

        ulong phOff;
        ushort phEntSize, phNum;
        if (is64)
        {
            info.Entry = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(24, 8));
            phOff = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(32, 8));
            info.ShOff = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(40, 8));
            phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(54, 2));
            phNum = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(56, 2));
            info.ShEntSize = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(58, 2));
            info.ShNum = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(60, 2));
            info.ShStrNdx = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(62, 2));
        }
        else
        {
            info.Entry = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(24, 4));
            phOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(28, 4));
            info.ShOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(32, 4));
            phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(42, 2));
            phNum = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(44, 2));
            info.ShEntSize = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(46, 2));
            info.ShNum = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(48, 2));
            info.ShStrNdx = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(50, 2));
        }

        for (int i = 0; i < phNum; i++)
        {
            ulong off = phOff + (ulong)i * phEntSize;
            if (off + phEntSize > (ulong)data.Length) break;
            int o = (int)off;
            var ph = new ElfProgramHeader();
            if (is64)
            {
                if (phEntSize < 56) break;
                ph.Type = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o, 4));
                ph.Flags = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 4, 4));
                ph.Offset = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 8, 8));
                ph.VAddr = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 16, 8));
                ph.FileSz = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 32, 8));
                ph.MemSz = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 40, 8));
                ph.Align = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 48, 8));
            }
            else
            {
                if (phEntSize < 32) break;
                ph.Type = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o, 4));
                ph.Offset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 4, 4));
                ph.VAddr = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 8, 4));
                ph.FileSz = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 16, 4));
                ph.MemSz = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 20, 4));
                ph.Flags = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 24, 4));
                ph.Align = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 28, 4));
            }
            info.ProgramHeaders.Add(ph);
        }

        ParseDynamicAndSymbols(data, info);
        return info;
    }

    public static bool TryVAddrToFileOffset(ElfInfo info, ulong vaddr, out ulong fileOffset)
    {
        foreach (var ph in info.ProgramHeaders)
        {
            if (!ph.IsLoad) continue;
            if (vaddr >= ph.VAddr && vaddr < ph.VAddr + ph.FileSz)
            {
                fileOffset = (vaddr - ph.VAddr) + ph.Offset;
                return true;
            }
        }
        fileOffset = 0;
        return false;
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

    private static void ParseDynamicAndSymbols(ReadOnlySpan<byte> data, ElfInfo info)
    {
        bool parsedFromShdr = false;
        if (info.ShOff != 0 && info.ShNum > 0 && info.ShEntSize >= (info.Is64Bit ? 64 : 40))
        {
            for (int i = 0; i < info.ShNum; i++)
            {
                ulong off = info.ShOff + (ulong)i * info.ShEntSize;
                if (off + info.ShEntSize > (ulong)data.Length) break;
                int o = (int)off;
                uint shType = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 4, 4));
                if (shType != SHT_DYNSYM) continue;

                ulong symOff, symSize, symEntSize;
                uint shLink;
                if (info.Is64Bit)
                {
                    symOff = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 24, 8));
                    symSize = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 32, 8));
                    shLink = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 40, 4));
                    symEntSize = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 56, 8));
                }
                else
                {
                    symOff = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 16, 4));
                    symSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 20, 4));
                    shLink = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 24, 4));
                    symEntSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 36, 4));
                }

                if (shLink >= info.ShNum || symEntSize == 0) continue;
                ulong strShOff = info.ShOff + (ulong)shLink * info.ShEntSize;
                if (strShOff + info.ShEntSize > (ulong)data.Length) continue;
                int so = (int)strShOff;
                ulong strOff = info.Is64Bit
                    ? BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(so + 24, 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(so + 16, 4));
                ulong strSize = info.Is64Bit
                    ? BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(so + 32, 8))
                    : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(so + 20, 4));

                ReadSymtab(data, info, symOff, symSize / symEntSize, symEntSize, strOff, strSize);
                parsedFromShdr = info.ExportedSymbols.Count > 0;
                break;
            }
        }

        // Parse PT_DYNAMIC for DT_NEEDED and fallback DT_SYMTAB/DT_STRTAB when e_shoff == 0
        var dynPh = info.ProgramHeaders.FirstOrDefault(p => p.IsDynamic);
        if (dynPh == null || dynPh.Offset + dynPh.FileSz > (ulong)data.Length) return;

        ulong dtSymtab = 0, dtStrtab = 0, dtStrsz = 0, dtSyment = info.Is64Bit ? 24UL : 16UL;
        ulong dtHash = 0, dtGnuHash = 0;
        var neededOffsets = new List<ulong>();

        int entSize = info.Is64Bit ? 16 : 8;
        ulong count = dynPh.FileSz / (ulong)entSize;
        for (ulong i = 0; i < count; i++)
        {
            int o = (int)(dynPh.Offset + i * (ulong)entSize);
            ulong tag = info.Is64Bit
                ? BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o, 8))
                : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o, 4));
            ulong val = info.Is64Bit
                ? BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 8, 8))
                : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 4, 4));
            if (tag == DT_NULL) break;
            switch (tag)
            {
                case DT_NEEDED: neededOffsets.Add(val); break;
                case DT_STRTAB: dtStrtab = val; break;
                case DT_SYMTAB: dtSymtab = val; break;
                case DT_STRSZ: dtStrsz = val; break;
                case DT_SYMENT: if (val > 0) dtSyment = val; break;
                case DT_HASH: dtHash = val; break;
                case DT_GNU_HASH: dtGnuHash = val; break;
            }
        }

        if (dtStrtab != 0 && dtStrsz > 0 && TryVAddrToFileOffset(info, dtStrtab, out ulong strFileOff))
        {
            foreach (ulong noff in neededOffsets)
            {
                string? lib = ReadCString(data, strFileOff + noff, strFileOff + dtStrsz);
                if (!string.IsNullOrEmpty(lib)) info.NeededLibraries.Add(lib);
            }

            if (!parsedFromShdr && dtSymtab != 0 && TryVAddrToFileOffset(info, dtSymtab, out ulong symFileOff))
            {
                ulong symCount = 0;
                if (dtHash != 0 && TryVAddrToFileOffset(info, dtHash, out ulong hashOff) && hashOff + 8 <= (ulong)data.Length)
                {
                    symCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)hashOff + 4, 4));
                }
                else if (dtGnuHash != 0 && TryVAddrToFileOffset(info, dtGnuHash, out ulong gnuOff) && gnuOff + 16 <= (ulong)data.Length)
                {
                    symCount = EstimateGnuHashSymCount(data, info.Is64Bit, gnuOff);
                }
                else if (strFileOff > symFileOff)
                {
                    symCount = (strFileOff - symFileOff) / dtSyment;
                }

                if (symCount > 0 && symCount < 200000)
                {
                    ReadSymtab(data, info, symFileOff, symCount, dtSyment, strFileOff, dtStrsz);
                }
            }
        }
    }

    private static ulong EstimateGnuHashSymCount(ReadOnlySpan<byte> data, bool is64, ulong gnuOff)
    {
        int o = (int)gnuOff;
        uint nbuckets = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o, 4));
        uint symoffset = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 4, 4));
        uint bloomSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 8, 4));
        ulong bucketsOff = gnuOff + 16 + (ulong)bloomSize * (is64 ? 8UL : 4UL);
        if (bucketsOff + (ulong)nbuckets * 4 > (ulong)data.Length) return 0;

        uint maxSym = 0;
        for (uint i = 0; i < nbuckets; i++)
        {
            uint b = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)(bucketsOff + i * 4), 4));
            if (b > maxSym) maxSym = b;
        }
        if (maxSym < symoffset) return symoffset;

        ulong chainsOff = bucketsOff + (ulong)nbuckets * 4;
        uint idx = maxSym;
        while (true)
        {
            ulong cOff = chainsOff + (ulong)(idx - symoffset) * 4;
            if (cOff + 4 > (ulong)data.Length) break;
            uint chain = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)cOff, 4));
            idx++;
            if ((chain & 1) != 0) break;
            if (idx > 200000) break;
        }
        return idx;
    }

    private static void ReadSymtab(ReadOnlySpan<byte> data, ElfInfo info, ulong symOff, ulong symCount, ulong symEntSize, ulong strOff, ulong strSize)
    {
        ulong strEnd = Math.Min((ulong)data.Length, strOff + strSize);
        for (ulong i = 0; i < symCount; i++)
        {
            ulong off = symOff + i * symEntSize;
            if (off + symEntSize > (ulong)data.Length) break;
            int o = (int)off;

            uint stName;
            byte stInfo;
            ushort stShndx;
            ulong stValue;

            if (info.Is64Bit)
            {
                stName = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o, 4));
                stInfo = data[o + 4];
                stShndx = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(o + 6, 2));
                stValue = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(o + 8, 8));
            }
            else
            {
                stName = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o, 4));
                stValue = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(o + 4, 4));
                stInfo = data[o + 12];
                stShndx = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(o + 14, 2));
            }

            if (stShndx == SHN_UNDEF || stValue == 0) continue;
            byte stType = (byte)(stInfo & 0xf);
            if (stType == STT_GNU_IFUNC) continue;

            string? name = ReadCString(data, strOff + stName, strEnd);
            if (!string.IsNullOrEmpty(name) && !info.ExportedSymbols.ContainsKey(name))
            {
                info.ExportedSymbols[name] = stValue;
            }
        }
    }

    private static string? ReadCString(ReadOnlySpan<byte> data, ulong offset, ulong limit)
    {
        if (offset >= limit || offset >= (ulong)data.Length) return null;
        int start = (int)offset;
        int max = (int)Math.Min(limit, (ulong)data.Length);
        int end = start;
        while (end < max && data[end] != 0) end++;
        if (end == start) return null;
        return Encoding.ASCII.GetString(data.Slice(start, end - start));
    }

    public static List<ProcVma> ParseProcMaps(string mapsText)
    {
        var list = new List<ProcVma>();
        if (string.IsNullOrEmpty(mapsText)) return list;

        using var sr = new StringReader(mapsText);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5) continue;
            int dash = parts[0].IndexOf('-');
            if (dash <= 0) continue;
            if (!ulong.TryParse(parts[0].Substring(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong start)) continue;
            if (!ulong.TryParse(parts[0].Substring(dash + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong end)) continue;
            if (!ulong.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong fileOff)) continue;

            string path = parts.Length >= 6 ? string.Join(" ", parts.Skip(5)) : "";
            var vma = new ProcVma
            {
                Start = start,
                End = end,
                Perms = parts[1],
                FileOffset = fileOff,
                Path = path,
                CoalescedBssEnd = end
            };

            // #83: Coalesce immediately-following anonymous rw-p VMA (.bss tail pages)
            if (list.Count > 0 && string.IsNullOrEmpty(path) && vma.Perms == "rw-p")
            {
                var prev = list[list.Count - 1];
                if (!string.IsNullOrEmpty(prev.Path) && prev.Perms == "rw-p" && vma.Start == prev.EffectiveEnd)
                {
                    prev.CoalescedBssEnd = vma.End;
                }
            }

            list.Add(vma);
        }
        return list;
    }

    public static List<ProcVma> ReadProcMaps(int pid)
    {
        if (!Compat.IsLinux() || pid <= 0) return new List<ProcVma>();
        try
        {
            return ParseProcMaps(File.ReadAllText($"/proc/{pid}/maps"));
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
