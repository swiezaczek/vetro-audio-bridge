using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;

namespace AudioBridge;

public sealed record SpatialBridgeSnapshot(
    bool Enabled,
    string Mode,
    string State,
    string Codec,
    bool AtmosPresent,
    uint FramesSent,
    uint Underruns,
    string FailClosedReason,
    bool AlsaDiscoveryOk,
    bool ModuleLoaded,
    int DelayMs,
    bool RingReady = false,
    uint Dec0CodecId = 0,
    uint Vr2438Rp = 0,
    uint Vr243cWp = 0)
{
    public static readonly SpatialBridgeSnapshot Disabled = new(
        Enabled: false,
        Mode: "off",
        State: "disabled",
        Codec: "none",
        AtmosPresent: false,
        FramesSent: 0,
        Underruns: 0,
        FailClosedReason: "",
        AlsaDiscoveryOk: false,
        ModuleLoaded: false,
        DelayMs: 0);

    public string Fingerprint() =>
        $"{Enabled}|{Mode}|{State}|{Codec}|{AtmosPresent}|{FramesSent}|{Underruns}|{FailClosedReason}|{AlsaDiscoveryOk}|{ModuleLoaded}|{DelayMs}|{RingReady}|{Dec0CodecId}";
}

public readonly record struct VabKernelStatus(
    uint Magic,
    uint Version,
    uint Mode,
    uint StateFlags,
    uint Vr2438Rp,
    uint Vr243cWp,
    uint AtmosPresent,
    uint Dec0Codec,
    uint Tx4Rp,
    uint RingWp,
    uint FramesWritten,
    uint LastRc)
{
    public const uint MAGIC_SBAV = KoHollower.VabStatusMagic; // 0x56414253 ("VABS")
    public const int SIZE = KoHollower.VabStatusBytes;        // 48

    public bool Valid => Magic == MAGIC_SBAV;
    public bool V2bActive => Mode == 1u;
    public bool V14Active => Mode == 2u || Mode == 3u;
    public bool Tx4Active => (StateFlags & 0x02u) != 0;
    public bool V3CaApplied => (StateFlags & 0x08u) != 0;
    public bool EarcReady => (StateFlags & 0x1000u) != 0;
    public uint EarcState => (StateFlags >> 16) & 0xFu;
    public uint LoopbackMatchedBytes => LastRc;
    public uint V2bMidMainNonZeroWords => Mode == 1u ? (Tx4Rp & 0xFFFFu) : 0u;
    public uint V2bPriMainNonZeroWords => Mode == 1u ? ((Tx4Rp >> 16) & 0xFFFFu) : 0u;
    public uint V2bVr2460 => Mode == 1u ? LastRc : 0u;
    public ushort LastCa4020Low16 => (ushort)(LastRc & 0xFFFFu);
    public ushort LastCa3910Low16 => (ushort)((LastRc >> 16) & 0xFFFFu);

    public static VabKernelStatus Parse(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < SIZE) return default;
        return new VabKernelStatus(
            Magic: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x00, 4)),
            Version: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x04, 4)),
            Mode: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x08, 4)),
            StateFlags: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x0c, 4)),
            Vr2438Rp: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x10, 4)),
            Vr243cWp: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x14, 4)),
            AtmosPresent: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x18, 4)),
            Dec0Codec: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x1c, 4)),
            Tx4Rp: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x20, 4)),
            RingWp: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x24, 4)),
            FramesWritten: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x28, 4)),
            LastRc: BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x2c, 4)));
    }
}

public static class VabProtocol
{
    public const uint CMD_MAGIC = KoHollower.VabCmdMagic;        // 0x56414243 ("VABC")
    public const int CMD_HDR_SIZE = KoHollower.VabCmdHdrBytes;   // 16 B: {magic, op, arg0, arg1}

    public const uint OP_START_V2B     = KoHollower.VabOpStartV2b;
    public const uint OP_PUSH_MAT      = KoHollower.VabOpPushMat;
    public const uint OP_START_V14     = KoHollower.VabOpStartV14;
    public const uint OP_PUSH_PCM      = KoHollower.VabOpPushPcm;
    public const uint OP_STOP          = KoHollower.VabOpStop;
    public const uint OP_PAUSE_RESUME  = KoHollower.VabOpPauseResume;
    public const uint OP_LOOPBACK_TEST = KoHollower.VabOpLoopbackTest;
    public const uint OP_SET_CA        = KoHollower.VabOpSetCa;

    // dev_audio_aio_start_i2s mode IDs for OP_START_V14
    public const uint V14_MODE_PS_MAT_HBR = 10u;
    public const uint V14_MODE_PS_MCH_PCM = 7u;

    public const string DEBUGFS_PATH = "/sys/kernel/debug/vab_spatial";
    public const string SHM_RING_PATH = "/dev/shm/vab_es_ring";

    public const uint VSP1_MAGIC = 0x31505356u; // "VSP1"
    public const uint ESPK_MAGIC = 0x4B505345u; // "ESPK"
    public const uint SHM_HDR_SIZE = 128;
    public const uint SHM_RING_CAP = 262144;    // 256 KiB
    public const uint SHM_RING_MASK = SHM_RING_CAP - 1;
    public const int SHM_TOTAL_SIZE = (int)(SHM_HDR_SIZE + SHM_RING_CAP);
    public const int ESPK_HDR_SIZE = 24;

    public const uint ESPK_FLAG_FLUSH    = 1u << 0;
    public const uint ESPK_FLAG_EOS      = 1u << 1;
    public const uint ESPK_FLAG_KEYFRAME = 1u << 2;

    public static void WriteCmdHeader(Span<byte> dst, uint op, uint arg0 = 0, uint arg1 = 0)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x00, 4), CMD_MAGIC);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x04, 4), op);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x08, 4), arg0);
        BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(0x0c, 4), arg1);
    }
}

internal interface ISpatialSysOps
{
    bool IsArmv7Linux();
    AlsaDiscoveryPlan RunDiscovery();
    bool IsModuleLoaded(string modName);
    int FinitModule(string modName, byte[] koBytes, out int errno);
    int DeleteModule(string modName, out int errno);
    bool EnsureDebugfsMounted();
    int OpenDebugfs(out int errno);
    void CloseDebugfs(int fd);
    int WriteDebugfs(int fd, ReadOnlySpan<byte> data, out int errno);
    int ReadDebugfs(int fd, Span<byte> dst, out int errno);
    bool TryAcquireModuleLock(int timeoutMs, out IDisposable? acquired, out string error);
    int? GetPmState();
    int? GetSourceType();
    ulong MonotonicNs();
    void SleepMs(int ms);
    bool SetMainOutMute(bool muted);
}

internal sealed unsafe class LinuxSpatialSysOps : ISpatialSysOps
{
    private const int O_RDWR = 2;
    private const int O_CLOEXEC = 0x80000;
    private const int CLOCK_MONOTONIC = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeSpec
    {
        public int tv_sec;
        public int tv_nsec;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int NativeClose(int fd);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern IntPtr NativeRead(int fd, byte* buf, IntPtr count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern IntPtr NativeWrite(int fd, byte* buf, IntPtr count);

    [DllImport("libc", EntryPoint = "clock_gettime", SetLastError = true)]
    private static extern int NativeClockGettime(int clkId, out TimeSpec ts);

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int NativeSetxattr(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        byte[] value,
        IntPtr size,
        int flags);

    [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
    private static extern int NativeChmod([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    private readonly LinuxHdmiSysOps _hdmiOps = new();

    public bool IsArmv7Linux() =>
        Compat.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.Arm;

    public static (string CmacPath, string SdpAlsaPath, string SdpHdmiPath) ResolveKernelPaths()
    {
        string rel = LinuxHdmiSysOps.ReadKernelRelease();
        if (string.IsNullOrEmpty(rel)) return ("", "", "");
        string kbase = $"/lib/modules/{rel}/kernel";
        string cmac = Path.Combine(kbase, "crypto", "cmac.ko");
        string alsa = Path.Combine(kbase, "soc", "sdp_alsa.ko");
        string hdmi = Path.Combine(kbase, "soc", "sdp_hdmi.ko");
        if (!File.Exists(cmac)) cmac = $"/usr/lib/modules/{rel}/kernel/crypto/cmac.ko";
        if (!File.Exists(alsa)) alsa = $"/usr/lib/modules/{rel}/kernel/soc/sdp_alsa.ko";
        if (!File.Exists(hdmi)) hdmi = $"/usr/lib/modules/{rel}/kernel/soc/sdp_hdmi.ko";
        return (cmac, alsa, hdmi);
    }

    public AlsaDiscoveryPlan RunDiscovery()
    {
        if (!Compat.IsLinux())
            return new AlsaDiscoveryPlan { Ok = false, FailClosedReason = "non-linux" };
        var (cmac, alsa, hdmi) = ResolveKernelPaths();
        var plan = AlsaKernelDiscovery.DiscoverCached(cmac, alsa, hdmi);
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch { }
        return plan;
    }

    public bool IsModuleLoaded(string modName) => LinuxHdmiSysOps.IsKernelModuleLoaded(modName);
    public int FinitModule(string modName, byte[] koBytes, out int errno) => _hdmiOps.FinitModule(modName, koBytes, out errno);
    public int DeleteModule(string modName, out int errno) => _hdmiOps.DeleteModule(modName, out errno);

    public bool EnsureDebugfsMounted()
    {
        if (!Compat.IsLinux()) return false;
        if (File.Exists(VabProtocol.DEBUGFS_PATH)) return true;
        if (Directory.Exists("/sys/kernel/debug") && File.Exists("/sys/kernel/debug/gpio")) return true;
        try
        {
            // Check /proc/mounts first
            if (File.Exists("/proc/mounts") && File.ReadAllText("/proc/mounts").Contains("debugfs /sys/kernel/debug"))
                return true;
            var res = OutputDetector.RunProcessResult("/bin/mount", new[] { "-t", "debugfs", "none", "/sys/kernel/debug" }, 3000);
            return res.Ok || Directory.Exists("/sys/kernel/debug");
        }
        catch { return false; }
    }

    public int OpenDebugfs(out int errno)
    {
        errno = 0;
        if (!Compat.IsLinux()) { errno = 38; return -1; }
        int fd = NativeOpen(VabProtocol.DEBUGFS_PATH, O_RDWR | O_CLOEXEC);
        if (fd < 0) errno = Marshal.GetLastWin32Error();
        return fd;
    }

    public void CloseDebugfs(int fd)
    {
        if (fd >= 0 && Compat.IsLinux())
        {
            try { NativeClose(fd); } catch { }
        }
    }

    public int WriteDebugfs(int fd, ReadOnlySpan<byte> data, out int errno)
    {
        errno = 0;
        if (fd < 0 || !Compat.IsLinux()) { errno = 9; return -1; }
        fixed (byte* p = data)
        {
            IntPtr rc = NativeWrite(fd, p, (IntPtr)data.Length);
            long n = rc.ToInt64();
            if (n < 0) { errno = Marshal.GetLastWin32Error(); return -1; }
            return (int)n;
        }
    }

    public int ReadDebugfs(int fd, Span<byte> dst, out int errno)
    {
        errno = 0;
        if (fd < 0 || !Compat.IsLinux()) { errno = 9; return -1; }
        fixed (byte* p = dst)
        {
            IntPtr rc = NativeRead(fd, p, (IntPtr)dst.Length);
            long n = rc.ToInt64();
            if (n < 0) { errno = Marshal.GetLastWin32Error(); return -1; }
            return (int)n;
        }
    }

    public bool TryAcquireModuleLock(int timeoutMs, out IDisposable? acquired, out string error)
    {
        if (CrossShardLock.TryAcquire(CrossShardLock.DefaultLockPath, timeoutMs, out var lk, out error))
        {
            acquired = lk;
            return true;
        }
        acquired = null;
        return false;
    }

    public int? GetPmState() => OutputDetector.TryGetPmState();
    public int? GetSourceType() => OutputDetector.TryGetSourceType();

    public ulong MonotonicNs()
    {
        if (Compat.IsLinux() && NativeClockGettime(CLOCK_MONOTONIC, out var ts) == 0)
            return (ulong)ts.tv_sec * 1_000_000_000UL + (ulong)ts.tv_nsec;
        return (ulong)Compat.MonotonicMs() * 1_000_000UL;
    }

    public void SleepMs(int ms) => Thread.Sleep(ms);

    public bool SetMainOutMute(bool muted)
    {
        if (!Compat.IsLinux()) return false;
        try
        {
            var res = OutputDetector.RunProcessResult(
                "/usr/bin/amixer",
                new[] { "-c", "0", "cset", "name=main out mute", muted ? "on" : "off" },
                1500);
            return res.Ok;
        }
        catch { return false; }
    }

    public static void ApplySmackStar(string path)
    {
        if (!Compat.IsLinux()) return;
        try { NativeChmod(path, 0x1B6 /* 0666 */); } catch { }
        try
        {
            byte[] star = new byte[] { (byte)'*' };
            NativeSetxattr(path, "security.SMACK64", star, (IntPtr)1, 0);
        }
        catch { }
    }
}

/// <summary>
/// Lock-free SPSC shared-memory ES ring (/dev/shm/vab_es_ring) matching CodeSpatialAttach / CodeSpatialTap.
/// Supports both real mmap on Linux /dev/shm and in-memory backing buffer for Windows unit tests.
/// </summary>
public sealed class SpatialEsShmRing : IDisposable
{
    private readonly string? _path;
    private FileStream? _fs;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _view;
    private readonly byte[]? _memBacking;
    private bool _disposed;

    public bool IsInMemory => _memBacking != null;

    private SpatialEsShmRing(string path, FileStream fs, MemoryMappedFile mmf, MemoryMappedViewAccessor view)
    {
        _path = path;
        _fs = fs;
        _mmf = mmf;
        _view = view;
    }

    public SpatialEsShmRing()
    {
        _memBacking = new byte[VabProtocol.SHM_TOTAL_SIZE];
        InitHeader(0);
    }

    public static SpatialEsShmRing CreateOrOpenFile(string path = VabProtocol.SHM_RING_PATH)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
        var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        fs.SetLength(VabProtocol.SHM_TOTAL_SIZE);
        var mmf = MemoryMappedFile.CreateFromFile(fs, null, VabProtocol.SHM_TOTAL_SIZE, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        var view = mmf.CreateViewAccessor(0, VabProtocol.SHM_TOTAL_SIZE, MemoryMappedFileAccess.ReadWrite);
        LinuxSpatialSysOps.ApplySmackStar(path);
        var ring = new SpatialEsShmRing(path, fs, mmf, view);
        ring.InitHeader(0);
        return ring;
    }

    public void InitHeader(ulong initialHeartbeatNs)
    {
        WriteU32(0x00, VabProtocol.VSP1_MAGIC);   // "VSP1" LE (0x31505356)
        WriteU32(0x04, 1u);                       // version
        WriteU32(0x08, VabProtocol.SHM_RING_CAP); // 262144
        WriteU32(0x0c, VabProtocol.SHM_RING_MASK);
        WriteU32(0x10, 0u); // activeCodec (written by CodeSpatialAttach)
        WriteU32(0x14, 0u); // attachCount (incremented by CodeSpatialAttach)
        WriteU32(0x18, 1u); // flags: enabled
        WriteU32(0x1c, 0u); // flushSeq (written by CodeSpatialTap)
        WriteU64(0x20, initialHeartbeatNs);
        WriteU32(0x28, 0u); // wp (producer write pointer, CodeSpatialTap +0x28)
        WriteU32(0x2c, 0u);
        WriteU32(0x40, 0u); // rp (consumer read pointer, CodeSpatialTap +0x40)
        WriteU32(0x50, 0u); // dropCount (CodeSpatialTap +0x50)
        WriteU32(0x58, 0u); // delaySeq
        SetDelayMs(0);      // tsOffsetStr @ +0x60..+0x6f ("0\0")
        WriteU32(0x70, 0u); // readyState (0=not ready, 2=ready for CodeSpatialAttach)
    }

    public void UpdateHeartbeat(ulong monotonicNs, bool enabled = true)
    {
        WriteU32(0x18, enabled ? 1u : 0u);
        WriteU64(0x20, monotonicNs);
    }

    public void SetReady(bool ready) => WriteU32(0x70, ready ? 2u : 0u);
    public uint ReadReadyState() => ReadU32(0x70);

    public void SetDelayMs(int delayMs)
    {
        long delayNs = (long)Math.Clamp(delayMs, -150, 150) * 1_000_000L;
        string s = delayNs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Span<byte> buf = stackalloc byte[16];
        buf.Clear();
        int n = Math.Min(s.Length, 15);
        for (int i = 0; i < n; i++) buf[i] = (byte)s[i];
        WriteBytes(0x60, buf);
        WriteU32(0x58, unchecked(ReadU32(0x58) + 1u));
    }

    public string ReadTsOffsetString()
    {
        Span<byte> buf = stackalloc byte[16];
        ReadBytes(0x60, buf);
        int len = buf.IndexOf((byte)0);
        if (len < 0) len = 16;
        return System.Text.Encoding.ASCII.GetString(buf.Slice(0, len));
    }

    public uint ReadWp() => ReadU32(0x28);
    public uint ReadRp() => ReadU32(0x40);
    public void WriteRp(uint rp) => WriteU32(0x40, rp);
    public uint ReadActiveCodec() => ReadU32(0x10);
    public uint ReadAttachCount() => ReadU32(0x14);
    public uint ReadDropCount() => ReadU32(0x50);

    public static uint AlignUp8(int bytes) => (uint)((bytes + 7) & ~7);

    /// <summary>Producer helper (for unit tests mimicking CodeSpatialTap byte-for-byte).</summary>
    public bool TryPushPacket(ReadOnlySpan<byte> payload, ulong ptsNs = 0, uint flags = 0, uint seq = 0)
    {
        uint recBytes = AlignUp8(VabProtocol.ESPK_HDR_SIZE + payload.Length);
        uint wp = ReadU32(0x28);
        uint rp = ReadU32(0x40);
        uint used = unchecked(wp - rp);
        if (used + recBytes > VabProtocol.SHM_RING_CAP) return false;

        Span<byte> hdr = stackalloc byte[VabProtocol.ESPK_HDR_SIZE];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(0x00, 4), VabProtocol.ESPK_MAGIC);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(0x04, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(0x08, 8), ptsNs);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(0x10, 4), seq);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(0x14, 4), flags);

        WriteRingWrapped(wp, hdr);
        if (payload.Length > 0)
            WriteRingWrapped(unchecked(wp + (uint)VabProtocol.ESPK_HDR_SIZE), payload);
        Thread.MemoryBarrier();
        WriteU32(0x28, unchecked(wp + recBytes));
        return true;
    }

    /// <summary>Consumer helper: drains next ESPK packet into caller-provided buffer (0 heap alloc, matches CodeSpatialTap).</summary>
    public bool TryPopPacket(Span<byte> payloadBuf, out int payloadLen, out ulong ptsNs, out uint flags, out uint seq)
    {
        payloadLen = 0; ptsNs = 0; flags = 0; seq = 0;
        uint rp = ReadU32(0x40);
        uint wp = ReadU32(0x28);
        Thread.MemoryBarrier();
        uint avail = unchecked(wp - rp);
        if (avail < VabProtocol.ESPK_HDR_SIZE) return false;

        Span<byte> hdr = stackalloc byte[VabProtocol.ESPK_HDR_SIZE];
        ReadRingWrapped(rp, hdr);
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(0x00, 4));
        if (magic != VabProtocol.ESPK_MAGIC)
        {
            // Desync recovery: catch rp up to wp
            WriteU32(0x40, wp);
            return false;
        }
        uint sz = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(0x04, 4));
        uint recBytes = AlignUp8(VabProtocol.ESPK_HDR_SIZE + (int)sz);
        if (sz > VabProtocol.SHM_RING_CAP - VabProtocol.ESPK_HDR_SIZE || avail < recBytes)
            return false;

        ptsNs = BinaryPrimitives.ReadUInt64LittleEndian(hdr.Slice(0x08, 8));
        seq = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(0x10, 4));
        flags = BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(0x14, 4));

        if (sz > 0)
        {
            int copyLen = (int)Math.Min(sz, (uint)payloadBuf.Length);
            ReadRingWrapped(unchecked(rp + (uint)VabProtocol.ESPK_HDR_SIZE), payloadBuf.Slice(0, copyLen));
            payloadLen = copyLen;
        }
        WriteU32(0x40, unchecked(rp + recBytes));
        return true;
    }

    private void WriteRingWrapped(uint pos, ReadOnlySpan<byte> src)
    {
        uint off = pos & VabProtocol.SHM_RING_MASK;
        int first = (int)Math.Min((uint)src.Length, VabProtocol.SHM_RING_CAP - off);
        WriteBytes((int)(VabProtocol.SHM_HDR_SIZE + off), src.Slice(0, first));
        int rem = src.Length - first;
        if (rem > 0)
            WriteBytes((int)VabProtocol.SHM_HDR_SIZE, src.Slice(first, rem));
    }

    private void ReadRingWrapped(uint pos, Span<byte> dst)
    {
        uint off = pos & VabProtocol.SHM_RING_MASK;
        int first = (int)Math.Min((uint)dst.Length, VabProtocol.SHM_RING_CAP - off);
        ReadBytes((int)(VabProtocol.SHM_HDR_SIZE + off), dst.Slice(0, first));
        int rem = dst.Length - first;
        if (rem > 0)
            ReadBytes((int)VabProtocol.SHM_HDR_SIZE, dst.Slice(first, rem));
    }

    private uint ReadU32(int offset)
    {
        if (_memBacking != null) return BinaryPrimitives.ReadUInt32LittleEndian(_memBacking.AsSpan(offset, 4));
        return _view!.ReadUInt32(offset);
    }

    private void WriteU32(int offset, uint val)
    {
        if (_memBacking != null) { BinaryPrimitives.WriteUInt32LittleEndian(_memBacking.AsSpan(offset, 4), val); return; }
        _view!.Write(offset, val);
    }

    private void WriteU64(int offset, ulong val)
    {
        if (_memBacking != null) { BinaryPrimitives.WriteUInt64LittleEndian(_memBacking.AsSpan(offset, 8), val); return; }
        _view!.Write(offset, val);
    }

    private void WriteBytes(int offset, ReadOnlySpan<byte> src)
    {
        if (_memBacking != null) { src.CopyTo(_memBacking.AsSpan(offset, src.Length)); return; }
        // MemoryMappedViewAccessor has no Span overload in netcoreapp3.1; use small fixed scratch if needed
        byte[] tmp = System.Buffers.ArrayPool<byte>.Shared.Rent(src.Length);
        try
        {
            src.CopyTo(tmp);
            _view!.WriteArray(offset, tmp, 0, src.Length);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(tmp); }
    }

    private void ReadBytes(int offset, Span<byte> dst)
    {
        if (_memBacking != null) { _memBacking.AsSpan(offset, dst.Length).CopyTo(dst); return; }
        byte[] tmp = System.Buffers.ArrayPool<byte>.Shared.Rent(dst.Length);
        try
        {
            _view!.ReadArray(offset, tmp, 0, dst.Length);
            tmp.AsSpan(0, dst.Length).CopyTo(dst);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(tmp); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { WriteU32(0x70, 0u); } catch { } // triggers GST_PAD_PROBE_REMOVE in CodeSpatialTap!
        try { WriteU32(0x18, 0u); } catch { }
        try { _view?.Dispose(); } catch { }
        try { _mmf?.Dispose(); } catch { }
        try { _fs?.Dispose(); } catch { }
        _view = null; _mmf = null; _fs = null;
        if (!string.IsNullOrEmpty(_path))
        {
            try { if (File.Exists(_path)) File.Delete(_path); } catch { }
        }
    }
}

/// <summary>
/// Orchestrates PontusM HW 3D Spatial Audio:
/// - Etap 1 (V2b): HW Dolby MS12_MAT Atmos via u32InI2sDec0Hbr DRAM ring (PA 0x6BAE3000)
/// - Etap 2 (V14): eARC Raw HBR bit-exact (TrueHD MAT 2.0 Pc=0x16, DTS-HD/DTS:X Pc=0x11) + V3 CA=0x2F (5.1.2 LPCM)
/// 100% opt-in (hwSpatialMode == 'off' by default) and strictly fail-closed on any incompatibility.
/// </summary>
public sealed class SpatialBridgeController : IDisposable
{
    public const int V2B_RING_BYTES = 1887436; // 0x1CCCCC / 1.8 MiB (1843200 usable)
    public const int V14_RING_BYTES = 8 * Iec61937Packer.MatFrameBytes; // 491,520 B = 0x78000

    private readonly ISpatialSysOps _sys;
    private readonly object _lock = new();
    private readonly Iec61937Packer _packer = new();
    private readonly byte[] _cmdBuf = new byte[VabProtocol.CMD_HDR_SIZE + Iec61937Packer.MatFrameBytes];
    private readonly byte[] _pktBuf = new byte[65536];
    private readonly byte[] _statusBuf = new byte[VabKernelStatus.SIZE];

    private AlsaDiscoveryPlan? _alsaPlan;
    private SpatialEsShmRing? _ring;
    private int _debugfsFd = -1;
    private bool _moduleLoadedByUs;
    private string _activeMode = "off";
    private string _activeCodec = "none";
    private string _state = "disabled";
    private string _failClosedReason = "";
    private bool _streamStarted;
    private bool _paused;
    private bool _unmutedByV2b;
    private bool _autoFallback = true;
    private ulong _lastDataPacketNs;
    private uint _lastAttachCount;
    private int _lastDelayWritten = int.MinValue;
    private bool _earcReady;
    private uint _earcState;
    private bool _atmosPresent;
    private uint _framesSent;
    private uint _underruns;
    private uint _dec0CodecId;
    private uint _vr2438Rp;
    private uint _vr243cWp;
    private int _delayMs;
    private bool _disposed;

    private Thread? _pumpThread;
    private volatile bool _pumpStop;

    private static bool IsV14Mode(string mode) =>
        string.Equals(mode, "v14-hbr", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mode, "v14-pcm512", StringComparison.OrdinalIgnoreCase);

    public SpatialBridgeController() : this(new LinuxSpatialSysOps()) { }
    internal SpatialBridgeController(ISpatialSysOps sys, SpatialEsShmRing? injectedRing = null)
    {
        _sys = sys;
        _ring = injectedRing;
    }

    public bool IsV2bActive
    {
        get { lock (_lock) { return _streamStarted && string.Equals(_activeMode, "v2b-atmos", StringComparison.OrdinalIgnoreCase); } }
    }

    private bool IsRingReadyLocked()
    {
        if (_ring == null || _debugfsFd < 0 || !string.IsNullOrEmpty(_failClosedReason))
            return false;
        if (IsV14Mode(_activeMode) && !_earcReady)
            return false;
        return _ring.ReadReadyState() >= 2u;
    }

    public bool IsRingReady
    {
        get { lock (_lock) { return IsRingReadyLocked(); } }
    }

    public uint EarcState { get { lock (_lock) { return _earcState; } } }
    public bool IsPaused { get { lock (_lock) { return _paused; } } }

    public SpatialBridgeSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            if (string.Equals(_activeMode, "off", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(_failClosedReason))
                return SpatialBridgeSnapshot.Disabled;
            return new SpatialBridgeSnapshot(
                Enabled: !string.Equals(_activeMode, "off", StringComparison.OrdinalIgnoreCase),
                Mode: _activeMode,
                State: _state,
                Codec: _activeCodec,
                AtmosPresent: _atmosPresent,
                FramesSent: _framesSent,
                Underruns: _underruns,
                FailClosedReason: _failClosedReason,
                AlsaDiscoveryOk: _alsaPlan?.Ok == true,
                ModuleLoaded: _moduleLoadedByUs || _sys.IsModuleLoaded(KoHollower.ModNameSpatial),
                DelayMs: _delayMs,
                RingReady: IsRingReadyLocked(),
                Dec0CodecId: _dec0CodecId,
                Vr2438Rp: _vr2438Rp,
                Vr243cWp: _vr243cWp);
        }
    }

    /// <summary>
    /// Periodic reconcile invoked by the watcher loop (no-op when HwSpatialMode == 'off').
    /// </summary>
    public SpatialBridgeSnapshot Update(DspConfig cfg, AudioOutputState? output = null, bool nativeSinkActive = false)
    {
        cfg.Clamp();
        string wantModeOuter = cfg.Enabled ? cfg.HwSpatialMode : "off";
        if (string.Equals(wantModeOuter, "off", StringComparison.OrdinalIgnoreCase))
            StopPumpThreadOutsideLock();

        lock (_lock)
        {
            _delayMs = cfg.HwAudioDelayMs;
            _autoFallback = cfg.HwSpatialAutoFallback;
            string wantMode = wantModeOuter;

            // Auto-teardown when disabled or set to 'off'
            if (string.Equals(wantMode, "off", StringComparison.OrdinalIgnoreCase))
            {
                if (_activeMode != "off" || _debugfsFd >= 0 || _moduleLoadedByUs)
                    TeardownLocked("mode-off");
                _activeMode = "off";
                _state = "disabled";
                _failClosedReason = "";
                return GetSnapshot();
            }

            // Safety interlock: auto-STOP on Standby/Sleep (pmState 4/5) or active HDMI-IN external source
            // (Tizen memory/system/source_type 13..16 = HDMI 1..4; SmartTV/Home/App is -1 or 0/43/44;
            // gate on output.IsHdmiMainOutSource when telemetry is present because source_type stays sticky after leaving HDMI!)
            int? pmState = _sys.GetPmState();
            if (pmState is 4 or 5)
            {
                if (_streamStarted) StopStreamLocked("standby");
                _activeMode = wantMode;
                _state = "standby";
                return GetSnapshot();
            }
            int? srcType = _sys.GetSourceType();
            bool isHdmiSrc = srcType.HasValue && srcType.Value >= 13 && srcType.Value <= 16;
            bool hdmiAudioActive = output == null || !output.HasMainOutSourceTelemetry || output.IsHdmiMainOutSource;
            if (isHdmiSrc && hdmiAudioActive)
            {
                if (_streamStarted) StopStreamLocked($"source-type-{srcType!.Value}");
                _activeMode = wantMode;
                _state = "paused-hdmi-in";
                return GetSnapshot();
            }

            // Fail-closed architecture & hardware discovery gate
            if (!_sys.IsArmv7Linux())
                return FailClosedLocked(wantMode, "non-armv7-linux");

            if (_alsaPlan == null)
            {
                _alsaPlan = _sys.RunDiscovery();
            }
            if (!_alsaPlan.Ok)
                return FailClosedLocked(wantMode, string.IsNullOrEmpty(_alsaPlan.FailClosedReason) ? "alsa-discovery-failed" : _alsaPlan.FailClosedReason);

            // Load vab_spatial.ko + open debugfs fd if not already open
            if (_debugfsFd < 0)
            {
                if (!EnsureKernelReadyLocked(out string err))
                    return FailClosedLocked(wantMode, err);
            }

            // Mode switch while active: stop previous stream cleanly first
            if (_streamStarted && !string.Equals(_activeMode, wantMode, StringComparison.OrdinalIgnoreCase))
            {
                StopStreamLocked("mode-change");
            }

            _activeMode = wantMode;
            _failClosedReason = "";

            // Create /dev/shm/vab_es_ring & start pump thread if not running
            if (_ring == null)
            {
                try
                {
                    _ring = SpatialEsShmRing.CreateOrOpenFile(VabProtocol.SHM_RING_PATH);
                    _ring.UpdateHeartbeat(_sys.MonotonicNs(), enabled: true);
                    _lastDelayWritten = int.MinValue;
                }
                catch (Exception ex)
                {
                    return FailClosedLocked(wantMode, $"shm-create-failed:{ex.GetType().Name}");
                }
            }
            else
            {
                _ring.UpdateHeartbeat(_sys.MonotonicNs(), enabled: true);
            }

            if (_lastDelayWritten != _delayMs)
            {
                _ring.SetDelayMs(_delayMs);
                _lastDelayWritten = _delayMs;
            }

            if (_pumpThread == null && !_ring.IsInMemory)
            {
                _pumpStop = false;
                _pumpThread = new Thread(PumpLoop) { IsBackground = true, Name = "vab-spatial-pump" };
                _pumpThread.Start();
            }

            // Poll live kernel status (incl. live earc_state from sdp_hdmi hrx)
            PollKernelStatusLocked();

            // Fail-closed eARC gate for V14 modes: require live kernel earc_state == 7 (and output.EarcOn if probed).
            // When eARC is absent, fall back seamlessly to Layer 0A (ring readyState = 0 -> IsRingReady = false -> 0 audio loss).
            if (IsV14Mode(wantMode))
            {
                bool outputBlocksEarc = output != null && output.Ok && !output.EarcOn;
                if (!_earcReady || outputBlocksEarc)
                {
                    if (_streamStarted) StopStreamLocked("no-earc");
                    _ring.SetReady(false);
                    _failClosedReason = $"earc-not-connected(state={_earcState})";
                    _state = "fallback-no-earc";
                    return GetSnapshot();
                }
            }

            // If muse-server opened a native comprC2D* sink (Layer 0A mmpcmsink or HW DEC0 E-AC-3/AC-3),
            // immediately release any held V2b/V14 DEC0/TX4 state so native playback never sees EBUSY!
            if (nativeSinkActive && _streamStarted)
            {
                StopStreamLocked("native-sink-active", restoreMute: false);
            }

            _ring.SetReady(true);
            if (!_streamStarted)
                _state = "ready";

            return GetSnapshot();
        }
    }

    /// <summary>
    /// Drains all currently queued packets from the shared-memory ring (callable directly in unit tests or from pump thread).
    /// </summary>
    public int DrainRingOnce(DspConfig cfg)
    {
        int processed = 0;
        lock (_lock)
        {
            if (_ring == null || _debugfsFd < 0 || !string.IsNullOrEmpty(_failClosedReason))
                return 0;

            _ring.UpdateHeartbeat(_sys.MonotonicNs(), enabled: true);

            // Detect new CodeSpatialAttach (track switch or movie restart) before consuming packets from the new stream!
            uint curAttach = _ring.ReadAttachCount();
            if (curAttach != _lastAttachCount)
            {
                _lastAttachCount = curAttach;
                _packer.Reset();
                if (_streamStarted)
                {
                    StopStreamLocked("new-stream-attach");
                    _state = "ready";
                }
            }

            while (_ring.TryPopPacket(_pktBuf, out int len, out ulong ptsNs, out uint flags, out uint seq))
            {
                processed++;
                if ((flags & VabProtocol.ESPK_FLAG_EOS) != 0)
                {
                    FlushPackersLocked();
                    StopStreamLocked("eos");
                    continue;
                }
                if ((flags & VabProtocol.ESPK_FLAG_FLUSH) != 0)
                {
                    _packer.Reset();
                    if (_streamStarted && string.Equals(_activeMode, "v2b-atmos", StringComparison.OrdinalIgnoreCase))
                    {
                        SendSimpleCmdLocked(VabProtocol.OP_PAUSE_RESUME, arg0: 1u, arg1: 1u); // pause + flush VR 0x243c = 0x2438
                        SendSimpleCmdLocked(VabProtocol.OP_PAUSE_RESUME, arg0: 0u, arg1: 0u); // resume DEC0
                    }
                    _paused = false;
                    continue;
                }
                if (len <= 0) continue;

                _lastDataPacketNs = _sys.MonotonicNs();
                if (_paused && _streamStarted && string.Equals(_activeMode, "v2b-atmos", StringComparison.OrdinalIgnoreCase))
                {
                    SendSimpleCmdLocked(VabProtocol.OP_PAUSE_RESUME, arg0: 0u, arg1: 0u);
                    if (_sys.SetMainOutMute(false)) _unmutedByV2b = true;
                    _paused = false;
                    _state = "active-v2b";
                }

                uint codecHint = (flags >> 8) & 0xFFu;
                ProcessEsPacketLocked(cfg, _pktBuf.AsSpan(0, len), codecHint);
            }
        }
        return processed;
    }

    /// <summary>
    /// Auto-pauses V2b DEC0 after idlePauseThresholdNs (180 ms) of silence from fakesink, and cleanly releases
    /// DEC0/TX4 (OP_STOP) after idleStopThresholdNs (1000 ms) so Back/Stop/E-AC-3/DTS switches never hold DEC0!
    /// Resuming playback after any pause duration seamlessly restarts OP_START_V2B/V14 on the next buffer.
    /// </summary>
    internal void CheckIdlePause(ulong idlePauseThresholdNs = 180_000_000UL, ulong idleStopThresholdNs = 1_000_000_000UL)
    {
        lock (_lock)
        {
            if (!_streamStarted || _debugfsFd < 0) return;
            if (_lastDataPacketNs == 0) return;
            ulong now = _sys.MonotonicNs();
            if (now < _lastDataPacketNs) return;
            ulong idleNs = now - _lastDataPacketNs;

            if (idleStopThresholdNs > 0 && idleNs >= idleStopThresholdNs)
            {
                StopStreamLocked("idle-release");
                _state = "ready";
                return;
            }

            if (!_paused &&
                string.Equals(_activeMode, "v2b-atmos", StringComparison.OrdinalIgnoreCase) &&
                idleNs >= idlePauseThresholdNs)
            {
                if (SendSimpleCmdLocked(VabProtocol.OP_PAUSE_RESUME, arg0: 1u, arg1: 0u))
                {
                    if (_unmutedByV2b) { _sys.SetMainOutMute(true); _unmutedByV2b = false; }
                    _paused = true;
                    _state = "paused-v2b";
                }
            }
        }
    }

    private void ProcessEsPacketLocked(DspConfig cfg, ReadOnlySpan<byte> packet, uint codecHint = 0u)
    {
        if (string.Equals(_activeMode, "v2b-atmos", StringComparison.OrdinalIgnoreCase))
        {
            // Check TrueHD sample rate on major sync: PontusM MS12_MAT (V2b) supports <= 48 kHz; 96/192 kHz fails closed!
            if (Iec61937Packer.TryParseTrueHdMajorSync(packet, out int sr, out _) && sr > 48000)
            {
                if (cfg.HwSpatialAutoFallback)
                {
                    StopStreamLocked($"truehd-{sr}hz-fallback");
                    _ring?.SetReady(false);
                    _failClosedReason = $"truehd-sr-{sr}-fallback-mmpcmsink";
                    _state = "fallback";
                    return;
                }
            }

            if (!_streamStarted)
            {
                // Start V2b HW Dolby MS12_MAT (case 0x0e, skipDecUse=0)
                if (!SendSimpleCmdLocked(VabProtocol.OP_START_V2B, arg0: 0u, arg1: 0u))
                {
                    _failClosedReason = "v2b-start-failed";
                    _state = "fallback";
                    return;
                }
                _streamStarted = true;
                _activeCodec = "truehd-atmos";
                _state = "active-v2b";
                _packer.Reset();
                // fakesink bypasses mmaudiosink, so alsa_avoc selects MULTIMEDIA DEC0 while leaving main out mute=ON;
                // unmute explicitly on V2b start and restore on pause/stop/teardown (never touching mute on native fallback).
                if (_sys.SetMainOutMute(false)) _unmutedByV2b = true;
            }

            // Pack TrueHD AU into 61,440 B BE16 MAT 2.0 frame(s) and push via OP_PUSH_MAT
            Span<byte> payloadSlice = _cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE, Iec61937Packer.MatFrameBytes);
            if (_packer.FeedTrueHdAccessUnit(packet, payloadSlice, bigEndian16: true))
            {
                PushFrameLocked(VabProtocol.OP_PUSH_MAT, Iec61937Packer.MatFrameBytes);
            }
        }
        else if (string.Equals(_activeMode, "v14-hbr", StringComparison.OrdinalIgnoreCase))
        {
            bool isDts = codecHint == 2u ||
                         Iec61937Packer.TryParseDtsHdFrame(packet, out _, out _, out _) ||
                         (packet.Length >= 4 && packet[0] == 0x7F && packet[1] == 0xFE);
            string wantCodec = isDts ? "dtshd-hbr" : "truehd-hbr";
            if (_streamStarted && !string.Equals(_activeCodec, wantCodec, StringComparison.Ordinal))
            {
                StopStreamLocked("codec-switch");
            }

            if (!_streamStarted)
            {
                // Start V14 mode 10 (PS MAT / HBR -> case 0x13) on I2S TX 4
                if (!SendSimpleCmdLocked(VabProtocol.OP_START_V14, arg0: VabProtocol.V14_MODE_PS_MAT_HBR, arg1: 0u))
                {
                    _failClosedReason = "v14-start-failed";
                    _state = "fallback";
                    return;
                }
                _streamStarted = true;
                _activeCodec = wantCodec;
                _state = "active-v14-hbr";
                _packer.Reset();
            }

            if (isDts)
            {
                Span<byte> dtsOut = _cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE, Iec61937Packer.DtsHdHbrBurstBytes);
                int written = _packer.PackDtsHdHbr(packet, dtsOut, bigEndian16: false);
                if (written > 0)
                {
                    PushFrameLocked(VabProtocol.OP_PUSH_MAT, written);
                }
            }
            else
            {
                Span<byte> matOut = _cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE, Iec61937Packer.MatFrameBytes);
                if (_packer.FeedTrueHdAccessUnit(packet, matOut, bigEndian16: false))
                {
                    PushFrameLocked(VabProtocol.OP_PUSH_MAT, Iec61937Packer.MatFrameBytes);
                }
            }
        }
        else if (string.Equals(_activeMode, "v14-pcm512", StringComparison.OrdinalIgnoreCase))
        {
            if (!_streamStarted)
            {
                // Start V14 mode 7 (PS MCH PCM 8ch 24-bit -> case 0x17) + V3 CA=0x2F (5.1.2)
                if (!SendSimpleCmdLocked(VabProtocol.OP_START_V14, arg0: VabProtocol.V14_MODE_PS_MCH_PCM, arg1: 0x2Fu))
                {
                    _failClosedReason = "v14-pcm-start-failed";
                    _state = "fallback";
                    return;
                }
                _streamStarted = true;
                _activeCodec = "lpcm-5.1.2";
                _state = "active-v14-pcm512";
            }

            // Push full 8ch S24LE buffer in 24-byte frame-aligned chunks <= 61,440 B (0 truncation, 0 lane skew!)
            const int pcmFrameBytes = 24; // 8 ch * 3 B (S24LE); 61440 % 24 == 0
            int maxChunk = (Iec61937Packer.MatFrameBytes / pcmFrameBytes) * pcmFrameBytes;
            int alignedTotal = (packet.Length / pcmFrameBytes) * pcmFrameBytes;
            int off = 0;
            while (off < alignedTotal)
            {
                int chunk = Math.Min(alignedTotal - off, maxChunk);
                packet.Slice(off, chunk).CopyTo(_cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE, chunk));
                PushFrameLocked(VabProtocol.OP_PUSH_PCM, chunk);
                off += chunk;
            }
        }
    }

    private void PushFrameLocked(uint op, int payloadLen)
    {
        // Kernel vab_write expects arg1 = payloadLen (4-byte aligned, <= 65536) right after 16-byte VabCmdHdr
        VabProtocol.WriteCmdHeader(_cmdBuf, op, arg0: 0u, arg1: (uint)payloadLen);
        int rc = _sys.WriteDebugfs(_debugfsFd, _cmdBuf.AsSpan(0, VabProtocol.CMD_HDR_SIZE + payloadLen), out _);
        if (rc >= 0)
        {
            _framesSent++;
            if ((_framesSent & 0x0Fu) == 1u)
                PollKernelStatusLocked();
        }
        else
        {
            _underruns++;
        }
    }

    private void FlushPackersLocked()
    {
        if (_streamStarted && string.Equals(_activeMode, "v2b-atmos", StringComparison.OrdinalIgnoreCase))
        {
            Span<byte> payloadSlice = _cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE, Iec61937Packer.MatFrameBytes);
            if (_packer.FlushMatFrame(payloadSlice, bigEndian16: true))
                PushFrameLocked(VabProtocol.OP_PUSH_MAT, Iec61937Packer.MatFrameBytes);
        }
        else if (_streamStarted && string.Equals(_activeMode, "v14-hbr", StringComparison.OrdinalIgnoreCase) && _activeCodec == "truehd-hbr")
        {
            Span<byte> payloadSlice = _cmdBuf.AsSpan(VabProtocol.CMD_HDR_SIZE, Iec61937Packer.MatFrameBytes);
            if (_packer.FlushMatFrame(payloadSlice, bigEndian16: false))
                PushFrameLocked(VabProtocol.OP_PUSH_MAT, Iec61937Packer.MatFrameBytes);
        }
        _packer.Reset();
    }

    private bool SendSimpleCmdLocked(uint op, uint arg0 = 0, uint arg1 = 0)
    {
        if (_debugfsFd < 0) return false;
        VabProtocol.WriteCmdHeader(_cmdBuf, op, arg0, arg1);
        return _sys.WriteDebugfs(_debugfsFd, _cmdBuf.AsSpan(0, VabProtocol.CMD_HDR_SIZE), out _) >= 0;
    }

    private void PollKernelStatusLocked()
    {
        if (_debugfsFd < 0) return;
        int n = _sys.ReadDebugfs(_debugfsFd, _statusBuf, out _);
        if (n >= VabKernelStatus.SIZE)
        {
            var st = VabKernelStatus.Parse(_statusBuf);
            if (st.Valid)
            {
                _atmosPresent = st.AtmosPresent != 0;
                _dec0CodecId = st.Dec0Codec;
                _vr2438Rp = st.Vr2438Rp;
                _vr243cWp = st.Vr243cWp;
                _earcReady = st.EarcReady;
                _earcState = st.EarcState;
            }
        }
    }

    private bool EnsureKernelReadyLocked(out string err)
    {
        err = "";
        if (_alsaPlan == null || !_alsaPlan.Ok) { err = "no-alsa-plan"; return false; }

        if (!_sys.EnsureDebugfsMounted())
        {
            err = "debugfs-mount-failed";
            return false;
        }

        if (!_sys.IsModuleLoaded(KoHollower.ModNameSpatial))
        {
            if (!_sys.TryAcquireModuleLock(CrossShardLock.DefaultTimeoutMs, out var lk, out string lockErr))
            {
                err = $"module-lock-failed:{lockErr}";
                return false;
            }
            using (lk)
            {
                if (!_sys.IsModuleLoaded(KoHollower.ModNameSpatial))
                {
                    byte[] koBytes = KoHollower.BuildSpatialRingModule(_alsaPlan);
                    int rc = _sys.FinitModule(KoHollower.ModNameSpatial, koBytes, out int errno);
                    if (rc != 0)
                    {
                        err = $"finit-spatial-failed(errno={errno})";
                        return false;
                    }
                    _moduleLoadedByUs = true;
                }
            }
        }

        int fd = _sys.OpenDebugfs(out int openErr);
        if (fd < 0)
        {
            err = $"open-debugfs-failed(errno={openErr})";
            return false;
        }
        _debugfsFd = fd;
        return true;
    }

    private void StopStreamLocked(string reason, bool restoreMute = true)
    {
        if (restoreMute && _unmutedByV2b)
        {
            _sys.SetMainOutMute(true);
            _unmutedByV2b = false;
        }
        else if (!restoreMute)
        {
            _unmutedByV2b = false;
        }
        if (_streamStarted && _debugfsFd >= 0)
        {
            SendSimpleCmdLocked(VabProtocol.OP_STOP);
        }
        _streamStarted = false;
        _paused = false;
        _atmosPresent = false;
        _activeCodec = "none";
        _packer.Reset();
    }

    private SpatialBridgeSnapshot FailClosedLocked(string wantMode, string reason)
    {
        if (_streamStarted || _debugfsFd >= 0 || _moduleLoadedByUs)
            TeardownLocked(reason);
        _activeMode = wantMode;
        _state = "fail-closed";
        _failClosedReason = reason;
        return GetSnapshot();
    }

    private void StopPumpThreadOutsideLock()
    {
        Thread? t;
        lock (_lock)
        {
            _pumpStop = true;
            t = _pumpThread;
            _pumpThread = null;
        }
        if (t != null && t != Thread.CurrentThread)
        {
            try { t.Join(500); } catch { }
        }
    }

    private void TeardownLocked(string reason)
    {
        _pumpStop = true;
        _pumpThread = null;

        StopStreamLocked(reason);

        if (_debugfsFd >= 0)
        {
            _sys.CloseDebugfs(_debugfsFd);
            _debugfsFd = -1;
        }

        if (_ring != null && !_ring.IsInMemory)
        {
            try { _ring.Dispose(); } catch { }
            _ring = null;
        }

        if (_moduleLoadedByUs || _sys.IsModuleLoaded(KoHollower.ModNameSpatial))
        {
            if (_sys.TryAcquireModuleLock(CrossShardLock.RestoreTimeoutMs, out var lk, out _))
            {
                using (lk)
                {
                    _sys.DeleteModule(KoHollower.ModNameSpatial, out _);
                }
            }
            _moduleLoadedByUs = false;
        }
    }

    private void PumpLoop()
    {
        var dummyCfg = new DspConfig { Enabled = true, HwSpatialMode = _activeMode, HwSpatialAutoFallback = _autoFallback };
        while (!_pumpStop)
        {
            try
            {
                dummyCfg.HwSpatialMode = _activeMode;
                dummyCfg.HwSpatialAutoFallback = _autoFallback;
                int n = DrainRingOnce(dummyCfg);
                if (n == 0)
                {
                    CheckIdlePause();
                    _sys.SleepMs(10); // < 20 ms heartbeat cadence!
                }
            }
            catch
            {
                _sys.SleepMs(20);
            }
        }
    }

    public static void RestoreFromDiskStateIfNeeded()
    {
        var sys = new LinuxSpatialSysOps();
        if (Compat.IsLinux())
        {
            try { if (File.Exists(VabProtocol.SHM_RING_PATH)) File.Delete(VabProtocol.SHM_RING_PATH); } catch { }
            if (sys.IsModuleLoaded(KoHollower.ModNameSpatial))
            {
                if (sys.TryAcquireModuleLock(CrossShardLock.RestoreTimeoutMs, out var lk, out _))
                {
                    using (lk) { sys.DeleteModule(KoHollower.ModNameSpatial, out _); }
                }
                else
                {
                    sys.DeleteModule(KoHollower.ModNameSpatial, out _);
                }
            }
            if (sys.IsModuleLoaded(KoHollower.ModNameSpatialRo))
            {
                sys.DeleteModule(KoHollower.ModNameSpatialRo, out _);
            }
        }
    }

    public void Dispose()
    {
        StopPumpThreadOutsideLock();
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            TeardownLocked("dispose");
        }
    }
}
