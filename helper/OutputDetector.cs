using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace AudioBridge;

public readonly record struct MuseSinkSnapshot(bool MmpcmOpen, bool HwComprOpen);

public sealed record ShellResult(
    bool Ok,
    int ExitCode,
    bool TimedOut,
    string Stdout,
    string Stderr,
    string? Error = null);

public sealed record AudioOutputState(
    bool Ok,
    int? SpeakerSelection,
    bool EarcOn,
    bool ArcOn,
    bool SymphonyOn,
    bool WifiConnected,
    bool BtKernelOut,
    bool ExternalSpeaker,
    string SpdifFormat = "unknown",
    string PassThrough = "unknown",
    int? MainOutSource = null,
    bool Dec0Locked = false,
    string Dec0Codec = "unknown",
    bool AtmosPresent = false,
    int? Dec0Channels = null,
    bool MainOutMuted = false,
    int? DnseScene = null,
    bool? Dnse3dOn = null,
    DateTime ProbedAtUtc = default,
    string? DnseAiSound = null,
    int? AlsaAutoVol = null,
    int? AlsaSoundMode = null,
    string MchPcmOutCh = "n/a")
{
    public static bool IsSymphonySelection(int? sel) =>
        sel is 8 or 12 or 17;

    public static bool IsWifiSymphonySelection(int? sel) =>
        sel is 10 or 16;

    public static bool IsBluetoothSelection(int? sel) =>
        sel is 5 or 6;

    public bool IsPassThroughActive =>
        string.Equals(PassThrough, "on", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(PassThrough, "1", StringComparison.Ordinal);

    public bool IsDigitalPassThroughOutput =>
        Summary() is "earc" or "arc" or "hdmi" or "optical" or "symphony";

    public bool IsEffectivePassThrough =>
        IsPassThroughActive && IsDigitalPassThroughOutput;

    public string Summary()
    {
        if (!Ok) return "unknown";
        // #77: Explicit SpeakerSelection == 0 is authoritative tv-speakers (never let lingering symphonyOn/earcOn/arcOn/bt/wifi lock out TV Parity Gain or TvDspGuard)
        if (SpeakerSelection == 0) return ExternalSpeaker ? "external(spk=0)" : "tv-speakers";
        // #77, #81: Optical combos (1=optical, 9=TV+optical, 11=optical centre, 18=TV+optical) are S/PDIF 2.0 PCM max
        if (SpeakerSelection is 1 or 9 or 11 or 18) return "optical";
        if (IsWifiSymphonySelection(SpeakerSelection)) return "wifi-symphony";
        if (IsSymphonySelection(SpeakerSelection) || SymphonyOn) return "symphony";
        if (IsBluetoothSelection(SpeakerSelection)) return "bluetooth";
        if (SpeakerSelection.HasValue && SpeakerSelection.Value != 2)
        {
            return SpeakerSelection.Value switch
            {
                3 => "sound-share",
                4 => "wifi-speaker",
                13 => "headphones",
                14 => "line-out",
                15 => "usb-headset",
                19 => "auracast",
                _ => $"external(spk={SpeakerSelection.Value})"
            };
        }
        if (EarcOn) return "earc";
        if (ArcOn) return "arc";
        if (BtKernelOut) return "bluetooth";
        if (WifiConnected) return "wifi-speaker";
        if (SpeakerSelection == 2) return "hdmi";
        if (ExternalSpeaker) return "external";
        return "tv-speakers";
    }

    public bool IsStandaloneTvSpeakers => Ok && SpeakerSelection == 0 && !ExternalSpeaker;

    // Only output-routing changes that affect ComputeEffectiveDsp() should trigger UpdateLiveHdr()
    public string Fingerprint() =>
        $"{Ok}|{SpeakerSelection}|{EarcOn}|{ArcOn}|{SymphonyOn}|{WifiConnected}|{BtKernelOut}|{ExternalSpeaker}|{IsEffectivePassThrough}";

    public string TelemetryFingerprint() =>
        $"{Fingerprint()}|{SpdifFormat}|{PassThrough}|{MainOutSource}|{Dec0Locked}|{Dec0Codec}|{AtmosPresent}|{Dec0Channels}|{MainOutMuted}|{DnseScene}|{Dnse3dOn}|{DnseAiSound}|{AlsaAutoVol}|{AlsaSoundMode}|{MchPcmOutCh}";
}

public static unsafe class OutputDetector
{
    public static string ClassifyActivePath(AudioOutputState output, MuseSinkSnapshot sinks)
    {
        if (sinks.MmpcmOpen) return "sw-mmpcmsink";
        if (sinks.HwComprOpen) return "hw-mmaudiosink";
        if (output.MainOutSource == 10 && (output.Dec0Locked || !output.MainOutMuted)) return "plusplayer";
        if (output.MainOutSource == 11) return "dec1";
        return "idle";
    }
    private const string SpeakerSelectionVconfKey = "file/private/sound/feature/SpeakerSelection";

    [DllImport("libvconf.so.0", EntryPoint = "vconf_get_int", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeVconfGetInt([MarshalAs(UnmanagedType.LPUTF8Str)] string key, out int intval);

    [DllImport("libcapi-media-sound-manager-tv.so.0", EntryPoint = "sound_manager_get_speaker_selection", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeGetSpeakerSelection(out int speakerSelection);

    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static extern nint NativeReadlink([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buf, nuint bufsiz);

    [DllImport("libc", EntryPoint = "readlinkat", SetLastError = true)]
    private static extern nint NativeReadlinkAt(int dirfd, byte* pathname, byte[] buf, nuint bufsiz);

    [DllImport("libc", EntryPoint = "opendir", SetLastError = true)]
    private static extern IntPtr NativeOpendir([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libc", EntryPoint = "readdir64", SetLastError = true)]
    private static extern byte* NativeReaddir64(IntPtr dirp);

    [DllImport("libc", EntryPoint = "closedir", SetLastError = true)]
    private static extern int NativeClosedir(IntPtr dirp);

    [DllImport("libc", EntryPoint = "dirfd", SetLastError = true)]
    private static extern int NativeDirfd(IntPtr dirp);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int NativeOpenAt(int dirfd, byte* pathname, int flags);

    [DllImport("libc", EntryPoint = "faccessat", SetLastError = true)]
    private static extern int NativeFAccessAt(int dirfd, byte* pathname, int mode, int flags);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint NativeRead(int fd, byte* buf, nuint count);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int NativeClose(int fd);

    [DllImport("libc", EntryPoint = "setpriority", SetLastError = true)]
    private static extern int NativeSetPriority(int which, uint who, int prio);

    [StructLayout(LayoutKind.Sequential)]
    private struct SchedParam
    {
        public int sched_priority;
    }

    [DllImport("libc", EntryPoint = "sched_setscheduler", SetLastError = true)]
    private static extern int NativeSchedSetScheduler(int pid, int policy, ref SchedParam param);

    private const int O_RDONLY = 0;
    private const int O_DIRECTORY = 0x10000;
    private const int O_CLOEXEC = 0x80000;
    private const int F_OK = 0;
    private const int DIRENT64_NAME_OFFSET = 19;
    private const int PRIO_PROCESS = 0;
    private const int SCHED_RR = 2;
    public const int FastSpeakerSelectionCacheMs = 2000;
    public const int FastHdmiVconfCacheMs = 1000;
    public const int HttpThreadNice = -10;
    public const int HttpThreadRtPrio = 36;

    private static readonly object _fastSpkLock = new();
    private static int? _cachedFastSpk;
    private static DateTime _cachedFastSpkUtc = DateTime.MinValue;
    private static int? _cachedPmState;
    private static DateTime _cachedPmStateUtc = DateTime.MinValue;
    private static int? _cachedSourceType;
    private static DateTime _cachedSourceTypeUtc = DateTime.MinValue;
    private static bool _vconfUnavailable;
    private static bool _capiUnavailable;
    internal static Func<bool, int?>? FastSpeakerSelectionOverride;
    internal static Func<bool, int?>? PmStateOverride;
    internal static Func<bool, int?>? SourceTypeOverride;

    private const string PmStateVconfKey = "memory/pm/state";
    private const string SourceTypeVconfKey = "memory/system/source_type";

    private static int? TryGetCachedVconfInt(string key, ref int? cacheVal, ref DateTime cacheUtc, bool forceRefresh)
    {
        if (!Compat.IsLinux()) return null;
        DateTime now = DateTime.UtcNow;
        if (!forceRefresh)
        {
            lock (_fastSpkLock)
            {
                if (cacheUtc != DateTime.MinValue &&
                    (now - cacheUtc).TotalMilliseconds < FastHdmiVconfCacheMs)
                {
                    return cacheVal;
                }
            }
        }
        int? fresh = null;
        if (!Volatile.Read(ref _vconfUnavailable))
        {
            try
            {
                if (NativeVconfGetInt(key, out int v) == 0)
                    fresh = v;
            }
            catch (DllNotFoundException)
            {
                Volatile.Write(ref _vconfUnavailable, true);
            }
            catch (EntryPointNotFoundException)
            {
                Volatile.Write(ref _vconfUnavailable, true);
            }
            catch
            {
                fresh = null;
            }
        }
        if (!fresh.HasValue && Volatile.Read(ref _vconfUnavailable))
        {
            var sh = RunShellResult($"vconftool get {key} 2>/dev/null", 1000);
            if (sh.Ok) fresh = ParseVconfInt(sh.Stdout);
        }
        lock (_fastSpkLock)
        {
            cacheVal = fresh;
            cacheUtc = DateTime.UtcNow;
        }
        return fresh;
    }

    public static int? TryGetPmState(bool forceRefresh = false)
    {
        if (PmStateOverride != null) return PmStateOverride(forceRefresh);
        return TryGetCachedVconfInt(PmStateVconfKey, ref _cachedPmState, ref _cachedPmStateUtc, forceRefresh);
    }

    public static int? TryGetSourceType(bool forceRefresh = false)
    {
        if (SourceTypeOverride != null) return SourceTypeOverride(forceRefresh);
        return TryGetCachedVconfInt(SourceTypeVconfKey, ref _cachedSourceType, ref _cachedSourceTypeUtc, forceRefresh);
    }

    public static int? TryGetFastSpeakerSelection(bool forceRefresh = false)
    {
        if (FastSpeakerSelectionOverride != null) return FastSpeakerSelectionOverride(forceRefresh);
        if (!Compat.IsLinux()) return null;
        DateTime now = DateTime.UtcNow;
        if (!forceRefresh)
        {
            lock (_fastSpkLock)
            {
                if (_cachedFastSpkUtc != DateTime.MinValue &&
                    (now - _cachedFastSpkUtc).TotalMilliseconds < FastSpeakerSelectionCacheMs)
                {
                    return _cachedFastSpk;
                }
            }
        }
        int? fresh = null;
        // Prefer direct libvconf.so.0 P/Invoke (57 KB, 0 threads) so libcapi-media-sound-manager-tv.so.0
        // and its 71 transitive deps + 3 GLib/GDBus threads (gmain/gkdbus/pool-spawner) are never loaded!
        if (!Volatile.Read(ref _vconfUnavailable))
        {
            try
            {
                if (NativeVconfGetInt(SpeakerSelectionVconfKey, out int vconfSel) == 0)
                    fresh = vconfSel;
            }
            catch (DllNotFoundException)
            {
                Volatile.Write(ref _vconfUnavailable, true);
            }
            catch (EntryPointNotFoundException)
            {
                Volatile.Write(ref _vconfUnavailable, true);
            }
            catch
            {
                fresh = null;
            }
        }
        if (!fresh.HasValue && !Volatile.Read(ref _capiUnavailable))
        {
            try
            {
                fresh = NativeGetSpeakerSelection(out int sel) == 0 ? sel : null;
            }
            catch (DllNotFoundException)
            {
                Volatile.Write(ref _capiUnavailable, true);
                fresh = null;
            }
            catch (EntryPointNotFoundException)
            {
                Volatile.Write(ref _capiUnavailable, true);
                fresh = null;
            }
            catch
            {
                fresh = null;
            }
        }
        lock (_fastSpkLock)
        {
            _cachedFastSpk = fresh;
            _cachedFastSpkUtc = DateTime.UtcNow;
        }
        return fresh;
    }

    private static readonly byte[] MmpcmPrefix = Encoding.ASCII.GetBytes("/dev/snd/comprC2D7");
    private static readonly byte[] HwCompr10Prefix = Encoding.ASCII.GetBytes("/dev/snd/comprC2D10");
    private static readonly byte[] HwCompr1Exact = Encoding.ASCII.GetBytes("/dev/snd/comprC2D1");
    private static readonly byte[] HwCompr2Exact = Encoding.ASCII.GetBytes("/dev/snd/comprC2D2");

    private static readonly object _sinkCacheLock = new();
    private static readonly byte[] _readlinkBuf = new byte[128];
    private static int _cachedSinkPid;
    private static string? _cachedMmpcmFdPath;
    private static string? _cachedHwComprFdPath;

    private static bool TryReadlink(string path, out int len)
    {
        nint n = NativeReadlink(path, _readlinkBuf, (nuint)_readlinkBuf.Length);
        if (n > 0)
        {
            len = (int)n;
            return true;
        }
        len = 0;
        return false;
    }

    private static bool MatchesMmpcmTarget(ReadOnlySpan<byte> target) =>
        target.StartsWith(MmpcmPrefix);

    private static bool MatchesHwComprTarget(ReadOnlySpan<byte> target) =>
        target.StartsWith(HwCompr10Prefix) ||
        target.SequenceEqual(HwCompr1Exact) ||
        target.SequenceEqual(HwCompr2Exact);

    private static readonly byte[] CommMmHttpSrcPrefix = Encoding.ASCII.GetBytes("mmhttpsrc");
    private static readonly byte[] CommHttpStreamingPrefix = Encoding.ASCII.GetBytes("http_streaming");
    private static readonly byte[] CommQueue2Prefix = Encoding.ASCII.GetBytes("queue2");

    private static bool MatchesHttpCommBytes(ReadOnlySpan<byte> comm)
    {
        int start = 0;
        while (start < comm.Length && (comm[start] == (byte)' ' || comm[start] == (byte)'\t')) start++;
        int end = comm.Length;
        while (end > start && (comm[end - 1] == (byte)'\n' || comm[end - 1] == (byte)'\r' || comm[end - 1] == (byte)' ' || comm[end - 1] == 0)) end--;
        var trimmed = comm.Slice(start, end - start);
        return trimmed.StartsWith(CommMmHttpSrcPrefix) ||
               trimmed.StartsWith(CommHttpStreamingPrefix) ||
               trimmed.StartsWith(CommQueue2Prefix);
    }

    private static bool TryParseAsciiPositiveInt(byte* p, out int value)
    {
        value = 0;
        if (p == null || *p < (byte)'0' || *p > (byte)'9') return false;
        long acc = 0;
        while (*p != 0)
        {
            byte c = *p++;
            if (c < (byte)'0' || c > (byte)'9') return false;
            acc = acc * 10 + (c - (byte)'0');
            if (acc > int.MaxValue) return false;
        }
        value = (int)acc;
        return value > 1;
    }

    private static int FormatAsciiInt(int value, byte* dst)
    {
        byte* tmp = stackalloc byte[16];
        int len = 0;
        uint v = (uint)value;
        do
        {
            tmp[len++] = (byte)('0' + (v % 10));
            v /= 10;
        } while (v != 0);
        for (int i = 0; i < len; i++) dst[i] = tmp[len - 1 - i];
        dst[len] = 0;
        return len;
    }

    public static MuseSinkSnapshot ProbeMuseSinks(int musePid, bool forceFullScan = false)
    {
        if (!Compat.IsLinux() || musePid <= 1)
            return new MuseSinkSnapshot(false, false);

        lock (_sinkCacheLock)
        {
            if (_cachedSinkPid != musePid)
            {
                _cachedSinkPid = musePid;
                _cachedMmpcmFdPath = null;
                _cachedHwComprFdPath = null;
            }

            // O(1) fast path: when active sink FD is cached and still points to the same ALSA compr node,
            // verify it in 1-2 readlink syscalls instead of scanning all ~55 FDs in /proc/<pid>/fd!
            if (!forceFullScan && (_cachedMmpcmFdPath != null || _cachedHwComprFdPath != null))
            {
                bool fastMmpcm = _cachedMmpcmFdPath != null &&
                    TryReadlink(_cachedMmpcmFdPath, out int mLen) &&
                    MatchesMmpcmTarget(_readlinkBuf.AsSpan(0, mLen));
                bool fastHw = _cachedHwComprFdPath != null &&
                    TryReadlink(_cachedHwComprFdPath, out int hLen) &&
                    MatchesHwComprTarget(_readlinkBuf.AsSpan(0, hLen));
                if (fastMmpcm)
                {
                    if (!fastHw) _cachedHwComprFdPath = null;
                    return new MuseSinkSnapshot(true, fastHw);
                }
                if (_cachedMmpcmFdPath == null && fastHw)
                {
                    return new MuseSinkSnapshot(false, true);
                }
                // Cached FD closed or reassigned -> fall through to full scan
                if (!fastMmpcm) _cachedMmpcmFdPath = null;
                if (!fastHw) _cachedHwComprFdPath = null;
            }

            bool mmpcm = false;
            bool hwCompr = false;
            string? foundMmpcmPath = null;
            string? foundHwPath = null;
            string fdDir = $"/proc/{musePid}/fd";
            IntPtr dir = IntPtr.Zero;
            try
            {
                dir = NativeOpendir(fdDir);
                if (dir != IntPtr.Zero)
                {
                    int dfd = NativeDirfd(dir);
                    if (dfd >= 0)
                    {
                        byte* ent;
                        while ((ent = NativeReaddir64(dir)) != null)
                        {
                            byte* namePtr = ent + DIRENT64_NAME_OFFSET;
                            if (namePtr[0] == (byte)'.' && (namePtr[1] == 0 || (namePtr[1] == (byte)'.' && namePtr[2] == 0)))
                                continue;
                            nint n = NativeReadlinkAt(dfd, namePtr, _readlinkBuf, (nuint)_readlinkBuf.Length);
                            if (n <= 0) continue;
                            var span = _readlinkBuf.AsSpan(0, (int)n);
                            if (!mmpcm && MatchesMmpcmTarget(span))
                            {
                                mmpcm = true;
                                string? fdName = Marshal.PtrToStringUTF8((IntPtr)namePtr);
                                if (!string.IsNullOrEmpty(fdName)) foundMmpcmPath = fdDir + "/" + fdName;
                            }
                            else if (!hwCompr && MatchesHwComprTarget(span))
                            {
                                hwCompr = true;
                                string? fdName = Marshal.PtrToStringUTF8((IntPtr)namePtr);
                                if (!string.IsNullOrEmpty(fdName)) foundHwPath = fdDir + "/" + fdName;
                            }
                            if (mmpcm && hwCompr) break;
                        }
                    }
                }
            }
            catch { }
            finally
            {
                if (dir != IntPtr.Zero) { try { NativeClosedir(dir); } catch { } }
            }

            _cachedMmpcmFdPath = foundMmpcmPath;
            _cachedHwComprFdPath = foundHwPath;
            return new MuseSinkSnapshot(mmpcm, hwCompr);
        }
    }

    public static bool IsHttpStreamingThreadComm(string? comm)
    {
        if (string.IsNullOrWhiteSpace(comm)) return false;
        string s = comm.Trim();
        return s.StartsWith("mmhttpsrc", StringComparison.Ordinal) ||
               s.StartsWith("http_streaming", StringComparison.Ordinal) ||
               s.StartsWith("queue2", StringComparison.Ordinal);
    }

    private static readonly object _boostLock = new();
    private static int _boostedPid;
    private static readonly HashSet<int> _boostedTids = new();
    private static readonly HashSet<int> _seenTidsScratch = new();

    public static int BoostHttpStreamingThreads(int musePid, bool forceFullScan = false)
    {
        if (!Compat.IsLinux() || musePid <= 1) return 0;
        lock (_boostLock)
        {
            if (_boostedPid != musePid)
            {
                _boostedPid = musePid;
                _boostedTids.Clear();
            }

            string taskDir = $"/proc/{musePid}/task";
            // O(1) fast path: verify already-boosted HTTP TIDs still exist via faccessat (zero managed string allocs)
            if (!forceFullScan)
            {
                if (_boostedTids.Count == 0) return 0;
                int checkDfd = NativeOpen(taskDir, O_RDONLY | O_DIRECTORY | O_CLOEXEC);
                if (checkDfd < 0) return 0;
                try
                {
                    byte* tidBuf = stackalloc byte[16];
                    bool allAlive = true;
                    foreach (int tid in _boostedTids)
                    {
                        FormatAsciiInt(tid, tidBuf);
                        if (NativeFAccessAt(checkDfd, tidBuf, F_OK, 0) != 0)
                        {
                            allAlive = false;
                            break;
                        }
                    }
                    if (allAlive) return 0;
                }
                finally
                {
                    NativeClose(checkDfd);
                }
            }

            int boostedNow = 0;
            bool trackSeen = _boostedTids.Count > 0;
            if (trackSeen) _seenTidsScratch.Clear();
            IntPtr dir = IntPtr.Zero;
            try
            {
                dir = NativeOpendir(taskDir);
                if (dir != IntPtr.Zero)
                {
                    int dfd = NativeDirfd(dir);
                    if (dfd >= 0)
                    {
                        byte* commRelPath = stackalloc byte[32];
                        byte* commBuf = stackalloc byte[32];
                        byte* ent;
                        while ((ent = NativeReaddir64(dir)) != null)
                        {
                            byte* namePtr = ent + DIRENT64_NAME_OFFSET;
                            if (!TryParseAsciiPositiveInt(namePtr, out int tid)) continue;
                            if (trackSeen) _seenTidsScratch.Add(tid);
                            if (_boostedTids.Contains(tid)) continue;

                            int nLen = FormatAsciiInt(tid, commRelPath);
                            commRelPath[nLen]     = (byte)'/';
                            commRelPath[nLen + 1] = (byte)'c';
                            commRelPath[nLen + 2] = (byte)'o';
                            commRelPath[nLen + 3] = (byte)'m';
                            commRelPath[nLen + 4] = (byte)'m';
                            commRelPath[nLen + 5] = 0;

                            int cfd = NativeOpenAt(dfd, commRelPath, O_RDONLY | O_CLOEXEC);
                            if (cfd < 0) continue;
                            nint readBytes;
                            try
                            {
                                readBytes = NativeRead(cfd, commBuf, 32);
                            }
                            finally
                            {
                                NativeClose(cfd);
                            }
                            if (readBytes <= 0) continue;
                            if (!MatchesHttpCommBytes(new ReadOnlySpan<byte>(commBuf, (int)readBytes))) continue;

                            var sp = new SchedParam { sched_priority = HttpThreadRtPrio };
                            bool ok = NativeSchedSetScheduler(tid, SCHED_RR, ref sp) == 0 ||
                                      NativeSetPriority(PRIO_PROCESS, (uint)tid, HttpThreadNice) == 0;
                            if (ok)
                            {
                                _boostedTids.Add(tid);
                                if (trackSeen) _seenTidsScratch.Add(tid);
                                boostedNow++;
                            }
                        }
                    }
                }
                if (trackSeen)
                {
                    _boostedTids.IntersectWith(_seenTidsScratch);
                }
            }
            catch { }
            finally
            {
                if (dir != IntPtr.Zero) { try { NativeClosedir(dir); } catch { } }
            }
            return boostedNow;
        }
    }

    private static readonly object _dec0ChLock = new();
    private static bool _dec0ChProbed;
    private static string? _dec0ChControl;

    private static string? GetCachedDec0ChannelControl()
    {
        lock (_dec0ChLock)
        {
            if (_dec0ChProbed) return _dec0ChControl;
        }
        if (!Compat.IsLinux())
        {
            lock (_dec0ChLock) { _dec0ChProbed = true; _dec0ChControl = null; }
            return null;
        }
        try
        {
            string found = RunShell(
                "amixer -c 0 controls 2>/dev/null | grep -m 1 -iE \"dec0[^']*(channel|ch info|ch num|ch')\" | cut -d, -f1",
                2000).Trim();
            string? ctrl = Regex.IsMatch(found, @"^numid=\d+$") ? found : null;
            lock (_dec0ChLock)
            {
                _dec0ChControl = ctrl;
                _dec0ChProbed = true;
            }
            return ctrl;
        }
        catch
        {
            return null;
        }
    }

    private static AudioOutputState? TryProbeNative()
    {
        if (!Compat.IsLinux() || !NativeAlsa.IsAvailable)
            return null;

        try
        {
            DateTime startedUtc = DateTime.UtcNow;
            int? spk = TryGetFastSpeakerSelection(forceRefresh: true);
            if (!spk.HasValue)
            {
                var vconfRes = RunShellResult("vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null || buxton2ctl get-int32 system file/private/sound/feature/SpeakerSelection 2>/dev/null", 1500);
                if (vconfRes.Ok) spk = ParseVconfInt(vconfRes.Stdout);
            }

            bool earcOk = NativeAlsa.TryReadBool("earc out enable", out bool earcVal);
            bool arcOk = NativeAlsa.TryReadBool("arc out enable", out bool arcVal);
            if (!spk.HasValue && !earcOk && !arcOk)
                return null;

            bool symphOn = NativeAlsa.TryReadBool("symphony sound enable", out bool symphVal) && symphVal;
            bool wifiOn = NativeAlsa.TryReadInt("wifi speaker connected", out int wifiVal) && wifiVal != 0;
            bool btOn = NativeAlsa.TryReadBool("bt kernel out buffer enable", out bool btVal) && btVal;
            string spdifFmt = NativeAlsa.TryReadEnumName("spdif out format", out string spdifName, out _) ? spdifName : "unknown";
            string passThrough = NativeAlsa.TryReadBool("pass through out", out bool ptVal) ? (ptVal ? "on" : "off") : "unknown";
            int? mainOutSrc = NativeAlsa.TryReadInt("main out source select", out int srcVal) ? srcVal : (int?)null;
            bool dec0Locked = NativeAlsa.TryReadBool("dec0 out lock state", out bool lockVal) && lockVal;
            bool mainOutMuted = NativeAlsa.TryReadBool("main out mute", out bool muteVal) && muteVal;
            string dec0Codec = NativeAlsa.TryReadEnumName("audio info dec0 codec", out string codecName, out _) ? codecName : "unknown";
            bool atmosPresent = NativeAlsa.TryReadBool("atmos present info", out bool atmosVal) && atmosVal;
            int? dnseScene = NativeAlsa.TryReadInt("dnse scene info", out int scnVal) ? scnVal : (int?)null;
            bool? dnse3dOn = NativeAlsa.TryReadBool("dnse 3d sound enable", out bool d3dVal) ? d3dVal : (bool?)null;
            string? dnseAiSound = NativeAlsa.TryReadIntVector("dnse ai sound", out string aiVec) ? aiVec : null;
            int? alsaAutoVol = NativeAlsa.TryReadInt("dnse auto vol", out int avVal) ? avVal : (int?)null;
            int? alsaSoundMode = NativeAlsa.TryReadInt("sound mode", out int smVal) ? smVal : (int?)null;
            string mchPcmOutCh = NativeAlsa.TryReadOptionalEnumName("mch pcm output channel", out string mchOutName, out _) ? mchOutName : "n/a";

            bool earcOn = earcOk && earcVal;
            bool arcOn = arcOk && arcVal;
            bool externalSpk = spk.HasValue ? (spk.Value != 0) : (earcOn || arcOn || symphOn || wifiOn || btOn);

            return new AudioOutputState(
                true, spk, earcOn, arcOn, symphOn, wifiOn, btOn, externalSpk,
                spdifFmt, passThrough, mainOutSrc, dec0Locked, dec0Codec, atmosPresent,
                Dec0Channels: null, MainOutMuted: mainOutMuted, DnseScene: dnseScene, Dnse3dOn: dnse3dOn, ProbedAtUtc: startedUtc,
                DnseAiSound: dnseAiSound, AlsaAutoVol: alsaAutoVol, AlsaSoundMode: alsaSoundMode, MchPcmOutCh: mchPcmOutCh);
        }
        catch
        {
            return null;
        }
    }

    public static AudioOutputState Probe()
    {
        var native = TryProbeNative();
        if (native != null) return native;

        try
        {
            string? dec0ChCtrl = GetCachedDec0ChannelControl();
            string dec0ChCmd = !string.IsNullOrEmpty(dec0ChCtrl)
                ? $"echo \"DEC0CH|$(amixer -c 0 cget {dec0ChCtrl} 2>/dev/null | grep -E 'Item #|: *values=' | tr '\\n' ';')\""
                : "echo \"DEC0CH|\"";

            string script =
                "echo \"SPK|$(vconftool get file/private/sound/feature/SpeakerSelection 2>/dev/null || buxton2ctl get-int32 system file/private/sound/feature/SpeakerSelection 2>/dev/null)\"; " +
                "echo \"EARC|$(amixer -c 0 cget 'name=earc out enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"ARC|$(amixer -c 0 cget 'name=arc out enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"SYMPH|$(amixer -c 0 cget 'name=symphony sound enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"WIFI|$(amixer -c 0 cget 'name=wifi speaker connected' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"BT|$(amixer -c 0 cget 'name=bt kernel out buffer enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"SPDIF|$(amixer -c 0 cget 'name=spdif out format' 2>/dev/null | grep -E 'Item #|: *values=' | tr '\\n' ';')\"; " +
                "echo \"PT|$(amixer -c 0 cget 'name=pass through out' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"SRC|$(amixer -c 0 cget 'name=main out source select' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"LOCK|$(amixer -c 0 cget 'name=dec0 out lock state' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"MUTE|$(amixer -c 0 cget 'name=main out mute' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"CODEC|$(amixer -c 0 cget 'name=audio info dec0 codec' 2>/dev/null | grep -E 'Item #|: *values=' | tr '\\n' ';')\"; " +
                "echo \"ATMOS|$(amixer -c 0 cget 'name=atmos present info' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"SCN|$(amixer -c 0 cget 'name=dnse scene info' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"D3D|$(amixer -c 0 cget 'name=dnse 3d sound enable' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"AISOUND|$(amixer -c 0 cget 'name=dnse ai sound' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"AVALSA|$(amixer -c 0 cget 'name=dnse auto vol' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"SMALSA|$(amixer -c 0 cget 'name=sound mode' 2>/dev/null | grep ': *values=' | tail -n 1)\"; " +
                "echo \"MCHPCM|$(amixer -c 0 cget 'name=mch pcm output channel' 2>/dev/null | grep -E 'Item #|: *values=' | tr '\\n' ';')\"; " +
                dec0ChCmd;

            DateTime startedUtc = DateTime.UtcNow;
            ShellResult res = RunShellResult(script, 3000);
            if (!res.Ok)
            {
                return new AudioOutputState(false, null, false, false, false, false, false, false);
            }
            return Parse(res.Stdout, startedUtc);
        }
        catch
        {
            return new AudioOutputState(false, null, false, false, false, false, false, false);
        }
    }

    public static AudioOutputState Parse(string stdout, DateTime probedAtUtc = default)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in (stdout ?? "").Split('\n'))
        {
            string line = raw.Trim();
            int idx = line.IndexOf('|');
            if (idx > 0) map[line.Substring(0, idx)] = line.Substring(idx + 1);
        }

        int? spk = ParseVconfInt(map.GetValueOrDefault("SPK"));
        bool? earc = ParseAlsaBool(map.GetValueOrDefault("EARC"));
        bool? arc = ParseAlsaBool(map.GetValueOrDefault("ARC"));
        bool? symph = ParseAlsaBool(map.GetValueOrDefault("SYMPH"));
        int? wifi = ParseAlsaInt(map.GetValueOrDefault("WIFI"));
        bool? bt = ParseAlsaBool(map.GetValueOrDefault("BT"));
        string spdifFmt = ParseAlsaEnumOrValue(map.GetValueOrDefault("SPDIF"));
        string passThrough = ParseAlsaRawValue(map.GetValueOrDefault("PT"));
        int? mainOutSrc = ParseAlsaInt(map.GetValueOrDefault("SRC"));
        bool? dec0LockBool = ParseAlsaBool(map.GetValueOrDefault("LOCK"));
        int? dec0LockInt = ParseAlsaInt(map.GetValueOrDefault("LOCK"));
        bool dec0Locked = dec0LockBool == true || (dec0LockInt.HasValue && dec0LockInt.Value != 0);
        string dec0Codec = ParseAlsaEnumOrValue(map.GetValueOrDefault("CODEC"));
        bool? atmosBool = ParseAlsaBool(map.GetValueOrDefault("ATMOS"));
        int? atmosInt = ParseAlsaInt(map.GetValueOrDefault("ATMOS"));
        bool atmosPresent = atmosBool == true || (atmosInt.HasValue && atmosInt.Value != 0);
        int? dec0Channels = ParseDec0Channels(map.GetValueOrDefault("DEC0CH"));
        bool mainOutMuted = ParseAlsaBool(map.GetValueOrDefault("MUTE")) ?? false;
        int? dnseScene = ParseAlsaInt(map.GetValueOrDefault("SCN"));
        bool? dnse3dOn = ParseAlsaBool(map.GetValueOrDefault("D3D"));
        string? dnseAiSound = ParseAlsaVector(map.GetValueOrDefault("AISOUND"));
        int? alsaAutoVol = ParseAlsaInt(map.GetValueOrDefault("AVALSA"));
        int? alsaSoundMode = ParseAlsaInt(map.GetValueOrDefault("SMALSA"));
        string mchPcmOutCh = ParseAlsaEnumOrValue(map.GetValueOrDefault("MCHPCM"));
        if (mchPcmOutCh == "unknown") mchPcmOutCh = "n/a";

        bool ok = spk.HasValue || earc.HasValue || arc.HasValue;
        bool earcOn = earc == true;
        bool arcOn = arc == true;
        bool symphOn = symph == true;
        bool wifiOn = wifi.HasValue && wifi.Value != 0;
        bool btOn = bt == true;
        bool externalSpk = spk.HasValue ? (spk.Value != 0) : (earcOn || arcOn || symphOn || wifiOn || btOn);

        return new AudioOutputState(
            ok, spk, earcOn, arcOn, symphOn, wifiOn, btOn, externalSpk,
            spdifFmt, passThrough, mainOutSrc, dec0Locked, dec0Codec, atmosPresent, dec0Channels, mainOutMuted, dnseScene, dnse3dOn, probedAtUtc, dnseAiSound, alsaAutoVol, alsaSoundMode, mchPcmOutCh);
    }

    private static string ParseAlsaRawValue(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "unknown";
        var m = Regex.Match(s, @"values=([^\r\n;]+)");
        return m.Success ? m.Groups[1].Value.Trim() : "unknown";
    }

    private static string ParseAlsaEnumOrValue(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "unknown";
        var mVal = Regex.Match(s, @"values=(-?\d+)\b");
        if (!mVal.Success) return ParseAlsaRawValue(s);
        string idx = mVal.Groups[1].Value;
        var mItem = Regex.Match(s, @"Item\s+#" + Regex.Escape(idx) + @"\s+'([^']+)'");
        return mItem.Success ? mItem.Groups[1].Value : idx;
    }

    public static int? ParseDec0Channels(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        string item = ParseAlsaEnumOrValue(s);
        if (item == "unknown") return null;
        if (int.TryParse(item, out int n))
        {
            return (n >= 1 && n <= 16) ? n : null;
        }
        string low = item.ToLowerInvariant();
        if (low.Contains("7.1") || low.Contains("8ch")) return 8;
        if (low.Contains("5.1") || low.Contains("6ch") || low.Contains("3/2.1")) return 6;
        if (low.Contains("5.0") || low.Contains("5ch") || low.Contains("3/2")) return 5;
        if (low.Contains("3.1") || low.Contains("4ch")) return 4;
        if (low.Contains("2.1") || low.Contains("3ch")) return 3;
        if (low.Contains("2.0") || low.Contains("2ch") || low.Contains("2/0") || low.Contains("stereo") || low.Contains("dual")) return 2;
        if (low.Contains("1.0") || low.Contains("1ch") || low.Contains("1/0") || low.Contains("mono")) return 1;
        return null;
    }

    public static int? ParseVconfInt(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = Regex.Match(s, @"(?:value\s*=\s*|:\s*Int32:\s*|Int32:\s*)(-?\d+)\b", RegexOptions.IgnoreCase);
        return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : null;
    }

    // #79: Card-agnostic /dev/snd/comprC*D* and /dev/snd/pcmC*D*p matcher
    public static bool IsCardAgnosticAudioSinkPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        return Regex.IsMatch(path, @"^/dev/snd/(?:comprC\d+D\d+|pcmC\d+D\d+p)$");
    }

    // #79: Fallback PlusPlayer/system playback activity check via /proc/asound/card*/pcm*p/sub*/status
    public static bool HasActiveAlsaPcmRunning()
    {
        if (!Compat.IsLinux()) return false;
        try
        {
            if (!Directory.Exists("/proc/asound")) return false;
            foreach (var cardDir in Directory.GetDirectories("/proc/asound", "card*"))
            {
                foreach (var pcmDir in Directory.GetDirectories(cardDir, "pcm*p"))
                {
                    foreach (var subDir in Directory.GetDirectories(pcmDir, "sub*"))
                    {
                        string statusPath = Path.Combine(subDir, "status");
                        if (!File.Exists(statusPath)) continue;
                        string txt = File.ReadAllText(statusPath);
                        if (txt.IndexOf("state: RUNNING", StringComparison.Ordinal) >= 0)
                            return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static bool? ParseAlsaBool(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = Regex.Match(s, @"values=(on|off|1|0)\b", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        string v = m.Groups[1].Value.ToLowerInvariant();
        return v == "on" || v == "1";
    }

    public static int? ParseAlsaInt(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = Regex.Match(s, @"values=(-?\d+)\b");
        return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : null;
    }

    public static string? ParseAlsaVector(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = Regex.Match(s, @"values=(-?\d+(?:\s*,\s*-?\d+)*)");
        return m.Success ? Regex.Replace(m.Groups[1].Value, @"\s+", "") : null;
    }

    private static string TryReadTask(Task<string> task, int waitMs)
    {
        try
        {
            return task.Wait(waitMs) ? task.Result : "";
        }
        catch
        {
            return "";
        }
    }

    private static ShellResult RunProcessCore(ProcessStartInfo psi, int timeoutMs)
    {
        try
        {
            using var proc = Process.Start(psi);
            if (proc == null)
                return new ShellResult(false, -1, false, "", "", "process-start-null");
            var tOut = proc.StandardOutput.ReadToEndAsync();
            var tErr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); }
                catch { try { proc.Kill(); } catch { } }
                try { proc.WaitForExit(500); } catch { }
                string partialOut = TryReadTask(tOut, 500);
                string partialErr = TryReadTask(tErr, 500);
                return new ShellResult(false, -1, true, partialOut, partialErr, $"timeout({timeoutMs}ms)");
            }
            string stderr = TryReadTask(tErr, 500);
            string stdout = TryReadTask(tOut, 1000);
            int exitCode = proc.ExitCode;
            return new ShellResult(
                exitCode == 0,
                exitCode,
                false,
                stdout,
                stderr,
                exitCode == 0 ? null : $"exit({exitCode})");
        }
        catch (Exception ex)
        {
            return new ShellResult(false, -1, false, "", "", ex.Message);
        }
    }

    public static ShellResult RunProcessResult(string fileName, IReadOnlyList<string> args, int timeoutMs = 4000)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        for (int i = 0; i < args.Count; i++)
            psi.ArgumentList.Add(args[i]);
        return RunProcessCore(psi, timeoutMs);
    }

    public static ShellResult RunShellResult(string cmd, int timeoutMs = 4000)
    {
        var psi = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(cmd);
        return RunProcessCore(psi, timeoutMs);
    }

    public static string RunShell(string cmd, int timeoutMs = 4000) =>
        RunShellResult(cmd, timeoutMs).Stdout;
}
