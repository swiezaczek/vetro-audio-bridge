using System.Buffers.Binary;
using System.Text;

namespace AudioBridge;

internal sealed class KoSection
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public uint Type { get; set; }
    public uint Flags { get; set; }
    public uint Addr { get; set; }
    public uint Offset { get; set; }
    public uint Size { get; set; }
    public uint Link { get; set; }
    public uint Info { get; set; }
    public uint AddrAlign { get; set; }
    public uint EntSize { get; set; }
}

internal sealed class KoSymbol
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public uint Value { get; set; }
    public uint Size { get; set; }
    public byte Info { get; set; }
    public byte Other { get; set; }
    public ushort Shndx { get; set; }

    public byte Bind => (byte)(Info >> 4);
    public byte Type => (byte)(Info & 0x0f);
    public bool IsUndefined => Shndx == 0;
    public bool IsGlobal => Bind == 1;
}

internal sealed class KoRelocation
{
    public uint Offset { get; set; }
    public int SymIndex { get; set; }
    public byte RelType { get; set; }
    public string SymName { get; set; } = "";
    public ushort SymShndx { get; set; }
    public uint SymValue { get; set; }
}

internal sealed class KoElfImage
{
    public const ushort ET_REL = 1;
    public const ushort EM_ARM = 40;
    public const ushort EM_AARCH64 = 183;

    public const uint SHT_NULL = 0;
    public const uint SHT_PROGBITS = 1;
    public const uint SHT_SYMTAB = 2;
    public const uint SHT_STRTAB = 3;
    public const uint SHT_NOBITS = 8;
    public const uint SHT_REL = 9;

    public const byte R_ARM_ABS32 = 2;
    public const byte R_ARM_CALL = 28;
    public const byte R_ARM_JUMP24 = 29;
    public const byte R_ARM_MOVW_ABS_NC = 43;
    public const byte R_ARM_MOVT_ABS = 44;

    public byte[] RawBytes { get; set; } = Array.Empty<byte>();
    public bool Is64Bit { get; set; }
    public bool IsLittleEndian { get; set; }
    public ushort ElfType { get; set; }
    public ushort Machine { get; set; }
    public bool HasUepTrailer { get; set; }
    public string Sha256 { get; set; } = "";
    public List<KoSection> Sections { get; set; } = new();
    public List<KoSymbol> Symbols { get; set; } = new();
    public Dictionary<int, List<KoRelocation>> RelocationsByTargetSection { get; set; } = new();
    public List<KeyValuePair<string, string>> ModInfo { get; set; } = new();

    public KoSection? FindSection(string name)
    {
        for (int i = 0; i < Sections.Count; i++)
        {
            if (string.Equals(Sections[i].Name, name, StringComparison.Ordinal))
                return Sections[i];
        }
        return null;
    }

    public ReadOnlySpan<byte> GetSectionSpan(KoSection? sec)
    {
        if (sec == null || sec.Type == SHT_NOBITS || sec.Size == 0)
            return ReadOnlySpan<byte>.Empty;
        long end = (long)sec.Offset + sec.Size;
        if (sec.Offset > (uint)RawBytes.Length || end > RawBytes.Length)
            return ReadOnlySpan<byte>.Empty;
        return RawBytes.AsSpan((int)sec.Offset, (int)sec.Size);
    }

    public List<KoSymbol> FindSymbolsByName(string name)
    {
        var list = new List<KoSymbol>();
        for (int i = 0; i < Symbols.Count; i++)
        {
            if (string.Equals(Symbols[i].Name, name, StringComparison.Ordinal))
                list.Add(Symbols[i]);
        }
        return list;
    }

    public KoSymbol? FindDefinedSymbol(string name, int? requiredShndx = null)
    {
        for (int i = 0; i < Symbols.Count; i++)
        {
            var s = Symbols[i];
            if (s.IsUndefined) continue;
            if (requiredShndx.HasValue && s.Shndx != requiredShndx.Value) continue;
            if (string.Equals(s.Name, name, StringComparison.Ordinal))
                return s;
        }
        return null;
    }

    public bool HasSymbolPrefix(string prefix)
    {
        for (int i = 0; i < Symbols.Count; i++)
        {
            if (Symbols[i].Name.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public bool HasExportedSymbol(string name)
    {
        string ksym = "__ksymtab_" + name;
        for (int i = 0; i < Symbols.Count; i++)
        {
            if (string.Equals(Symbols[i].Name, ksym, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public List<KoRelocation> GetRelocationsForSection(int targetShndx)
    {
        return RelocationsByTargetSection.TryGetValue(targetShndx, out var list) ? list : new List<KoRelocation>();
    }

    public string? GetModInfoValue(string key)
    {
        for (int i = 0; i < ModInfo.Count; i++)
        {
            if (string.Equals(ModInfo[i].Key, key, StringComparison.Ordinal))
                return ModInfo[i].Value;
        }
        return null;
    }
}

internal static class KoElfParser
{
    public static KoElfImage? ParseFile(string path, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            error = "file-not-found";
            return null;
        }
        try
        {
            byte[] data = File.ReadAllBytes(path);
            return ParseBytes(data, out error);
        }
        catch (Exception ex)
        {
            error = "read-failed:" + ex.Message;
            return null;
        }
    }

    public static KoElfImage? ParseBytes(byte[] data, out string error)
    {
        error = "";
        if (data == null || data.Length < 52)
        {
            error = "too-small";
            return null;
        }
        if (data[0] != 0x7f || data[1] != (byte)'E' || data[2] != (byte)'L' || data[3] != (byte)'F')
        {
            error = "bad-elf-magic";
            return null;
        }
        byte elfClass = data[4];
        byte elfData = data[5];
        if ((elfClass != 1 && elfClass != 2) || elfData != 1)
        {
            error = "unsupported-elf-class-or-endian";
            return null;
        }

        bool is64 = elfClass == 2;
        if (is64 && data.Length < 64)
        {
            error = "truncated-elf64-ehdr";
            return null;
        }

        ushort eType = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(16, 2));
        ushort eMachine = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(18, 2));

        var img = new KoElfImage
        {
            RawBytes = data,
            Is64Bit = is64,
            IsLittleEndian = true,
            ElfType = eType,
            Machine = eMachine,
            HasUepTrailer = HasUepMarker(data),
            Sha256 = Compat.Sha256HexLower(data)
        };

        if (eType != KoElfImage.ET_REL)
        {
            error = $"not-et-rel(type={eType})";
            return img;
        }
        if (is64 || eMachine == KoElfImage.EM_AARCH64)
        {
            error = "unsupported-arch-aarch64";
            return img;
        }
        if (eMachine != KoElfImage.EM_ARM)
        {
            error = $"unsupported-arch(machine={eMachine})";
            return img;
        }

        uint shOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(32, 4));
        ushort shEntSize = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(46, 2));
        ushort shNum = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(48, 2));
        ushort shStrNdx = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(50, 2));

        if (shEntSize < 40 || shNum == 0 || shStrNdx >= shNum)
        {
            error = "invalid-shdr-table";
            return null;
        }
        long shTableEnd = (long)shOff + (long)shNum * shEntSize;
        if (shTableEnd > data.Length)
        {
            error = "truncated-shdr-table";
            return null;
        }

        for (int i = 0; i < shNum; i++)
        {
            int o = (int)(shOff + (uint)(i * shEntSize));
            var sec = new KoSection
            {
                Index = i,
                Type = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 4, 4)),
                Flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 8, 4)),
                Addr = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 12, 4)),
                Offset = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 16, 4)),
                Size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 20, 4)),
                Link = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 24, 4)),
                Info = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 28, 4)),
                AddrAlign = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 32, 4)),
                EntSize = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o + 36, 4))
            };
            img.Sections.Add(sec);
        }

        // Resolve section names from .shstrtab
        var shStrSec = img.Sections[shStrNdx];
        var shStrBytes = img.GetSectionSpan(shStrSec);
        for (int i = 0; i < shNum; i++)
        {
            int o = (int)(shOff + (uint)(i * shEntSize));
            uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4));
            img.Sections[i].Name = ReadNullTermAscii(shStrBytes, nameOff);
        }

        // Parse SHT_SYMTAB + linked SHT_STRTAB
        KoSection? symTabSec = null;
        for (int i = 0; i < img.Sections.Count; i++)
        {
            if (img.Sections[i].Type == KoElfImage.SHT_SYMTAB)
            {
                symTabSec = img.Sections[i];
                break;
            }
        }
        if (symTabSec != null && symTabSec.Link < (uint)img.Sections.Count)
        {
            var strTabBytes = img.GetSectionSpan(img.Sections[(int)symTabSec.Link]);
            var symBytes = img.GetSectionSpan(symTabSec);
            int entSz = symTabSec.EntSize >= 16 ? (int)symTabSec.EntSize : 16;
            int symCount = symBytes.Length / entSz;
            for (int i = 0; i < symCount; i++)
            {
                int so = i * entSz;
                uint stName = BinaryPrimitives.ReadUInt32LittleEndian(symBytes.Slice(so, 4));
                var sym = new KoSymbol
                {
                    Index = i,
                    Name = ReadNullTermAscii(strTabBytes, stName),
                    Value = BinaryPrimitives.ReadUInt32LittleEndian(symBytes.Slice(so + 4, 4)),
                    Size = BinaryPrimitives.ReadUInt32LittleEndian(symBytes.Slice(so + 8, 4)),
                    Info = symBytes[so + 12],
                    Other = symBytes[so + 13],
                    Shndx = BinaryPrimitives.ReadUInt16LittleEndian(symBytes.Slice(so + 14, 2))
                };
                img.Symbols.Add(sym);
            }
        }

        // Parse all SHT_REL sections
        for (int i = 0; i < img.Sections.Count; i++)
        {
            var sec = img.Sections[i];
            if (sec.Type != KoElfImage.SHT_REL) continue;
            var relBytes = img.GetSectionSpan(sec);
            int entSz = sec.EntSize >= 8 ? (int)sec.EntSize : 8;
            int relCount = relBytes.Length / entSz;
            int targetIdx = (int)sec.Info;
            if (!img.RelocationsByTargetSection.TryGetValue(targetIdx, out var list))
            {
                list = new List<KoRelocation>(relCount);
                img.RelocationsByTargetSection[targetIdx] = list;
            }
            for (int r = 0; r < relCount; r++)
            {
                int ro = r * entSz;
                uint rOff = BinaryPrimitives.ReadUInt32LittleEndian(relBytes.Slice(ro, 4));
                uint rInfo = BinaryPrimitives.ReadUInt32LittleEndian(relBytes.Slice(ro + 4, 4));
                int symIdx = (int)(rInfo >> 8);
                byte relType = (byte)(rInfo & 0xFF);
                KoSymbol? sym = (symIdx >= 0 && symIdx < img.Symbols.Count) ? img.Symbols[symIdx] : null;
                list.Add(new KoRelocation
                {
                    Offset = rOff,
                    SymIndex = symIdx,
                    RelType = relType,
                    SymName = sym?.Name ?? "",
                    SymShndx = sym?.Shndx ?? 0,
                    SymValue = sym?.Value ?? 0
                });
            }
        }

        // Parse .modinfo NUL-separated key=value entries
        var modInfoSec = img.FindSection(".modinfo");
        if (modInfoSec != null)
        {
            var mi = img.GetSectionSpan(modInfoSec);
            int pos = 0;
            while (pos < mi.Length)
            {
                while (pos < mi.Length && mi[pos] == 0) pos++;
                if (pos >= mi.Length) break;
                int start = pos;
                while (pos < mi.Length && mi[pos] != 0) pos++;
                string entry = Encoding.ASCII.GetString(mi.Slice(start, pos - start));
                int eq = entry.IndexOf('=');
                if (eq > 0)
                {
                    img.ModInfo.Add(new KeyValuePair<string, string>(
                        entry.Substring(0, eq),
                        entry.Substring(eq + 1)));
                }
            }
        }

        return img;
    }

    private static bool HasUepMarker(byte[] data)
    {
        int start = Math.Max(0, data.Length - 64);
        for (int i = data.Length - 4; i >= start; i--)
        {
            if (data[i] == (byte)':' && data[i + 1] == (byte)'U' && data[i + 2] == (byte)'E' && data[i + 3] == (byte)'P')
                return true;
        }
        return false;
    }

    private static string ReadNullTermAscii(ReadOnlySpan<byte> table, uint offset)
    {
        if (offset >= (uint)table.Length) return "";
        int start = (int)offset;
        int end = start;
        while (end < table.Length && table[end] != 0) end++;
        if (end == start) return "";
        return Encoding.ASCII.GetString(table.Slice(start, end - start));
    }
}
