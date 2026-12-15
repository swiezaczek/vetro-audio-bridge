using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using AudioBridge;

namespace AudioBridge.Tests;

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

internal sealed class KoElfImage
{
    public const ushort ET_REL = KoElfConst.ET_REL;
    public const ushort EM_ARM = KoElfConst.EM_ARM;
    public const ushort EM_AARCH64 = KoElfConst.EM_AARCH64;

    public const uint SHT_NULL = KoElfConst.SHT_NULL;
    public const uint SHT_PROGBITS = KoElfConst.SHT_PROGBITS;
    public const uint SHT_SYMTAB = KoElfConst.SHT_SYMTAB;
    public const uint SHT_STRTAB = KoElfConst.SHT_STRTAB;
    public const uint SHT_NOBITS = KoElfConst.SHT_NOBITS;
    public const uint SHT_REL = KoElfConst.SHT_REL;

    public const byte R_ARM_ABS32 = KoElfConst.R_ARM_ABS32;
    public const byte R_ARM_CALL = KoElfConst.R_ARM_CALL;
    public const byte R_ARM_JUMP24 = KoElfConst.R_ARM_JUMP24;
    public const byte R_ARM_MOVW_ABS_NC = KoElfConst.R_ARM_MOVW_ABS_NC;
    public const byte R_ARM_MOVT_ABS = KoElfConst.R_ARM_MOVT_ABS;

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
    public static KoElfImage? ParseBytes(byte[] data, out string error, bool computeSha256 = false)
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
            Sha256 = computeSha256 ? Compat.Sha256HexLower(data) : ""
        };

        if (eType != KoElfConst.ET_REL)
        {
            error = $"not-et-rel(type={eType})";
            return img;
        }
        if (is64 || eMachine == KoElfConst.EM_AARCH64)
        {
            error = "unsupported-arch-aarch64";
            return img;
        }
        if (eMachine != KoElfConst.EM_ARM)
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

        img.Sections.Capacity = shNum;
        for (int i = 0; i < shNum; i++)
        {
            int o = (int)(shOff + (uint)(i * shEntSize));
            img.Sections.Add(new KoSection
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
            });
        }

        var shStrBytes = img.GetSectionSpan(img.Sections[shStrNdx]);
        for (int i = 0; i < shNum; i++)
        {
            int o = (int)(shOff + (uint)(i * shEntSize));
            uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(o, 4));
            img.Sections[i].Name = KoElfStreamReader.ReadNullTermAscii(shStrBytes, nameOff);
        }

        KoSection? symTabSec = null;
        for (int i = 0; i < img.Sections.Count; i++)
        {
            if (img.Sections[i].Type == KoElfConst.SHT_SYMTAB)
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
            img.Symbols.Capacity = symCount;
            for (int i = 0; i < symCount; i++)
            {
                int so = i * entSz;
                uint stName = BinaryPrimitives.ReadUInt32LittleEndian(symBytes.Slice(so, 4));
                img.Symbols.Add(new KoSymbol
                {
                    Index = i,
                    Name = KoElfStreamReader.ReadNullTermAscii(strTabBytes, stName),
                    Value = BinaryPrimitives.ReadUInt32LittleEndian(symBytes.Slice(so + 4, 4)),
                    Size = BinaryPrimitives.ReadUInt32LittleEndian(symBytes.Slice(so + 8, 4)),
                    Info = symBytes[so + 12],
                    Other = symBytes[so + 13],
                    Shndx = BinaryPrimitives.ReadUInt16LittleEndian(symBytes.Slice(so + 14, 2))
                });
            }
        }

        for (int i = 0; i < img.Sections.Count; i++)
        {
            var sec = img.Sections[i];
            if (sec.Type != KoElfConst.SHT_REL) continue;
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
}
