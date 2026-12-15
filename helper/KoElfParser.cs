using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AudioBridge;

internal static class KoElfConst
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
}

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

internal sealed class KoRelocation
{
    public uint Offset { get; set; }
    public int SymIndex { get; set; }
    public byte RelType { get; set; }
    public string SymName { get; set; } = "";
    public ushort SymShndx { get; set; }
    public uint SymValue { get; set; }
}

/// <summary>
/// Streaming zero-LOH ELF32 ET_REL reader for on-device kernel module discovery ([H1]/[H4]).
/// Backs both FileStream (sequential on-device files) and MemoryStream (synthetic byte[] tests).
/// </summary>
internal sealed class KoElfStreamReader : IDisposable
{
    private const int StreamChunkBytes = 65536; // 64 KiB (strictly SOH < 85,000 B)
    private const int MaxPooledStrTabBytes = 65536;

    private readonly Stream _stream;
    private readonly long _fileLen;
    private KoSection? _symTabSec;
    private byte[]? _strTabBuf;
    private int _strTabLen;
    private bool _strTabPooled;
    private bool _disposed;

    public bool Is64Bit { get; private set; }
    public ushort ElfType { get; private set; }
    public ushort Machine { get; private set; }
    public string Sha256 { get; private set; } = "";
    public List<KoSection> Sections { get; } = new();

    private KoElfStreamReader(Stream stream, long fileLen)
    {
        _stream = stream;
        _fileLen = fileLen;
    }

    public static KoElfStreamReader? Open(string path, bool computeSha256, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            error = "file-not-found";
            return null;
        }
        try
        {
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.None);
            return OpenStream(fs, computeSha256, out error);
        }
        catch (Exception ex)
        {
            error = "read-failed:" + ex.Message;
            return null;
        }
    }

    public static KoElfStreamReader? OpenBytes(byte[] data, bool computeSha256, out string error)
    {
        if (data == null || data.Length < 52)
        {
            error = "too-small";
            return null;
        }
        return OpenStream(new MemoryStream(data, writable: false), computeSha256, out error);
    }

    private static KoElfStreamReader? OpenStream(Stream stream, bool computeSha256, out string error)
    {
        error = "";
        KoElfStreamReader? reader = null;
        try
        {
            long len = stream.Length;
            if (len < 52)
            {
                error = "too-small";
                stream.Dispose();
                return null;
            }

            Span<byte> ehdr = stackalloc byte[52];
            if (!ReadExact(stream, ehdr))
            {
                error = "too-small";
                stream.Dispose();
                return null;
            }
            if (ehdr[0] != 0x7f || ehdr[1] != (byte)'E' || ehdr[2] != (byte)'L' || ehdr[3] != (byte)'F')
            {
                error = "bad-elf-magic";
                stream.Dispose();
                return null;
            }
            byte elfClass = ehdr[4];
            byte elfData = ehdr[5];
            if ((elfClass != 1 && elfClass != 2) || elfData != 1)
            {
                error = "unsupported-elf-class-or-endian";
                stream.Dispose();
                return null;
            }

            bool is64 = elfClass == 2;
            if (is64 && len < 64)
            {
                error = "truncated-elf64-ehdr";
                stream.Dispose();
                return null;
            }

            ushort eType = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.Slice(16, 2));
            ushort eMachine = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.Slice(18, 2));

            if (eType != KoElfConst.ET_REL)
            {
                error = $"not-et-rel(type={eType})";
                stream.Dispose();
                return null;
            }
            if (is64 || eMachine == KoElfConst.EM_AARCH64)
            {
                error = "unsupported-arch-aarch64";
                stream.Dispose();
                return null;
            }
            if (eMachine != KoElfConst.EM_ARM)
            {
                error = $"unsupported-arch(machine={eMachine})";
                stream.Dispose();
                return null;
            }

            uint shOff = BinaryPrimitives.ReadUInt32LittleEndian(ehdr.Slice(32, 4));
            ushort shEntSize = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.Slice(46, 2));
            ushort shNum = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.Slice(48, 2));
            ushort shStrNdx = BinaryPrimitives.ReadUInt16LittleEndian(ehdr.Slice(50, 2));

            if (shEntSize < 40 || shNum == 0 || shStrNdx >= shNum)
            {
                error = "invalid-shdr-table";
                stream.Dispose();
                return null;
            }
            long shTableBytes = (long)shNum * shEntSize;
            long shTableEnd = (long)shOff + shTableBytes;
            if (shTableBytes > 4 * 1024 * 1024 || shTableEnd > len)
            {
                error = "truncated-shdr-table";
                stream.Dispose();
                return null;
            }

            reader = new KoElfStreamReader(stream, len)
            {
                Is64Bit = is64,
                ElfType = eType,
                Machine = eMachine
            };
            stream = null!; // owned by reader now

            if (computeSha256)
            {
                reader.Sha256 = ComputeStreamSha256Streaming(reader._stream);
            }

            bool shPooled = shTableBytes <= MaxPooledStrTabBytes;
            byte[] shBuf = shPooled ? ArrayPool<byte>.Shared.Rent((int)shTableBytes) : new byte[shTableBytes];
            try
            {
                reader._stream.Seek(shOff, SeekOrigin.Begin);
                if (!ReadExact(reader._stream, shBuf.AsSpan(0, (int)shTableBytes)))
                {
                    error = "truncated-shdr-table";
                    reader.Dispose();
                    return null;
                }

                uint[] nameOffs = new uint[shNum];
                reader.Sections.Capacity = shNum;
                for (int i = 0; i < shNum; i++)
                {
                    int o = i * shEntSize;
                    nameOffs[i] = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o, 4));
                    var sec = new KoSection
                    {
                        Index = i,
                        Type = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 4, 4)),
                        Flags = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 8, 4)),
                        Addr = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 12, 4)),
                        Offset = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 16, 4)),
                        Size = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 20, 4)),
                        Link = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 24, 4)),
                        Info = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 28, 4)),
                        AddrAlign = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 32, 4)),
                        EntSize = BinaryPrimitives.ReadUInt32LittleEndian(shBuf.AsSpan(o + 36, 4))
                    };
                    reader.Sections.Add(sec);
                    if (reader._symTabSec == null && sec.Type == KoElfConst.SHT_SYMTAB)
                        reader._symTabSec = sec;
                }

                var shStrSec = reader.Sections[shStrNdx];
                byte[] shStrBytes = reader.ReadSectionBytes(shStrSec);
                for (int i = 0; i < shNum; i++)
                {
                    reader.Sections[i].Name = ReadNullTermAscii(shStrBytes, nameOffs[i]);
                }
            }
            finally
            {
                if (shPooled) ArrayPool<byte>.Shared.Return(shBuf);
            }

            return reader;
        }
        catch (Exception ex)
        {
            error = "read-failed:" + ex.Message;
            reader?.Dispose();
            stream?.Dispose();
            return null;
        }
    }

    public KoSection? FindSection(string name)
    {
        for (int i = 0; i < Sections.Count; i++)
        {
            if (string.Equals(Sections[i].Name, name, StringComparison.Ordinal))
                return Sections[i];
        }
        return null;
    }

    public byte[] ReadSectionBytes(KoSection? sec)
    {
        if (sec == null || sec.Type == KoElfConst.SHT_NOBITS || sec.Size == 0)
            return Array.Empty<byte>();
        long end = (long)sec.Offset + sec.Size;
        if (sec.Offset > _fileLen || end > _fileLen)
            return Array.Empty<byte>();
        byte[] buf = new byte[sec.Size];
        _stream.Seek(sec.Offset, SeekOrigin.Begin);
        return ReadExact(_stream, buf) ? buf : Array.Empty<byte>();
    }

    public byte[] ReadSlice(KoSection sec, uint relOff, uint length)
    {
        if (sec.Type == KoElfConst.SHT_NOBITS || length == 0)
            return Array.Empty<byte>();
        if ((long)relOff + length > sec.Size)
            return Array.Empty<byte>();
        long fileOff = (long)sec.Offset + relOff;
        if (fileOff + length > _fileLen)
            return Array.Empty<byte>();
        byte[] buf = new byte[length];
        _stream.Seek(fileOff, SeekOrigin.Begin);
        return ReadExact(_stream, buf) ? buf : Array.Empty<byte>();
    }

    public List<KeyValuePair<string, string>> ParseModInfo()
    {
        var list = new List<KeyValuePair<string, string>>();
        var modInfoSec = FindSection(".modinfo");
        if (modInfoSec == null) return list;
        byte[] mi = ReadSectionBytes(modInfoSec);
        int pos = 0;
        while (pos < mi.Length)
        {
            while (pos < mi.Length && mi[pos] == 0) pos++;
            if (pos >= mi.Length) break;
            int start = pos;
            while (pos < mi.Length && mi[pos] != 0) pos++;
            string entry = Encoding.ASCII.GetString(mi, start, pos - start);
            int eq = entry.IndexOf('=');
            if (eq > 0)
            {
                list.Add(new KeyValuePair<string, string>(
                    entry.Substring(0, eq),
                    entry.Substring(eq + 1)));
            }
        }
        return list;
    }

    private bool EnsureStrTabLoaded()
    {
        if (_strTabBuf != null) return true;
        if (_symTabSec == null || _symTabSec.Link >= (uint)Sections.Count) return false;
        var strSec = Sections[(int)_symTabSec.Link];
        if (strSec.Size == 0 || (long)strSec.Offset + strSec.Size > _fileLen) return false;
        int sz = (int)strSec.Size;
        bool pool = sz <= MaxPooledStrTabBytes;
        byte[] buf = pool ? ArrayPool<byte>.Shared.Rent(sz) : new byte[sz];
        _stream.Seek(strSec.Offset, SeekOrigin.Begin);
        if (!ReadExact(_stream, buf.AsSpan(0, sz)))
        {
            if (pool) ArrayPool<byte>.Shared.Return(buf);
            return false;
        }
        _strTabBuf = buf;
        _strTabLen = sz;
        _strTabPooled = pool;
        return true;
    }

    public delegate void SymbolVisitor(int index, ReadOnlySpan<byte> nameUtf8, uint value, uint size, byte info, ushort shndx);

    public void ScanSymbols(SymbolVisitor visitor)
    {
        if (_symTabSec == null || !EnsureStrTabLoaded()) return;
        if ((long)_symTabSec.Offset + _symTabSec.Size > _fileLen) return;

        int entSz = _symTabSec.EntSize >= 16 ? (int)_symTabSec.EntSize : 16;
        int totalSyms = (int)(_symTabSec.Size / (uint)entSz);
        if (totalSyms <= 0) return;

        int maxPerChunk = Math.Max(1, StreamChunkBytes / entSz);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(maxPerChunk * entSz);
        try
        {
            ReadOnlySpan<byte> strSpan = _strTabBuf.AsSpan(0, _strTabLen);
            int idx = 0;
            _stream.Seek(_symTabSec.Offset, SeekOrigin.Begin);
            while (idx < totalSyms)
            {
                int batch = Math.Min(maxPerChunk, totalSyms - idx);
                int byteLen = batch * entSz;
                if (!ReadExact(_stream, chunk.AsSpan(0, byteLen))) break;
                for (int i = 0; i < batch; i++)
                {
                    int so = i * entSz;
                    uint stName = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(so, 4));
                    uint stValue = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(so + 4, 4));
                    uint stSize = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(so + 8, 4));
                    byte stInfo = chunk[so + 12];
                    ushort stShndx = BinaryPrimitives.ReadUInt16LittleEndian(chunk.AsSpan(so + 14, 2));
                    ReadOnlySpan<byte> nameBytes = SliceNullTerm(strSpan, stName);
                    visitor(idx + i, nameBytes, stValue, stSize, stInfo, stShndx);
                }
                idx += batch;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    public bool ReadSymbolInfo(int symIdx, out string name, out ushort shndx, out uint value)
    {
        name = "";
        shndx = 0;
        value = 0;
        if (_symTabSec == null || symIdx < 0 || !EnsureStrTabLoaded()) return false;
        int entSz = _symTabSec.EntSize >= 16 ? (int)_symTabSec.EntSize : 16;
        long relOff = (long)symIdx * entSz;
        if (relOff + 16 > _symTabSec.Size) return false;
        long fileOff = (long)_symTabSec.Offset + relOff;
        if (fileOff + 16 > _fileLen) return false;

        Span<byte> raw = stackalloc byte[16];
        _stream.Seek(fileOff, SeekOrigin.Begin);
        if (!ReadExact(_stream, raw)) return false;

        uint stName = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(0, 4));
        value = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(4, 4));
        shndx = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(14, 2));
        name = ReadNullTermAscii(_strTabBuf.AsSpan(0, _strTabLen), stName);
        return true;
    }

    public delegate void RelocVisitor(uint offset, int symIndex, byte relType);

    public void ScanRelocations(int targetShndx, RelocVisitor visitor)
    {
        byte[]? chunk = null;
        try
        {
            for (int i = 0; i < Sections.Count; i++)
            {
                var sec = Sections[i];
                if (sec.Type != KoElfConst.SHT_REL || (int)sec.Info != targetShndx) continue;
                if (sec.Size == 0 || (long)sec.Offset + sec.Size > _fileLen) continue;

                int entSz = sec.EntSize >= 8 ? (int)sec.EntSize : 8;
                int totalRels = (int)(sec.Size / (uint)entSz);
                if (totalRels <= 0) continue;

                int maxPerChunk = Math.Max(1, StreamChunkBytes / entSz);
                int needBytes = maxPerChunk * entSz;
                if (chunk == null || chunk.Length < needBytes)
                {
                    if (chunk != null) ArrayPool<byte>.Shared.Return(chunk);
                    chunk = ArrayPool<byte>.Shared.Rent(needBytes);
                }

                int idx = 0;
                _stream.Seek(sec.Offset, SeekOrigin.Begin);
                while (idx < totalRels)
                {
                    int batch = Math.Min(maxPerChunk, totalRels - idx);
                    int byteLen = batch * entSz;
                    if (!ReadExact(_stream, chunk.AsSpan(0, byteLen))) break;
                    for (int r = 0; r < batch; r++)
                    {
                        int ro = r * entSz;
                        uint rOff = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(ro, 4));
                        uint rInfo = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(ro + 4, 4));
                        visitor(rOff, (int)(rInfo >> 8), (byte)(rInfo & 0xFF));
                    }
                    idx += batch;
                }
            }
        }
        finally
        {
            if (chunk != null) ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static ReadOnlySpan<byte> SliceNullTerm(ReadOnlySpan<byte> table, uint offset)
    {
        if (offset >= (uint)table.Length) return ReadOnlySpan<byte>.Empty;
        int start = (int)offset;
        int end = start;
        while (end < table.Length && table[end] != 0) end++;
        return table.Slice(start, end - start);
    }

    internal static string ReadNullTermAscii(ReadOnlySpan<byte> table, uint offset)
    {
        if (offset >= (uint)table.Length) return "";
        int start = (int)offset;
        int end = start;
        while (end < table.Length && table[end] != 0) end++;
        if (end == start) return "";
        return Encoding.ASCII.GetString(table.Slice(start, end - start));
    }

    private static string ComputeStreamSha256Streaming(Stream s)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(StreamChunkBytes);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            s.Seek(0, SeekOrigin.Begin);
            int n;
            while ((n = s.Read(buf, 0, StreamChunkBytes)) > 0)
            {
                hasher.AppendData(buf, 0, n);
            }
            return Compat.ToHexStringLower(hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static bool ReadExact(Stream s, Span<byte> dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = s.Read(dst.Slice(total));
            if (n <= 0) return false;
            total += n;
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_strTabBuf != null)
        {
            if (_strTabPooled) ArrayPool<byte>.Shared.Return(_strTabBuf);
            _strTabBuf = null;
            _strTabLen = 0;
        }
        _stream.Dispose();
    }
}
