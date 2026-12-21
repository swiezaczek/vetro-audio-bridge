using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AudioBridge;

public sealed record RxpVerifyEntry(string Library, int Bytes, string DiskSha256, string MemSha256, bool Match);

public sealed record PatchApplyResult(
    bool Ok,
    bool OtaBlocked,
    int MusePid,
    int AppliedCount,
    bool AlreadyPatched,
    bool MmpcmPatched,
    string Message,
    string FirmwareId = "",
    string DiscoveryMode = "",
    uint SwChRuntimeAddr = 0);

public sealed record PatchMmpcmResult(
    bool Ok,
    bool OtaBlocked,
    bool Mapped,
    int AppliedCount,
    string Message);

public sealed record PatchRestoreResult(
    bool Ok,
    int MusePid,
    int RestoredCount,
    int TotalCount,
    string Message);

public static unsafe class MusePatcher
{
    public static readonly object PatchLock = new();

    private const int O_RDWR = 2;
    private const int O_RDONLY = 0;
    private const int O_CLOEXEC = 0x80000;
    private const int EINTR = 4;
    private const uint IN_OPEN = 0x00000020;
    private const int IN_NONBLOCK = 0x800;
    private const int IN_CLOEXEC = 0x80000;
    private const int EFD_NONBLOCK = 0x800;
    private const int EFD_CLOEXEC = 0x80000;
    private const short POLLIN = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr pread64(int fd, byte* buf, IntPtr count, long offset);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr pwrite64(int fd, byte* buf, IntPtr count, long offset);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr read(int fd, byte* buf, IntPtr count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern IntPtr writeU64(int fd, ref ulong val, IntPtr count);

    [DllImport("libc", SetLastError = true)]
    private static extern int eventfd(uint initval, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int inotify_init1(int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int inotify_add_watch(int fd, string pathname, uint mask);

    [DllImport("libc", SetLastError = true)]
    private static extern int poll([In, Out] PollFd[] fds, uint nfds, int timeoutMs);

    private const int DIRENT64_NAME_OFFSET = 19;

    [DllImport("libc", EntryPoint = "opendir", SetLastError = true)]
    private static extern IntPtr NativeOpendir([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libc", EntryPoint = "readdir64", SetLastError = true)]
    private static extern byte* NativeReaddir64(IntPtr dirp);

    [DllImport("libc", EntryPoint = "closedir", SetLastError = true)]
    private static extern int NativeClosedir(IntPtr dirp);

    [DllImport("libc", EntryPoint = "dirfd", SetLastError = true)]
    private static extern int NativeDirfd(IntPtr dirp);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int NativeOpenAt(int dirfd, byte* pathname, int flags);

    private static readonly byte[] MuseServerCommBytes = System.Text.Encoding.ASCII.GetBytes("muse-server");

    // [D8]: Zero-alloc parsers for /proc/<pid>/stat and /proc/<pid>/comm (safe under SIGSTOP!)
    internal static char ParseProcStatState(ReadOnlySpan<byte> statBytes)
    {
        for (int i = statBytes.Length - 1; i >= 0; i--)
        {
            if (statBytes[i] == (byte)')')
                return i + 2 < statBytes.Length ? (char)statBytes[i + 2] : '\0';
        }
        return '\0';
    }

    internal static bool MatchesCommName(ReadOnlySpan<byte> commBytes, ReadOnlySpan<byte> target)
    {
        int len = commBytes.Length;
        while (len > 0 && (commBytes[len - 1] == (byte)'\n' || commBytes[len - 1] == (byte)'\r' || commBytes[len - 1] == (byte)' '))
            len--;
        return len == target.Length && commBytes.Slice(0, len).SequenceEqual(target);
    }

    private static bool TryParsePositiveIntAscii(byte* p, out int val, out int len)
    {
        val = 0; len = 0;
        if (p == null || p[0] < (byte)'0' || p[0] > (byte)'9') return false;
        while (true)
        {
            byte c = p[len];
            if (c == 0) break;
            if (c < (byte)'0' || c > (byte)'9') return false;
            if (len >= 9) return false;
            val = val * 10 + (c - (byte)'0');
            len++;
        }
        return len > 0 && val > 1;
    }

    private static char ReadProcStatStateNative(int dirFd, byte* relPath)
    {
        int fd = NativeOpenAt(dirFd, relPath, O_RDONLY | O_CLOEXEC);
        if (fd < 0) return '\0';
        try
        {
            byte* buf = stackalloc byte[256];
            int n = (int)read(fd, buf, (IntPtr)256).ToInt64();
            return n > 0 ? ParseProcStatState(new ReadOnlySpan<byte>(buf, n)) : '\0';
        }
        finally { close(fd); }
    }

    public sealed class FileOpenMonitor : IDisposable
    {
        private int _fd = -1;
        private int _stopEventFd = -1;
        private int _stopSignaled;
        private readonly PollFd[] _pfds = new PollFd[2];
        public bool IsActive => _fd >= 0;
        public bool SupportsEventFdWake => _fd >= 0 && _stopEventFd >= 0;

        public FileOpenMonitor(string path)
        {
            if (!Compat.IsLinux()) return;
            try
            {
                int fd = inotify_init1(IN_NONBLOCK | IN_CLOEXEC);
                if (fd >= 0)
                {
                    int wd = inotify_add_watch(fd, path, IN_OPEN);
                    if (wd >= 0)
                    {
                        _fd = fd;
                        int efd = eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC);
                        if (efd >= 0) _stopEventFd = efd;
                        _pfds[0] = new PollFd { fd = _fd, events = POLLIN, revents = 0 };
                        _pfds[1] = new PollFd { fd = _stopEventFd, events = POLLIN, revents = 0 };
                        return;
                    }
                    close(fd);
                }
            }
            catch { }
        }

        public void SignalStop()
        {
            if (Interlocked.Exchange(ref _stopSignaled, 1) != 0) return;
            int efd = _stopEventFd;
            if (efd >= 0)
            {
                try
                {
                    ulong one = 1;
                    writeU64(efd, ref one, (IntPtr)sizeof(ulong));
                }
                catch { }
            }
        }

        public bool WaitForOpen(int timeoutMs)
        {
            if (Volatile.Read(ref _stopSignaled) != 0) return false;
            if (_fd < 0)
            {
                Thread.Sleep(timeoutMs < 0 ? 10 : Math.Min(timeoutMs, 10));
                return false;
            }
            uint nfds = _stopEventFd >= 0 ? 2u : 1u;
            int effectiveTimeout = (timeoutMs < 0 && _stopEventFd < 0) ? 500 : timeoutMs;
            _pfds[0].revents = 0;
            _pfds[1].revents = 0;
            int r = poll(_pfds, nfds, effectiveTimeout);
            if (r > 0)
            {
                if (nfds == 2 && (_pfds[1].revents & POLLIN) != 0)
                    return false;
                if ((_pfds[0].revents & POLLIN) != 0)
                {
                    byte* buf = stackalloc byte[512];
                    while (read(_fd, buf, (IntPtr)512).ToInt64() > 0) { }
                    return true;
                }
            }
            return false;
        }

        public void Dispose()
        {
            SignalStop();
            if (_fd >= 0)
            {
                try { close(_fd); } catch { }
                _fd = -1;
            }
            if (_stopEventFd >= 0)
            {
                try { close(_stopEventFd); } catch { }
                _stopEventFd = -1;
            }
        }
    }

    public sealed record RxpMapping(uint Start, uint End, uint FileOffset, string Path);

    public static bool IsLiveMuseServer(int pid)
    {
        if (pid <= 1) return false;
        if (Compat.IsLinux())
        {
            int fd = open($"/proc/{pid}/comm", O_RDONLY | O_CLOEXEC);
            if (fd < 0) return false;
            try
            {
                byte* buf = stackalloc byte[64];
                int n = (int)read(fd, buf, (IntPtr)64).ToInt64();
                if (n <= 0 || !MatchesCommName(new ReadOnlySpan<byte>(buf, n), MuseServerCommBytes))
                    return false;
            }
            catch { return false; }
            finally { close(fd); }
            char st = ReadProcessStateChar(pid);
            return st != '\0' && st != 'Z' && st != 'X';
        }
        try
        {
            string comm = File.ReadAllText($"/proc/{pid}/comm").Trim();
            return comm == "muse-server" && !IsProcessState(pid, 'Z') && !IsProcessState(pid, 'X');
        }
        catch { return false; }
    }

    public static int FindMuseServerPid()
    {
        if (Compat.IsLinux())
        {
            IntPtr dirp = NativeOpendir("/proc");
            if (dirp != IntPtr.Zero)
            {
                try
                {
                    int dfd = NativeDirfd(dirp);
                    byte* rel = stackalloc byte[32];
                    byte* buf = stackalloc byte[64];
                    while (true)
                    {
                        byte* ent = NativeReaddir64(dirp);
                        if (ent == null) break;
                        byte* dname = ent + DIRENT64_NAME_OFFSET;
                        if (!TryParsePositiveIntAscii(dname, out int pid, out int dlen)) continue;
                        // Build "<pid>/comm\0" on stack (zero heap alloc!)
                        for (int i = 0; i < dlen; i++) rel[i] = dname[i];
                        rel[dlen] = (byte)'/'; rel[dlen + 1] = (byte)'c'; rel[dlen + 2] = (byte)'o';
                        rel[dlen + 3] = (byte)'m'; rel[dlen + 4] = (byte)'m'; rel[dlen + 5] = 0;
                        int fd = NativeOpenAt(dfd, rel, O_RDONLY | O_CLOEXEC);
                        if (fd < 0) continue;
                        bool matched = false;
                        try
                        {
                            int n = (int)read(fd, buf, (IntPtr)64).ToInt64();
                            matched = n > 0 && MatchesCommName(new ReadOnlySpan<byte>(buf, n), MuseServerCommBytes);
                        }
                        finally { close(fd); }
                        if (!matched) continue;
                        // Verify non-zombie via "<pid>/stat\0" on same stack buffer
                        rel[dlen + 1] = (byte)'s'; rel[dlen + 2] = (byte)'t';
                        rel[dlen + 3] = (byte)'a'; rel[dlen + 4] = (byte)'t'; rel[dlen + 5] = 0;
                        char st = ReadProcStatStateNative(dfd, rel);
                        if (st != '\0' && st != 'Z' && st != 'X') return pid;
                    }
                    return 0;
                }
                catch { }
                finally { NativeClosedir(dirp); }
            }
        }
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                string name = Path.GetFileName(dir);
                if (!int.TryParse(name, out int pid) || pid <= 1) continue;
                if (IsLiveMuseServer(pid)) return pid;
            }
        }
        catch { }
        return 0;
    }

    public static long ReadProcessStartTime(int pid)
    {
        if (pid <= 1) return -1;
        if (Compat.IsLinux())
        {
            int fd = open($"/proc/{pid}/stat", O_RDONLY | O_CLOEXEC);
            if (fd < 0) return -1;
            try
            {
                byte* buf = stackalloc byte[512];
                int n = (int)read(fd, buf, (IntPtr)512).ToInt64();
                if (n <= 0) return -1;
                int rparen = -1;
                for (int i = n - 1; i >= 0; i--)
                {
                    if (buf[i] == (byte)')') { rparen = i; break; }
                }
                if (rparen < 0 || rparen + 2 >= n) return -1;
                // After ') ', field 0 is state (field 3), so field 22 (starttime) is index 19
                int p = rparen + 2;
                int fieldIdx = 0;
                while (p < n)
                {
                    while (p < n && buf[p] == (byte)' ') p++;
                    if (p >= n) break;
                    int start = p;
                    while (p < n && buf[p] != (byte)' ' && buf[p] != (byte)'\n' && buf[p] != (byte)'\r') p++;
                    if (fieldIdx == 19)
                    {
                        long ticks = 0;
                        bool any = false;
                        for (int j = start; j < p; j++)
                        {
                            byte c = buf[j];
                            if (c < (byte)'0' || c > (byte)'9') return -1;
                            ticks = ticks * 10 + (c - (byte)'0');
                            any = true;
                        }
                        return any ? ticks : -1;
                    }
                    fieldIdx++;
                }
                return -1;
            }
            catch { return -1; }
            finally { close(fd); }
        }
        try
        {
            string stat = File.ReadAllText($"/proc/{pid}/stat");
            int rparen = stat.LastIndexOf(')');
            if (rparen < 0 || rparen + 2 >= stat.Length) return -1;
            string[] fields = stat.Substring(rparen + 2).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length > 19 && long.TryParse(fields[19], out long ticks))
                return ticks;
        }
        catch { }
        return -1;
    }

    public static RxpMapping? FindRxpMapping(int pid, string libSubstr) =>
        FindMappingByPerm(pid, libSubstr, "r-xp");

    public static RxpMapping? FindRwMapping(int pid, string libSubstr) =>
        FindMappingByPerm(pid, libSubstr, "rw-p");

    private static RxpMapping? FindMappingByPerm(int pid, string libSubstr, string perm)
    {
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/maps"))
            {
                if (!line.Contains(perm) || !line.Contains(libSubstr)) continue;
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 6) continue;
                int dash = parts[0].IndexOf('-');
                if (dash <= 0) continue;
                uint start = Convert.ToUInt32(parts[0].Substring(0, dash), 16);
                uint end = Convert.ToUInt32(parts[0].Substring(dash + 1), 16);
                uint fileOff = Convert.ToUInt32(parts[2], 16);
                return new RxpMapping(start, end, fileOff, parts[^1]);
            }
        }
        catch { }
        return null;
    }

    public static int? ReadSwChannels(int musePid, uint mmfBase, uint swChRuntimeAddr = 0)
    {
        if (!Compat.IsLinux() || musePid <= 1 || (mmfBase == 0 && swChRuntimeAddr == 0)) return null;
        int fd = open($"/proc/{musePid}/mem", O_RDONLY | O_CLOEXEC);
        if (fd < 0) return null;
        try
        {
            uint targetAddr = swChRuntimeAddr != 0 ? swChRuntimeAddr : (mmfBase + Trampoline.OFF_SW_CHANNELS_RW);
            byte[] buf = new byte[4];
            if (!ReadMem(fd, targetAddr, buf)) return null;
            uint ch = BitConverter.ToUInt32(buf, 0);
            return (ch >= 1 && ch <= 16) ? (int)ch : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            close(fd);
        }
    }

    public static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Compat.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    internal static (string MmfPath, string FfPath, string MmpcmPath) ResolveLibraryPaths(IReadOnlyList<ProcVma>? maps = null)
    {
        string? mmf = maps?.FirstOrDefault(m => ElfInspector.MatchesLibPrefix(m.Path, "libmmfplayer.so") && m.IsExec)?.Path;
        string? ff = maps?.FirstOrDefault(m => ElfInspector.MatchesLibPrefix(m.Path, "libgstffmpeg.so") && m.IsExec)?.Path;
        string? mmpcm = maps?.FirstOrDefault(m => ElfInspector.MatchesLibPrefix(m.Path, "libgstmmpcmsink.so") && m.IsExec)?.Path;

        if (string.IsNullOrEmpty(mmf))
        {
            string[] cands = { Trampoline.LIB_MMF, "/usr/lib/libmmfplayer.so.0", "/usr/lib64/libmmfplayer.so.0.0.0", "/usr/lib64/libmmfplayer.so.0" };
            mmf = cands.FirstOrDefault(File.Exists) ?? Trampoline.LIB_MMF;
        }
        if (string.IsNullOrEmpty(ff))
        {
            string[] cands = { Trampoline.LIB_FF, "/usr/lib64/gstreamer-1.0/libgstffmpeg.so" };
            ff = cands.FirstOrDefault(File.Exists) ?? Trampoline.LIB_FF;
        }
        if (string.IsNullOrEmpty(mmpcm))
        {
            string[] cands = { Trampoline.LIB_MMPCM, "/usr/lib64/gstreamer-1.0/libgstmmpcmsink.so" };
            mmpcm = cands.FirstOrDefault(File.Exists) ?? Trampoline.LIB_MMPCM;
        }
        return (mmf, ff, mmpcm);
    }

    internal static ResolvedFirmwarePlan DiscoverFirmwareForProcess(int musePid = 0, IReadOnlyList<ProcVma>? maps = null)
    {
        var effectiveMaps = maps ?? (musePid > 1 ? ElfInspector.ReadProcMaps(musePid) : null);
        var (mmfPath, ffPath, mmpcmPath) = ResolveLibraryPaths(effectiveMaps);
        return SemanticPatcher.DiscoverCached(mmfPath, ffPath, mmpcmPath);
    }

    public static (bool Ok, string Detail) VerifyFirmwareDiskBaselines(int musePid = 0) =>
        VerifyFirmwareDiskBaselines(musePid, null);

    internal static (bool Ok, string Detail) VerifyFirmwareDiskBaselines(int musePid, IReadOnlyList<ProcVma>? preParsedMaps)
    {
        var plan = DiscoverFirmwareForProcess(musePid, preParsedMaps);
        if (!plan.Ok)
            return (false, plan.Error);
        return (true, $"{plan.FirmwareId}:{plan.DiscoveryMode}");
    }

    public static (bool Ok, string Detail) VerifyMmpcmDiskBaseline(int musePid = 0) =>
        VerifyMmpcmDiskBaseline(musePid, null);

    internal static (bool Ok, string Detail) VerifyMmpcmDiskBaseline(int musePid, IReadOnlyList<ProcVma>? preParsedMaps)
    {
        var plan = DiscoverFirmwareForProcess(musePid, preParsedMaps);
        if (!plan.Ok)
            return (false, plan.Error);
        return (true, $"{plan.FirmwareId}:{plan.DiscoveryMode}");
    }

    private static bool ReadMem(int fd, uint addr, byte[] buf) => ReadMemSlice(fd, addr, buf, buf.Length);

    private static bool ReadMemSlice(int fd, uint addr, byte[] buf, int count)
    {
        int total = 0;
        fixed (byte* p = buf)
        {
            while (total < count)
            {
                long n = pread64(fd, p + total, (IntPtr)(count - total), (long)addr + total).ToInt64();
                if (n < 0)
                {
                    if (Marshal.GetLastWin32Error() == EINTR) continue;
                    return false;
                }
                if (n == 0) return false;
                total += (int)n;
            }
        }
        return true;
    }

    private static bool WriteMem(int fd, uint addr, byte[] buf)
    {
        int total = 0;
        fixed (byte* p = buf)
        {
            while (total < buf.Length)
            {
                long n = pwrite64(fd, p + total, (IntPtr)(buf.Length - total), (long)addr + total).ToInt64();
                if (n < 0)
                {
                    if (Marshal.GetLastWin32Error() == EINTR) continue;
                    return false;
                }
                if (n == 0) return false;
                total += (int)n;
            }
        }
        return true;
    }

    public static bool ResolveMuseSymbols(int musePid, out MuseSymbols? syms, out string err) =>
        ResolveMuseSymbols(musePid, null, out syms, out err);

    internal static bool ResolveMuseSymbols(int musePid, IReadOnlyList<ProcVma>? preParsedMaps, out MuseSymbols? syms, out string err)
    {
        syms = null;
        err = "";
        try
        {
            const string gstSub = "libgstreamer-1.0.so";
            const string gstDefaultPath = "/usr/lib/libgstreamer-1.0.so.0";
            const string glibSub = "libglib-2.0.so";
            const string glibDefaultPath = "/usr/lib/libglib-2.0.so.0";

            var maps = preParsedMaps ?? ElfInspector.ReadProcMaps(musePid);
            string gstPath = maps.FirstOrDefault(m => ElfInspector.MatchesLibPrefix(m.Path, gstSub) && m.IsExec)?.Path ?? gstDefaultPath;
            string glibPath = maps.FirstOrDefault(m => ElfInspector.MatchesLibPrefix(m.Path, glibSub) && m.IsExec)?.Path ?? glibDefaultPath;

            // Resolve purely via targeted on-disk ELF .dynsym/.dynstr streaming + single-pass /proc/<musePid>/maps
            // (never reads .text, never allocates unused symbol strings, never dlopens libgstreamer/libglib into helper!)
            string[] gstSymNames =
            {
                "gst_util_set_object_arg",
                "gst_element_get_static_pad",
                "gst_pad_add_probe",
                "gst_object_unref",
                "gst_pad_get_current_caps",
                "gst_caps_get_structure",
                "gst_structure_get_int",
                "gst_mini_object_unref"
            };
            string[] glibSymNames =
            {
                "g_strdup",
                "g_free",
                "g_usleep",
                "g_malloc0"
            };
            var gstResolved = ElfInspector.ResolveSymbolsFromFile(gstPath, maps, gstSub, gstSymNames);
            var glibResolved = ElfInspector.ResolveSymbolsFromFile(glibPath, maps, glibSub, glibSymNames);

            uint ResolveSym(Dictionary<string, ulong> map, string libSubstr, string libPath, string symName)
            {
                if (map.TryGetValue(symName, out ulong addr) && addr != 0)
                    return unchecked((uint)addr);
                // Safe fallback if ELF symbol table was unusual (e.g., stripped shdr or STT_GNU_IFUNC)
                return ResolveOne(musePid, libSubstr, libPath, symName);
            }

            var resolved = new MuseSymbols(
                FnSetArg:        ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_util_set_object_arg"),
                FnStrdup:        ResolveSym(glibResolved, glibSub, glibPath, "g_strdup"),
                FnFree:          ResolveSym(glibResolved, glibSub, glibPath, "g_free"),
                FnUsleep:        ResolveSym(glibResolved, glibSub, glibPath, "g_usleep"),
                FnGetStaticPad:  ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_element_get_static_pad"),
                FnAddProbe:      ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_pad_add_probe"),
                FnObjUnref:      ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_object_unref"),
                FnGetCurrCaps:   ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_pad_get_current_caps"),
                FnCapsGetStruct: ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_caps_get_structure"),
                FnStructGetInt:  ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_structure_get_int"),
                FnMiniObjUnref:  ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_mini_object_unref"),
                FnMalloc0:       ResolveSym(glibResolved, glibSub, glibPath, "g_malloc0")
            );
            if (resolved.FnSetArg == 0 || resolved.FnStrdup == 0 || resolved.FnFree == 0 || resolved.FnUsleep == 0 ||
                resolved.FnGetStaticPad == 0 || resolved.FnAddProbe == 0 || resolved.FnObjUnref == 0 ||
                resolved.FnGetCurrCaps == 0 || resolved.FnCapsGetStruct == 0 || resolved.FnStructGetInt == 0 ||
                resolved.FnMiniObjUnref == 0 || resolved.FnMalloc0 == 0)
            {
                err = "symbol-resolve-zero";
                return false;
            }
            syms = resolved;
            return true;
        }
        catch (Exception ex)
        {
            err = $"symbol-resolve-error:{ex.Message}";
            return false;
        }
    }

    internal static bool ResolveSpatialCaveSymbols(int musePid, IReadOnlyList<ProcVma> maps, out Trampoline.SpatialCaveSymbols? spSyms, out string err)
    {
        spSyms = null;
        err = "";
        try
        {
            const string gstSub = "libgstreamer-1.0.so";
            const string gstDefaultPath = "/usr/lib/libgstreamer-1.0.so.0";

            string gstPath = maps.FirstOrDefault(m => ElfInspector.MatchesLibPrefix(m.Path, gstSub) && m.IsExec)?.Path ?? gstDefaultPath;
            var libcVma = maps.FirstOrDefault(m => m.IsExec &&
                (ElfInspector.MatchesLibPrefix(m.Path, "libc.so") || ElfInspector.MatchesLibPrefix(m.Path, "libc-")));
            string libcPath = libcVma?.Path ?? "/usr/lib/libc.so.6";
            string libcSub = libcVma != null ? Path.GetFileName(libcVma.Path) : "libc.so";

            string[] gstNames =
            {
                "gst_element_factory_make",
                "gst_buffer_map",
                "gst_buffer_unmap",
                "gst_structure_get_name",
                "gst_util_set_object_arg"
            };
            string[] libcNames =
            {
                "open",
                "mmap",
                "close",
                "munmap"
            };
            var gstResolved = ElfInspector.ResolveSymbolsFromFile(gstPath, maps, gstSub, gstNames);
            var libcResolved = ElfInspector.ResolveSymbolsFromFile(libcPath, maps, libcSub, libcNames);

            uint ResolveSym(Dictionary<string, ulong> map, string libSubstr, string libPath, string symName)
            {
                if (map.TryGetValue(symName, out ulong addr) && addr != 0)
                    return unchecked((uint)addr);
                return ResolveOne(musePid, libSubstr, libPath, symName);
            }

            var resolved = new Trampoline.SpatialCaveSymbols(
                FnFactoryMake:   ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_element_factory_make"),
                FnBufferMap:     ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_buffer_map"),
                FnBufferUnmap:   ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_buffer_unmap"),
                FnOpen:          ResolveSym(libcResolved, libcSub, libcPath, "open"),
                FnMmap:          ResolveSym(libcResolved, libcSub, libcPath, "mmap"),
                FnClose:         ResolveSym(libcResolved, libcSub, libcPath, "close"),
                FnStructGetName: ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_structure_get_name"),
                FnMunmap:        ResolveSym(libcResolved, libcSub, libcPath, "munmap"),
                FnSetArg:        ResolveSym(gstResolved,  gstSub,  gstPath,  "gst_util_set_object_arg")
            );
            if (resolved.FnFactoryMake == 0 || resolved.FnBufferMap == 0 || resolved.FnBufferUnmap == 0 ||
                resolved.FnOpen == 0 || resolved.FnMmap == 0 || resolved.FnClose == 0 || resolved.FnStructGetName == 0 ||
                resolved.FnMunmap == 0 || resolved.FnSetArg == 0)
            {
                err = "spatial-symbol-resolve-zero";
                return false;
            }
            spSyms = resolved;
            return true;
        }
        catch (Exception ex)
        {
            err = $"spatial-symbol-resolve-error:{ex.Message}";
            return false;
        }
    }

    private static uint ResolveOne(int musePid, string libSubstr, string libPath, string symName)
    {
        IntPtr h = NativeLibrary.Load(libPath);
        IntPtr sym = NativeLibrary.GetExport(h, symName);
        var selfMap = FindRxpMapping(Compat.ProcessId, libSubstr)
            ?? throw new InvalidOperationException($"self map missing for {libSubstr}");
        var museMap = FindRxpMapping(musePid, libSubstr)
            ?? throw new InvalidOperationException($"muse map missing for {libSubstr}");
        uint symAddr = unchecked((uint)sym.ToInt64());
        uint offset = unchecked(symAddr - selfMap.Start);
        return unchecked(museMap.Start + offset);
    }

    // [D1]: Cached per-PID live metadata under PatchLock so UpdateLiveHdr & ApplyMmpcmIfMapped avoid redundant /proc/maps & stat calls
    private static int _cachedLivePid;
    private static long _cachedLiveStartTime;
    private static ResolvedFirmwarePlan? _cachedLiveFwPlan;
    private static bool _cachedLiveSwChOk;
    private static uint _cachedLiveSwChAddr;
    private static uint _cachedLiveSpatialAttachAddr;
    private static uint _cachedLiveSpatialTapAddr;

    // [M7]: Cached last written HDR payload under PatchLock to skip identical /proc/<pid>/mem writes & hdrSeq += 2 bumps
    private static int _lastWrittenHdrPid;
    private static long _lastWrittenHdrStart;
    private static uint _lastWrittenHdrAddr;
    private static byte[]? _lastWrittenHdr;

    private static void ClearLivePatchCacheLocked()
    {
        _cachedLivePid = 0;
        _cachedLiveStartTime = -1;
        _cachedLiveFwPlan = null;
        _cachedLiveSwChOk = false;
        _cachedLiveSwChAddr = 0u;
        _cachedLiveSpatialAttachAddr = 0u;
        _cachedLiveSpatialTapAddr = 0u;
        _lastWrittenHdrPid = 0;
        _lastWrittenHdrStart = -1;
        _lastWrittenHdrAddr = 0u;
        _lastWrittenHdr = null;
    }

    // [M7]: Exact byte-for-byte HDR payload equality ignoring ONLY the 4-byte hdrSeq seqlock counter at +0x8c..+0x8f
    internal static bool HdrPayloadEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        if (a.Length != b.Length || a.Length < 0x120) return false;
        return a.Slice(0, 0x8c).SequenceEqual(b.Slice(0, 0x8c)) &&
               a.Slice(0x90).SequenceEqual(b.Slice(0x90));
    }

    internal static bool IsSameRegisterQueue2MovW(ReadOnlySpan<byte> cur, ReadOnlySpan<byte> expected) =>
        SemanticPatcher.TryDecodeThumb2MovWImm(expected, out uint expRd, out _) &&
        SemanticPatcher.TryDecodeThumb2MovWImm(cur, out uint curRd, out _) &&
        curRd == expRd;

    public static PatchApplyResult ApplyAll(int musePid, DspConfig cfg, EffectiveDspPlan plan, out uint mmfBase, out uint hdrMuseAddr, out MuseSymbols? syms, DeviceCapabilities? deviceCaps = null, bool spatialRingReady = false) =>
        ApplyAll(musePid, cfg, plan, out mmfBase, out hdrMuseAddr, out syms, deviceCaps, null, spatialRingReady);

    internal static PatchApplyResult ApplyAll(int musePid, DspConfig cfg, EffectiveDspPlan plan, out uint mmfBase, out uint hdrMuseAddr, out MuseSymbols? syms, DeviceCapabilities? deviceCaps, IReadOnlyList<ProcVma>? preParsedMaps, bool spatialRingReady = false)
    {
        lock (PatchLock)
        {
            return ApplyAllUnlocked(musePid, cfg, plan, out mmfBase, out hdrMuseAddr, out syms, deviceCaps, preParsedMaps, spatialRingReady);
        }
    }

    private static RxpMapping? ToRxpMapping(ProcVma? vma) =>
        vma == null ? null : new RxpMapping((uint)vma.Start, (uint)vma.End, (uint)vma.FileOffset, vma.Path);

    private static PatchApplyResult ApplyAllUnlocked(int musePid, DspConfig cfg, EffectiveDspPlan plan, out uint mmfBase, out uint hdrMuseAddr, out MuseSymbols? syms, DeviceCapabilities? deviceCaps = null, IReadOnlyList<ProcVma>? preParsedMaps = null, bool spatialRingReady = false)
    {
        mmfBase = hdrMuseAddr = 0;
        syms = null;

        // Single-pass /proc/<musePid>/maps parse shared by core mapping lookup + semantic discovery + ELF symbol resolution
        var allMaps = preParsedMaps ?? ElfInspector.ReadProcMaps(musePid);
        var mmfMap   = ToRxpMapping(allMaps.FirstOrDefault(m => m.IsExec && ElfInspector.MatchesLibPrefix(m.Path, "libmmfplayer.so")));
        var ffMap    = ToRxpMapping(allMaps.FirstOrDefault(m => m.IsExec && ElfInspector.MatchesLibPrefix(m.Path, "libgstffmpeg.so")));
        var mmpcmMap = ToRxpMapping(allMaps.FirstOrDefault(m => m.IsExec && ElfInspector.MatchesLibPrefix(m.Path, "libgstmmpcmsink.so")));
        if (mmfMap == null || ffMap == null)
            return new PatchApplyResult(false, false, musePid, 0, false, false, "muse-maps-missing");

        // 1. Fail-closed Dynamic Semantic Discovery against this TV's actual on-disk ELF binaries before touching /proc/<pid>/mem
        var fwPlan = DiscoverFirmwareForProcess(musePid, allMaps);
        if (!fwPlan.Ok)
            return new PatchApplyResult(false, true, musePid, 0, false, false, fwPlan.Error);

        if (!ResolveMuseSymbols(musePid, allMaps, out syms, out string symErr) || syms == null)
            return new PatchApplyResult(false, false, musePid, 0, false, false, symErr);

        mmfBase = mmfMap.Start - mmfMap.FileOffset;
        if (!SemanticPatcher.TryMapFileOffsetToRuntimeAddr(allMaps, "libmmfplayer.so", fwPlan.MmfSegments, fwPlan.RegionStart, out uint regionRuntimeAddr, (uint)fwPlan.RegionLength) ||
            !SemanticPatcher.TryMapFileOffsetToRuntimeAddr(allMaps, "libmmfplayer.so", fwPlan.MmfSegments, fwPlan.HdrOffset, out hdrMuseAddr, (uint)fwPlan.HdrLength))
            return new PatchApplyResult(false, false, musePid, 0, false, false, "map-region-failed");

        uint mmpcmCaveRuntimeAddr = 0u;
        if (mmpcmMap != null &&
            !SemanticPatcher.TryMapFileOffsetToRuntimeAddr(allMaps, "libgstmmpcmsink.so", fwPlan.MmpcmSegments, fwPlan.MmpcmCaveOffset, out mmpcmCaveRuntimeAddr, (uint)fwPlan.MmpcmCaveBytes.Length))
            return new PatchApplyResult(false, false, musePid, 0, false, false, "map-mmpcm-cave-failed");

        // Verify libmmfplayer.so rw-p page covers our 4-byte swCh scratch cell immediately past .bss (before dl-minimal-malloc)
        bool swChCellOk = SemanticPatcher.TryMapRwVAddrToRuntimeAddr(allMaps, "libmmfplayer.so", fwPlan.MmfSegments, fwPlan.SwChannelsVaddr, 4u, out uint swChRuntimeAddr);

        // Optional HW 3D Spatial ES tap cave in libgstreamer-1.0.so r-xp tail (opt-in only; fail-closed if cave or symbols unavailable)
        uint spatialCaveRuntimeAddr = 0u;
        byte[]? spatialCaveBytes = null;
        uint spatialAttachAddr = 0u;
        uint spatialTapAddr = 0u;
        bool wantSpatialCave = !string.Equals(cfg.HwSpatialMode, "off", StringComparison.OrdinalIgnoreCase);
        if (wantSpatialCave)
        {
            var gstMap = ToRxpMapping(allMaps.FirstOrDefault(m => m.IsExec && ElfInspector.MatchesLibPrefix(m.Path, "libgstreamer-1.0.so")));
            if (gstMap != null && !fwPlan.HasSpatialCave)
                SemanticPatcher.DiscoverSpatialCaveInLibGst(fwPlan, gstMap.Path);
            if (gstMap != null && fwPlan.HasSpatialCave &&
                SemanticPatcher.TryMapFileOffsetToRuntimeAddr(allMaps, "libgstreamer-1.0.so", fwPlan.GstSegments, fwPlan.SpatialCaveOffset, out uint scAddr, (uint)fwPlan.SpatialCaveLength) &&
                ResolveSpatialCaveSymbols(musePid, allMaps, out var spSyms, out _) && spSyms != null)
            {
                spatialCaveRuntimeAddr = scAddr;
                spatialCaveBytes = Trampoline.BuildSpatialCave(spSyms);
                spatialAttachAddr = (spatialCaveRuntimeAddr + Trampoline.SPATIAL_ATTACH_REL) | 1u;
                spatialTapAddr = (spatialCaveRuntimeAddr + Trampoline.SPATIAL_TAP_REL) | 1u;
            }
        }

        var patches = fwPlan.AllPatches;
        uint[] patchAddrs = new uint[patches.Count];
        bool[] skipPatch = new bool[patches.Count];
        for (int i = 0; i < patches.Count; i++)
        {
            var p = patches[i];
            if (p.TargetLib == Trampoline.LIB_MMPCM && mmpcmMap == null)
            {
                skipPatch[i] = true;
                continue;
            }
            string prefix = p.TargetLib == Trampoline.LIB_FF ? "libgstffmpeg.so"
                          : (p.TargetLib == Trampoline.LIB_MMPCM ? "libgstmmpcmsink.so" : "libmmfplayer.so");
            var segs = p.TargetLib == Trampoline.LIB_FF ? fwPlan.FfSegments
                     : (p.TargetLib == Trampoline.LIB_MMPCM ? fwPlan.MmpcmSegments : fwPlan.MmfSegments);
            if (!SemanticPatcher.TryMapFileOffsetToRuntimeAddr(allMaps, prefix, segs, p.FileOffset, out uint addr, (uint)p.Expected.Length))
                return new PatchApplyResult(false, false, musePid, 0, false, false, $"map-patch-failed:{p.Label}");
            patchAddrs[i] = addr;
        }

        long museStartTime = ReadProcessStartTime(musePid);
        uint initHdrSeq = NextMonotonicHdrSeq(musePid, museStartTime);
        byte[] initHdr = Trampoline.BuildHdr(
            mmfBase, hdrMuseAddr, syms, cfg, plan, mmpcmMap != null,
            hdrSeq: initHdrSeq, swChCellAvailable: swChCellOk,
            audioBufferSplitAvailable: Trampoline.HasAudioBufferSplitPlugin(),
            deviceCaps: deviceCaps, fwPlan: fwPlan,
            swChRuntimeAddr: swChCellOk ? swChRuntimeAddr : (uint?)null,
            spatialRingReady: spatialRingReady && spatialAttachAddr != 0u,
            spatialAttachFnAddr: spatialAttachAddr,
            spatialTapFnAddr: spatialTapAddr);
        byte[] initRegion = fwPlan.BuildInitRegion(initHdr);

        int fd = open($"/proc/{musePid}/mem", O_RDWR | O_CLOEXEC);
        if (fd < 0)
            return new PatchApplyResult(false, false, musePid, 0, false, false, $"open-mem-failed:errno={Marshal.GetLastWin32Error()}");

        try
        {
            // 2. Atomic pre-check of 0-xref region + mmpcm cave + ALL mapped code sites BEFORE writing a single byte
            byte[] curRegion = new byte[fwPlan.RegionLength];
            if (!ReadMem(fd, regionRuntimeAddr, curRegion))
                return new PatchApplyResult(false, false, musePid, 0, false, false, "read-0xref-failed");

            bool regionIsStock = curRegion.All(b => b == 0);
            int autoplugAc3Off  = (int)SemanticPatcher.REL_AUTOPLUG_AC3_CODE;
            int code3aOff       = (int)SemanticPatcher.REL_3A_CODE;
            int waitMmpcmOff    = (int)SemanticPatcher.REL_WAIT_MMPCM_CODE;
            int iniOff          = (int)SemanticPatcher.REL_INI_CODE;
            int trackCapOff     = (int)SemanticPatcher.REL_TRACKCAP_CODE;
            int trackInfoCapOff = (int)SemanticPatcher.REL_TRACKINFOCAP_CODE;
            int setArgDupOff    = (int)SemanticPatcher.REL_SETARGDUP_CODE;
            int helper3bOff     = fwPlan.Helper3BOffsetInRegion;
            int attachProbeOff  = fwPlan.AttachProbeOffsetInRegion;
            int probeOff        = fwPlan.ProbeOffsetInRegion;
            uint probeRuntimeAddr = regionRuntimeAddr + (uint)probeOff;

            bool regionIsOurs =
                curRegion.AsSpan(0, fwPlan.Code3B.Length).SequenceEqual(fwPlan.Code3B) &&
                curRegion.AsSpan(autoplugAc3Off, fwPlan.CodeAutoplugAc3.Length).SequenceEqual(fwPlan.CodeAutoplugAc3) &&
                curRegion.AsSpan(code3aOff, fwPlan.Code3A.Length).SequenceEqual(fwPlan.Code3A) &&
                curRegion.AsSpan(waitMmpcmOff, fwPlan.CodeWaitMmpcm.Length).SequenceEqual(fwPlan.CodeWaitMmpcm) &&
                curRegion.AsSpan(iniOff, fwPlan.CodeIni.Length).SequenceEqual(fwPlan.CodeIni) &&
                curRegion.AsSpan(trackCapOff, fwPlan.CodeTrackCap.Length).SequenceEqual(fwPlan.CodeTrackCap) &&
                curRegion.AsSpan(trackInfoCapOff, fwPlan.CodeTrackInfoCap.Length).SequenceEqual(fwPlan.CodeTrackInfoCap) &&
                curRegion.AsSpan(setArgDupOff, fwPlan.CodeSetArgDup.Length).SequenceEqual(fwPlan.CodeSetArgDup) &&
                curRegion.AsSpan(helper3bOff, fwPlan.Code3BHelper.Length).SequenceEqual(fwPlan.Code3BHelper) &&
                curRegion.AsSpan(attachProbeOff, fwPlan.AttachProbe.Length).SequenceEqual(fwPlan.AttachProbe) &&
                curRegion.AsSpan(probeOff, fwPlan.CodeProbe.Length).SequenceEqual(fwPlan.CodeProbe);

            bool regionIsRetiredProbe =
                IsZeroSlice(curRegion, 0, probeOff) &&
                curRegion.AsSpan(probeOff, Trampoline.CodeProbeRetiredStub.Length).SequenceEqual(Trampoline.CodeProbeRetiredStub) &&
                IsZeroSlice(curRegion, probeOff + Trampoline.CodeProbeRetiredStub.Length, curRegion.Length - (probeOff + Trampoline.CodeProbeRetiredStub.Length));

            if (!regionIsStock && !regionIsOurs && !regionIsRetiredProbe)
                return new PatchApplyResult(false, true, musePid, 0, false, false, "0xref-region-unexpected-bytes");

            byte[]? capturedSwChStock = null;
            if (swChCellOk)
            {
                byte[] curSwCh = new byte[4];
                if (!ReadMem(fd, swChRuntimeAddr, curSwCh))
                    return new PatchApplyResult(false, false, musePid, 0, false, false, "read-swch-cell-failed");
                byte[] stockSwCh = fwPlan.SwChannelsStockBytes.Length == 4 ? fwPlan.SwChannelsStockBytes : Trampoline.EXPECTED_SW_CHANNELS_STOCK;
                uint curSwChVal = BitConverter.ToUInt32(curSwCh, 0);
                bool swChIsStock = curSwCh.SequenceEqual(stockSwCh);
                bool swChIsValidLive = curSwChVal <= 16u;
                if (regionIsStock && !swChIsStock && !swChIsValidLive)
                    return new PatchApplyResult(false, true, musePid, 0, false, false, "swch-cell-unexpected-bytes");
                if (regionIsStock && (swChIsStock || curSwChVal == 0u))
                    capturedSwChStock = curSwCh;
            }

            bool mmpcmCaveIsStock = false;
            bool mmpcmCaveIsOurs = false;
            if (mmpcmMap != null)
            {
                byte[] curMmpcmCave = new byte[fwPlan.MmpcmCaveBytes.Length];
                if (!ReadMem(fd, mmpcmCaveRuntimeAddr, curMmpcmCave))
                    return new PatchApplyResult(false, false, musePid, 0, false, false, "read-mmpcm-cave-failed");
                mmpcmCaveIsStock = IsZeroSlice(curMmpcmCave, 0, curMmpcmCave.Length);
                mmpcmCaveIsOurs  = curMmpcmCave.SequenceEqual(fwPlan.MmpcmCaveBytes);
                if (!mmpcmCaveIsStock && !mmpcmCaveIsOurs)
                    return new PatchApplyResult(false, true, musePid, 0, false, false, "mmpcm-cave-unexpected-bytes");
            }

            bool spatialCaveNeedsWrite = false;
            if (spatialCaveBytes != null && spatialCaveRuntimeAddr != 0u)
            {
                byte[] curSpatialCave = new byte[spatialCaveBytes.Length];
                if (!ReadMem(fd, spatialCaveRuntimeAddr, curSpatialCave))
                {
                    spatialCaveBytes = null;
                    spatialCaveRuntimeAddr = 0u;
                    spatialAttachAddr = 0u;
                    spatialTapAddr = 0u;
                }
                else
                {
                    bool spStock = IsZeroSlice(curSpatialCave, 0, curSpatialCave.Length);
                    bool spOurs = curSpatialCave.AsSpan(0, Trampoline.CodeSpatialCave.Length).SequenceEqual(Trampoline.CodeSpatialCave);
                    bool spRetired = IsRetiredSpatialCave(curSpatialCave);
                    if (spStock || spRetired)
                        spatialCaveNeedsWrite = true;
                    else if (spOurs)
                        spatialCaveNeedsWrite = !curSpatialCave.SequenceEqual(spatialCaveBytes);
                    else
                    {
                        // Fail-closed: leave unexpected bytes untouched and disable spatial hook
                        spatialCaveBytes = null;
                        spatialCaveRuntimeAddr = 0u;
                        spatialAttachAddr = 0u;
                        spatialTapAddr = 0u;
                    }
                }
            }

            // [M5]: Compute dynamic queue2 replacement bytes honoring VodBufferTuning & ComputeSafeRingBufferBytes()
            cfg.Clamp();
            uint safeRingBytes = cfg.VodBufferTuning
                ? (deviceCaps != null ? (uint)deviceCaps.ComputeSafeRingBufferBytes((int)cfg.HttpMaxRingBufferBytes) : cfg.HttpMaxRingBufferBytes)
                : 0u;
            uint q2TargetBytes = SemanticPatcher.SelectQueue2TargetBytes(safeRingBytes, cfg.VodBufferTuning);
            byte[][] effectiveRepl = new byte[patches.Count][];
            for (int i = 0; i < patches.Count; i++)
            {
                effectiveRepl[i] = SemanticPatcher.IsQueue2PatchLabel(patches[i].Label)
                    ? SemanticPatcher.ResolveQueue2PatchBytes(patches[i], cfg.VodBufferTuning, q2TargetBytes)
                    : patches[i].Replacement;
            }

            int stockCount = 0, patchedCount = 0, activeCount = 0;
            bool[] needsWrite = new bool[patches.Count];
            bool hasPatchedMmpcmCallSite = false;
            for (int i = 0; i < patches.Count; i++)
            {
                if (skipPatch[i]) continue;
                var p = patches[i];
                byte[] desired = effectiveRepl[i];
                activeCount++;
                byte[] cur = new byte[p.Expected.Length];
                if (!ReadMem(fd, patchAddrs[i], cur))
                    return new PatchApplyResult(false, false, musePid, 0, false, false, $"read-fail:{p.Label}");
                if (cur.SequenceEqual(desired))
                {
                    patchedCount++;
                    needsWrite[i] = false;
                    if (p.TargetLib == Trampoline.LIB_MMPCM && p.Label != "mmpcm_alloc_ringbuf" && !p.Label.StartsWith("mmpcm_no_maxlat_", StringComparison.Ordinal))
                        hasPatchedMmpcmCallSite = true;
                }
                else if (cur.SequenceEqual(p.Expected))
                {
                    stockCount++;
                    needsWrite[i] = true;
                }
                else if (SemanticPatcher.IsQueue2PatchLabel(p.Label) && regionIsOurs && IsSameRegisterQueue2MovW(cur, p.Expected))
                {
                    // Previously patched mmf_q2_* site with a different Thumb-2 mov.w Rd, #imm (e.g. 64 MiB -> 32 MiB or stock)
                    needsWrite[i] = true;
                }
                else
                    return new PatchApplyResult(false, true, musePid, 0, false, false,
                        $"sig-mismatch:{p.Label}:got={Compat.ToHexString(cur.Take(8).ToArray())}");
            }

            if (mmpcmMap != null && mmpcmCaveIsStock && hasPatchedMmpcmCallSite)
                return new PatchApplyResult(false, true, musePid, 0, false, false, "mmpcm-hook-without-cave");

            bool alreadyAllPatched = regionIsOurs && patchedCount == activeCount && stockCount == 0;

            // #4 Atomic Rollback: persist full applied-plan.json BEFORE writing a single byte to /proc/<pid>/mem
            bool hasInstructionWrites = false;
            for (int i = 0; i < patches.Count; i++)
            {
                if (!skipPatch[i] && needsWrite[i]) { hasInstructionWrites = true; break; }
            }
            var curSavedPlan = LoadAppliedPlan();
            bool savedPlanComplete = curSavedPlan != null &&
                curSavedPlan.Pid == musePid &&
                (curSavedPlan.StartTime <= 0 || museStartTime <= 0 || curSavedPlan.StartTime == museStartTime) &&
                curSavedPlan.RegionAddress == regionRuntimeAddr &&
                curSavedPlan.Entries != null &&
                curSavedPlan.Entries.Count >= activeCount &&
                (mmpcmMap == null || curSavedPlan.MmpcmCaveAddress == mmpcmCaveRuntimeAddr);
            if (hasInstructionWrites || !savedPlanComplete)
            {
                string swChOrigHex = "";
                if (swChCellOk)
                {
                    if (capturedSwChStock != null)
                        swChOrigHex = Compat.ToHexString(capturedSwChStock);
                    else if (curSavedPlan != null && curSavedPlan.Pid == musePid &&
                             (curSavedPlan.StartTime <= 0 || museStartTime <= 0 || curSavedPlan.StartTime == museStartTime) &&
                             curSavedPlan.SwChAddress == swChRuntimeAddr &&
                             !string.IsNullOrEmpty(curSavedPlan.SwChOriginalHex) &&
                             curSavedPlan.SwChOriginalHex.Length == 8)
                        swChOrigHex = curSavedPlan.SwChOriginalHex;
                    else
                        swChOrigHex = Compat.ToHexString(fwPlan.SwChannelsStockBytes);
                }
                var appliedPlan = new AppliedPlan
                {
                    Pid = musePid,
                    StartTime = museStartTime,
                    PatchMode = "breakthrough-b",
                    FirmwareId = fwPlan.FirmwareId,
                    DiscoveryMode = fwPlan.DiscoveryMode,
                    RegionAddress = regionRuntimeAddr,
                    RegionLength = fwPlan.RegionLength,
                    ProbeOffsetInRegion = probeOff,
                    HdrAddress = hdrMuseAddr,
                    HdrLength = fwPlan.HdrLength,
                    SwChAddress = swChCellOk ? swChRuntimeAddr : 0UL,
                    SwChOriginalHex = swChOrigHex,
                    MmpcmCaveAddress = mmpcmMap != null ? mmpcmCaveRuntimeAddr : 0UL,
                    MmpcmCaveLength = mmpcmMap != null ? fwPlan.MmpcmCaveBytes.Length : 0,
                    SpatialCaveAddress = spatialCaveBytes != null ? spatialCaveRuntimeAddr : (curSavedPlan != null && curSavedPlan.Pid == musePid ? curSavedPlan.SpatialCaveAddress : 0UL),
                    SpatialCaveLength = spatialCaveBytes != null ? spatialCaveBytes.Length : (curSavedPlan != null && curSavedPlan.Pid == musePid ? curSavedPlan.SpatialCaveLength : 0),
                    Entries = new List<AppliedPatchEntry>()
                };
                for (int i = 0; i < patches.Count; i++)
                {
                    if (skipPatch[i]) continue;
                    var p = patches[i];
                    appliedPlan.Entries.Add(new AppliedPatchEntry
                    {
                        Label = p.Label,
                        Address = patchAddrs[i],
                        OriginalHex = Compat.ToHexString(p.Expected)
                    });
                }
                SaveAppliedPlan(appliedPlan);
            }

            // 3. Safe apply order:
            //    - If all trampoline stubs are already installed (watcher restart/reattach), ONLY refresh HDR via 3-step seqlock
            //      so we never rewrite live executing instructions on SMP ARMv7.
            //    - Otherwise write 0-xref code+HDR, libgstmmpcmsink cave (if mapped), core patches, and hooks atomically
            //      under multi-thread SIGSTOP/SIGCONT so no streaming thread can observe half-written instructions or HDR.
            int applied = 0;
            string? failedLabel = null;
            bool patchOk;
            if (regionIsOurs)
            {
                if (spatialCaveNeedsWrite && spatialCaveBytes != null && spatialCaveRuntimeAddr != 0u)
                {
                    if (!RunUnderSigStopBracket(musePid, () => WriteMem(fd, spatialCaveRuntimeAddr, spatialCaveBytes)))
                    {
                        spatialAttachAddr = 0u;
                        spatialTapAddr = 0u;
                    }
                }

                if (!WriteHdrSeqlock(fd, musePid, museStartTime, mmfBase, hdrMuseAddr, syms, cfg, plan, mmpcmMap != null, swChCellOk, deviceCaps, fwPlan, swChCellOk ? swChRuntimeAddr : (uint?)null, spatialRingReady: spatialRingReady && spatialAttachAddr != 0u, spatialAttachFnAddr: spatialAttachAddr, spatialTapFnAddr: spatialTapAddr))
                    return new PatchApplyResult(false, false, musePid, 0, false, false, "write-hdr-seqlock-failed");

                if (mmpcmMap != null && mmpcmCaveIsStock)
                {
                    bool caveOk = RunUnderSigStopBracket(musePid, () =>
                        WriteMem(fd, mmpcmCaveRuntimeAddr, fwPlan.MmpcmCaveBytes));
                    if (!caveOk)
                    {
                        try { RestoreToStockUnlocked(musePid); } catch { }
                        return new PatchApplyResult(false, false, musePid, 0, false, false, "write-mmpcm-cave-failed");
                    }
                }

                patchOk = !hasInstructionWrites
                    ? true
                    : RunUnderSigStopBracket(musePid, () =>
                    {
                        for (int i = 0; i < patches.Count; i++)
                        {
                            if (skipPatch[i]) continue;
                            var p = patches[i];
                            if (!needsWrite[i])
                            {
                                applied++;
                                continue;
                            }
                            if (!WriteMem(fd, patchAddrs[i], effectiveRepl[i]))
                            {
                                failedLabel = p.Label;
                                return false;
                            }
                            applied++;
                        }
                        return true;
                    });
            }
            else
            {
                string? stageErr = null;
                patchOk = RunUnderSigStopBracket(musePid, () =>
                {
                    if (swChCellOk)
                        WriteMem(fd, swChRuntimeAddr, BitConverter.GetBytes(0u));
                    if (regionIsRetiredProbe)
                    {
                        // Write prefix (including HDR) and CodeProbe tail first, then flip +12..+15 back to active CodeProbe.
                        if (!WriteMem(fd, regionRuntimeAddr, initRegion.AsSpan(0, probeOff).ToArray()))
                        {
                            stageErr = "write-0xref-failed";
                            return false;
                        }
                        int tailOff = probeOff + Trampoline.CodeProbeRetiredStub.Length;
                        if (!WriteMem(fd, regionRuntimeAddr + (uint)tailOff, initRegion.AsSpan(tailOff).ToArray()))
                        {
                            stageErr = "write-0xref-failed";
                            return false;
                        }
                        if (!WriteMem(fd, probeRuntimeAddr + 12u, fwPlan.CodeProbe.AsSpan(12, 4).ToArray()))
                        {
                            stageErr = "write-0xref-failed";
                            return false;
                        }
                    }
                    else
                    {
                        if (!WriteMem(fd, regionRuntimeAddr, initRegion))
                        {
                            stageErr = "write-0xref-failed";
                            return false;
                        }
                    }
                    RecordHdrSeq(musePid, museStartTime, initHdrSeq);

                    if (mmpcmMap != null && mmpcmCaveIsStock)
                    {
                        if (!WriteMem(fd, mmpcmCaveRuntimeAddr, fwPlan.MmpcmCaveBytes))
                        {
                            stageErr = "write-mmpcm-cave-failed";
                            return false;
                        }
                    }

                    if (spatialCaveNeedsWrite && spatialCaveBytes != null && spatialCaveRuntimeAddr != 0u)
                    {
                        WriteMem(fd, spatialCaveRuntimeAddr, spatialCaveBytes);
                    }

                    for (int i = 0; i < patches.Count; i++)
                    {
                        if (skipPatch[i]) continue;
                        var p = patches[i];
                        if (!needsWrite[i])
                        {
                            applied++;
                            continue;
                        }
                        if (!WriteMem(fd, patchAddrs[i], effectiveRepl[i]))
                        {
                            failedLabel = p.Label;
                            return false;
                        }
                        applied++;
                    }
                    return true;
                });

                if (!patchOk && stageErr != null)
                {
                    if (stageErr == "write-mmpcm-cave-failed")
                    {
                        try { RestoreToStockUnlocked(musePid); } catch { }
                    }
                    return new PatchApplyResult(false, false, musePid, applied, false, false, stageErr);
                }
            }

            if (!hasInstructionWrites)
            {
                applied = activeCount;
            }
            if (!patchOk)
            {
                // Best-effort rollback on partial failure so muse-server is never left half-patched
                try { RestoreToStockUnlocked(musePid); } catch { }
                return new PatchApplyResult(false, false, musePid, applied, false, false, $"write-fail:{failedLabel ?? "unknown"}");
            }

            _cachedLivePid = musePid;
            _cachedLiveStartTime = museStartTime;
            _cachedLiveFwPlan = fwPlan;
            _cachedLiveSwChOk = swChCellOk;
            _cachedLiveSwChAddr = swChCellOk ? swChRuntimeAddr : 0u;
            _cachedLiveSpatialAttachAddr = spatialAttachAddr;
            _cachedLiveSpatialTapAddr = spatialTapAddr;
            if (!regionIsOurs)
            {
                _lastWrittenHdrPid = musePid;
                _lastWrittenHdrStart = museStartTime;
                _lastWrittenHdrAddr = hdrMuseAddr;
                _lastWrittenHdr = initHdr;
            }

            bool mmpcmPatched = mmpcmMap != null;
            string statusMsg = alreadyAllPatched
                ? (mmpcmPatched ? "reattached-and-refreshed" : "reattached-awaiting-mmpcm")
                : (mmpcmPatched ? "applied-all" : "applied-core-awaiting-mmpcm");
            return new PatchApplyResult(true, false, musePid, applied, alreadyAllPatched, mmpcmPatched, statusMsg, fwPlan.FirmwareId, fwPlan.DiscoveryMode, swChCellOk ? swChRuntimeAddr : 0u);
        }
        finally
        {
            close(fd);
        }
    }

    private static bool WriteHdrSeqlock(int fd, int musePid, long museStartTime, uint mmfBase, uint hdrMuseAddr, MuseSymbols syms, DspConfig cfg, EffectiveDspPlan plan, bool mmpcmReady, bool swChCellAvailable = true, DeviceCapabilities? deviceCaps = null, ResolvedFirmwarePlan? fwPlan = null, uint? swChRuntimeAddr = null, bool spatialRingReady = false, uint spatialAttachFnAddr = 0u, uint spatialTapFnAddr = 0u)
    {
        if (fwPlan == null) return false;
        bool splitAvail = Trampoline.HasAudioBufferSplitPlugin();
        bool cacheMatchesTarget = _lastWrittenHdr != null &&
            _lastWrittenHdrPid == musePid &&
            _lastWrittenHdrAddr == hdrMuseAddr &&
            (_lastWrittenHdrStart <= 0 || museStartTime <= 0 || _lastWrittenHdrStart == museStartTime);

        // [M7]: Skip redundant /proc/<pid>/mem writes & hdrSeq += 2 bumps when the 1308-byte HDR payload is byte-for-byte identical
        if (cacheMatchesTarget && _lastWrittenHdr != null)
        {
            bool cachedMmpcm = BitConverter.ToUInt32(_lastWrittenHdr, 0x54) != 0;
            byte[] candidate = Trampoline.BuildHdr(mmfBase, hdrMuseAddr, syms, cfg, plan, mmpcmReady || cachedMmpcm, hdrSeq: 0u, swChCellAvailable: swChCellAvailable, audioBufferSplitAvailable: splitAvail, deviceCaps: deviceCaps, fwPlan: fwPlan, swChRuntimeAddr: swChRuntimeAddr, spatialRingReady: spatialRingReady, spatialAttachFnAddr: spatialAttachFnAddr, spatialTapFnAddr: spatialTapFnAddr);
            if (HdrPayloadEquals(candidate, _lastWrittenHdr))
                return true;
        }

        byte[] seqBytes = new byte[4];
        if (!ReadMem(fd, hdrMuseAddr + 0x8cu, seqBytes)) return false;
        uint curSeq = BitConverter.ToUInt32(seqBytes, 0);
        if ((curSeq & 1u) != 0) curSeq++;
        uint oddSeq = curSeq + 1u;
        uint evenSeq = curSeq + 2u;

        byte[] mmpcmBytes = new byte[4];
        bool curMmpcm = ReadMem(fd, hdrMuseAddr + 0x54u, mmpcmBytes) && BitConverter.ToUInt32(mmpcmBytes, 0) != 0;

        byte[] hdr = Trampoline.BuildHdr(mmfBase, hdrMuseAddr, syms, cfg, plan, mmpcmReady || curMmpcm, hdrSeq: oddSeq, swChCellAvailable: swChCellAvailable, audioBufferSplitAvailable: splitAvail, deviceCaps: deviceCaps, fwPlan: fwPlan, swChRuntimeAddr: swChRuntimeAddr, spatialRingReady: spatialRingReady, spatialAttachFnAddr: spatialAttachFnAddr, spatialTapFnAddr: spatialTapFnAddr);

        // 3-step seqlock:
        //   1) odd seq+1 -> signals readers (CodeProbe / Code3B) that a write is in progress
        //   2) full HDR payload + StringPool while keeping hdrSeq == odd seq+1
        //   3) even seq+2 -> publishes consistent snapshot atomically
        if (!WriteMem(fd, hdrMuseAddr + 0x8cu, BitConverter.GetBytes(oddSeq))) return false;
        if (!WriteMem(fd, hdrMuseAddr, hdr)) return false;
        if (!WriteMem(fd, hdrMuseAddr + 0x8cu, BitConverter.GetBytes(evenSeq))) return false;
        RecordHdrSeq(musePid, museStartTime, evenSeq);
        _lastWrittenHdrPid = musePid;
        _lastWrittenHdrStart = museStartTime;
        _lastWrittenHdrAddr = hdrMuseAddr;
        _lastWrittenHdr = hdr;
        return true;
    }

    public static PatchMmpcmResult ApplyMmpcmIfMapped(int musePid, uint hdrMuseAddr = 0)
    {
        lock (PatchLock)
        {
            if (musePid <= 1)
                return new PatchMmpcmResult(false, false, false, 0, "muse-server-not-running");

            var mmpcmMaps = ElfInspector.ReadProcMaps(musePid, pathFilter: "libgstmmpcmsink.so");
            var mmpcmMap = ToRxpMapping(mmpcmMaps.FirstOrDefault(m => m.IsExec && ElfInspector.MatchesLibPrefix(m.Path, "libgstmmpcmsink.so")));
            if (mmpcmMap == null)
                return new PatchMmpcmResult(true, false, false, 0, "mmpcm-not-mapped");

            long curMuseStart = ReadProcessStartTime(musePid);
            var fwPlan = (_cachedLivePid == musePid && _cachedLiveFwPlan != null && _cachedLiveFwPlan.Ok &&
                (_cachedLiveStartTime <= 0 || curMuseStart <= 0 || _cachedLiveStartTime == curMuseStart))
                ? _cachedLiveFwPlan
                : DiscoverFirmwareForProcess(musePid);
            if (!fwPlan.Ok)
                return new PatchMmpcmResult(false, true, true, 0, fwPlan.Error);

            if (!SemanticPatcher.TryMapFileOffsetToRuntimeAddr(mmpcmMaps, "libgstmmpcmsink.so", fwPlan.MmpcmSegments, fwPlan.MmpcmCaveOffset, out uint mmpcmCaveAddr, (uint)fwPlan.MmpcmCaveBytes.Length))
                return new PatchMmpcmResult(false, false, true, 0, "map-mmpcm-cave-failed");

            var mmpcmPatches = fwPlan.MmpcmPatches;
            uint[] patchAddrs = new uint[mmpcmPatches.Count];
            for (int i = 0; i < mmpcmPatches.Count; i++)
            {
                if (!SemanticPatcher.TryMapFileOffsetToRuntimeAddr(mmpcmMaps, "libgstmmpcmsink.so", fwPlan.MmpcmSegments, mmpcmPatches[i].FileOffset, out uint addr, (uint)mmpcmPatches[i].Expected.Length))
                    return new PatchMmpcmResult(false, false, true, 0, $"map-patch-failed:{mmpcmPatches[i].Label}");
                patchAddrs[i] = addr;
            }

            int fd = open($"/proc/{musePid}/mem", O_RDWR | O_CLOEXEC);
            if (fd < 0)
                return new PatchMmpcmResult(false, false, true, 0, $"open-mem-failed:errno={Marshal.GetLastWin32Error()}");

            try
            {
                byte[] curCave = new byte[fwPlan.MmpcmCaveBytes.Length];
                if (!ReadMem(fd, mmpcmCaveAddr, curCave))
                    return new PatchMmpcmResult(false, false, true, 0, "read-mmpcm-cave-failed");
                bool caveIsStock = IsZeroSlice(curCave, 0, curCave.Length);
                bool caveIsOurs  = curCave.SequenceEqual(fwPlan.MmpcmCaveBytes);
                if (!caveIsStock && !caveIsOurs)
                    return new PatchMmpcmResult(false, true, true, 0, "mmpcm-cave-unexpected-bytes");

                bool[] needsWrite = new bool[mmpcmPatches.Count];
                int patchedCount = 0;
                bool hasPatchedCallSite = false;
                for (int i = 0; i < mmpcmPatches.Count; i++)
                {
                    var p = mmpcmPatches[i];
                    byte[] cur = new byte[p.Expected.Length];
                    if (!ReadMem(fd, patchAddrs[i], cur))
                        return new PatchMmpcmResult(false, false, true, 0, $"read-fail:{p.Label}");
                    if (cur.SequenceEqual(p.Expected)) { needsWrite[i] = true; }
                    else if (cur.SequenceEqual(p.Replacement))
                    {
                        needsWrite[i] = false;
                        patchedCount++;
                        if (p.Label != "mmpcm_alloc_ringbuf" && !p.Label.StartsWith("mmpcm_no_maxlat_", StringComparison.Ordinal)) hasPatchedCallSite = true;
                    }
                    else
                        return new PatchMmpcmResult(false, true, true, 0,
                            $"sig-mismatch:{p.Label}:got={Compat.ToHexString(cur.Take(8).ToArray())}");
                }

                if (caveIsStock && hasPatchedCallSite)
                    return new PatchMmpcmResult(false, true, true, 0, "mmpcm-hook-without-cave");

                // Update applied-plan.json with mmpcm cave + entries BEFORE writing to libgstmmpcmsink.so
                var existingPlan = LoadAppliedPlan();
                if (existingPlan != null && existingPlan.Pid == musePid &&
                    (existingPlan.StartTime <= 0 || curMuseStart <= 0 || existingPlan.StartTime == curMuseStart))
                {
                    existingPlan.Entries ??= new List<AppliedPatchEntry>();
                    existingPlan.MmpcmCaveAddress = mmpcmCaveAddr;
                    existingPlan.MmpcmCaveLength = fwPlan.MmpcmCaveBytes.Length;
                    var existingByLabel = new Dictionary<string, AppliedPatchEntry>(StringComparer.Ordinal);
                    foreach (var e in existingPlan.Entries)
                    {
                        if (!string.IsNullOrEmpty(e.Label)) existingByLabel[e.Label] = e;
                    }
                    for (int i = 0; i < mmpcmPatches.Count; i++)
                    {
                        var p = mmpcmPatches[i];
                        string origHex = Compat.ToHexString(p.Expected);
                        if (existingByLabel.TryGetValue(p.Label, out var prevEntry))
                        {
                            prevEntry.Address = patchAddrs[i];
                            prevEntry.OriginalHex = origHex;
                        }
                        else
                        {
                            var added = new AppliedPatchEntry
                            {
                                Label = p.Label,
                                Address = patchAddrs[i],
                                OriginalHex = origHex
                            };
                            existingPlan.Entries.Add(added);
                            existingByLabel[p.Label] = added;
                        }
                    }
                    SaveAppliedPlan(existingPlan);
                }

                int applied = 0;
                string? failedLabel = null;
                bool caveWriteFailed = false;
                bool mmpcmOk = RunUnderSigStopBracket(musePid, () =>
                {
                    if (caveIsStock && !WriteMem(fd, mmpcmCaveAddr, fwPlan.MmpcmCaveBytes))
                    {
                        caveWriteFailed = true;
                        return false;
                    }
                    for (int i = 0; i < mmpcmPatches.Count; i++)
                    {
                        var p = mmpcmPatches[i];
                        if (!needsWrite[i])
                        {
                            applied++;
                            continue;
                        }
                        if (!WriteMem(fd, patchAddrs[i], p.Replacement))
                        {
                            failedLabel = p.Label;
                            return false;
                        }
                        applied++;
                    }
                    return true;
                });

                if (!mmpcmOk)
                {
                    if (caveWriteFailed)
                        return new PatchMmpcmResult(false, false, true, 0, "write-mmpcm-cave-failed");
                    try { RestoreMmpcmOnly(musePid, fd, mmpcmCaveAddr, fwPlan.MmpcmCaveBytes.Length, mmpcmPatches, patchAddrs); } catch { }
                    return new PatchMmpcmResult(false, false, true, applied, $"write-fail:{failedLabel ?? "unknown"}");
                }

                if (hdrMuseAddr != 0)
                {
                    WriteMem(fd, hdrMuseAddr + 0x54u, BitConverter.GetBytes(1u));
                    _lastWrittenHdr = null; // Invalidate [M7] HDR cache since +0x54 flipped to 1
                }

                return new PatchMmpcmResult(true, false, true, applied,
                    patchedCount == mmpcmPatches.Count ? "mmpcm-already-patched" : "mmpcm-applied");
            }
            finally
            {
                close(fd);
            }
        }
    }

    private static int RestoreMmpcmOnly(int musePid, int fd, uint mmpcmCaveAddr, int caveLen, List<PatchDef> mmpcmPatches, uint[] patchAddrs)
    {
        int ok = 0;
        RunUnderSigStopBracket(musePid, () =>
        {
            for (int i = mmpcmPatches.Count - 1; i >= 0; i--)
            {
                var p = mmpcmPatches[i];
                byte[] stock = p.Expected;
                byte[] cur = new byte[stock.Length];
                if (ReadMem(fd, patchAddrs[i], cur) && cur.SequenceEqual(stock))
                {
                    ok++;
                    continue;
                }
                if (WriteMem(fd, patchAddrs[i], stock))
                {
                    byte[] rb = new byte[stock.Length];
                    if (ReadMem(fd, patchAddrs[i], rb) && rb.SequenceEqual(stock))
                        ok++;
                }
            }
            return true;
        });
        Thread.Sleep(BreakthroughB.TEARDOWN_DRAIN_MS);
        RunUnderSigStopBracket(musePid, () =>
        {
            byte[] stockCave = new byte[caveLen];
            byte[] curCave = new byte[caveLen];
            if (ReadMem(fd, mmpcmCaveAddr, curCave) && curCave.SequenceEqual(stockCave))
            {
                ok++;
            }
            else if (WriteMem(fd, mmpcmCaveAddr, stockCave))
            {
                byte[] rb = new byte[caveLen];
                if (ReadMem(fd, mmpcmCaveAddr, rb) && rb.SequenceEqual(stockCave))
                    ok++;
            }
            return true;
        });
        return ok;
    }

    public static bool UpdateLiveHdr(
        int musePid,
        uint mmfBase,
        uint hdrMuseAddr,
        MuseSymbols? syms,
        DspConfig cfg,
        EffectiveDspPlan plan,
        bool mmpcmReady = true,
        DeviceCapabilities? deviceCaps = null,
        uint? knownSwChRuntimeAddr = null,
        long knownMuseStartTime = -1,
        bool spatialRingReady = false)
    {
        if (musePid <= 1 || mmfBase == 0 || hdrMuseAddr == 0 || syms == null) return false;
        lock (PatchLock)
        {
            long museStart = knownMuseStartTime > 0 ? knownMuseStartTime : ReadProcessStartTime(musePid);
            ResolvedFirmwarePlan? fwPlan = null;
            bool swChCellOk;
            uint swChRuntimeAddr;

            if (_cachedLivePid == musePid && _cachedLiveFwPlan != null && _cachedLiveFwPlan.Ok &&
                (_cachedLiveStartTime <= 0 || museStart <= 0 || _cachedLiveStartTime == museStart))
            {
                fwPlan = _cachedLiveFwPlan;
                if (knownSwChRuntimeAddr.HasValue && knownSwChRuntimeAddr.Value != 0u)
                {
                    swChCellOk = true;
                    swChRuntimeAddr = knownSwChRuntimeAddr.Value;
                }
                else
                {
                    swChCellOk = _cachedLiveSwChOk;
                    swChRuntimeAddr = _cachedLiveSwChAddr;
                }
            }
            else
            {
                var allMaps = ElfInspector.ReadProcMaps(musePid);
                var discovered = DiscoverFirmwareForProcess(musePid, allMaps);
                if (discovered.Ok)
                {
                    fwPlan = discovered;
                    if (knownSwChRuntimeAddr.HasValue && knownSwChRuntimeAddr.Value != 0u)
                    {
                        swChCellOk = true;
                        swChRuntimeAddr = knownSwChRuntimeAddr.Value;
                    }
                    else
                    {
                        swChCellOk = SemanticPatcher.TryMapRwVAddrToRuntimeAddr(allMaps, "libmmfplayer.so", discovered.MmfSegments, discovered.SwChannelsVaddr, 4u, out swChRuntimeAddr);
                    }
                    _cachedLivePid = musePid;
                    _cachedLiveStartTime = museStart;
                    _cachedLiveFwPlan = discovered;
                    _cachedLiveSwChOk = swChCellOk;
                    _cachedLiveSwChAddr = swChCellOk ? swChRuntimeAddr : 0u;
                }
                else if (TryReconstructPlanFromApplied(LoadAppliedPlan(), musePid, museStart, mmfBase, hdrMuseAddr, out var reconstructed))
                {
                    fwPlan = reconstructed;
                    var mmfRwVma = allMaps.FirstOrDefault(m => m.IsWrite && ElfInspector.MatchesLibPrefix(m.Path, "libmmfplayer.so"));
                    uint candSwCh = knownSwChRuntimeAddr.HasValue && knownSwChRuntimeAddr.Value != 0u
                        ? knownSwChRuntimeAddr.Value
                        : (reconstructed.SwChannelsVaddr != 0u ? (mmfBase + reconstructed.SwChannelsVaddr) : 0u);
                    swChRuntimeAddr = candSwCh;
                    swChCellOk = candSwCh != 0u && mmfRwVma != null && candSwCh >= mmfRwVma.Start && (ulong)candSwCh + 4UL <= mmfRwVma.EffectiveEnd;
                }
                else
                {
                    // Fail-closed: never proceed with fwPlan == null (would default to 1,312 B Tier-1 HDR and overwrite Code3BHelper on Tier-2 caves)
                    return false;
                }
            }

            int fd = open($"/proc/{musePid}/mem", O_RDWR | O_CLOEXEC);
            if (fd < 0) return false;
            try
            {
                // Live opt-in transition (hwSpatialMode 'off' -> 'v2b-atmos'/'v14-*'): lazily stage CodeSpatialCave in libgstreamer-1.0.so!
                bool wantSpatial = !string.Equals(cfg.HwSpatialMode, "off", StringComparison.OrdinalIgnoreCase);
                if (wantSpatial && _cachedLiveSpatialAttachAddr == 0u && fwPlan != null && fwPlan.Ok)
                {
                    var liveMaps = ElfInspector.ReadProcMaps(musePid);
                    var gstMap = ToRxpMapping(liveMaps.FirstOrDefault(m => m.IsExec && ElfInspector.MatchesLibPrefix(m.Path, "libgstreamer-1.0.so")));
                    if (gstMap != null && !fwPlan.HasSpatialCave)
                        SemanticPatcher.DiscoverSpatialCaveInLibGst(fwPlan, gstMap.Path);
                    if (gstMap != null && fwPlan.HasSpatialCave &&
                        SemanticPatcher.TryMapFileOffsetToRuntimeAddr(liveMaps, "libgstreamer-1.0.so", fwPlan.GstSegments, fwPlan.SpatialCaveOffset, out uint scAddr, (uint)fwPlan.SpatialCaveLength) &&
                        ResolveSpatialCaveSymbols(musePid, liveMaps, out var spSyms, out string spSymErr) && spSyms != null)
                    {
                        byte[] spBytes = Trampoline.BuildSpatialCave(spSyms);
                        byte[] curSp = new byte[spBytes.Length];
                        if (ReadMem(fd, scAddr, curSp))
                        {
                            bool spStock = IsZeroSlice(curSp, 0, curSp.Length);
                            bool spOurs = curSp.AsSpan(0, Trampoline.CodeSpatialCave.Length).SequenceEqual(Trampoline.CodeSpatialCave);
                            bool spRetired = IsRetiredSpatialCave(curSp);
                            if (spStock || spOurs || spRetired)
                            {
                                bool writeOk = curSp.SequenceEqual(spBytes);
                                if (!writeOk)
                                {
                                    var saved = LoadAppliedPlan();
                                    if (saved != null && saved.Pid == musePid)
                                    {
                                        saved.SpatialCaveAddress = scAddr;
                                        saved.SpatialCaveLength = spBytes.Length;
                                        SaveAppliedPlan(saved);
                                    }
                                    writeOk = RunUnderSigStopBracket(musePid, () => WriteMem(fd, scAddr, spBytes));
                                }
                                if (writeOk)
                                {
                                    _cachedLiveSpatialAttachAddr = (scAddr + Trampoline.SPATIAL_ATTACH_REL) | 1u;
                                    _cachedLiveSpatialTapAddr = (scAddr + Trampoline.SPATIAL_TAP_REL) | 1u;
                                    Console.WriteLine($"[audio-bridge] staged CodeSpatialCave @ 0x{scAddr:x} ({spBytes.Length} B, attach=0x{_cachedLiveSpatialAttachAddr:x}, tap=0x{_cachedLiveSpatialTapAddr:x})");
                                }
                            }
                            else
                            {
                                Console.WriteLine($"[audio-bridge] spatial cave @ 0x{scAddr:x} unexpected bytes (fail-closed)");
                            }
                        }
                    }
                    else
                    {
                        Console.WriteLine($"[audio-bridge] spatial cave staging skipped (gstMap={gstMap != null}, hasCave={fwPlan.HasSpatialCave})");
                    }
                }

                bool effSpatialReady = spatialRingReady && _cachedLiveSpatialAttachAddr != 0u;
                return WriteHdrSeqlock(fd, musePid, museStart, mmfBase, hdrMuseAddr, syms, cfg, plan, mmpcmReady, swChCellAvailable: swChCellOk, deviceCaps: deviceCaps, fwPlan: fwPlan, swChRuntimeAddr: swChCellOk ? swChRuntimeAddr : (uint?)null, spatialRingReady: effSpatialReady, spatialAttachFnAddr: _cachedLiveSpatialAttachAddr, spatialTapFnAddr: _cachedLiveSpatialTapAddr);
            }
            finally
            {
                close(fd);
            }
        }
    }

    internal static bool TryReconstructPlanFromApplied(
        AppliedPlan? saved,
        int musePid,
        long museStart,
        uint mmfBase,
        uint hdrMuseAddr,
        out ResolvedFirmwarePlan plan)
    {
        plan = null!;
        if (saved == null || saved.Pid != musePid) return false;
        if (saved.StartTime > 0 && museStart > 0 && saved.StartTime != museStart) return false;
        if (saved.HdrAddress != hdrMuseAddr) return false;
        if (saved.HdrLength != Trampoline.HDR_LEN && saved.HdrLength != Trampoline.COMPACT_HDR_LEN) return false;
        if (saved.RegionAddress < mmfBase) return false;

        uint regionStart = unchecked((uint)(saved.RegionAddress - mmfBase));
        uint hdrOffset = unchecked((uint)(saved.HdrAddress - mmfBase));
        if (hdrOffset != regionStart + SemanticPatcher.REL_HDR) return false;

        int createTableOff = saved.HdrLength == Trampoline.COMPACT_HDR_LEN
            ? Trampoline.COMPACT_HDR_CREATE_TABLE_OFF
            : Trampoline.HDR_CREATE_TABLE_OFF;
        int defaultProbeRel = (int)SemanticPatcher.REL_HDR + saved.HdrLength + 268 + Trampoline.AttachProbe.Length;
        int probeRel = saved.ProbeOffsetInRegion > 0 ? saved.ProbeOffsetInRegion : defaultProbeRel;
        int defaultRegionLen = probeRel + Trampoline.CodeProbe.Length;
        int regionLen = saved.RegionLength > 0 ? saved.RegionLength : defaultRegionLen;
        if (probeRel != defaultProbeRel || regionLen != defaultRegionLen) return false;

        plan = new ResolvedFirmwarePlan
        {
            Ok = false,
            FirmwareId = saved.FirmwareId,
            DiscoveryMode = saved.DiscoveryMode,
            RegionStart = regionStart,
            HdrOffset = hdrOffset,
            HdrLength = saved.HdrLength,
            HdrCreateTableOff = createTableOff,
            ProbeOffset = regionStart + (uint)probeRel,
            RegionLength = regionLen,
            SwChannelsVaddr = saved.SwChAddress >= mmfBase ? unchecked((uint)(saved.SwChAddress - mmfBase)) : 0u
        };
        return true;
    }

    public static PatchRestoreResult RestoreToStock(int musePid)
    {
        lock (PatchLock)
        {
            return RestoreToStockUnlocked(musePid);
        }
    }

    private static PatchRestoreResult RestoreToStockUnlocked(int musePid)
    {
        ClearLivePatchCacheLocked();
        if (musePid <= 1)
        {
            ClearAppliedPlan();
            return new PatchRestoreResult(true, 0, 0, 0, "muse-server-not-running");
        }

        long museStartTime = ReadProcessStartTime(musePid);
        var savedPlan = LoadAppliedPlan();
        var savedEntries = savedPlan?.Entries;
        bool savedPlanValid = savedPlan != null &&
            savedPlan.Pid == musePid &&
            (savedPlan.StartTime <= 0 || museStartTime <= 0 || savedPlan.StartTime == museStartTime) &&
            savedEntries != null &&
            savedEntries.Count > 0;

        var allMaps = ElfInspector.ReadProcMaps(musePid);
        var mmfMap   = ToRxpMapping(allMaps.FirstOrDefault(m => m.IsExec && ElfInspector.MatchesLibPrefix(m.Path, "libmmfplayer.so")));
        var ffMap    = ToRxpMapping(allMaps.FirstOrDefault(m => m.IsExec && ElfInspector.MatchesLibPrefix(m.Path, "libgstffmpeg.so")));
        var mmpcmMap = ToRxpMapping(allMaps.FirstOrDefault(m => m.IsExec && ElfInspector.MatchesLibPrefix(m.Path, "libgstmmpcmsink.so")));
        var gstMap   = ToRxpMapping(allMaps.FirstOrDefault(m => m.IsExec && ElfInspector.MatchesLibPrefix(m.Path, "libgstreamer-1.0.so")));

        // Build restore target list: prefer applied-plan.json (never needs re-scanning patched binaries); fall back to on-disk SemanticPatcher discovery.
        List<(string Label, uint Addr, byte[] Original)> restoreEntries;
        uint regionAddr = 0u;
        int regionLen = Trampoline.REGION_LEN;
        int probeOff = (int)SemanticPatcher.REL_PROBE_CODE;
        uint hdrAddr = 0u;
        uint swChAddr = 0u;
        byte[]? swChOrig = null;
        uint mmpcmCaveAddr = 0u;
        int mmpcmCaveLen = Trampoline.MmpcmCave.Length;
        uint spatialCaveAddr = 0u;
        int spatialCaveLen = Trampoline.SPATIAL_CAVE_LEN;
        string? mmfDiskPath = mmfMap?.Path;
        uint regionDiskOff = 0u;
        bool hasRegionDiskOff = false;

        if (savedPlanValid && savedPlan != null && savedEntries != null && savedPlan.RegionAddress != 0)
        {
            restoreEntries = new List<(string, uint, byte[])>(savedEntries.Count);
            foreach (var e in savedEntries)
            {
                byte[] orig = Compat.FromHexString(e.OriginalHex);
                if (orig.Length > 0 && e.Address != 0)
                    restoreEntries.Add((e.Label, (uint)e.Address, orig));
            }
            bool savedCompact = savedPlan.HdrLength > 0 && savedPlan.HdrLength < Trampoline.HDR_LEN;
            int defaultProbeOff = savedCompact
                ? ((int)SemanticPatcher.REL_HDR + savedPlan.HdrLength + 268 + Trampoline.AttachProbe.Length)
                : (int)SemanticPatcher.REL_PROBE_CODE;
            int defaultRegionLen = savedCompact
                ? (defaultProbeOff + Trampoline.CodeProbe.Length)
                : Trampoline.REGION_LEN;
            regionAddr = (uint)savedPlan.RegionAddress;
            regionLen = savedPlan.RegionLength > 0 ? savedPlan.RegionLength : defaultRegionLen;
            probeOff = savedPlan.ProbeOffsetInRegion > 0 ? savedPlan.ProbeOffsetInRegion : defaultProbeOff;
            hdrAddr = savedPlan.HdrAddress != 0 ? (uint)savedPlan.HdrAddress : (regionAddr + SemanticPatcher.REL_HDR);
            swChAddr = (uint)savedPlan.SwChAddress;
            if (!string.IsNullOrEmpty(savedPlan.SwChOriginalHex))
                swChOrig = Compat.FromHexString(savedPlan.SwChOriginalHex);
            mmpcmCaveAddr = (uint)savedPlan.MmpcmCaveAddress;
            mmpcmCaveLen = savedPlan.MmpcmCaveLength > 0 ? savedPlan.MmpcmCaveLength : Trampoline.MmpcmCave.Length;
            spatialCaveAddr = (uint)savedPlan.SpatialCaveAddress;
            spatialCaveLen = savedPlan.SpatialCaveLength > 0 ? savedPlan.SpatialCaveLength : Trampoline.SPATIAL_CAVE_LEN;
        }
        else
        {
            if (mmfMap == null || ffMap == null)
                return new PatchRestoreResult(false, musePid, 0, 0, "muse-maps-missing");

            var fwPlan = DiscoverFirmwareForProcess(musePid, allMaps);
            if (!fwPlan.Ok)
                return new PatchRestoreResult(false, musePid, 0, 0, fwPlan.Error);

            restoreEntries = new List<(string, uint, byte[])>();
            foreach (var p in fwPlan.AllPatches)
            {
                if (p.TargetLib == Trampoline.LIB_MMPCM && mmpcmMap == null) continue;
                string prefix = p.TargetLib == Trampoline.LIB_FF ? "libgstffmpeg.so"
                              : (p.TargetLib == Trampoline.LIB_MMPCM ? "libgstmmpcmsink.so" : "libmmfplayer.so");
                var segs = p.TargetLib == Trampoline.LIB_FF ? fwPlan.FfSegments
                         : (p.TargetLib == Trampoline.LIB_MMPCM ? fwPlan.MmpcmSegments : fwPlan.MmfSegments);
                if (SemanticPatcher.TryMapFileOffsetToRuntimeAddr(allMaps, prefix, segs, p.FileOffset, out uint addr, (uint)p.Expected.Length))
                    restoreEntries.Add((p.Label, addr, p.Expected));
            }
            if (!SemanticPatcher.TryMapFileOffsetToRuntimeAddr(allMaps, "libmmfplayer.so", fwPlan.MmfSegments, fwPlan.RegionStart, out regionAddr, (uint)fwPlan.RegionLength))
                return new PatchRestoreResult(false, musePid, 0, 0, "map-region-failed");
            regionLen = fwPlan.RegionLength;
            probeOff = fwPlan.ProbeOffsetInRegion;
            hdrAddr = regionAddr + SemanticPatcher.REL_HDR;
            regionDiskOff = fwPlan.RegionStart;
            hasRegionDiskOff = true;
            if (SemanticPatcher.TryMapRwVAddrToRuntimeAddr(allMaps, "libmmfplayer.so", fwPlan.MmfSegments, fwPlan.SwChannelsVaddr, 4u, out uint scAddr))
            {
                swChAddr = scAddr;
                swChOrig = fwPlan.SwChannelsStockBytes;
            }
            if (mmpcmMap != null && SemanticPatcher.TryMapFileOffsetToRuntimeAddr(allMaps, "libgstmmpcmsink.so", fwPlan.MmpcmSegments, fwPlan.MmpcmCaveOffset, out uint mcAddr, (uint)fwPlan.MmpcmCaveBytes.Length))
            {
                mmpcmCaveAddr = mcAddr;
                mmpcmCaveLen = fwPlan.MmpcmCaveBytes.Length;
            }
            if (gstMap != null)
            {
                if (!fwPlan.HasSpatialCave) SemanticPatcher.DiscoverSpatialCaveInLibGst(fwPlan, gstMap.Path);
                if (fwPlan.HasSpatialCave && SemanticPatcher.TryMapFileOffsetToRuntimeAddr(allMaps, "libgstreamer-1.0.so", fwPlan.GstSegments, fwPlan.SpatialCaveOffset, out uint spcAddr, (uint)fwPlan.SpatialCaveLength))
                {
                    spatialCaveAddr = spcAddr;
                    spatialCaveLen = fwPlan.SpatialCaveLength;
                }
            }
        }

        int total = restoreEntries.Count + (regionAddr != 0 ? 1 : 0) + (mmpcmMap != null && mmpcmCaveAddr != 0 ? 1 : 0) + (gstMap != null && spatialCaveAddr != 0 ? 1 : 0);
        int fd = open($"/proc/{musePid}/mem", O_RDWR | O_CLOEXEC);
        if (fd < 0)
            return new PatchRestoreResult(false, musePid, 0, total, $"open-mem-failed:errno={Marshal.GetLastWin32Error()}");

        try
        {
            int ok = 0;
            if (hdrAddr != 0)
            {
                byte[] seqBuf = new byte[4];
                if (ReadMem(fd, hdrAddr + 0x8cu, seqBuf))
                {
                    uint curSeq = BitConverter.ToUInt32(seqBuf, 0);
                    if (curSeq > 0) RecordHdrSeq(musePid, museStartTime, curSeq);
                }
            }

            bool preserveRetiredProbe = false;
            bool preserveRetiredSpatialTap = false;
            uint probeAddr = regionAddr + (uint)probeOff;
            uint spatialTapAddr = spatialCaveAddr + Trampoline.SPATIAL_TAP_REL;

            // Step 1: Restore call-sites in REVERSE order under multi-thread SIGSTOP/SIGCONT bracket.
            // If libgstmmpcmsink.so is mapped, atomically retire active CodeProbe (+12: 01D10120 -> 00BF0220 = nop; movs r0, #2 = GST_PAD_PROBE_REMOVE)
            // so any in-flight or future buffer on active/paused audioconvert:sink pads self-removes cleanly instead of faulting into zeroed code.
            RunUnderSigStopBracket(musePid, () =>
            {
                for (int i = restoreEntries.Count - 1; i >= 0; i--)
                {
                    var (_, addr, stock) = restoreEntries[i];
                    byte[] cur = new byte[stock.Length];
                    if (ReadMem(fd, addr, cur) && cur.SequenceEqual(stock))
                    {
                        ok++;
                        continue;
                    }
                    if (WriteMem(fd, addr, stock))
                    {
                        byte[] rb = new byte[stock.Length];
                        if (ReadMem(fd, addr, rb) && rb.SequenceEqual(stock))
                            ok++;
                    }
                }

                if (mmpcmMap != null && regionAddr != 0)
                {
                    byte[] probeHead = new byte[Trampoline.CodeProbeRetiredStub.Length];
                    if (ReadMem(fd, probeAddr, probeHead))
                    {
                        bool isActiveProbe = probeHead.AsSpan(0, 12).SequenceEqual(Trampoline.CodeProbe.AsSpan(0, 12)) &&
                            probeHead.AsSpan(12, 4).SequenceEqual(Trampoline.CodeProbe.AsSpan(12, 4));
                        bool isAlreadyRetired = probeHead.SequenceEqual(Trampoline.CodeProbeRetiredStub);
                        if (isActiveProbe)
                        {
                            if (WriteMem(fd, probeAddr + 12u, Trampoline.CodeProbeRetirePatch))
                                preserveRetiredProbe = true;
                        }
                        else if (isAlreadyRetired)
                        {
                            preserveRetiredProbe = true;
                        }
                    }
                }

                // Live-teardown safety (SKILL.md Section 5): if CodeSpatialTap is staged in libgstreamer-1.0.so,
                // retire its 4-byte entry (+SPATIAL_TAP_REL) to CodeSpatialTapRetiredStub (02207047 = movs r0, #2; bx lr)
                // so any paused/active fakesink pad probe self-removes with ZERO memory dereferences!
                // (NEVER reuse CodeProbeRetiredStub here: CodeSpatialTap user_data+4 is codecId 1..3, not HDR*!)
                if (gstMap != null && spatialCaveAddr != 0 && spatialCaveLen >= (int)Trampoline.SPATIAL_TAP_REL + Trampoline.CodeSpatialTapRetiredStub.Length)
                {
                    int stubLen = Trampoline.CodeSpatialTapRetiredStub.Length;
                    byte[] tapHead = new byte[stubLen];
                    if (ReadMem(fd, spatialTapAddr, tapHead))
                    {
                        bool isActiveTap = tapHead.SequenceEqual(Trampoline.CodeSpatialCave.AsSpan((int)Trampoline.SPATIAL_TAP_REL, stubLen).ToArray());
                        bool isAlreadyRetiredTap = tapHead.SequenceEqual(Trampoline.CodeSpatialTapRetiredStub);
                        if (isActiveTap)
                        {
                            if (WriteMem(fd, spatialTapAddr, Trampoline.CodeSpatialTapRetiredStub))
                                preserveRetiredSpatialTap = true;
                        }
                        else if (isAlreadyRetiredTap)
                        {
                            preserveRetiredSpatialTap = true;
                        }
                    }
                }
                return true;
            });

            // Step 2: Drain > CodeWaitMmpcm (150 ms g_usleep) & any in-flight CodeProbe slow-path before zeroing cave regions.
            Thread.Sleep(BreakthroughB.TEARDOWN_DRAIN_MS);

            // Step 3: Restore trampoline & mmpcm cave regions under multi-thread SIGSTOP/SIGCONT.
            RunUnderSigStopBracket(musePid, () =>
            {
                if (regionAddr != 0)
                {
                    byte[] stockRegion = (hasRegionDiskOff && !string.IsNullOrEmpty(mmfDiskPath) ? ReadDiskBytes(mmfDiskPath, regionDiskOff, regionLen) : null)
                        ?? new byte[regionLen];
                    byte[] expectedRegion = (byte[])stockRegion.Clone();
                    if (preserveRetiredProbe)
                    {
                        Buffer.BlockCopy(Trampoline.CodeProbeRetiredStub, 0, expectedRegion, probeOff, Trampoline.CodeProbeRetiredStub.Length);
                    }

                    byte[] curReg = new byte[expectedRegion.Length];
                    if (ReadMem(fd, regionAddr, curReg) && curReg.SequenceEqual(expectedRegion))
                    {
                        ok++;
                    }
                    else if (preserveRetiredProbe)
                    {
                        int tailOff = probeOff + Trampoline.CodeProbeRetiredStub.Length;
                        bool preOk = WriteMem(fd, regionAddr, expectedRegion.AsSpan(0, probeOff).ToArray());
                        bool postOk = WriteMem(fd, regionAddr + (uint)tailOff, expectedRegion.AsSpan(tailOff).ToArray());
                        if (preOk && postOk)
                        {
                            byte[] rb = new byte[expectedRegion.Length];
                            if (ReadMem(fd, regionAddr, rb) && rb.SequenceEqual(expectedRegion))
                                ok++;
                        }
                    }
                    else if (WriteMem(fd, regionAddr, expectedRegion))
                    {
                        byte[] rb = new byte[expectedRegion.Length];
                        if (ReadMem(fd, regionAddr, rb) && rb.SequenceEqual(expectedRegion))
                            ok++;
                    }
                }

                // Restore 4-byte swCh scratch cell back to exact stock bytes
                if (swChAddr != 0 && swChOrig != null && swChOrig.Length == 4)
                {
                    byte[] curSwCh = new byte[4];
                    if (ReadMem(fd, swChAddr, curSwCh) && !curSwCh.SequenceEqual(swChOrig))
                    {
                        WriteMem(fd, swChAddr, swChOrig);
                    }
                }

                if (mmpcmMap != null && mmpcmCaveAddr != 0)
                {
                    byte[] stockCave = new byte[mmpcmCaveLen];
                    byte[] curCave = new byte[mmpcmCaveLen];
                    if (ReadMem(fd, mmpcmCaveAddr, curCave) && curCave.SequenceEqual(stockCave))
                    {
                        ok++;
                    }
                    else if (WriteMem(fd, mmpcmCaveAddr, stockCave))
                    {
                        byte[] rb = new byte[mmpcmCaveLen];
                        if (ReadMem(fd, mmpcmCaveAddr, rb) && rb.SequenceEqual(stockCave))
                            ok++;
                    }
                }

                if (gstMap != null && spatialCaveAddr != 0)
                {
                    byte[] expectedSpatial = new byte[spatialCaveLen];
                    int tapOff = (int)Trampoline.SPATIAL_TAP_REL;
                    int stubLen = Trampoline.CodeSpatialTapRetiredStub.Length;
                    if (preserveRetiredSpatialTap && tapOff + stubLen <= spatialCaveLen)
                        Buffer.BlockCopy(Trampoline.CodeSpatialTapRetiredStub, 0, expectedSpatial, tapOff, stubLen);

                    byte[] curSpatial = new byte[spatialCaveLen];
                    if (ReadMem(fd, spatialCaveAddr, curSpatial) && curSpatial.SequenceEqual(expectedSpatial))
                    {
                        ok++;
                    }
                    else if (preserveRetiredSpatialTap && tapOff + stubLen <= spatialCaveLen)
                    {
                        int tailOff = tapOff + stubLen;
                        bool preOk = WriteMem(fd, spatialCaveAddr, expectedSpatial.AsSpan(0, tapOff).ToArray());
                        bool postOk = WriteMem(fd, spatialCaveAddr + (uint)tailOff, expectedSpatial.AsSpan(tailOff).ToArray());
                        if (preOk && postOk)
                        {
                            byte[] rb = new byte[spatialCaveLen];
                            if (ReadMem(fd, spatialCaveAddr, rb) && rb.SequenceEqual(expectedSpatial))
                                ok++;
                        }
                    }
                    else if (WriteMem(fd, spatialCaveAddr, expectedSpatial))
                    {
                        byte[] rb = new byte[spatialCaveLen];
                        if (ReadMem(fd, spatialCaveAddr, rb) && rb.SequenceEqual(expectedSpatial))
                            ok++;
                    }
                }
                return true;
            });

            if (ok == total)
                ClearAppliedPlan();

            return new PatchRestoreResult(ok == total, musePid, ok, total,
                ok == total
                    ? (preserveRetiredProbe ? "restored-100%-verified (retired-probe-18B)" : "restored-100%-verified")
                    : $"partial-restore:{ok}/{total}");
        }
        finally
        {
            close(fd);
        }
    }

    internal static bool IsRetiredSpatialCave(byte[] cur)
    {
        int tapOff = (int)Trampoline.SPATIAL_TAP_REL;
        int stubLen = Trampoline.CodeSpatialTapRetiredStub.Length;
        if (cur == null || cur.Length < tapOff + stubLen) return false;
        if (!IsZeroSlice(cur, 0, tapOff)) return false;
        if (!cur.AsSpan(tapOff, stubLen).SequenceEqual(Trampoline.CodeSpatialTapRetiredStub)) return false;
        return IsZeroSlice(cur, tapOff + stubLen, cur.Length - (tapOff + stubLen));
    }

    private static bool IsRelroWritableVma(ProcVma map, IReadOnlyList<ElfSegmentInfo>? segs)
    {
        if (map.IsExec || segs == null || segs.Count == 0) return false;
        ulong vmaOff = map.FileOffset;
        ulong vmaEnd = vmaOff + (map.End > map.Start ? (map.End - map.Start) : 0UL);
        foreach (var seg in segs)
        {
            if (!seg.IsWrite) continue;
            ulong segPageStart = seg.Offset & ~0xFFFUL;
            ulong segPageEnd = (seg.Offset + seg.FileSz + 0xFFFUL) & ~0xFFFUL;
            if (vmaOff < segPageEnd && vmaEnd > segPageStart)
                return true;
        }
        return false;
    }

    private static int ReadExactStream(Stream s, byte[] buf, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = s.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    // [D2]: Exact byte-level verification of a streamed chunk against on-disk bytes, allowing ONLY the 18-byte CodeProbeRetiredStub
    // window [probeRel .. probeRel + retiredStub.Length), including when that window straddles a chunk boundary.
    internal static bool ChunkMatchesWithOptionalRetiredStub(
        ReadOnlySpan<byte> mem,
        ReadOnlySpan<byte> disk,
        int chunkOffset,
        long probeRel,
        ReadOnlySpan<byte> retiredStub)
    {
        if (mem.Length != disk.Length) return false;
        long chunkStart = chunkOffset;
        long chunkEnd = chunkStart + mem.Length;
        long stubStart = probeRel;
        long stubEnd = probeRel + retiredStub.Length;

        if (chunkEnd <= stubStart || chunkStart >= stubEnd)
            return mem.SequenceEqual(disk);

        int preLen = (int)Math.Max(0L, stubStart - chunkStart);
        if (preLen > 0 && !mem.Slice(0, preLen).SequenceEqual(disk.Slice(0, preLen)))
            return false;

        long ovStart = Math.Max(chunkStart, stubStart);
        long ovEnd = Math.Min(chunkEnd, stubEnd);
        int memOff = (int)(ovStart - chunkStart);
        int stubOff = (int)(ovStart - stubStart);
        int ovLen = (int)(ovEnd - ovStart);
        if (ovLen > 0 && !mem.Slice(memOff, ovLen).SequenceEqual(retiredStub.Slice(stubOff, ovLen)))
            return false;

        int postStart = (int)(ovEnd - chunkStart);
        int postLen = mem.Length - postStart;
        if (postLen > 0 && !mem.Slice(postStart, postLen).SequenceEqual(disk.Slice(postStart, postLen)))
            return false;

        return true;
    }

    internal static bool VerifySegmentStreams(
        Stream diskStream,
        Func<int, byte[], int, bool> readMemChunk,
        int len,
        bool allowRetiredStub,
        long probeRel,
        ReadOnlySpan<byte> retiredStub,
        out string diskSha256,
        out string memSha256,
        out bool exactMatch,
        out bool retiredStubMatch,
        int chunkSize = 65536)
    {
        diskSha256 = "";
        memSha256 = "";
        exactMatch = false;
        retiredStubMatch = false;
        if (len <= 0) return false;

        int bufSize = Math.Min(Math.Max(64, chunkSize), 65536);
        byte[] memChunk = ArrayPool<byte>.Shared.Rent(bufSize);
        byte[] diskChunk = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            using var diskHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var memHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            bool canMatchStub = allowRetiredStub &&
                retiredStub.Length > 0 &&
                probeRel >= 0 &&
                probeRel + retiredStub.Length <= len;
            bool allMatchWithStub = canMatchStub;

            int pos = 0;
            while (pos < len)
            {
                int toRead = Math.Min(bufSize, len - pos);
                if (!readMemChunk(pos, memChunk, toRead)) return false;
                if (ReadExactStream(diskStream, diskChunk, toRead) != toRead) return false;

                diskHash.AppendData(diskChunk, 0, toRead);
                memHash.AppendData(memChunk, 0, toRead);

                if (allMatchWithStub &&
                    !ChunkMatchesWithOptionalRetiredStub(
                        memChunk.AsSpan(0, toRead),
                        diskChunk.AsSpan(0, toRead),
                        pos,
                        probeRel,
                        retiredStub))
                {
                    allMatchWithStub = false;
                }
                pos += toRead;
            }

            diskSha256 = Compat.ToHexStringLower(diskHash.GetHashAndReset());
            memSha256 = Compat.ToHexStringLower(memHash.GetHashAndReset());
            exactMatch = diskSha256 == memSha256;
            retiredStubMatch = !exactMatch && allMatchWithStub;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(memChunk);
            ArrayPool<byte>.Shared.Return(diskChunk);
        }
    }

    public static List<RxpVerifyEntry> VerifyStockRxp(int musePid) => VerifyStockRxp(musePid, null);

    internal static List<RxpVerifyEntry> VerifyStockRxp(int musePid, IReadOnlyList<ProcVma>? preParsedMaps)
    {
        var results = new List<RxpVerifyEntry>();
        // #56, #62, #66, #83: Drop libgstomx.so, match libmmfplayer.so by prefix, use map.Path, clamp to fileLen - FileOffset
        // [D2]: Stream 64 KiB chunks via ArrayPool<byte> + IncrementalHash (0 LOH!) while preserving exact retired-probe-18B checks
        var prefixes = new[] { "libmmfplayer.so", "libgstffmpeg.so", "libgstmmpcmsink.so", "libgstreamer-1.0.so" };
        var maps = preParsedMaps ?? ElfInspector.ReadProcMaps(musePid);
        bool hasMmpcmMapped = maps.Any(m => ElfInspector.MatchesLibPrefix(m.Path, "libgstmmpcmsink.so") && m.IsExec);
        uint probeFileOffset = Trampoline.OFF_PROBE_CODE;
        var discovered = DiscoverFirmwareForProcess(musePid, maps);
        if (discovered.Ok)
        {
            probeFileOffset = discovered.ProbeOffset;
            var gstMapV = maps.FirstOrDefault(m => ElfInspector.MatchesLibPrefix(m.Path, "libgstreamer-1.0.so") && m.IsExec);
            if (gstMapV != null && discovered.GstSegments.Count == 0)
                SemanticPatcher.DiscoverSpatialCaveInLibGst(discovered, gstMapV.Path);
        }

        int fd = open($"/proc/{musePid}/mem", O_RDONLY | 0x80000);
        if (fd < 0) return results;
        try
        {
            foreach (var prefix in prefixes)
            {
                IReadOnlyList<ElfSegmentInfo>? segs = discovered.Ok
                    ? (prefix == "libmmfplayer.so" ? discovered.MmfSegments
                        : (prefix == "libgstffmpeg.so" ? discovered.FfSegments
                            : (prefix == "libgstreamer-1.0.so" ? discovered.GstSegments : discovered.MmpcmSegments)))
                    : null;
                foreach (var map in maps)
                {
                    if (!ElfInspector.MatchesLibPrefix(map.Path, prefix)) continue;
                    if (!map.IsRead || map.IsWrite) continue; // Verify r-xp and immutable r--p (.rodata)
                    // Skip Full-RELRO r--p VMAs (.data.rel.ro / .got inside PT_LOAD[PF_R|PF_W]), which ld.so relocates at load time!
                    if (IsRelroWritableVma(map, segs)) continue;
                    if (!File.Exists(map.Path)) continue;
                    long fileLen = new FileInfo(map.Path).Length;
                    if ((long)map.FileOffset >= fileLen) continue;
                    long avail = Math.Min((long)(map.End - map.Start), fileLen - (long)map.FileOffset);
                    if (avail <= 0 || avail > 64L * 1024 * 1024) continue;
                    int len = (int)avail;

                    bool isGstSpatial = prefix == "libgstreamer-1.0.so" && discovered.Ok && discovered.HasSpatialCave;
                    bool allowRetiredStub = (hasMmpcmMapped && prefix == "libmmfplayer.so" && map.IsExec) ||
                        (isGstSpatial && map.IsExec);
                    long probeRel = isGstSpatial
                        ? ((long)(discovered.SpatialCaveOffset + Trampoline.SPATIAL_TAP_REL) - (long)map.FileOffset)
                        : ((long)probeFileOffset - (long)map.FileOffset);
                    ReadOnlySpan<byte> expectedRetiredStub = isGstSpatial
                        ? Trampoline.CodeSpatialTapRetiredStub
                        : Trampoline.CodeProbeRetiredStub;
                    ulong mapStart = map.Start;

                    try
                    {
                        using var diskFs = new FileStream(map.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096);
                        diskFs.Seek((long)map.FileOffset, SeekOrigin.Begin);
                        if (!VerifySegmentStreams(
                            diskFs,
                            (pos, buf, count) => ReadMemSlice(fd, unchecked((uint)(mapStart + (ulong)pos)), buf, count),
                            len,
                            allowRetiredStub,
                            probeRel,
                            expectedRetiredStub,
                            out string diskH,
                            out string memH,
                            out bool exactMatch,
                            out bool retiredStubMatch))
                        {
                            continue;
                        }

                        bool isMatch = exactMatch || retiredStubMatch;
                        string label = $"{map.Path}[{map.Perms}@0x{map.FileOffset:x}]";
                        if (retiredStubMatch)
                            label += isGstSpatial ? " (retired-spatial-tap-4B)" : " (retired-probe-18B)";
                        results.Add(new RxpVerifyEntry(label, len, diskH, memH, isMatch));
                    }
                    catch { }
                }
            }
        }
        finally
        {
            close(fd);
        }
        return results;
    }

    // #85: SMP-safe SIGSTOP/SIGCONT bracket (< 3 ms) for multi-instruction live /proc/<pid>/mem writes
    private const int SIGSTOP = 19;
    private const int SIGCONT = 18;

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int KillNative(int pid, int sig);

    public static bool RunUnderSigStopBracket(int pid, Func<bool> action)
    {
        if (!Compat.IsLinux() || pid <= 1) return action();
        bool alreadyStopped = AreAllThreadsStopped(pid);
        bool sentStop = false;
        try
        {
            if (!alreadyStopped)
            {
                if (KillNative(pid, SIGSTOP) == 0)
                {
                    sentStop = true;
                    long deadline = Compat.MonotonicMs() + 50;
                    while (Compat.MonotonicMs() < deadline)
                    {
                        if (AreAllThreadsStopped(pid)) break;
                        Thread.Sleep(1);
                    }
                }
            }
            return action();
        }
        finally
        {
            if (sentStop)
            {
                try { KillNative(pid, SIGCONT); } catch { }
            }
        }
    }

    public static bool AreAllThreadsStopped(int pid)
    {
        if (Compat.IsLinux() && pid > 1)
        {
            // [D8]: Zero-alloc opendir/readdir64/openat/read on /proc/<pid>/task so SIGSTOP polling allocates 0 bytes!
            IntPtr dirp = NativeOpendir($"/proc/{pid}/task");
            if (dirp != IntPtr.Zero)
            {
                try
                {
                    int dfd = NativeDirfd(dirp);
                    byte* rel = stackalloc byte[32];
                    bool sawAny = false;
                    while (true)
                    {
                        byte* ent = NativeReaddir64(dirp);
                        if (ent == null) break;
                        byte* dname = ent + DIRENT64_NAME_OFFSET;
                        if (!TryParsePositiveIntAscii(dname, out _, out int dlen)) continue;
                        for (int i = 0; i < dlen; i++) rel[i] = dname[i];
                        rel[dlen] = (byte)'/'; rel[dlen + 1] = (byte)'s'; rel[dlen + 2] = (byte)'t';
                        rel[dlen + 3] = (byte)'a'; rel[dlen + 4] = (byte)'t'; rel[dlen + 5] = 0;
                        char st = ReadProcStatStateNative(dfd, rel);
                        if (st == '\0' || st == 'Z' || st == 'X') continue;
                        sawAny = true;
                        if (st != 'T' && st != 't') return false;
                    }
                    return sawAny;
                }
                catch { }
                finally { NativeClosedir(dirp); }
            }
            char procSt = ReadProcessStateChar(pid);
            return procSt == 'T' || procSt == 't';
        }
        try
        {
            string taskDir = $"/proc/{pid}/task";
            if (!Directory.Exists(taskDir))
                return IsProcessState(pid, 'T') || IsProcessState(pid, 't');
            bool sawAny = false;
            foreach (var dir in Directory.EnumerateDirectories(taskDir))
            {
                string statPath = Path.Combine(dir, "stat");
                try
                {
                    string stat = File.ReadAllText(statPath);
                    int rp = stat.LastIndexOf(')');
                    if (rp < 0 || rp + 2 >= stat.Length) continue;
                    char st = stat[rp + 2];
                    if (st == 'Z' || st == 'X') continue;
                    sawAny = true;
                    if (st != 'T' && st != 't') return false;
                }
                catch { }
            }
            return sawAny;
        }
        catch { return IsProcessState(pid, 'T') || IsProcessState(pid, 't'); }
    }

    public static bool AreCoreMuseMapsReady(int musePid)
    {
        if (!Compat.IsLinux() || musePid <= 1) return false;
        bool hasMmf = false, hasFf = false;
        try
        {
            foreach (var line in File.ReadLines($"/proc/{musePid}/maps"))
            {
                if (!line.Contains("r-xp", StringComparison.Ordinal)) continue;
                if (!hasMmf && line.Contains("libmmfplayer.so", StringComparison.Ordinal)) hasMmf = true;
                else if (!hasFf && line.Contains("libgstffmpeg.so", StringComparison.Ordinal)) hasFf = true;
                if (hasMmf && hasFf) return true;
            }
        }
        catch { }
        return false;
    }

    public const string LAST_HDR_SEQ_PATH = "/tmp/vetro-audio-bridge/last-hdr-seq";
    private static int _lastHdrSeqPid = 0;
    private static long _lastHdrSeqStart = -1;
    private static uint _lastHdrSeqVal = 0;

    public static void RecordHdrSeq(int pid, long startTime, uint seq)
    {
        if (pid <= 1 || seq == 0) return;
        if ((seq & 1u) != 0) seq++;
        if (pid == _lastHdrSeqPid && startTime == _lastHdrSeqStart && seq <= _lastHdrSeqVal)
            return;
        _lastHdrSeqPid = pid;
        _lastHdrSeqStart = startTime;
        _lastHdrSeqVal = seq;
        try
        {
            var dir = Path.GetDirectoryName(LAST_HDR_SEQ_PATH);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(LAST_HDR_SEQ_PATH, $"{pid} {startTime} {seq}\n");
        }
        catch { }
    }

    public static uint NextMonotonicHdrSeq(int pid, long startTime)
    {
        uint best = 0;
        if (pid == _lastHdrSeqPid && (startTime <= 0 || _lastHdrSeqStart <= 0 || startTime == _lastHdrSeqStart))
            best = _lastHdrSeqVal;
        try
        {
            if (File.Exists(LAST_HDR_SEQ_PATH))
            {
                var parts = File.ReadAllText(LAST_HDR_SEQ_PATH).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 &&
                    int.TryParse(parts[0], out int fPid) && fPid == pid &&
                    long.TryParse(parts[1], out long fStart) && (startTime <= 0 || fStart <= 0 || fStart == startTime) &&
                    uint.TryParse(parts[2], out uint fSeq) && fSeq > best)
                {
                    best = fSeq;
                }
            }
        }
        catch { }
        if ((best & 1u) != 0) best++;
        return best >= 2u ? best + 2u : 2u;
    }

    private static char ReadProcessStateChar(int pid)
    {
        if (pid <= 1) return '\0';
        if (Compat.IsLinux())
        {
            int fd = open($"/proc/{pid}/stat", O_RDONLY | O_CLOEXEC);
            if (fd < 0) return '\0';
            try
            {
                byte* buf = stackalloc byte[256];
                int n = (int)read(fd, buf, (IntPtr)256).ToInt64();
                return n > 0 ? ParseProcStatState(new ReadOnlySpan<byte>(buf, n)) : '\0';
            }
            catch { return '\0'; }
            finally { close(fd); }
        }
        try
        {
            string stat = File.ReadAllText($"/proc/{pid}/stat");
            int rp = stat.LastIndexOf(')');
            return (rp >= 0 && rp + 2 < stat.Length) ? stat[rp + 2] : '\0';
        }
        catch { return '\0'; }
    }

    public static bool IsProcessState(int pid, char stateChar)
        => ReadProcessStateChar(pid) == stateChar;

    // #4 Atomic Rollback: applied-plan.json (mutable DTO for System.Text.Json 3.1)
    public sealed class AppliedPatchEntry
    {
        public string Label { get; set; } = "";
        public ulong Address { get; set; }
        public string OriginalHex { get; set; } = "";
    }

    public sealed class AppliedPlan
    {
        public int Pid { get; set; }
        public long StartTime { get; set; }
        public string PatchMode { get; set; } = "";
        public string FirmwareId { get; set; } = "";
        public string DiscoveryMode { get; set; } = "";
        public ulong RegionAddress { get; set; }
        public int RegionLength { get; set; }
        public int ProbeOffsetInRegion { get; set; }
        public ulong HdrAddress { get; set; }
        public int HdrLength { get; set; }
        public ulong SwChAddress { get; set; }
        public string SwChOriginalHex { get; set; } = "";
        public ulong MmpcmCaveAddress { get; set; }
        public int MmpcmCaveLength { get; set; }
        public ulong SpatialCaveAddress { get; set; }
        public int SpatialCaveLength { get; set; }
        public List<AppliedPatchEntry> Entries { get; set; } = new();
    }

    public const string APPLIED_PLAN_PATH = "/tmp/vetro-audio-bridge/applied-plan.json";

    public static bool HasAppliedPlanForPid(int pid)
    {
        var plan = LoadAppliedPlan();
        return plan != null && plan.Pid == pid;
    }

    public static AppliedPlan? LoadAppliedPlan(string? path = null)
    {
        string p = path ?? APPLIED_PLAN_PATH;
        try
        {
            if (!File.Exists(p)) return null;
            return System.Text.Json.JsonSerializer.Deserialize<AppliedPlan>(File.ReadAllText(p));
        }
        catch { return null; }
    }

    public static void SaveAppliedPlan(AppliedPlan plan, string? path = null)
    {
        string p = path ?? APPLIED_PLAN_PATH;
        try
        {
            var dir = Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmp = p + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(plan));
            File.Move(tmp, p, true);
        }
        catch { }
    }

    public static void ClearAppliedPlan(string? path = null)
    {
        string p = path ?? APPLIED_PLAN_PATH;
        try { if (File.Exists(p)) File.Delete(p); } catch { }
    }

    // Dynamic Thumb-2 B.W / BL re-encoder (±16 MiB range)
    public static byte[] EncodeThumb2Branch(ulong pcAddr, ulong targetAddr, bool isLink)
    {
        long delta = (long)(targetAddr & ~1UL) - (long)((pcAddr & ~1UL) + 4);
        if (delta < -16777216 || delta > 16777214 || (delta & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(targetAddr), $"Thumb-2 branch out of ±16 MiB range: delta={delta}");
        uint imm = (uint)(delta >> 1);
        uint s = (imm >> 23) & 1;
        uint i1 = (imm >> 22) & 1;
        uint i2 = (imm >> 21) & 1;
        uint j1 = (~(i1 ^ s)) & 1;
        uint j2 = (~(i2 ^ s)) & 1;
        uint imm10 = (imm >> 11) & 0x3ff;
        uint imm11 = imm & 0x7ff;

        ushort hw1 = (ushort)(0xF000 | (s << 10) | imm10);
        ushort hw2 = (ushort)((isLink ? 0xD000u : 0x9000u) | (j1 << 13) | (j2 << 11) | imm11);
        return new byte[] { (byte)(hw1 & 0xff), (byte)(hw1 >> 8), (byte)(hw2 & 0xff), (byte)(hw2 >> 8) };
    }

    // Check muse-server architecture & capabilities (fail-closed to tv-dsp-only on aarch64 or missing mmpcmsink)
    public static DeviceCapabilities ProbeDeviceCapabilities(int musePid) => ProbeDeviceCapabilities(musePid, out _);

    internal static DeviceCapabilities ProbeDeviceCapabilities(int musePid, out List<ProcVma>? parsedMaps)
    {
        parsedMaps = null;
        var caps = DeviceCapabilities.CreateDefault();
        caps.CgroupMemoryLimitBytes = DeviceCapabilities.ReadCgroupMemoryLimitBytes();
        caps.MemTotalBytes = DeviceCapabilities.ReadMemTotalBytes();
        if (!Compat.IsLinux() || musePid <= 1) return caps;

        var exeMach = ElfInspector.ReadExeMachine(musePid);
        caps.MuseArch = exeMach switch
        {
            ElfMachine.Arm => "armv7l",
            ElfMachine.AArch64 => "aarch64",
            ElfMachine.X86_64 => "x86_64",
            ElfMachine.X86 => "x86",
            _ => caps.Arch
        };

        var maps = ElfInspector.ReadProcMaps(musePid);
        parsedMaps = maps;
        var avc = ElfInspector.ProbeLibAvCodec(maps);
        caps.Codecs = new CodecCapabilities
        {
            Probed = avc.Probed,
            LibAvCodecPath = avc.LibAvCodecPath,
            TrueHd = avc.HasTrueHd,
            Dca = avc.HasDca,
            DcaXll = avc.HasDcaXll,
            Ac3 = avc.HasAc3,
            Eac3 = avc.HasEac3
        };

        if (exeMach == ElfMachine.AArch64)
        {
            caps.PatchMode = "tv-dsp-only";
            caps.FailClosedReason = "aarch64-fail-closed";
            caps.PopulateHalCapabilities();
            return caps;
        }

        // #68: Pre-scan libgstmmpcmsink.so on disk before patching
        bool hasMmpcm = File.Exists("/usr/lib/gstreamer-1.0/libgstmmpcmsink.so")
            || File.Exists("/usr/lib64/gstreamer-1.0/libgstmmpcmsink.so");
        if (!hasMmpcm)
        {
            caps.PatchMode = "tv-dsp-only";
            caps.FailClosedReason = "mmpcmsink-absent";
            caps.PopulateHalCapabilities();
            return caps;
        }

        var mmfMap = maps.FirstOrDefault(m => ElfInspector.MatchesLibPrefix(m.Path, "libmmfplayer.so") && m.IsExec);
        if (mmfMap == null)
        {
            bool mmfOnDisk = File.Exists("/usr/lib/libmmfplayer.so.0.0.0")
                || File.Exists("/usr/lib/libmmfplayer.so.0")
                || File.Exists("/usr/lib64/libmmfplayer.so.0.0.0")
                || File.Exists("/usr/lib64/libmmfplayer.so.0");
            caps.PatchMode = "tv-dsp-only";
            caps.FailClosedReason = mmfOnDisk ? "libmmfplayer-not-mapped" : "libmmfplayer-absent";
            caps.PopulateHalCapabilities();
            return caps;
        }

        caps.PatchMode = "breakthrough-b";
        caps.CoreUnlock = true;
        caps.LiveDspTier1 = true;
        caps.MmpcmS24Align = true;
        caps.TrackCap32 = true;
        caps.PopulateHalCapabilities();
        return caps;
    }

    private static bool IsZeroSlice(byte[] buf, int offset, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (buf[offset + i] != 0) return false;
        }
        return true;
    }

    private static byte[]? ReadDiskBytes(string path, uint offset, int len)
    {
        try
        {
            using var fs = File.OpenRead(path);
            fs.Seek(offset, SeekOrigin.Begin);
            byte[] buf = new byte[len];
            int total = 0;
            while (total < len)
            {
                int n = fs.Read(buf, total, len - total);
                if (n <= 0) return null;
                total += n;
            }
            return buf;
        }
        catch { return null; }
    }
}
