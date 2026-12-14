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
    string Message);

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

    public static int FindMuseServerPid()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                string name = Path.GetFileName(dir);
                if (!int.TryParse(name, out int pid) || pid <= 1) continue;
                try
                {
                    string comm = File.ReadAllText(Path.Combine(dir, "comm")).Trim();
                    if (comm == "muse-server") return pid;
                }
                catch { }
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

    public static int? ReadSwChannels(int musePid, uint mmfBase)
    {
        if (!Compat.IsLinux() || musePid <= 1 || mmfBase == 0) return null;
        int fd = open($"/proc/{musePid}/mem", O_RDONLY);
        if (fd < 0) return null;
        try
        {
            byte[] buf = new byte[4];
            if (!ReadMem(fd, mmfBase + Trampoline.OFF_SW_CHANNELS_RW, buf)) return null;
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

    public static (bool Ok, string Detail) VerifyFirmwareDiskBaselines()
    {
        var checks = new (string Path, string Expected)[]
        {
            (Trampoline.LIB_MMF,   Trampoline.EXPECTED_MMF_FILE_SHA256),
            (Trampoline.LIB_FF,    Trampoline.EXPECTED_FF_FILE_SHA256),
            (Trampoline.LIB_MMPCM, Trampoline.EXPECTED_MMPCM_FILE_SHA256),
        };
        foreach (var (path, expected) in checks)
        {
            if (!File.Exists(path))
                return (false, $"missing:{path}");
            string actual = Sha256File(path);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                return (false, $"ota-mismatch:{Path.GetFileName(path)} got={actual.Substring(0, 12)} exp={expected.Substring(0, 12)}");
        }
        return (true, "verified");
    }

    public static (bool Ok, string Detail) VerifyMmpcmDiskBaseline()
    {
        if (!File.Exists(Trampoline.LIB_MMPCM))
            return (false, $"missing:{Trampoline.LIB_MMPCM}");
        string actual = Sha256File(Trampoline.LIB_MMPCM);
        if (!string.Equals(actual, Trampoline.EXPECTED_MMPCM_FILE_SHA256, StringComparison.OrdinalIgnoreCase))
            return (false, $"ota-mismatch:libgstmmpcmsink.so got={actual.Substring(0, 12)} exp={Trampoline.EXPECTED_MMPCM_FILE_SHA256.Substring(0, 12)}");
        return (true, "verified");
    }

    private static bool ReadMem(int fd, uint addr, byte[] buf)
    {
        int total = 0;
        fixed (byte* p = buf)
        {
            while (total < buf.Length)
            {
                long n = pread64(fd, p + total, (IntPtr)(buf.Length - total), (long)addr + total).ToInt64();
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

    public static PatchApplyResult ApplyAll(int musePid, DspConfig cfg, EffectiveDspPlan plan, out uint mmfBase, out uint hdrMuseAddr, out MuseSymbols? syms, DeviceCapabilities? deviceCaps = null)
    {
        lock (PatchLock)
        {
            return ApplyAllUnlocked(musePid, cfg, plan, out mmfBase, out hdrMuseAddr, out syms, deviceCaps);
        }
    }

    private static RxpMapping? ToRxpMapping(ProcVma? vma) =>
        vma == null ? null : new RxpMapping((uint)vma.Start, (uint)vma.End, (uint)vma.FileOffset, vma.Path);

    private static PatchApplyResult ApplyAllUnlocked(int musePid, DspConfig cfg, EffectiveDspPlan plan, out uint mmfBase, out uint hdrMuseAddr, out MuseSymbols? syms, DeviceCapabilities? deviceCaps = null)
    {
        mmfBase = hdrMuseAddr = 0;
        syms = null;

        // 1. Fail-closed OTA check before touching /proc/<pid>/mem
        var fw = VerifyFirmwareDiskBaselines();
        if (!fw.Ok)
            return new PatchApplyResult(false, true, musePid, 0, false, false, fw.Detail);

        // Single-pass /proc/<musePid>/maps parse shared by core mapping lookup + ELF symbol resolution
        var allMaps = ElfInspector.ReadProcMaps(musePid);
        var mmfMap   = ToRxpMapping(allMaps.FirstOrDefault(m => m.Perms == "r-xp" && m.Path.Contains("libmmfplayer.so.0.0.0", StringComparison.Ordinal)));
        var mmfRwMap = ToRxpMapping(allMaps.FirstOrDefault(m => m.Perms == "rw-p" && m.Path.Contains("libmmfplayer.so.0.0.0", StringComparison.Ordinal)));
        var ffMap    = ToRxpMapping(allMaps.FirstOrDefault(m => m.Perms == "r-xp" && m.Path.Contains("libgstffmpeg.so", StringComparison.Ordinal)));
        var mmpcmMap = ToRxpMapping(allMaps.FirstOrDefault(m => m.Perms == "r-xp" && m.Path.Contains("libgstmmpcmsink.so", StringComparison.Ordinal)));
        if (mmfMap == null || ffMap == null)
            return new PatchApplyResult(false, false, musePid, 0, false, false, "muse-maps-missing");

        if (!ResolveMuseSymbols(musePid, allMaps, out syms, out string symErr) || syms == null)
            return new PatchApplyResult(false, false, musePid, 0, false, false, symErr);

        mmfBase        = mmfMap.Start - mmfMap.FileOffset;
        uint ffBase    = ffMap.Start  - ffMap.FileOffset;
        uint mmpcmBase = mmpcmMap != null ? (mmpcmMap.Start - mmpcmMap.FileOffset) : 0u;
        hdrMuseAddr = mmfBase + Trampoline.OFF_HDR;

        // Verify libmmfplayer.so rw-p page covers our 4-byte swCh scratch cell @ 0x14c430 (immediately past .bss, before dl-minimal-malloc)
        bool swChCellOk = mmfRwMap != null &&
            mmfBase + Trampoline.OFF_SW_CHANNELS_RW >= mmfRwMap.Start &&
            mmfBase + Trampoline.OFF_SW_CHANNELS_RW + 4u <= mmfRwMap.End;

        var patches = Trampoline.BuildCodePatches();
        long museStartTime = ReadProcessStartTime(musePid);
        uint initHdrSeq = NextMonotonicHdrSeq(musePid, museStartTime);
        byte[] initHdr = Trampoline.BuildHdr(mmfBase, hdrMuseAddr, syms, cfg, plan, mmpcmMap != null, hdrSeq: initHdrSeq, swChCellAvailable: swChCellOk, audioBufferSplitAvailable: Trampoline.HasAudioBufferSplitPlugin(), deviceCaps: deviceCaps);
        byte[] initRegion = Trampoline.BuildInitRegion(initHdr);

        int fd = open($"/proc/{musePid}/mem", O_RDWR);
        if (fd < 0)
            return new PatchApplyResult(false, false, musePid, 0, false, false, $"open-mem-failed:errno={Marshal.GetLastWin32Error()}");

        try
        {
            // 2. Atomic pre-check of 0-xref region + mmpcm cave + ALL mapped code sites BEFORE writing a single byte
            byte[] curRegion = new byte[Trampoline.REGION_LEN];
            if (!ReadMem(fd, mmfBase + Trampoline.OFF_3B_CODE, curRegion))
                return new PatchApplyResult(false, false, musePid, 0, false, false, "read-0xref-failed");

            bool regionIsStock = curRegion.All(b => b == 0);
            int autoplugAc3Off  = (int)(Trampoline.OFF_AUTOPLUG_AC3_CODE - Trampoline.OFF_3B_CODE);
            int code3aOff       = (int)(Trampoline.OFF_3A_CODE - Trampoline.OFF_3B_CODE);
            int waitMmpcmOff    = (int)(Trampoline.OFF_WAIT_MMPCM_CODE - Trampoline.OFF_3B_CODE);
            int iniOff          = (int)(Trampoline.OFF_INI_CODE - Trampoline.OFF_3B_CODE);
            int trackCapOff     = (int)(Trampoline.OFF_TRACKCAP_CODE - Trampoline.OFF_3B_CODE);
            int trackInfoCapOff = (int)(Trampoline.OFF_TRACKINFOCAP_CODE - Trampoline.OFF_3B_CODE);
            int setArgDupOff    = (int)(Trampoline.OFF_SETARGDUP_CODE - Trampoline.OFF_3B_CODE);
            int helper3bOff     = (int)(Trampoline.OFF_3B_HELPER_CODE - Trampoline.OFF_3B_CODE);
            int attachProbeOff  = (int)(Trampoline.OFF_ATTACH_PROBE_CODE - Trampoline.OFF_3B_CODE);
            int probeOff        = (int)(Trampoline.OFF_PROBE_CODE - Trampoline.OFF_3B_CODE);

            bool regionIsOurs =
                curRegion.AsSpan(0, Trampoline.Code3B.Length).SequenceEqual(Trampoline.Code3B) &&
                curRegion.AsSpan(autoplugAc3Off, Trampoline.CodeAutoplugAc3.Length).SequenceEqual(Trampoline.CodeAutoplugAc3) &&
                curRegion.AsSpan(code3aOff, Trampoline.Code3A.Length).SequenceEqual(Trampoline.Code3A) &&
                curRegion.AsSpan(waitMmpcmOff, Trampoline.CodeWaitMmpcm.Length).SequenceEqual(Trampoline.CodeWaitMmpcm) &&
                curRegion.AsSpan(iniOff, Trampoline.CodeIni.Length).SequenceEqual(Trampoline.CodeIni) &&
                curRegion.AsSpan(trackCapOff, Trampoline.CodeTrackCap.Length).SequenceEqual(Trampoline.CodeTrackCap) &&
                curRegion.AsSpan(trackInfoCapOff, Trampoline.CodeTrackInfoCap.Length).SequenceEqual(Trampoline.CodeTrackInfoCap) &&
                curRegion.AsSpan(setArgDupOff, Trampoline.CodeSetArgDup.Length).SequenceEqual(Trampoline.CodeSetArgDup) &&
                curRegion.AsSpan(helper3bOff, Trampoline.Code3BHelper.Length).SequenceEqual(Trampoline.Code3BHelper) &&
                curRegion.AsSpan(attachProbeOff, Trampoline.AttachProbe.Length).SequenceEqual(Trampoline.AttachProbe) &&
                curRegion.AsSpan(probeOff, Trampoline.CodeProbe.Length).SequenceEqual(Trampoline.CodeProbe);

            bool regionIsRetiredProbe =
                IsZeroSlice(curRegion, 0, probeOff) &&
                curRegion.AsSpan(probeOff, Trampoline.CodeProbeRetiredStub.Length).SequenceEqual(Trampoline.CodeProbeRetiredStub) &&
                IsZeroSlice(curRegion, probeOff + Trampoline.CodeProbeRetiredStub.Length, curRegion.Length - (probeOff + Trampoline.CodeProbeRetiredStub.Length));

            if (!regionIsStock && !regionIsOurs && !regionIsRetiredProbe)
                return new PatchApplyResult(false, true, musePid, 0, false, false, "0xref-region-unexpected-bytes");

            if (swChCellOk)
            {
                byte[] curSwCh = new byte[4];
                if (!ReadMem(fd, mmfBase + Trampoline.OFF_SW_CHANNELS_RW, curSwCh))
                    return new PatchApplyResult(false, false, musePid, 0, false, false, "read-swch-cell-failed");
                byte[] stockSwCh = ReadDiskBytes(Trampoline.LIB_MMF, Trampoline.OFF_SW_CHANNELS_DISK, 4) ?? Trampoline.EXPECTED_SW_CHANNELS_STOCK;
                uint curSwChVal = BitConverter.ToUInt32(curSwCh, 0);
                bool swChIsStock = curSwCh.SequenceEqual(stockSwCh);
                bool swChIsValidLive = curSwChVal <= 16u;
                if (regionIsStock && !swChIsStock && !swChIsValidLive)
                    return new PatchApplyResult(false, true, musePid, 0, false, false, "swch-cell-unexpected-bytes");
            }

            bool mmpcmCaveIsStock = false;
            bool mmpcmCaveIsOurs = false;
            if (mmpcmMap != null)
            {
                byte[] curMmpcmCave = new byte[Trampoline.MmpcmCave.Length];
                if (!ReadMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, curMmpcmCave))
                    return new PatchApplyResult(false, false, musePid, 0, false, false, "read-mmpcm-cave-failed");
                mmpcmCaveIsStock = IsZeroSlice(curMmpcmCave, 0, curMmpcmCave.Length);
                mmpcmCaveIsOurs  = curMmpcmCave.SequenceEqual(Trampoline.MmpcmCave);
                if (!mmpcmCaveIsStock && !mmpcmCaveIsOurs)
                    return new PatchApplyResult(false, true, musePid, 0, false, false, "mmpcm-cave-unexpected-bytes");
            }

            int stockCount = 0, patchedCount = 0, activeCount = 0;
            bool[] needsWrite = new bool[patches.Count];
            bool[] skipPatch  = new bool[patches.Count];
            bool hasPatchedMmpcmCallSite = false;
            for (int i = 0; i < patches.Count; i++)
            {
                var p = patches[i];
                if (p.TargetLib == Trampoline.LIB_MMPCM && mmpcmMap == null)
                {
                    skipPatch[i] = true;
                    continue;
                }
                activeCount++;
                uint baseAddr = p.TargetLib == Trampoline.LIB_FF ? ffBase
                              : (p.TargetLib == Trampoline.LIB_MMPCM ? mmpcmBase : mmfBase);
                byte[] cur = new byte[p.Expected.Length];
                if (!ReadMem(fd, baseAddr + p.FileOffset, cur))
                    return new PatchApplyResult(false, false, musePid, 0, false, false, $"read-fail:{p.Label}");
                if (cur.SequenceEqual(p.Expected)) { stockCount++; needsWrite[i] = true; }
                else if (cur.SequenceEqual(p.Replacement))
                {
                    patchedCount++;
                    needsWrite[i] = false;
                    if (p.TargetLib == Trampoline.LIB_MMPCM && p.Label != "mmpcm_alloc_ringbuf" && !p.Label.StartsWith("mmpcm_no_maxlat_", StringComparison.Ordinal))
                        hasPatchedMmpcmCallSite = true;
                }
                else
                    return new PatchApplyResult(false, true, musePid, 0, false, false,
                        $"sig-mismatch:{p.Label}:got={Compat.ToHexString(cur.Take(8).ToArray())}");
            }

            if (mmpcmMap != null && mmpcmCaveIsStock && hasPatchedMmpcmCallSite)
                return new PatchApplyResult(false, true, musePid, 0, false, false, "mmpcm-hook-without-cave");

            bool alreadyAllPatched = regionIsOurs && patchedCount == activeCount && stockCount == 0;

            // #4 Atomic Rollback: persist applied-plan.json BEFORE writing any instruction patches
            bool hasInstructionWrites = false;
            for (int i = 0; i < patches.Count; i++)
            {
                if (!skipPatch[i] && needsWrite[i]) { hasInstructionWrites = true; break; }
            }
            if (hasInstructionWrites || !HasAppliedPlanForPid(musePid))
            {
                var appliedPlan = new AppliedPlan
                {
                    Pid = musePid,
                    StartTime = ReadProcessStartTime(musePid),
                    PatchMode = "breakthrough-b",
                    Entries = new List<AppliedPatchEntry>()
                };
                for (int i = 0; i < patches.Count; i++)
                {
                    if (skipPatch[i]) continue;
                    var p = patches[i];
                    uint baseAddr = p.TargetLib == Trampoline.LIB_FF ? ffBase
                                  : (p.TargetLib == Trampoline.LIB_MMPCM ? mmpcmBase : mmfBase);
                    appliedPlan.Entries.Add(new AppliedPatchEntry
                    {
                        Label = p.Label,
                        Address = (ulong)(baseAddr + p.FileOffset),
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
            uint localMmfBase = mmfBase;
            bool patchOk;
            if (regionIsOurs)
            {
                if (!WriteHdrSeqlock(fd, musePid, museStartTime, mmfBase, hdrMuseAddr, syms, cfg, plan, mmpcmMap != null, swChCellOk, deviceCaps))
                    return new PatchApplyResult(false, false, musePid, 0, false, false, "write-hdr-seqlock-failed");

                if (mmpcmMap != null && mmpcmCaveIsStock)
                {
                    bool caveOk = RunUnderSigStopBracket(musePid, () =>
                        WriteMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, Trampoline.MmpcmCave));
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
                            uint baseAddr = p.TargetLib == Trampoline.LIB_FF ? ffBase
                                          : (p.TargetLib == Trampoline.LIB_MMPCM ? mmpcmBase : localMmfBase);
                            if (!WriteMem(fd, baseAddr + p.FileOffset, p.Replacement))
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
                        WriteMem(fd, localMmfBase + Trampoline.OFF_SW_CHANNELS_RW, BitConverter.GetBytes(0u));
                    if (regionIsRetiredProbe)
                    {
                        // Write prefix (including HDR) and CodeProbe tail first, then flip +12..+15 back to active CodeProbe.
                        if (!WriteMem(fd, localMmfBase + Trampoline.OFF_3B_CODE, initRegion.AsSpan(0, probeOff).ToArray()))
                        {
                            stageErr = "write-0xref-failed";
                            return false;
                        }
                        int tailOff = probeOff + Trampoline.CodeProbeRetiredStub.Length;
                        if (!WriteMem(fd, localMmfBase + Trampoline.OFF_3B_CODE + (uint)tailOff, initRegion.AsSpan(tailOff).ToArray()))
                        {
                            stageErr = "write-0xref-failed";
                            return false;
                        }
                        if (!WriteMem(fd, localMmfBase + Trampoline.OFF_PROBE_CODE + 12u, Trampoline.CodeProbe.AsSpan(12, 4).ToArray()))
                        {
                            stageErr = "write-0xref-failed";
                            return false;
                        }
                    }
                    else
                    {
                        if (!WriteMem(fd, localMmfBase + Trampoline.OFF_3B_CODE, initRegion))
                        {
                            stageErr = "write-0xref-failed";
                            return false;
                        }
                    }
                    RecordHdrSeq(musePid, museStartTime, initHdrSeq);

                    if (mmpcmMap != null && mmpcmCaveIsStock)
                    {
                        if (!WriteMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, Trampoline.MmpcmCave))
                        {
                            stageErr = "write-mmpcm-cave-failed";
                            return false;
                        }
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
                        uint baseAddr = p.TargetLib == Trampoline.LIB_FF ? ffBase
                                      : (p.TargetLib == Trampoline.LIB_MMPCM ? mmpcmBase : localMmfBase);
                        if (!WriteMem(fd, baseAddr + p.FileOffset, p.Replacement))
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

            bool mmpcmPatched = mmpcmMap != null;
            string statusMsg = alreadyAllPatched
                ? (mmpcmPatched ? "reattached-and-refreshed" : "reattached-awaiting-mmpcm")
                : (mmpcmPatched ? "applied-all" : "applied-core-awaiting-mmpcm");
            return new PatchApplyResult(true, false, musePid, applied, alreadyAllPatched, mmpcmPatched, statusMsg);
        }
        finally
        {
            close(fd);
        }
    }

    private static bool WriteHdrSeqlock(int fd, int musePid, long museStartTime, uint mmfBase, uint hdrMuseAddr, MuseSymbols syms, DspConfig cfg, EffectiveDspPlan plan, bool mmpcmReady, bool swChCellAvailable = true, DeviceCapabilities? deviceCaps = null)
    {
        byte[] seqBytes = new byte[4];
        if (!ReadMem(fd, hdrMuseAddr + 0x8cu, seqBytes)) return false;
        uint curSeq = BitConverter.ToUInt32(seqBytes, 0);
        if ((curSeq & 1u) != 0) curSeq++;
        uint oddSeq = curSeq + 1u;
        uint evenSeq = curSeq + 2u;

        byte[] mmpcmBytes = new byte[4];
        bool curMmpcm = ReadMem(fd, hdrMuseAddr + 0x54u, mmpcmBytes) && BitConverter.ToUInt32(mmpcmBytes, 0) != 0;

        byte[] hdr = Trampoline.BuildHdr(mmfBase, hdrMuseAddr, syms, cfg, plan, mmpcmReady || curMmpcm, hdrSeq: oddSeq, swChCellAvailable: swChCellAvailable, audioBufferSplitAvailable: Trampoline.HasAudioBufferSplitPlugin(), deviceCaps: deviceCaps);

        // 3-step seqlock:
        //   1) odd seq+1 -> signals readers (CodeProbe / Code3B) that a write is in progress
        //   2) full HDR payload + StringPool while keeping hdrSeq == odd seq+1
        //   3) even seq+2 -> publishes consistent snapshot atomically
        if (!WriteMem(fd, hdrMuseAddr + 0x8cu, BitConverter.GetBytes(oddSeq))) return false;
        if (!WriteMem(fd, hdrMuseAddr, hdr)) return false;
        if (!WriteMem(fd, hdrMuseAddr + 0x8cu, BitConverter.GetBytes(evenSeq))) return false;
        RecordHdrSeq(musePid, museStartTime, evenSeq);
        return true;
    }

    public static PatchMmpcmResult ApplyMmpcmIfMapped(int musePid, uint hdrMuseAddr = 0)
    {
        lock (PatchLock)
        {
            if (musePid <= 1)
                return new PatchMmpcmResult(false, false, false, 0, "muse-server-not-running");

            var mmpcmMap = FindRxpMapping(musePid, "libgstmmpcmsink.so");
            if (mmpcmMap == null)
                return new PatchMmpcmResult(true, false, false, 0, "mmpcm-not-mapped");

            var fw = VerifyMmpcmDiskBaseline();
            if (!fw.Ok)
                return new PatchMmpcmResult(false, true, true, 0, fw.Detail);

            uint mmpcmBase = mmpcmMap.Start - mmpcmMap.FileOffset;
            var mmpcmPatches = Trampoline.BuildCodePatches().Where(p => p.TargetLib == Trampoline.LIB_MMPCM).ToList();

            int fd = open($"/proc/{musePid}/mem", O_RDWR);
            if (fd < 0)
                return new PatchMmpcmResult(false, false, true, 0, $"open-mem-failed:errno={Marshal.GetLastWin32Error()}");

            try
            {
                byte[] curCave = new byte[Trampoline.MmpcmCave.Length];
                if (!ReadMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, curCave))
                    return new PatchMmpcmResult(false, false, true, 0, "read-mmpcm-cave-failed");
                bool caveIsStock = IsZeroSlice(curCave, 0, curCave.Length);
                bool caveIsOurs  = curCave.SequenceEqual(Trampoline.MmpcmCave);
                if (!caveIsStock && !caveIsOurs)
                    return new PatchMmpcmResult(false, true, true, 0, "mmpcm-cave-unexpected-bytes");

                bool[] needsWrite = new bool[mmpcmPatches.Count];
                int patchedCount = 0;
                bool hasPatchedCallSite = false;
                for (int i = 0; i < mmpcmPatches.Count; i++)
                {
                    var p = mmpcmPatches[i];
                    byte[] cur = new byte[p.Expected.Length];
                    if (!ReadMem(fd, mmpcmBase + p.FileOffset, cur))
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

                int applied = 0;
                string? failedLabel = null;
                bool caveWriteFailed = false;
                bool mmpcmOk = RunUnderSigStopBracket(musePid, () =>
                {
                    if (caveIsStock && !WriteMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, Trampoline.MmpcmCave))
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
                        if (!WriteMem(fd, mmpcmBase + p.FileOffset, p.Replacement))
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
                    try { RestoreMmpcmOnly(musePid, fd, mmpcmBase, mmpcmPatches); } catch { }
                    return new PatchMmpcmResult(false, false, true, applied, $"write-fail:{failedLabel ?? "unknown"}");
                }

                if (hdrMuseAddr != 0)
                    WriteMem(fd, hdrMuseAddr + 0x54u, BitConverter.GetBytes(1u));

                return new PatchMmpcmResult(true, false, true, applied,
                    patchedCount == mmpcmPatches.Count ? "mmpcm-already-patched" : "mmpcm-applied");
            }
            finally
            {
                close(fd);
            }
        }
    }

    private static int RestoreMmpcmOnly(int musePid, int fd, uint mmpcmBase, List<PatchDef> mmpcmPatches)
    {
        int ok = 0;
        RunUnderSigStopBracket(musePid, () =>
        {
            for (int i = mmpcmPatches.Count - 1; i >= 0; i--)
            {
                var p = mmpcmPatches[i];
                byte[] stock = ReadDiskBytes(p.TargetLib, p.FileOffset, p.Expected.Length) ?? p.Expected;
                byte[] cur = new byte[stock.Length];
                if (ReadMem(fd, mmpcmBase + p.FileOffset, cur) && cur.SequenceEqual(stock))
                {
                    ok++;
                    continue;
                }
                if (WriteMem(fd, mmpcmBase + p.FileOffset, stock))
                {
                    byte[] rb = new byte[stock.Length];
                    if (ReadMem(fd, mmpcmBase + p.FileOffset, rb) && rb.SequenceEqual(stock))
                        ok++;
                }
            }
            return true;
        });
        Thread.Sleep(BreakthroughB.TEARDOWN_DRAIN_MS);
        RunUnderSigStopBracket(musePid, () =>
        {
            byte[] stockCave = ReadDiskBytes(Trampoline.LIB_MMPCM, Trampoline.OFF_MMPCM_CAVE, Trampoline.MmpcmCave.Length)
                ?? new byte[Trampoline.MmpcmCave.Length];
            byte[] curCave = new byte[stockCave.Length];
            if (ReadMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, curCave) && curCave.SequenceEqual(stockCave))
            {
                ok++;
            }
            else if (WriteMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, stockCave))
            {
                byte[] rb = new byte[stockCave.Length];
                if (ReadMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, rb) && rb.SequenceEqual(stockCave))
                    ok++;
            }
            return true;
        });
        return ok;
    }

    public static bool UpdateLiveHdr(int musePid, uint mmfBase, uint hdrMuseAddr, MuseSymbols? syms, DspConfig cfg, EffectiveDspPlan plan, bool mmpcmReady = true, DeviceCapabilities? deviceCaps = null)
    {
        if (musePid <= 1 || mmfBase == 0 || hdrMuseAddr == 0 || syms == null) return false;
        lock (PatchLock)
        {
            var mmfRwMap = FindRwMapping(musePid, "libmmfplayer.so.0.0.0");
            bool swChCellOk = mmfRwMap != null &&
                mmfBase + Trampoline.OFF_SW_CHANNELS_RW >= mmfRwMap.Start &&
                mmfBase + Trampoline.OFF_SW_CHANNELS_RW + 4u <= mmfRwMap.End;
            int fd = open($"/proc/{musePid}/mem", O_RDWR);
            if (fd < 0) return false;
            try
            {
                return WriteHdrSeqlock(fd, musePid, ReadProcessStartTime(musePid), mmfBase, hdrMuseAddr, syms, cfg, plan, mmpcmReady, swChCellAvailable: swChCellOk, deviceCaps: deviceCaps);
            }
            finally
            {
                close(fd);
            }
        }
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
        if (musePid <= 1)
        {
            ClearAppliedPlan();
            return new PatchRestoreResult(true, 0, 0, 0, "muse-server-not-running");
        }

        var savedPlan = LoadAppliedPlan();
        var savedEntries = savedPlan?.Entries;
        bool savedPlanValid = savedPlan != null &&
            savedPlan.Pid == musePid &&
            (savedPlan.StartTime <= 0 || savedPlan.StartTime == ReadProcessStartTime(musePid)) &&
            savedEntries != null &&
            savedEntries.Count > 0;

        var mmfMap   = FindRxpMapping(musePid, "libmmfplayer.so.0.0.0");
        var ffMap    = FindRxpMapping(musePid, "libgstffmpeg.so");
        var mmpcmMap = FindRxpMapping(musePid, "libgstmmpcmsink.so");
        if (mmfMap == null || ffMap == null)
        {
            if (savedPlanValid && savedEntries != null)
            {
                int fbFd = open($"/proc/{musePid}/mem", O_RDWR);
                if (fbFd >= 0)
                {
                    try
                    {
                        int fbOk = 0;
                        RunUnderSigStopBracket(musePid, () =>
                        {
                            for (int i = savedEntries.Count - 1; i >= 0; i--)
                            {
                                var e = savedEntries[i];
                                byte[] orig = Compat.FromHexString(e.OriginalHex);
                                if (orig.Length == 0) continue;
                                if (WriteMem(fbFd, (uint)e.Address, orig))
                                    fbOk++;
                            }
                            return true;
                        });
                        if (fbOk == savedEntries.Count)
                            ClearAppliedPlan();
                        return new PatchRestoreResult(fbOk == savedEntries.Count, musePid, fbOk, savedEntries.Count,
                            fbOk == savedEntries.Count ? "restored-from-applied-plan" : $"partial-applied-plan-restore:{fbOk}/{savedEntries.Count}");
                    }
                    finally { close(fbFd); }
                }
            }
            return new PatchRestoreResult(false, musePid, 0, 0, "muse-maps-missing");
        }

        uint mmfBase   = mmfMap.Start - mmfMap.FileOffset;
        uint ffBase    = ffMap.Start  - ffMap.FileOffset;
        uint mmpcmBase = mmpcmMap != null ? (mmpcmMap.Start - mmpcmMap.FileOffset) : 0u;

        var patches = Trampoline.BuildCodePatches();
        int activePatchCount = patches.Count(p => p.TargetLib != Trampoline.LIB_MMPCM || mmpcmMap != null);
        int total = activePatchCount + 1 + (mmpcmMap != null ? 1 : 0);

        int fd = open($"/proc/{musePid}/mem", O_RDWR);
        if (fd < 0)
            return new PatchRestoreResult(false, musePid, 0, total, $"open-mem-failed:errno={Marshal.GetLastWin32Error()}");

        try
        {
            int ok = 0;
            long museStartTime = ReadProcessStartTime(musePid);
            byte[] seqBuf = new byte[4];
            if (ReadMem(fd, mmfBase + Trampoline.OFF_HDR + 0x8cu, seqBuf))
            {
                uint curSeq = BitConverter.ToUInt32(seqBuf, 0);
                if (curSeq > 0) RecordHdrSeq(musePid, museStartTime, curSeq);
            }

            bool preserveRetiredProbe = false;
            int probeOff = (int)(Trampoline.OFF_PROBE_CODE - Trampoline.OFF_3B_CODE);
            // Step 1: Restore call-sites in REVERSE order under multi-thread SIGSTOP/SIGCONT bracket.
            // If libgstmmpcmsink.so is mapped, atomically retire active CodeProbe (+12: 01D10120 -> 00BF0220 = nop; movs r0, #2 = GST_PAD_PROBE_REMOVE)
            // so any in-flight or future buffer on active/paused audioconvert:sink pads self-removes cleanly instead of faulting into zeroed code.
            RunUnderSigStopBracket(musePid, () =>
            {
                for (int i = patches.Count - 1; i >= 0; i--)
                {
                    var p = patches[i];
                    if (p.TargetLib == Trampoline.LIB_MMPCM && mmpcmMap == null)
                        continue;
                    uint baseAddr = p.TargetLib == Trampoline.LIB_FF ? ffBase
                                  : (p.TargetLib == Trampoline.LIB_MMPCM ? mmpcmBase : mmfBase);
                    byte[] stock = ReadDiskBytes(p.TargetLib, p.FileOffset, p.Expected.Length) ?? p.Expected;
                    byte[] cur = new byte[stock.Length];
                    if (ReadMem(fd, baseAddr + p.FileOffset, cur) && cur.SequenceEqual(stock))
                    {
                        ok++;
                        continue;
                    }
                    if (WriteMem(fd, baseAddr + p.FileOffset, stock))
                    {
                        byte[] rb = new byte[stock.Length];
                        if (ReadMem(fd, baseAddr + p.FileOffset, rb) && rb.SequenceEqual(stock))
                            ok++;
                    }
                }

                if (mmpcmMap != null)
                {
                    byte[] probeHead = new byte[Trampoline.CodeProbeRetiredStub.Length];
                    if (ReadMem(fd, mmfBase + Trampoline.OFF_PROBE_CODE, probeHead))
                    {
                        bool isActiveProbe = probeHead.AsSpan(0, 12).SequenceEqual(Trampoline.CodeProbe.AsSpan(0, 12)) &&
                            probeHead.AsSpan(12, 4).SequenceEqual(Trampoline.CodeProbe.AsSpan(12, 4));
                        bool isAlreadyRetired = probeHead.SequenceEqual(Trampoline.CodeProbeRetiredStub);
                        if (isActiveProbe)
                        {
                            if (WriteMem(fd, mmfBase + Trampoline.OFF_PROBE_CODE + 12u, Trampoline.CodeProbeRetirePatch))
                                preserveRetiredProbe = true;
                        }
                        else if (isAlreadyRetired)
                        {
                            preserveRetiredProbe = true;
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
                byte[] stockRegion = ReadDiskBytes(Trampoline.LIB_MMF, Trampoline.OFF_3B_CODE, Trampoline.REGION_LEN)
                    ?? new byte[Trampoline.REGION_LEN];
                byte[] expectedRegion = (byte[])stockRegion.Clone();
                if (preserveRetiredProbe)
                {
                    Buffer.BlockCopy(Trampoline.CodeProbeRetiredStub, 0, expectedRegion, probeOff, Trampoline.CodeProbeRetiredStub.Length);
                }

                byte[] curReg = new byte[expectedRegion.Length];
                if (ReadMem(fd, mmfBase + Trampoline.OFF_3B_CODE, curReg) && curReg.SequenceEqual(expectedRegion))
                {
                    ok++;
                }
                else if (preserveRetiredProbe)
                {
                    int tailOff = probeOff + Trampoline.CodeProbeRetiredStub.Length;
                    bool preOk = WriteMem(fd, mmfBase + Trampoline.OFF_3B_CODE, expectedRegion.AsSpan(0, probeOff).ToArray());
                    bool postOk = WriteMem(fd, mmfBase + Trampoline.OFF_3B_CODE + (uint)tailOff, expectedRegion.AsSpan(tailOff).ToArray());
                    if (preOk && postOk)
                    {
                        byte[] rb = new byte[expectedRegion.Length];
                        if (ReadMem(fd, mmfBase + Trampoline.OFF_3B_CODE, rb) && rb.SequenceEqual(expectedRegion))
                            ok++;
                    }
                }
                else if (WriteMem(fd, mmfBase + Trampoline.OFF_3B_CODE, expectedRegion))
                {
                    byte[] rb = new byte[expectedRegion.Length];
                    if (ReadMem(fd, mmfBase + Trampoline.OFF_3B_CODE, rb) && rb.SequenceEqual(expectedRegion))
                        ok++;
                }

                // Restore 4-byte swCh scratch cell @ 0x14c430 back to exact stock ELF shdr disk bytes
                var mmfRwMap = FindRwMapping(musePid, "libmmfplayer.so.0.0.0");
                if (mmfRwMap != null &&
                    mmfBase + Trampoline.OFF_SW_CHANNELS_RW >= mmfRwMap.Start &&
                    mmfBase + Trampoline.OFF_SW_CHANNELS_RW + 4u <= mmfRwMap.End)
                {
                    byte[] stockSwCh = ReadDiskBytes(Trampoline.LIB_MMF, Trampoline.OFF_SW_CHANNELS_DISK, 4) ?? Trampoline.EXPECTED_SW_CHANNELS_STOCK;
                    byte[] curSwCh = new byte[4];
                    if (ReadMem(fd, mmfBase + Trampoline.OFF_SW_CHANNELS_RW, curSwCh) && !curSwCh.SequenceEqual(stockSwCh))
                    {
                        WriteMem(fd, mmfBase + Trampoline.OFF_SW_CHANNELS_RW, stockSwCh);
                    }
                }

                if (mmpcmMap != null)
                {
                    byte[] stockCave = ReadDiskBytes(Trampoline.LIB_MMPCM, Trampoline.OFF_MMPCM_CAVE, Trampoline.MmpcmCave.Length)
                        ?? new byte[Trampoline.MmpcmCave.Length];
                    byte[] curCave = new byte[stockCave.Length];
                    if (ReadMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, curCave) && curCave.SequenceEqual(stockCave))
                    {
                        ok++;
                    }
                    else if (WriteMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, stockCave))
                    {
                        byte[] rb = new byte[stockCave.Length];
                        if (ReadMem(fd, mmpcmBase + Trampoline.OFF_MMPCM_CAVE, rb) && rb.SequenceEqual(stockCave))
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

    public static List<RxpVerifyEntry> VerifyStockRxp(int musePid)
    {
        var results = new List<RxpVerifyEntry>();
        // #56, #62, #66, #83: Drop libgstomx.so, match libmmfplayer.so by prefix, use map.Path, clamp to fileLen - FileOffset
        var prefixes = new[] { "libmmfplayer.so", "libgstffmpeg.so", "libgstmmpcmsink.so" };
        var maps = ElfInspector.ReadProcMaps(musePid);
        bool hasMmpcmMapped = maps.Any(m => ElfInspector.MatchesLibPrefix(m.Path, "libgstmmpcmsink.so") && m.IsExec);
        int fd = open($"/proc/{musePid}/mem", O_RDONLY | 0x80000);
        if (fd < 0) return results;
        try
        {
            foreach (var prefix in prefixes)
            {
                foreach (var map in maps)
                {
                    if (!ElfInspector.MatchesLibPrefix(map.Path, prefix)) continue;
                    if (!map.IsRead || map.IsWrite) continue; // Verify both r-xp and r--p (.rodata)
                    if (!File.Exists(map.Path)) continue;
                    long fileLen = new FileInfo(map.Path).Length;
                    if ((long)map.FileOffset >= fileLen) continue;
                    long avail = Math.Min((long)(map.End - map.Start), fileLen - (long)map.FileOffset);
                    if (avail <= 0 || avail > 64L * 1024 * 1024) continue;
                    int len = (int)avail;
                    byte[] memBuf = new byte[len];
                    byte[] diskBuf = ReadDiskBytes(map.Path, (uint)map.FileOffset, len) ?? Array.Empty<byte>();
                    if (!ReadMem(fd, (uint)map.Start, memBuf) || diskBuf.Length != len) continue;
                    string diskH = Compat.Sha256HexLower(diskBuf);
                    string memH = Compat.Sha256HexLower(memBuf);
                    bool isMatch = diskH == memH;
                    string label = $"{map.Path}[{map.Perms}@0x{map.FileOffset:x}]";
                    if (!isMatch && hasMmpcmMapped && prefix == "libmmfplayer.so" && map.IsExec)
                    {
                        long probeRel = (long)Trampoline.OFF_PROBE_CODE - (long)map.FileOffset;
                        if (probeRel >= 0 && probeRel + Trampoline.CodeProbeRetiredStub.Length <= len &&
                            memBuf.AsSpan((int)probeRel, Trampoline.CodeProbeRetiredStub.Length).SequenceEqual(Trampoline.CodeProbeRetiredStub))
                        {
                            byte[] expectedWithStub = (byte[])diskBuf.Clone();
                            Buffer.BlockCopy(Trampoline.CodeProbeRetiredStub, 0, expectedWithStub, (int)probeRel, Trampoline.CodeProbeRetiredStub.Length);
                            if (memBuf.SequenceEqual(expectedWithStub))
                            {
                                isMatch = true;
                                label += " (retired-probe-18B)";
                            }
                        }
                    }
                    results.Add(new RxpVerifyEntry(label, len, diskH, memH, isMatch));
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
                catch
                {
                    // Vanished TID during enumeration is safe to skip
                }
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
                if (!hasMmf && line.Contains("libmmfplayer.so.0.0.0", StringComparison.Ordinal)) hasMmf = true;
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

    public static bool IsProcessState(int pid, char stateChar)
    {
        try
        {
            string stat = File.ReadAllText($"/proc/{pid}/stat");
            int rp = stat.LastIndexOf(')');
            if (rp < 0 || rp + 2 >= stat.Length) return false;
            return stat[rp + 2] == stateChar;
        }
        catch { return false; }
    }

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
    public static DeviceCapabilities ProbeDeviceCapabilities(int musePid)
    {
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
