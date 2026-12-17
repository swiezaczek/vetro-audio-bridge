using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AudioBridge;

public sealed record HdmiPassthroughSnapshot(
    bool Enabled,
    string State,
    string Reason,
    bool LoopbackActive,
    bool EdidHooked,
    int? ActivePort,
    int? PmState,
    string Vermagic,
    string FailClosedReason)
{
    public static readonly HdmiPassthroughSnapshot Disabled = new(
        Enabled: false,
        State: "disabled",
        Reason: "off",
        LoopbackActive: false,
        EdidHooked: false,
        ActivePort: null,
        PmState: null,
        Vermagic: "",
        FailClosedReason: "");

    public string Fingerprint() =>
        $"{Enabled}|{State}|{Reason}|{LoopbackActive}|{EdidHooked}|{ActivePort}|{PmState}|{Vermagic}|{FailClosedReason}";
}

internal interface IHdmiSysOps
{
    HdmiDiscoveryPlan RunDiscovery();
    string? FindHdmiSwitchVideoDevice();
    bool TryGetSdpHdmiPmPaths(out string getPath, out string putPath);
    int? GetPmState();
    int? GetSourceType();
    string? GetFullscreenAppId();
    string? GetPartialAppId();
    bool IsModuleLoaded(string modName);
    int FinitModule(string modName, byte[] koBytes, out int errno);
    int DeleteModule(string modName, out int errno);
    bool WriteSysfsOne(string path);
    bool IoctlEdidDataReload(string videoDevPath, out int errno);
    bool TryAcquireEdidLock(int timeoutMs, out IDisposable? acquired, out string error);
    void SleepMs(int ms);
    void PersistStateFile(bool edidHooked, bool loopbackActive, int? activePort);
    bool TryReadPersistedState(out bool edidHooked, out bool loopbackActive, out int? activePort);
    void PersistPlan(HdmiDiscoveryPlan plan);
    HdmiDiscoveryPlan? TryLoadPersistedPlan();
    void DeleteStateFileAndKmodDir();
}

internal sealed class PersistedHdmiPlanDto
{
    public string OsRelease { get; set; } = "";
    public long CmacLen { get; set; }
    public long CmacMtimeTicks { get; set; }
    public long SdpLen { get; set; }
    public long SdpMtimeTicks { get; set; }
    public long ApiLen { get; set; }
    public long ApiMtimeTicks { get; set; }
    public HdmiDiscoveryPlan? Plan { get; set; }
}

internal sealed unsafe class LinuxHdmiSysOps : IHdmiSysOps
{
    public const string StateFilePath = "/tmp/vetro-audio-bridge/hdmi-state.json";
    public const string PlanFilePath  = "/tmp/vetro-audio-bridge/hdmi-plan.json";
    public const string KmodStageDir  = "/tmp/vetro-audio-bridge/kmod";

    // Linux ARMv7 EABI syscall numbers
    private const int SYS_delete_module = 129;
    private const int SYS_finit_module  = 379;

    // V4L2 VIDIOC_S_CTRL = _IOWR('V', 28, struct v4l2_control{u32 id; s32 value;}) = 0xC008561C
    private const uint VIDIOC_S_CTRL = 0xC008561Cu;
    private const uint V4L2_CID_HDMI_SWITCH_EDID_DATA_RELOAD = 0x00A009CFu;

    private const int O_RDONLY  = 0;
    private const int O_RDWR    = 2;
    private const int O_NONBLOCK = 0x800;
    private const int O_CLOEXEC = 0x80000;
    private const int ENOSYS    = 38;

    [StructLayout(LayoutKind.Sequential)]
    private struct V4l2Control
    {
        public uint Id;
        public int Value;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int NativeClose(int fd);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int NativeIoctlCtrl(int fd, uint request, ref V4l2Control ctrl);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern int NativeSyscallFinitModule(int number, int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string paramValues, int flags);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern int NativeSyscallDeleteModule(int number, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);

    public static string ReadKernelRelease()
    {
        try
        {
            if (File.Exists("/proc/sys/kernel/osrelease"))
                return File.ReadAllText("/proc/sys/kernel/osrelease").Trim();
        }
        catch { }
        return "";
    }

    public static (string CmacPath, string SdpHdmiPath, string SwitchApiPath, string EdidDir) ResolveKernelPaths()
    {
        string rel = ReadKernelRelease();
        if (string.IsNullOrEmpty(rel))
            return ("", "", "", "/lib/firmware/hdmiedid/4K_1");
        string kbase = $"/lib/modules/{rel}/kernel";
        string cmac = Path.Combine(kbase, "crypto", "cmac.ko");
        string sdp  = Path.Combine(kbase, "soc", "sdp_hdmi.ko");
        string api  = Path.Combine(kbase, "tztv_hdmi_switch_api.ko");
        if (!File.Exists(cmac)) cmac = $"/usr/lib/modules/{rel}/kernel/crypto/cmac.ko";
        if (!File.Exists(sdp))  sdp  = $"/usr/lib/modules/{rel}/kernel/soc/sdp_hdmi.ko";
        if (!File.Exists(api))  api  = $"/usr/lib/modules/{rel}/kernel/tztv_hdmi_switch_api.ko";
        return (cmac, sdp, api, "/lib/firmware/hdmiedid/4K_1");
    }

    public HdmiDiscoveryPlan RunDiscovery()
    {
        if (!Compat.IsLinux())
            return new HdmiDiscoveryPlan { Ok = false, FailClosedReason = "non-linux" };
        var paths = ResolveKernelPaths();
        // [H1]/[H4]: Streaming sequential discovery with computeSha256=false (runtime never uses SHA-256 or CtaEdidRewriter)
        var plan = HdmiKernelDiscovery.DiscoverFromFiles(paths.CmacPath, paths.SdpHdmiPath, paths.SwitchApiPath, computeSha256: false);
        // [H1]: Compact LOH immediately after opt-in live discovery so transient segments never stick in RSS.
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch { }
        return plan;
    }

    public string? FindHdmiSwitchVideoDevice()
    {
        if (!Compat.IsLinux()) return null;
        try
        {
            const string v4lBase = "/sys/class/video4linux";
            if (!Directory.Exists(v4lBase)) return null;
            foreach (var dir in Directory.GetDirectories(v4lBase, "video*"))
            {
                string nameFile = Path.Combine(dir, "name");
                if (!File.Exists(nameFile)) continue;
                string name = File.ReadAllText(nameFile).Trim();
                if (string.Equals(name, "hdmi_switch", StringComparison.Ordinal))
                {
                    string devName = Path.GetFileName(dir);
                    string devPath = "/dev/" + devName;
                    if (File.Exists(devPath)) return devPath;
                }
            }
        }
        catch { }
        return null;
    }

    public bool TryGetSdpHdmiPmPaths(out string getPath, out string putPath)
    {
        getPath = "/sys/devices/platform/sdp-power/devices/sdp-hdmi/get";
        putPath = "/sys/devices/platform/sdp-power/devices/sdp-hdmi/put";
        if (Compat.IsLinux() && File.Exists(getPath) && File.Exists(putPath))
            return true;
        getPath = "";
        putPath = "";
        return false;
    }

    public int? GetPmState() => OutputDetector.TryGetPmState();
    public int? GetSourceType() => OutputDetector.TryGetSourceType();
    public string? GetFullscreenAppId() => OutputDetector.TryGetFullscreenAppId();
    public string? GetPartialAppId() => OutputDetector.TryGetPartialAppId();

    public bool IsModuleLoaded(string modName) => IsKernelModuleLoaded(modName);

    public static bool IsKernelModuleLoaded(string modName)
    {
        if (!Compat.IsLinux() || string.IsNullOrEmpty(modName)) return false;
        try
        {
            // [H6]: O(1) stat(2) check via /sys/module/<name> (0 allocations, avoids scanning all /proc/modules lines)
            if (Directory.Exists("/sys/module"))
                return Directory.Exists("/sys/module/" + modName);
            if (!File.Exists("/proc/modules")) return false;
            string prefix = modName + " ";
            foreach (string line in File.ReadLines("/proc/modules"))
            {
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
        }
        catch { }
        return false;
    }

    public int FinitModule(string modName, byte[] koBytes, out int errno)
    {
        errno = 0;
        if (!Compat.IsLinux()) { errno = ENOSYS; return -1; }
        string koPath = Path.Combine(KmodStageDir, $"{modName}-{Compat.ProcessId}.ko");
        try
        {
            Directory.CreateDirectory(KmodStageDir);
            File.WriteAllBytes(koPath, koBytes);
            int fd = NativeOpen(koPath, O_RDONLY | O_CLOEXEC);
            if (fd < 0)
            {
                errno = Marshal.GetLastWin32Error();
                return -1;
            }
            int rc;
            try
            {
                rc = NativeSyscallFinitModule(SYS_finit_module, fd, "", 0);
                if (rc != 0) errno = Marshal.GetLastWin32Error();
            }
            finally
            {
                NativeClose(fd);
            }
            if (rc != 0 && errno == ENOSYS && File.Exists("/sbin/insmod"))
            {
                var sh = OutputDetector.RunProcessResult("/sbin/insmod", new[] { koPath }, 5000);
                if (sh.Ok) { errno = 0; return 0; }
                errno = sh.Stderr.IndexOf("No such file", StringComparison.OrdinalIgnoreCase) >= 0 ? 2 : 1;
                return -1;
            }
            return rc;
        }
        catch
        {
            errno = 5; // EIO
            return -1;
        }
        finally
        {
            try { if (File.Exists(koPath)) File.Delete(koPath); } catch { }
        }
    }

    public int DeleteModule(string modName, out int errno)
    {
        errno = 0;
        if (!Compat.IsLinux()) { errno = ENOSYS; return -1; }
        try
        {
            int rc = NativeSyscallDeleteModule(SYS_delete_module, modName, O_NONBLOCK);
            if (rc != 0) errno = Marshal.GetLastWin32Error();
            if (rc != 0 && errno == ENOSYS && File.Exists("/sbin/rmmod"))
            {
                var sh = OutputDetector.RunProcessResult("/sbin/rmmod", new[] { modName }, 5000);
                if (sh.Ok) { errno = 0; return 0; }
            }
            return rc;
        }
        catch
        {
            errno = 5;
            return -1;
        }
    }

    public bool WriteSysfsOne(string path)
    {
        try
        {
            File.WriteAllText(path, "1");
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool IoctlEdidDataReload(string videoDevPath, out int errno)
    {
        errno = 0;
        if (!Compat.IsLinux() || string.IsNullOrEmpty(videoDevPath)) { errno = ENOSYS; return false; }
        int fd = NativeOpen(videoDevPath, O_RDWR | O_CLOEXEC);
        if (fd < 0)
        {
            errno = Marshal.GetLastWin32Error();
            return false;
        }
        try
        {
            var ctrl = new V4l2Control
            {
                Id = V4L2_CID_HDMI_SWITCH_EDID_DATA_RELOAD,
                Value = 1
            };
            int rc = NativeIoctlCtrl(fd, VIDIOC_S_CTRL, ref ctrl);
            if (rc != 0)
            {
                errno = Marshal.GetLastWin32Error();
                return false;
            }
            return true;
        }
        finally
        {
            NativeClose(fd);
        }
    }

    public bool TryAcquireEdidLock(int timeoutMs, out IDisposable? acquired, out string error)
    {
        bool ok = CrossShardLock.TryAcquire(CrossShardLock.DefaultLockPath, timeoutMs, out CrossShardLock? lk, out error);
        acquired = lk;
        return ok;
    }

    public void SleepMs(int ms) => Thread.Sleep(ms);

    public void PersistStateFile(bool edidHooked, bool loopbackActive, int? activePort)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StateFilePath) ?? "/tmp/vetro-audio-bridge");
            string tmp = StateFilePath + ".tmp";
            string json = JsonSerializer.Serialize(new
            {
                edidHooked,
                loopbackActive,
                activePort,
                updatedAtUtc = DateTime.UtcNow.ToString("o")
            });
            File.WriteAllText(tmp, json);
            File.Move(tmp, StateFilePath, true);
        }
        catch { }
    }

    public bool TryReadPersistedState(out bool edidHooked, out bool loopbackActive, out int? activePort)
    {
        edidHooked = false;
        loopbackActive = false;
        activePort = null;
        if (!File.Exists(StateFilePath)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(StateFilePath));
            var root = doc.RootElement;
            if (root.TryGetProperty("edidHooked", out var ep) && ep.ValueKind == JsonValueKind.True)
                edidHooked = true;
            if (root.TryGetProperty("loopbackActive", out var lp) && lp.ValueKind == JsonValueKind.True)
                loopbackActive = true;
            if (root.TryGetProperty("activePort", out var ap) && ap.ValueKind == JsonValueKind.Number && ap.TryGetInt32(out int p))
                activePort = p;
            return true;
        }
        catch
        {
            return true; // file exists even if corrupt; still allow cleanup
        }
    }

    private static bool TryGetFileStamp(string path, out long len, out long mtimeTicks)
    {
        len = 0;
        mtimeTicks = 0;
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return false;
            len = fi.Length;
            mtimeTicks = fi.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch
        {
            return false;
        }
    }

    // [H2]: Persist compact RAM-only discovery offsets (< 1 KB) validated by osrelease + .ko file stamps
    // so --restore-only never re-parses 3 kernel modules during emergency teardown.
    public void PersistPlan(HdmiDiscoveryPlan plan)
    {
        if (plan == null || !plan.Ok || !Compat.IsLinux()) return;
        try
        {
            string rel = ReadKernelRelease();
            var paths = ResolveKernelPaths();
            if (string.IsNullOrEmpty(rel) ||
                !TryGetFileStamp(paths.CmacPath, out long cmacLen, out long cmacMt) ||
                !TryGetFileStamp(paths.SdpHdmiPath, out long sdpLen, out long sdpMt) ||
                !TryGetFileStamp(paths.SwitchApiPath, out long apiLen, out long apiMt))
                return;

            var dto = new PersistedHdmiPlanDto
            {
                OsRelease = rel,
                CmacLen = cmacLen,
                CmacMtimeTicks = cmacMt,
                SdpLen = sdpLen,
                SdpMtimeTicks = sdpMt,
                ApiLen = apiLen,
                ApiMtimeTicks = apiMt,
                Plan = plan
            };
            Directory.CreateDirectory(Path.GetDirectoryName(PlanFilePath) ?? "/tmp/vetro-audio-bridge");
            string tmp = PlanFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(dto));
            File.Move(tmp, PlanFilePath, true);
        }
        catch { }
    }

    public HdmiDiscoveryPlan? TryLoadPersistedPlan()
    {
        if (!Compat.IsLinux() || !File.Exists(PlanFilePath)) return null;
        try
        {
            var dto = JsonSerializer.Deserialize<PersistedHdmiPlanDto>(File.ReadAllText(PlanFilePath));
            if (dto?.Plan == null || !dto.Plan.Ok || string.IsNullOrEmpty(dto.OsRelease))
                return null;
            string rel = ReadKernelRelease();
            if (!string.Equals(dto.OsRelease, rel, StringComparison.Ordinal))
                return null;
            var paths = ResolveKernelPaths();
            if (!TryGetFileStamp(paths.CmacPath, out long cmacLen, out long cmacMt) ||
                !TryGetFileStamp(paths.SdpHdmiPath, out long sdpLen, out long sdpMt) ||
                !TryGetFileStamp(paths.SwitchApiPath, out long apiLen, out long apiMt))
                return null;
            if (dto.CmacLen != cmacLen || dto.CmacMtimeTicks != cmacMt ||
                dto.SdpLen != sdpLen || dto.SdpMtimeTicks != sdpMt ||
                dto.ApiLen != apiLen || dto.ApiMtimeTicks != apiMt)
                return null;
            return dto.Plan;
        }
        catch
        {
            return null;
        }
    }

    public void DeleteStateFileAndKmodDir()
    {
        try { if (File.Exists(StateFilePath)) File.Delete(StateFilePath); } catch { }
        try { if (File.Exists(PlanFilePath)) File.Delete(PlanFilePath); } catch { }
        try { if (Directory.Exists(KmodStageDir)) Directory.Delete(KmodStageDir, true); } catch { }
    }
}

internal sealed class HdmiPassthroughController
{
    public const double WakeSettleSeconds = 10.0;
    public const double TransientRetryCooldownSeconds = 5.0;
    // Settle/debounce windows prevent wake/CEC auto-switch disruption, HDMI mode-switch blips,
    // and Smart Hub / Home Screen loopback ping-pong while keeping internal TV app release immediate (0 ms).
    public const double LoopbackEngageSettleSeconds = 1.5;
    public const double LoopbackReleaseDebounceSeconds = 1.5;
    // Hold loopback across 2-5 s HDMI/eARC dips during Apple TV 4K Connection Test / PS5 4K60-120-HDR-VRR switches
    // (SpeakerSelection==2, Output=="hdmi") so AUD_CHG_REACQ_STATE never ping-pongs mid-handshake.
    public const double EarcTransientDipHoldSeconds = 8.0;
    public const double HpdSettleSeconds = 1.5;
    // Allow FRL 40 Gbps + HDCP 2.3 + ALLM / Game Mode to settle after any HPD pulse before engaging loopback.
    public const double HpdPostSettleSeconds = 3.0;
    // Samsung sdp_swi_toggle_port_hpd_w_time validates [800..2000] ms; 850 ms preserves ALLM/Game Mode while minimizing blackout.
    public const int HpdPulseMs = 850;
    private const string TvViewerAppId = "org.tizen.tv-viewer";
    // Live S90C dmesg proves VIDIOC_S_CTRL DATA_RELOAD wakes EdidTask asynchronously (~430 ms).
    // Holding sdp-hdmi/get across a 600 ms settle ensures EdidTask finishes WriteEDID before HPD or rmmod!
    public const int EdidReloadSettleMs = 600;
    private const int MaxTransientHpdRetriesPerPort = 3;
    private const int MaxRmmodAttempts = 5;
    private const int RmmodRetryDelayMs = 100;
    private const int ERRNO_EPERM  = 1;
    private const int ERRNO_ENOENT = 2;
    private const int ERRNO_ENOEXEC = 8;
    private const int ERRNO_EAGAIN = 11;
    private const int ERRNO_EACCES = 13;
    private const int ERRNO_EBUSY  = 16;
    private const int ERRNO_EEXIST = 17;
    private const int ERRNO_ENODEV = 19;
    private const int ERRNO_EINVAL = 22;
    private const int ERRNO_ERANGE = 34;
    private const int ERRNO_ENOSYS = 38;

    private readonly IHdmiSysOps _sys;
    private bool _everActive;
    private bool _preflightAttempted;
    private HdmiDiscoveryPlan? _plan;
    private string? _videoDev;
    private string _sdpGetPath = "";
    private string _sdpPutPath = "";
    private string _failClosedReason = "";
    private bool _edidHooked;
    private bool _loopbackActive;
    private bool _needWakeHmonCleanup;
    private readonly HashSet<int> _hpdRefreshedPorts = new();
    private readonly Dictionary<int, int> _hpdRetryCounts = new();
    private DateTime _nextHpdRetryUtc = DateTime.MinValue;
    private DateTime? _awakeSinceUtc;
    private DateTime? _wantLoopbackSinceUtc;
    private DateTime? _releaseLoopbackSinceUtc;
    private DateTime? _earcDipSinceUtc;
    private DateTime? _lastHpdPulseUtc;
    private int? _hpdCandidatePort;
    private DateTime? _hpdCandidateSinceUtc;
    private DateTime _nextEdidRetryUtc = DateTime.MinValue;
    private string _lastTransientEdidErr = "";
    private string _lastTransientLpErr = "";
    private DateTime _nextLpRetryUtc = DateTime.MinValue;
    private HdmiPassthroughSnapshot _snapshot = HdmiPassthroughSnapshot.Disabled;

    private static readonly string[] HdmiPortLabels = { "", "hdmi1", "hdmi2", "hdmi3", "hdmi4" };

    public HdmiPassthroughController(IHdmiSysOps? sys = null)
    {
        _sys = sys ?? new LinuxHdmiSysOps();
    }

    public HdmiPassthroughSnapshot Snapshot => _snapshot;
    public bool NeedsRestore => _everActive || _edidHooked || _loopbackActive;
    public bool HasPendingFastWork => _everActive && _snapshot.State == "standby-wait" && _snapshot.Reason == "wake-settle";

    // [CM2]: Exact deadline computation (replaces 4 Hz 250 ms spin during 10 s wake-settle & 5 s HPD/LP retry backoffs).
    public int? GetNextWaitMs(DateTime nowUtc)
    {
        if (!_everActive) return null;
        int? best = null;
        void Consider(DateTime deadlineUtc)
        {
            int rem = Math.Max(50, (int)Math.Ceiling((deadlineUtc - nowUtc).TotalMilliseconds));
            if (!best.HasValue || rem < best.Value) best = rem;
        }
        if (_awakeSinceUtc.HasValue && _snapshot.State == "standby-wait" && _snapshot.Reason == "wake-settle")
            Consider(_awakeSinceUtc.Value.AddSeconds(WakeSettleSeconds));
        if (!_loopbackActive && _wantLoopbackSinceUtc.HasValue)
        {
            DateTime engageAt = _wantLoopbackSinceUtc.Value.AddSeconds(LoopbackEngageSettleSeconds);
            if (_lastHpdPulseUtc.HasValue)
            {
                DateTime postHpdAt = _lastHpdPulseUtc.Value.AddSeconds(HpdPostSettleSeconds);
                if (postHpdAt > engageAt) engageAt = postHpdAt;
            }
            Consider(engageAt);
        }
        if (_loopbackActive && _releaseLoopbackSinceUtc.HasValue)
            Consider(_releaseLoopbackSinceUtc.Value.AddSeconds(LoopbackReleaseDebounceSeconds));
        if (_loopbackActive && _earcDipSinceUtc.HasValue)
            Consider(_earcDipSinceUtc.Value.AddSeconds(EarcTransientDipHoldSeconds));
        if (_edidHooked && _hpdCandidatePort.HasValue && _hpdCandidateSinceUtc.HasValue &&
            !_hpdRefreshedPorts.Contains(_hpdCandidatePort.Value))
            Consider(_hpdCandidateSinceUtc.Value.AddSeconds(HpdSettleSeconds));
        if (_nextLpRetryUtc > nowUtc && _snapshot.State == "armed-idle" && !string.IsNullOrEmpty(_lastTransientLpErr))
            Consider(_nextLpRetryUtc);
        if (_nextEdidRetryUtc > nowUtc && !_edidHooked && !string.IsNullOrEmpty(_lastTransientEdidErr))
            Consider(_nextEdidRetryUtc);
        if (_nextHpdRetryUtc > nowUtc)
            Consider(_nextHpdRetryUtc);
        return best;
    }

    private void ResetStabilityTimers()
    {
        _wantLoopbackSinceUtc = null;
        _releaseLoopbackSinceUtc = null;
        _earcDipSinceUtc = null;
        _hpdCandidatePort = null;
        _hpdCandidateSinceUtc = null;
    }

    internal static bool IsSamsungHomeAppId(string? appId)
    {
        if (string.IsNullOrEmpty(appId)) return false;
        return string.Equals(appId, "com.samsung.tv.csfs", StringComparison.OrdinalIgnoreCase) ||
               appId.StartsWith("com.samsung.tv.home", StringComparison.OrdinalIgnoreCase) ||
               appId.StartsWith("com.samsung.tv.coba", StringComparison.OrdinalIgnoreCase) ||
               appId.StartsWith("com.samsung.tv.eden", StringComparison.OrdinalIgnoreCase) ||
               appId.StartsWith("com.samsung.tv.smarthub", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanPulseHpd(HdmiDiscoveryPlan? plan) =>
        plan != null && plan.Ok && plan.HasHpdToggleSym && plan.HasEarcPortGuard && plan.HasUtilGetInputPort;

    internal static bool DeleteEdidModuleWithRetry(IHdmiSysOps sys, out int lastErrno)
    {
        lastErrno = 0;
        if (!sys.IsModuleLoaded(KoHollower.ModNameEdid))
            return true;
        for (int attempt = 0; attempt < MaxRmmodAttempts; attempt++)
        {
            int rc = sys.DeleteModule(KoHollower.ModNameEdid, out lastErrno);
            if (rc == 0 || lastErrno == ERRNO_ENOENT || !sys.IsModuleLoaded(KoHollower.ModNameEdid))
                return true;
            if (lastErrno != ERRNO_EAGAIN && lastErrno != ERRNO_EBUSY)
                break;
            if (attempt + 1 < MaxRmmodAttempts)
                sys.SleepMs(RmmodRetryDelayMs);
        }
        return !sys.IsModuleLoaded(KoHollower.ModNameEdid);
    }

    private HdmiPassthroughSnapshot UpdateSnapshot(
        bool enabled,
        string state,
        string reason,
        bool loopbackActive,
        bool edidHooked,
        int? activePort,
        int? pmState,
        string vermagic,
        string failClosedReason)
    {
        var cur = _snapshot;
        if (cur.Enabled == enabled &&
            cur.LoopbackActive == loopbackActive &&
            cur.EdidHooked == edidHooked &&
            cur.ActivePort == activePort &&
            cur.PmState == pmState &&
            string.Equals(cur.State, state, StringComparison.Ordinal) &&
            string.Equals(cur.Reason, reason, StringComparison.Ordinal) &&
            string.Equals(cur.Vermagic, vermagic, StringComparison.Ordinal) &&
            string.Equals(cur.FailClosedReason, failClosedReason, StringComparison.Ordinal))
        {
            return cur;
        }
        _snapshot = new HdmiPassthroughSnapshot(
            Enabled: enabled,
            State: state,
            Reason: reason,
            LoopbackActive: loopbackActive,
            EdidHooked: edidHooked,
            ActivePort: activePort,
            PmState: pmState,
            Vermagic: vermagic,
            FailClosedReason: failClosedReason);
        return _snapshot;
    }

    private static string FormatStandbyReason(int? pmState) => pmState switch
    {
        null => "pm-unknown",
        0 => "standby(pm=0)",
        2 => "standby(pm=2)",
        3 => "standby(pm=3)",
        _ => $"standby(pm={pmState.Value})"
    };

    private static string FormatPortReason(int? activePort) =>
        (activePort.HasValue && activePort.Value >= 1 && activePort.Value <= 4)
            ? HdmiPortLabels[activePort.Value]
            : $"hdmi{activePort}";

    public HdmiPassthroughSnapshot Update(
        DspConfig cfg,
        AudioOutputState output,
        MuseSinkSnapshot sinks,
        string activePath,
        DateTime nowUtc,
        Action<HdmiPassthroughSnapshot>? onBeforeBlockingWork = null,
        Func<bool>? isStopping = null)
    {
        // Strict zero-overhead / zero-ring-0 fast path when opt-in feature is disabled and never active.
        // Intentionally decoupled from cfg.Enabled so pure HDMI-IN passthrough works without patching muse-server.
        if (!cfg.HdmiPassthrough)
        {
            if (!_everActive && !_edidHooked && !_loopbackActive)
            {
                _snapshot = HdmiPassthroughSnapshot.Disabled;
                return _snapshot;
            }
            if (onBeforeBlockingWork != null)
            {
                var preRestore = UpdateSnapshot(
                    enabled: false, state: "restoring", reason: "unloading-hdmi",
                    loopbackActive: _loopbackActive, edidHooked: _edidHooked,
                    activePort: _snapshot.ActivePort, pmState: _snapshot.PmState,
                    vermagic: _plan?.Vermagic ?? "", failClosedReason: "");
                onBeforeBlockingWork(preRestore);
            }
            RestoreAll();
            _plan = null;
            _videoDev = null;
            _sdpGetPath = "";
            _sdpPutPath = "";
            _preflightAttempted = false;
            _failClosedReason = "";
            _needWakeHmonCleanup = false;
            _awakeSinceUtc = null;
            _lastHpdPulseUtc = null;
            ResetStabilityTimers();
            _nextEdidRetryUtc = DateTime.MinValue;
            _lastTransientEdidErr = "";
            _lastTransientLpErr = "";
            _nextLpRetryUtc = DateTime.MinValue;
            _everActive = false;
            _snapshot = HdmiPassthroughSnapshot.Disabled;
            return _snapshot;
        }

        _everActive = true;

        // 1. One-time fail-closed preflight
        if (!_preflightAttempted)
        {
            if (isStopping != null && isStopping())
                return _snapshot;
            // [H2]: Flush status.json with new configFingerprint BEFORE potentially blocking discovery
            // so index.js waitHelperSync (1.2 s) resolves immediately instead of timing out!
            if (onBeforeBlockingWork != null)
            {
                var preSnap = UpdateSnapshot(
                    enabled: true, state: "starting", reason: "discovering",
                    loopbackActive: _loopbackActive, edidHooked: _edidHooked,
                    activePort: null, pmState: null, vermagic: "", failClosedReason: "");
                onBeforeBlockingWork(preSnap);
            }
            _preflightAttempted = true;
            _plan = _sys.RunDiscovery();
            if (!_plan.Ok)
            {
                _failClosedReason = string.IsNullOrEmpty(_plan.FailClosedReason) ? "discovery-failed" : _plan.FailClosedReason;
            }
            else
            {
                _videoDev = _sys.FindHdmiSwitchVideoDevice();
                if (string.IsNullOrEmpty(_videoDev))
                    _failClosedReason = "hdmi-switch-video-dev-missing";
                else if (!_sys.TryGetSdpHdmiPmPaths(out _sdpGetPath, out _sdpPutPath))
                    _failClosedReason = "sdp-hdmi-pm-sysfs-missing";
                else
                    _sys.PersistPlan(_plan);
            }
        }

        if (!string.IsNullOrEmpty(_failClosedReason) || _plan == null || !_plan.Ok)
        {
            return UpdateSnapshot(
                enabled: true,
                state: "preflight-blocked",
                reason: _failClosedReason,
                loopbackActive: false,
                edidHooked: _edidHooked,
                activePort: null,
                pmState: null,
                vermagic: _plan?.Vermagic ?? "",
                failClosedReason: _failClosedReason);
        }

        // 2. Read power state (zero-fork libvconf); [CM2]: defer GetSourceType() until pmState==1 && (eARC or active loopback)!
        int? pmState = _sys.GetPmState();
        int? activePort = null;
        int? ReadActivePort()
        {
            int? srcType = _sys.GetSourceType();
            return (srcType.HasValue && srcType.Value >= 13 && srcType.Value <= 16)
                ? (srcType.Value - 12) // 13..16 -> HDMI 1..4
                : (int?)null;
        }

        // 3. Standby guard: NEVER touch HDMI MMIO registers or sdp-hdmi/get while pmState != 1!
        //    Writing HMON/DMAC registers when sdp_dp_main is clock-gated risks a bus error / MICOM WDC reboot.
        //    Instead, perform a one-shot ZERO-MMIO RAM-only clear of is_enable_earc_loopback=0 under
        //    state_machine_thread_sem so loopbackActive drops cleanly to false immediately on standby, and
        //    schedule one HMON/CLKMUX reset on wake (pmState == 1) via _needWakeHmonCleanup.
        if (pmState != 1)
        {
            _awakeSinceUtc = null;
            _lastHpdPulseUtc = null;
            ResetStabilityTimers();
            _nextEdidRetryUtc = DateTime.MinValue;
            _lastTransientEdidErr = "";
            _lastTransientLpErr = "";
            if (_loopbackActive)
            {
                if (nowUtc >= _nextLpRetryUtc)
                {
                    string? ramErr = ClearLoopbackRamOnly();
                    if (string.IsNullOrEmpty(ramErr))
                    {
                        _needWakeHmonCleanup = true;
                        _nextLpRetryUtc = DateTime.MinValue;
                    }
                    else
                    {
                        _nextLpRetryUtc = nowUtc.AddSeconds(TransientRetryCooldownSeconds);
                    }
                }
            }
            else
            {
                _nextLpRetryUtc = DateTime.MinValue;
            }
            return UpdateSnapshot(
                enabled: true,
                state: "standby-wait",
                reason: FormatStandbyReason(pmState),
                loopbackActive: _loopbackActive,
                edidHooked: _edidHooked,
                activePort: null,
                pmState: pmState,
                vermagic: _plan.Vermagic,
                failClosedReason: "");
        }

        // 4. 10-second wake stabilization window
        _awakeSinceUtc ??= nowUtc;
        double awakeSec = (nowUtc - _awakeSinceUtc.Value).TotalSeconds;
        if (awakeSec < WakeSettleSeconds)
        {
            _lastHpdPulseUtc = null;
            ResetStabilityTimers();
            if (_loopbackActive || _needWakeHmonCleanup)
            {
                activePort = ReadActivePort();
                string? wakeErr = SetLoopback(false, activePort);
                if (string.IsNullOrEmpty(wakeErr))
                    _needWakeHmonCleanup = false;
            }
            return UpdateSnapshot(
                enabled: true,
                state: "standby-wait",
                reason: "wake-settle",
                loopbackActive: _loopbackActive,
                edidHooked: _edidHooked,
                activePort: activePort,
                pmState: pmState,
                vermagic: _plan.Vermagic,
                failClosedReason: "");
        }

        // 5. Output gate: strictly require eARC output (never arm on TV speakers / BT / Optical).
        //    When SpeakerSelection==2 ("hdmi") transiently loses earcOn during HDMI/CEC/resolution renegotiation
        //    (e.g. Apple TV 4K Connection Test or PS5 Pro 4K60/120/HDR/VRR switches, typically 2-5 s),
        //    hold loopback for EarcTransientDipHoldSeconds (8.0 s) so AUD_CHG_REACQ_STATE never ping-pongs.
        //    Explicit switch to TV Speakers / Optical / BT / Q-Symphony still releases immediately (0 ms).
        string outSummary = output.Summary();
        bool isEarc = string.Equals(outSummary, "earc", StringComparison.Ordinal);
        if (!isEarc)
        {
            _wantLoopbackSinceUtc = null;
            _releaseLoopbackSinceUtc = null;
            _hpdCandidatePort = null;
            _hpdCandidateSinceUtc = null;
            if (_loopbackActive)
            {
                bool transientEarcDip = string.Equals(outSummary, "hdmi", StringComparison.Ordinal);
                if (transientEarcDip)
                {
                    _earcDipSinceUtc ??= nowUtc;
                    if ((nowUtc - _earcDipSinceUtc.Value).TotalSeconds >= EarcTransientDipHoldSeconds)
                    {
                        activePort = ReadActivePort();
                        SetLoopback(false, activePort);
                        _earcDipSinceUtc = null;
                    }
                }
                else
                {
                    _earcDipSinceUtc = null;
                    activePort = ReadActivePort();
                    SetLoopback(false, activePort);
                }
            }
            else
            {
                _earcDipSinceUtc = null;
            }
            if (_edidHooked && !cfg.HdmiPassthroughEdid)
                UninstallEdidHook(pmState: 1, activePort: null);
            return UpdateSnapshot(
                enabled: true,
                state: "standby-wait",
                reason: "waiting-earc",
                loopbackActive: _loopbackActive,
                edidHooked: _edidHooked,
                activePort: activePort,
                pmState: pmState,
                vermagic: _plan.Vermagic,
                failClosedReason: "");
        }
        _earcDipSinceUtc = null;
        activePort = ReadActivePort();
        string? fgApp = activePort.HasValue ? _sys.GetFullscreenAppId() : null;
        string? partialApp = activePort.HasValue ? _sys.GetPartialAppId() : null;
        bool homeFullShown = IsSamsungHomeAppId(fgApp) || IsSamsungHomeAppId(partialApp);
        bool fgIsOtherApp = !string.IsNullOrEmpty(fgApp) &&
                            !IsSamsungHomeAppId(fgApp) &&
                            !string.Equals(fgApp, TvViewerAppId, StringComparison.OrdinalIgnoreCase);
        bool hdmiAudioRouteActive = !output.HasMainOutSourceTelemetry || output.IsHdmiMainOutSource;
        bool isHdmiViewing = activePort.HasValue && !homeFullShown && !fgIsOtherApp && hdmiAudioRouteActive;

        // [H2]: Do not begin new blocking EDID/HPD/loopback activation once shutdown (SIGTERM) has been signaled.
        if (isStopping != null && isStopping())
            return _snapshot;

        // 6. Manage resident vab_edid hook (when eARC active & settled).
        //    Only inline-pulse HPD during install if the user is actively viewing that HDMI input (never on Home Screen!).
        int? hpdPortForInstall = isHdmiViewing ? activePort : null;
        if (cfg.HdmiPassthroughEdid && !_edidHooked)
        {
            if (nowUtc >= _nextEdidRetryUtc)
            {
                if (onBeforeBlockingWork != null)
                {
                    var armSnap = UpdateSnapshot(
                        enabled: true, state: "starting", reason: "arming-edid",
                        loopbackActive: _loopbackActive, edidHooked: false,
                        activePort: activePort, pmState: pmState,
                        vermagic: _plan.Vermagic, failClosedReason: "");
                    onBeforeBlockingWork(armSnap);
                }
                string? hookErr = InstallEdidHook(hpdPortForInstall, nowUtc);
                if (!string.IsNullOrEmpty(hookErr))
                {
                    if (string.Equals(hookErr, "edid-lock-timeout", StringComparison.Ordinal))
                    {
                        // Transient cross-shard lock contention with vetro-lldv-bridge: retry cleanly after cooldown
                        _lastTransientEdidErr = hookErr;
                        _nextEdidRetryUtc = nowUtc.AddSeconds(TransientRetryCooldownSeconds);
                        return UpdateSnapshot(
                            enabled: true,
                            state: "standby-wait",
                            reason: hookErr,
                            loopbackActive: _loopbackActive,
                            edidHooked: false,
                            activePort: activePort,
                            pmState: pmState,
                            vermagic: _plan.Vermagic,
                            failClosedReason: "");
                    }
                    _failClosedReason = hookErr;
                    return UpdateSnapshot(
                        enabled: true,
                        state: "preflight-blocked",
                        reason: hookErr,
                        loopbackActive: _loopbackActive,
                        edidHooked: false,
                        activePort: activePort,
                        pmState: pmState,
                        vermagic: _plan.Vermagic,
                        failClosedReason: hookErr);
                }
                _lastTransientEdidErr = "";
                _nextEdidRetryUtc = DateTime.MinValue;
            }
            else if (!string.IsNullOrEmpty(_lastTransientEdidErr))
            {
                return UpdateSnapshot(
                    enabled: true,
                    state: "standby-wait",
                    reason: _lastTransientEdidErr,
                    loopbackActive: _loopbackActive,
                    edidHooked: false,
                    activePort: activePort,
                    pmState: pmState,
                    vermagic: _plan.Vermagic,
                    failClosedReason: "");
            }
        }
        else if (!cfg.HdmiPassthroughEdid && _edidHooked)
        {
            _lastTransientEdidErr = "";
            _nextEdidRetryUtc = DateTime.MinValue;
            if (onBeforeBlockingWork != null)
            {
                var disarmSnap = UpdateSnapshot(
                    enabled: true, state: "starting", reason: "restoring-edid",
                    loopbackActive: _loopbackActive, edidHooked: _edidHooked,
                    activePort: activePort, pmState: pmState,
                    vermagic: _plan.Vermagic, failClosedReason: "");
                onBeforeBlockingWork(disarmSnap);
            }
            UninstallEdidHook(pmState: 1, activePort: hpdPortForInstall);
        }

        if (isStopping != null && isStopping())
            return _snapshot;

        // 6b. Per-port one-time auto-HPD on first settled viewing of each HDMI port after EDID hook install/reload
        //     (e.g. enabled while on Home Screen or a TV app, then user later switches to PS5/Apple TV/Shield).
        //     Wait HpdSettleSeconds (2.0 s) of continuous HDMI viewing so CEC auto-switch & wake settle first!
        //     vab_hpd translates logical -> physical port via Util_GetInputPort and checks live physical
        //     earc_tx_info.earc_port_on_board in ring 0 (returning -EACCES on the eARC port without pulsing).
        if (_edidHooked && cfg.HdmiPassthroughEdid && isHdmiViewing && activePort.HasValue && !_hpdRefreshedPorts.Contains(activePort.Value))
        {
            if (CanPulseHpd(_plan))
            {
                if (_hpdCandidatePort != activePort.Value)
                {
                    _hpdCandidatePort = activePort.Value;
                    _hpdCandidateSinceUtc = nowUtc;
                }
                bool hpdSettled = _hpdCandidateSinceUtc.HasValue &&
                    (nowUtc - _hpdCandidateSinceUtc.Value).TotalSeconds >= HpdSettleSeconds;
                if (hpdSettled && nowUtc >= _nextHpdRetryUtc)
                {
                    if (TriggerGuardedHpdPulse(activePort.Value, out int hpdErrno, out bool hpdPulsed))
                    {
                        if (hpdPulsed)
                            _lastHpdPulseUtc = nowUtc;
                        _hpdRefreshedPorts.Add(activePort.Value);
                        _hpdRetryCounts.Remove(activePort.Value);
                        _nextHpdRetryUtc = DateTime.MinValue;
                        _hpdCandidatePort = null;
                        _hpdCandidateSinceUtc = null;
                    }
                    else
                    {
                        string? fatalHpd = ClassifyFatalHpdErrno(hpdErrno);
                        if (!string.IsNullOrEmpty(fatalHpd))
                        {
                            _failClosedReason = fatalHpd;
                            return UpdateSnapshot(
                                enabled: true,
                                state: "preflight-blocked",
                                reason: _failClosedReason,
                                loopbackActive: _loopbackActive,
                                edidHooked: _edidHooked,
                                activePort: activePort,
                                pmState: pmState,
                                vermagic: _plan.Vermagic,
                                failClosedReason: _failClosedReason);
                        }
                        int tries = _hpdRetryCounts.TryGetValue(activePort.Value, out int prev) ? prev + 1 : 1;
                        if (tries >= MaxTransientHpdRetriesPerPort)
                        {
                            _hpdRefreshedPorts.Add(activePort.Value);
                            _hpdRetryCounts.Remove(activePort.Value);
                            _nextHpdRetryUtc = DateTime.MinValue;
                            _hpdCandidatePort = null;
                            _hpdCandidateSinceUtc = null;
                        }
                        else
                        {
                            _hpdRetryCounts[activePort.Value] = tries;
                            _nextHpdRetryUtc = nowUtc.AddSeconds(TransientRetryCooldownSeconds);
                        }
                    }
                }
            }
            else
            {
                _hpdRefreshedPorts.Add(activePort.Value);
                _hpdCandidatePort = null;
                _hpdCandidateSinceUtc = null;
            }
        }
        else
        {
            _hpdCandidatePort = null;
            _hpdCandidateSinceUtc = null;
        }

        // 7. Loopback coordination with Layer-0A muse-server, Home Screen / Smart Hub & active TV app audio.
        //    - Require BOTH active HDMI source_type (13..16) AND HDMI ALSA main out source (2/3/8 / "HDMI*") so
        //      returning to Samsung Home Screen (where source_type stays sticky at 16 while main out source drops
        //      to None / MULTIMEDIA DEC0) cleanly disengages loopback!
        //    - Engage after LoopbackEngageSettleSeconds (1.5 s) so wake/CEC/input-switch completes uninterrupted.
        //    - Disengage IMMEDIATELY (0 ms) when internal TV app audio starts (!tvAudioIdle), and after
        //      LoopbackReleaseDebounceSeconds (1.5 s) on non-HDMI route changes so transient HDR/mode blips don't flicker.
        bool tvAudioIdle = !sinks.MmpcmOpen && !sinks.HwComprOpen &&
                           string.Equals(activePath, "idle", StringComparison.Ordinal);
        bool wantLoopback = isHdmiViewing && tvAudioIdle;
        bool settlingLoopback = false;

        if (wantLoopback)
        {
            _releaseLoopbackSinceUtc = null;
            if (!_loopbackActive)
            {
                if (isStopping != null && isStopping())
                    return _snapshot;
                _wantLoopbackSinceUtc ??= nowUtc;
                bool settleDone = (nowUtc - _wantLoopbackSinceUtc.Value).TotalSeconds >= LoopbackEngageSettleSeconds;
                bool postHpdDone = !_lastHpdPulseUtc.HasValue ||
                                   (nowUtc - _lastHpdPulseUtc.Value).TotalSeconds >= HpdPostSettleSeconds;
                if (!settleDone || !postHpdDone)
                {
                    settlingLoopback = true;
                }
                else if (nowUtc >= _nextLpRetryUtc)
                {
                    string? lpErr = SetLoopback(true, activePort);
                    if (!string.IsNullOrEmpty(lpErr))
                    {
                        if (IsFatalLoopbackError(lpErr))
                        {
                            _failClosedReason = lpErr;
                            return UpdateSnapshot(
                                enabled: true,
                                state: "preflight-blocked",
                                reason: lpErr,
                                loopbackActive: false,
                                edidHooked: _edidHooked,
                                activePort: activePort,
                                pmState: pmState,
                                vermagic: _plan.Vermagic,
                                failClosedReason: lpErr);
                        }
                        _lastTransientLpErr = lpErr;
                        _nextLpRetryUtc = nowUtc.AddSeconds(TransientRetryCooldownSeconds);
                    }
                    else
                    {
                        _lastTransientLpErr = "";
                        _nextLpRetryUtc = DateTime.MinValue;
                        _wantLoopbackSinceUtc = null;
                    }
                }
            }
            else
            {
                _wantLoopbackSinceUtc = null;
            }
        }
        else
        {
            _wantLoopbackSinceUtc = null;
            _lastTransientLpErr = "";
            _nextLpRetryUtc = DateTime.MinValue;
            if (_loopbackActive)
            {
                if (!tvAudioIdle)
                {
                    // Internal TV app audio (Stremio/Plex/PlusPlayer/mmpcm): immediate 0 ms release!
                    _releaseLoopbackSinceUtc = null;
                    SetLoopback(false, activePort);
                }
                else
                {
                    _releaseLoopbackSinceUtc ??= nowUtc;
                    if ((nowUtc - _releaseLoopbackSinceUtc.Value).TotalSeconds >= LoopbackReleaseDebounceSeconds)
                    {
                        _releaseLoopbackSinceUtc = null;
                        SetLoopback(false, activePort);
                    }
                }
            }
            else
            {
                _releaseLoopbackSinceUtc = null;
            }
        }

        string curState = _loopbackActive ? "loopback-active" : "armed-idle";
        string curReason = _loopbackActive
            ? FormatPortReason(activePort)
            : (!activePort.HasValue
                ? "tv-app-source"
                : (!tvAudioIdle
                    ? $"tv-audio-{activePath}"
                    : (homeFullShown
                        ? "home-screen"
                        : (fgIsOtherApp
                            ? "tv-app-foreground"
                            : (!hdmiAudioRouteActive
                                ? "non-hdmi-audio"
                                : (settlingLoopback
                                    ? "hdmi-settling"
                                    : (!string.IsNullOrEmpty(_lastTransientLpErr) ? _lastTransientLpErr : "idle")))))));

        return UpdateSnapshot(
            enabled: true,
            state: curState,
            reason: curReason,
            loopbackActive: _loopbackActive,
            edidHooked: _edidHooked,
            activePort: isHdmiViewing ? activePort : null,
            pmState: pmState,
            vermagic: _plan.Vermagic,
            failClosedReason: "");
    }

    private string? InstallEdidHook(int? activePort, DateTime nowUtc)
    {
        if (_plan == null || !_plan.Ok) return "no-plan";
        if (_sys.IsModuleLoaded(KoHollower.ModNameEdid))
        {
            _edidHooked = true;
            _sys.PersistStateFile(_edidHooked, _loopbackActive, activePort);
            return null;
        }
        if (!_sys.TryAcquireEdidLock(CrossShardLock.DefaultTimeoutMs, out IDisposable? edidLock, out string lockErr))
            return string.IsNullOrEmpty(lockErr) ? "edid-lock-timeout" : lockErr;
        using (edidLock)
        {
            byte[] ko = KoHollower.BuildEdidModule(_plan);
            int rc = _sys.FinitModule(KoHollower.ModNameEdid, ko, out int errno);
            if (rc != 0 && errno != ERRNO_EEXIST)
            {
                if (errno == ERRNO_ENODEV) return "one-connect-unsupported";
                if (errno == ERRNO_EINVAL) return "edid-guard-mismatch";
                if (errno == ERRNO_ERANGE) return "edid-bl-out-of-range";
                return $"edid-insmod-failed(errno={errno})";
            }
            _edidHooked = true;
            ResetHpdTracking();
            _sys.PersistStateFile(_edidHooked, _loopbackActive, activePort);
            bool reloadOk = TriggerGuardedEdidReload(activePort, out bool hpdHandled, out bool hpdPulsed, lockAlreadyHeld: true);
            if (activePort.HasValue && (reloadOk || hpdPulsed))
                _lastHpdPulseUtc = nowUtc;
            if (activePort.HasValue && hpdHandled)
                _hpdRefreshedPorts.Add(activePort.Value);
            return null;
        }
    }

    private void ResetHpdTracking()
    {
        _hpdRefreshedPorts.Clear();
        _hpdRetryCounts.Clear();
        _nextHpdRetryUtc = DateTime.MinValue;
    }

    private static string? ClassifyFatalHpdErrno(int errno) => errno switch
    {
        ERRNO_ENODEV  => "one-connect-unsupported",
        ERRNO_EINVAL  => "hpd-guard-mismatch",
        ERRNO_EPERM   => "hpd-perm-denied",
        ERRNO_ENOEXEC => "hpd-exec-format-error",
        ERRNO_ENOSYS  => "hpd-syscall-unsupported",
        _ => null
    };

    private void UninstallEdidHook(int? pmState, int? activePort)
    {
        // Best-effort cross-shard lock so rmmod + DATA_RELOAD + HPD stay serialized with vetro-lldv-bridge
        // without ever blocking disable/teardown indefinitely if a peer were wedged.
        _ = _sys.TryAcquireEdidLock(CrossShardLock.RestoreTimeoutMs, out IDisposable? edidLock, out _);
        using (edidLock)
        {
            DeleteEdidModuleWithRetry(_sys, out _);
            _edidHooked = _sys.IsModuleLoaded(KoHollower.ModNameEdid);
            ResetHpdTracking();
            if (_edidHooked || _loopbackActive)
                _sys.PersistStateFile(_edidHooked, _loopbackActive, activePort);
            else
                _sys.DeleteStateFileAndKmodDir();

            if (!_edidHooked && pmState == 1)
                TriggerGuardedEdidReload(activePort, out _, lockAlreadyHeld: true);
        }
    }

    private static int? SourceTypeToPort(int? srcType) =>
        (srcType.HasValue && srcType.Value >= 13 && srcType.Value <= 16) ? (srcType.Value - 12) : (int?)null;

    private static bool IsFatalLoopbackError(string err) =>
        err == "one-connect-unsupported" ||
        err == "lp-guard-mismatch" ||
        err == "lp-perm-denied" ||
        err == "lp-exec-format-error" ||
        err == "lp-syscall-unsupported";

    private string? SetLoopback(bool enable, int? activePort)
    {
        if (_plan == null || !_plan.Ok) return "no-plan";
        // Strictly require awake power state + sdp-hdmi runtime PM refcount around vab_lp MMIO writes
        if (_sys.GetPmState() != 1) return "pm-not-awake";
        if (string.IsNullOrEmpty(_sdpGetPath) || string.IsNullOrEmpty(_sdpPutPath))
            return "sdp-hdmi-pm-sysfs-missing";

        byte[] ko = KoHollower.BuildLoopbackModule(_plan, enable);
        if (!_sys.WriteSysfsOne(_sdpGetPath))
            return "sdp-hdmi-pm-get-failed";

        int rc;
        int errno;
        try
        {
            rc = _sys.FinitModule(KoHollower.ModNameLp, ko, out errno);
        }
        finally
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (_sys.WriteSysfsOne(_sdpPutPath)) break;
                _sys.SleepMs(50);
            }
        }

        // One-shot vab_lp returns -ENOENT (-2) on success so it never stays resident!
        if (rc == 0 || errno == ERRNO_ENOENT)
        {
            _loopbackActive = enable;
            if (_edidHooked || _loopbackActive)
                _sys.PersistStateFile(_edidHooked, _loopbackActive, activePort);
            else
                _sys.DeleteStateFileAndKmodDir();
            return null;
        }
        if (errno == ERRNO_ENODEV) return "one-connect-unsupported";
        if (errno == ERRNO_EINVAL) return "lp-guard-mismatch";
        if (errno == ERRNO_EBUSY)  return "earc-sm-halted";
        if (errno == ERRNO_EPERM || errno == ERRNO_EACCES) return "lp-perm-denied";
        if (errno == ERRNO_ENOEXEC) return "lp-exec-format-error";
        if (errno == ERRNO_ENOSYS) return "lp-syscall-unsupported";
        return $"lp-insmod-failed(errno={errno})";
    }

    // Standby-safe ZERO-MMIO RAM-only loopback clear (no sdp-hdmi/get, no fn_hmon, no fn_set_state).
    // Clears kernel RAM is_enable_earc_loopback=0 under state_machine_thread_sem so standby cleanly reports loopback=false.
    private string? ClearLoopbackRamOnly()
    {
        if (_plan == null || !_plan.Ok) return "no-plan";
        byte[] ko = KoHollower.BuildLoopbackModule(_plan, enable: false, ramOnly: true);
        int rc = _sys.FinitModule(KoHollower.ModNameLp, ko, out int errno);
        if (rc == 0 || errno == ERRNO_ENOENT)
        {
            _loopbackActive = false;
            if (_edidHooked)
                _sys.PersistStateFile(_edidHooked, false, null);
            else
                _sys.DeleteStateFileAndKmodDir();
            return null;
        }
        return $"lp-ram-clear-failed(errno={errno})";
    }

    // Guarded one-shot HPD pulse (HpdPulseMs = 850 ms) for a single HDMI port (1..4) inside cross-shard flock + sdp-hdmi/get..put.
    // Returns true if HPD pulsed (-ENOENT / 0) OR port was dynamically identified as earc_port_on_board (-EACCES).
    internal bool TriggerGuardedHpdPulse(int port, out int errno) =>
        TriggerGuardedHpdPulse(port, out errno, out _);

    internal bool TriggerGuardedHpdPulse(int port, out int errno, out bool hpdPulsed)
    {
        errno = 0;
        hpdPulsed = false;
        if (!CanPulseHpd(_plan) || port < 1 || port > 4)
            return false;
        if (string.IsNullOrEmpty(_sdpGetPath) || string.IsNullOrEmpty(_sdpPutPath))
            return false;
        if (_sys.GetPmState() != 1)
            return false;

        if (!_sys.TryAcquireEdidLock(CrossShardLock.DefaultTimeoutMs, out IDisposable? edidLock, out _))
        {
            errno = ERRNO_EBUSY;
            return false;
        }
        using (edidLock)
        {
            if (!_sys.WriteSysfsOne(_sdpGetPath))
                return false;
            try
            {
                byte[] hpdKo = KoHollower.BuildHpdModule(_plan!, port - 1, HpdPulseMs);
                int rc = _sys.FinitModule(KoHollower.ModNameHpd, hpdKo, out errno);
                hpdPulsed = rc == 0 || errno == ERRNO_ENOENT;
                return hpdPulsed || errno == ERRNO_EACCES;
            }
            finally
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (_sys.WriteSysfsOne(_sdpPutPath)) break;
                    _sys.SleepMs(50);
                }
            }
        }
    }

    // Strict try/finally around cross-shard flock + sdp-hdmi/get .. VIDIOC_S_CTRL DATA_RELOAD .. HPD pulse .. sdp-hdmi/put
    // Prevents any sdp-hdmi power refcount leak (which would cause SIGBUS / MICOM WDC reboot in standby!)
    internal bool TriggerGuardedEdidReload(int? activePort) => TriggerGuardedEdidReload(activePort, out _, out _, lockAlreadyHeld: false);

    internal bool TriggerGuardedEdidReload(int? activePort, out bool hpdHandled, bool lockAlreadyHeld = false) =>
        TriggerGuardedEdidReload(activePort, out hpdHandled, out _, lockAlreadyHeld);

    internal bool TriggerGuardedEdidReload(int? activePort, out bool hpdHandled, out bool hpdPulsed, bool lockAlreadyHeld = false)
    {
        hpdHandled = false;
        hpdPulsed = false;
        if (string.IsNullOrEmpty(_videoDev) || string.IsNullOrEmpty(_sdpGetPath) || string.IsNullOrEmpty(_sdpPutPath))
            return false;
        if (_sys.GetPmState() != 1)
            return false;

        IDisposable? edidLock = null;
        if (!lockAlreadyHeld && !_sys.TryAcquireEdidLock(CrossShardLock.DefaultTimeoutMs, out edidLock, out _))
            return false;
        using (edidLock)
        {
            bool acquired = _sys.WriteSysfsOne(_sdpGetPath);
            if (!acquired) return false;
            try
            {
                bool ioctlOk = _sys.IoctlEdidDataReload(_videoDev, out _);
                if (ioctlOk)
                {
                    _sys.SleepMs(EdidReloadSettleMs);
                }
                if (ioctlOk && _plan != null && _plan.Ok && activePort.HasValue)
                {
                    if (!CanPulseHpd(_plan))
                    {
                        hpdHandled = true;
                    }
                    else
                    {
                        int portIdx = activePort.Value - 1;
                        if (portIdx >= 0 && portIdx <= 3)
                        {
                            byte[] hpdKo = KoHollower.BuildHpdModule(_plan, portIdx, HpdPulseMs);
                            int rc = _sys.FinitModule(KoHollower.ModNameHpd, hpdKo, out int hpdErrno);
                            hpdPulsed = rc == 0 || hpdErrno == ERRNO_ENOENT;
                            hpdHandled = hpdPulsed || hpdErrno == ERRNO_EACCES;
                        }
                    }
                }
                return ioctlOk;
            }
            finally
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (_sys.WriteSysfsOne(_sdpPutPath)) break;
                    _sys.SleepMs(50);
                }
            }
        }
    }

    public bool RestoreAll(int? prePmState = null, int? preSrcType = null)
    {
        // [H6]: True zero-cost Idle-OFF teardown (0 /proc/modules reads, 0 filesystem ops when never active).
        if (!_everActive && !_edidHooked && !_loopbackActive)
        {
            _snapshot = HdmiPassthroughSnapshot.Disabled;
            return true;
        }

        bool ok = true;
        int? pmState = prePmState ?? _sys.GetPmState();
        int? liveSrc = preSrcType ?? _sys.GetSourceType();
        int? activePort = liveSrc.HasValue ? SourceTypeToPort(liveSrc) : _snapshot.ActivePort;

        if (_loopbackActive)
        {
            if (pmState == 1)
            {
                string? err = SetLoopback(false, activePort);
                if (!string.IsNullOrEmpty(err)) ok = false;
            }
            else
            {
                // TV is in standby; use zero-MMIO RAM-only clear so is_enable_earc_loopback returns to 0 safely.
                _ = ClearLoopbackRamOnly();
                _loopbackActive = false;
            }
        }
        _needWakeHmonCleanup = false;
        _lastHpdPulseUtc = null;

        if (_edidHooked || _sys.IsModuleLoaded(KoHollower.ModNameEdid))
        {
            _ = _sys.TryAcquireEdidLock(CrossShardLock.RestoreTimeoutMs, out IDisposable? edidLock, out _);
            using (edidLock)
            {
                DeleteEdidModuleWithRetry(_sys, out _);
                _edidHooked = _sys.IsModuleLoaded(KoHollower.ModNameEdid);
                if (_edidHooked) ok = false;
                else if (pmState == 1) TriggerGuardedEdidReload(activePort, out _, lockAlreadyHeld: true);
            }
        }

        ResetHpdTracking();
        ResetStabilityTimers();
        _sys.DeleteStateFileAndKmodDir();
        _snapshot = HdmiPassthroughSnapshot.Disabled;
        return ok;
    }

    // Emergency restore entry point for `--restore-only` (zero-cost no-op if feature was never used)
    public static bool RestoreFromDiskStateIfNeeded(IHdmiSysOps? sysOverride = null)
    {
        var sys = sysOverride ?? new LinuxHdmiSysOps();
        bool modLoaded = sys.IsModuleLoaded(KoHollower.ModNameEdid);
        bool stateFileExists = sys.TryReadPersistedState(out _, out bool wasLoopback, out int? savedPort);
        if (!modLoaded && !stateFileExists)
            return true;

        bool ok = true;
        int? pmState = sys.GetPmState();
        bool hasPmPaths = sys.TryGetSdpHdmiPmPaths(out string getP, out string putP);
        HdmiDiscoveryPlan? plan = null;

        if (wasLoopback && pmState == 1)
        {
            // [H2]: Use validated RAM-only cached plan first so --restore-only avoids re-parsing 3 .ko files!
            plan = sys.TryLoadPersistedPlan() ?? sys.RunDiscovery();
            if (!plan.Ok)
            {
                ok = false;
            }
            else if (!hasPmPaths || !sys.WriteSysfsOne(getP))
            {
                ok = false;
            }
            else
            {
                try
                {
                    byte[] lpOff = KoHollower.BuildLoopbackModule(plan, enable: false);
                    int rc = sys.FinitModule(KoHollower.ModNameLp, lpOff, out int errno);
                    if (rc != 0 && errno != ERRNO_ENOENT) ok = false;
                }
                finally
                {
                    for (int a = 0; a < 3; a++) { if (sys.WriteSysfsOne(putP)) break; sys.SleepMs(50); }
                }
            }
        }
        else if (wasLoopback && pmState != 1)
        {
            plan = sys.TryLoadPersistedPlan();
            if (plan != null && plan.Ok)
            {
                byte[] lpRamOff = KoHollower.BuildLoopbackModule(plan, enable: false, ramOnly: true);
                sys.FinitModule(KoHollower.ModNameLp, lpRamOff, out _);
            }
        }

        if (modLoaded)
        {
            _ = sys.TryAcquireEdidLock(CrossShardLock.RestoreTimeoutMs, out IDisposable? edidLock, out _);
            using (edidLock)
            {
                DeleteEdidModuleWithRetry(sys, out _);
                if (sys.IsModuleLoaded(KoHollower.ModNameEdid)) ok = false;
                else if (pmState == 1)
                {
                    string? vid = sys.FindHdmiSwitchVideoDevice();
                    int? liveSrc = sys.GetSourceType();
                    int? activePort = liveSrc.HasValue ? SourceTypeToPort(liveSrc) : savedPort;
                    if (!string.IsNullOrEmpty(vid) && hasPmPaths && sys.WriteSysfsOne(getP))
                    {
                        try
                        {
                            bool ioctlOk = sys.IoctlEdidDataReload(vid, out _);
                            // [H2]: Always hold sdp-hdmi/get across EdidReloadSettleMs (600 ms) so EdidTask finishes
                            // stock WriteEDID before HPD pulse or sdp-hdmi/put!
                            if (ioctlOk)
                            {
                                sys.SleepMs(EdidReloadSettleMs);
                            }
                            if (ioctlOk && activePort.HasValue)
                            {
                                plan ??= sys.TryLoadPersistedPlan() ?? sys.RunDiscovery();
                                int portIdx = activePort.Value - 1;
                                if (CanPulseHpd(plan) && portIdx >= 0 && portIdx <= 3)
                                {
                                    byte[] hpdKo = KoHollower.BuildHpdModule(plan!, portIdx, HpdPulseMs);
                                    sys.FinitModule(KoHollower.ModNameHpd, hpdKo, out _);
                                }
                            }
                        }
                        finally
                        {
                            for (int a = 0; a < 3; a++) { if (sys.WriteSysfsOne(putP)) break; sys.SleepMs(50); }
                        }
                    }
                }
            }
        }

        sys.DeleteStateFileAndKmodDir();
        return ok;
    }
}
