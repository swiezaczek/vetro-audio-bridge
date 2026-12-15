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
    bool IsModuleLoaded(string modName);
    int FinitModule(string modName, byte[] koBytes, out int errno);
    int DeleteModule(string modName, out int errno);
    bool WriteSysfsOne(string path);
    bool IoctlEdidDataReload(string videoDevPath, out int errno);
    void SleepMs(int ms);
    void PersistStateFile(bool edidHooked, bool loopbackActive, int? activePort);
    bool TryReadPersistedState(out bool edidHooked, out bool loopbackActive, out int? activePort);
    void DeleteStateFileAndKmodDir();
}

internal sealed unsafe class LinuxHdmiSysOps : IHdmiSysOps
{
    public const string StateFilePath = "/tmp/vetro-audio-bridge/hdmi-state.json";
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
        return HdmiKernelDiscovery.DiscoverFromFiles(paths.CmacPath, paths.SdpHdmiPath, paths.SwitchApiPath, paths.EdidDir);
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

    public bool IsModuleLoaded(string modName) => IsKernelModuleLoaded(modName);

    public static bool IsKernelModuleLoaded(string modName)
    {
        if (!Compat.IsLinux() || string.IsNullOrEmpty(modName)) return false;
        try
        {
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

    public void DeleteStateFileAndKmodDir()
    {
        try { if (File.Exists(StateFilePath)) File.Delete(StateFilePath); } catch { }
        try { if (Directory.Exists(KmodStageDir)) Directory.Delete(KmodStageDir, true); } catch { }
    }
}

internal sealed class HdmiPassthroughController
{
    public const double WakeSettleSeconds = 10.0;
    public const double TransientRetryCooldownSeconds = 5.0;
    // Live S90C dmesg proves VIDIOC_S_CTRL DATA_RELOAD wakes EdidTask asynchronously (~430 ms).
    // Holding sdp-hdmi/get across a 600 ms settle ensures EdidTask finishes WriteEDID before HPD or rmmod!
    public const int EdidReloadSettleMs = 600;
    private const int MaxTransientHpdRetriesPerPort = 3;
    private const int ERRNO_EPERM  = 1;
    private const int ERRNO_ENOENT = 2;
    private const int ERRNO_ENOEXEC = 8;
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
    private readonly HashSet<int> _hpdRefreshedPorts = new();
    private readonly Dictionary<int, int> _hpdRetryCounts = new();
    private DateTime _nextHpdRetryUtc = DateTime.MinValue;
    private DateTime? _awakeSinceUtc;
    private string _lastTransientLpErr = "";
    private DateTime _nextLpRetryUtc = DateTime.MinValue;
    private HdmiPassthroughSnapshot _snapshot = HdmiPassthroughSnapshot.Disabled;

    public HdmiPassthroughController(IHdmiSysOps? sys = null)
    {
        _sys = sys ?? new LinuxHdmiSysOps();
    }

    public HdmiPassthroughSnapshot Snapshot => _snapshot;
    public bool HasPendingFastWork => _everActive && _snapshot.State == "standby-wait" && _snapshot.Reason == "wake-settle";

    public HdmiPassthroughSnapshot Update(
        DspConfig cfg,
        AudioOutputState output,
        MuseSinkSnapshot sinks,
        string activePath,
        DateTime nowUtc)
    {
        // Strict zero-overhead / zero-ring-0 fast path when opt-in feature is disabled and never active
        if (!cfg.Enabled || !cfg.HdmiPassthrough)
        {
            if (!_everActive && !_edidHooked && !_loopbackActive)
            {
                _snapshot = HdmiPassthroughSnapshot.Disabled;
                return _snapshot;
            }
            RestoreAll();
            _preflightAttempted = false;
            _failClosedReason = "";
            _awakeSinceUtc = null;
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
            }
        }

        if (!string.IsNullOrEmpty(_failClosedReason) || _plan == null || !_plan.Ok)
        {
            _snapshot = new HdmiPassthroughSnapshot(
                Enabled: true,
                State: "preflight-blocked",
                Reason: _failClosedReason,
                LoopbackActive: false,
                EdidHooked: _edidHooked,
                ActivePort: null,
                PmState: null,
                Vermagic: _plan?.Vermagic ?? "",
                FailClosedReason: _failClosedReason);
            return _snapshot;
        }

        // 2. Read power state & HDMI input source (zero-fork libvconf)
        int? pmState = _sys.GetPmState();
        int? srcType = _sys.GetSourceType();
        int? activePort = (srcType.HasValue && srcType.Value >= 13 && srcType.Value <= 16)
            ? (srcType.Value - 12) // 13..16 -> HDMI 1..4
            : (int?)null;

        // 3. Standby guard: NEVER touch HDMI MMIO registers (vab_lp) while pmState != 1!
        // Writing HMON/DMAC registers when sdp_dp_main is clock-gated risks a bus error / MICOM WDC reboot.
        // Keep _loopbackActive armed so it is cleanly cleared (inside sdp-hdmi/get..put) on wake (pmState == 1).
        if (pmState != 1)
        {
            _awakeSinceUtc = null;
            _lastTransientLpErr = "";
            _nextLpRetryUtc = DateTime.MinValue;
            _snapshot = new HdmiPassthroughSnapshot(
                Enabled: true,
                State: "standby-wait",
                Reason: pmState.HasValue ? $"standby(pm={pmState.Value})" : "pm-unknown",
                LoopbackActive: _loopbackActive,
                EdidHooked: _edidHooked,
                ActivePort: activePort,
                PmState: pmState,
                Vermagic: _plan.Vermagic,
                FailClosedReason: "");
            return _snapshot;
        }

        // 4. 10-second wake stabilization window
        _awakeSinceUtc ??= nowUtc;
        double awakeSec = (nowUtc - _awakeSinceUtc.Value).TotalSeconds;
        if (awakeSec < WakeSettleSeconds)
        {
            if (_loopbackActive)
                SetLoopback(false, activePort);
            _snapshot = new HdmiPassthroughSnapshot(
                Enabled: true,
                State: "standby-wait",
                Reason: "wake-settle",
                LoopbackActive: _loopbackActive,
                EdidHooked: _edidHooked,
                ActivePort: activePort,
                PmState: pmState,
                Vermagic: _plan.Vermagic,
                FailClosedReason: "");
            return _snapshot;
        }

        // 5. Output gate: strictly require eARC output (never arm on TV speakers / BT / Optical)
        bool isEarc = string.Equals(output.Summary(), "earc", StringComparison.Ordinal);
        if (!isEarc)
        {
            if (_loopbackActive)
                SetLoopback(false, activePort);
            if (_edidHooked && !cfg.HdmiPassthroughEdid)
                UninstallEdidHook(pmState: 1, activePort: null);
            _snapshot = new HdmiPassthroughSnapshot(
                Enabled: true,
                State: "standby-wait",
                Reason: "waiting-earc",
                LoopbackActive: _loopbackActive,
                EdidHooked: _edidHooked,
                ActivePort: activePort,
                PmState: pmState,
                Vermagic: _plan.Vermagic,
                FailClosedReason: "");
            return _snapshot;
        }

        // 6. Manage resident vab_edid hook (when eARC active & settled)
        if (cfg.HdmiPassthroughEdid && !_edidHooked)
        {
            string? hookErr = InstallEdidHook(activePort);
            if (!string.IsNullOrEmpty(hookErr))
            {
                _failClosedReason = hookErr;
                _snapshot = new HdmiPassthroughSnapshot(
                    Enabled: true,
                    State: "preflight-blocked",
                    Reason: hookErr,
                    LoopbackActive: _loopbackActive,
                    EdidHooked: false,
                    ActivePort: activePort,
                    PmState: pmState,
                    Vermagic: _plan.Vermagic,
                    FailClosedReason: hookErr);
                return _snapshot;
            }
        }
        else if (!cfg.HdmiPassthroughEdid && _edidHooked)
        {
            UninstallEdidHook(pmState: 1, activePort: activePort);
        }

        // 6b. Per-port one-time auto-HPD on first entry to each HDMI port after EDID hook install/reload
        //     (e.g. enabled while on a TV app, then user later switches to Shield/console on HDMI 1/2/4).
        //     vab_hpd dynamically checks live earc_tx_info.earc_port_on_board in ring 0 and returns -EACCES
        //     on the eARC port without ever pulsing HPD there!
        if (_edidHooked && cfg.HdmiPassthroughEdid && activePort.HasValue && !_hpdRefreshedPorts.Contains(activePort.Value))
        {
            if (_plan.HasHpdToggleSym && _plan.HasEarcPortGuard)
            {
                if (nowUtc >= _nextHpdRetryUtc)
                {
                    if (TriggerGuardedHpdPulse(activePort.Value, out int hpdErrno))
                    {
                        _hpdRefreshedPorts.Add(activePort.Value);
                        _hpdRetryCounts.Remove(activePort.Value);
                        _nextHpdRetryUtc = DateTime.MinValue;
                    }
                    else
                    {
                        string? fatalHpd = ClassifyFatalHpdErrno(hpdErrno);
                        if (!string.IsNullOrEmpty(fatalHpd))
                        {
                            _failClosedReason = fatalHpd;
                            _snapshot = new HdmiPassthroughSnapshot(
                                Enabled: true,
                                State: "preflight-blocked",
                                Reason: _failClosedReason,
                                LoopbackActive: _loopbackActive,
                                EdidHooked: _edidHooked,
                                ActivePort: activePort,
                                PmState: pmState,
                                Vermagic: _plan.Vermagic,
                                FailClosedReason: _failClosedReason);
                            return _snapshot;
                        }
                        int tries = _hpdRetryCounts.TryGetValue(activePort.Value, out int prev) ? prev + 1 : 1;
                        if (tries >= MaxTransientHpdRetriesPerPort)
                        {
                            _hpdRefreshedPorts.Add(activePort.Value);
                            _hpdRetryCounts.Remove(activePort.Value);
                            _nextHpdRetryUtc = DateTime.MinValue;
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
            }
        }

        // 7. Loopback coordination with Layer-0A muse-server & active TV app audio
        bool tvAudioIdle = !sinks.MmpcmOpen && !sinks.HwComprOpen &&
                           string.Equals(activePath, "idle", StringComparison.Ordinal);
        bool wantLoopback = activePort.HasValue && tvAudioIdle;

        if (wantLoopback && !_loopbackActive)
        {
            if (nowUtc >= _nextLpRetryUtc)
            {
                string? lpErr = SetLoopback(true, activePort);
                if (!string.IsNullOrEmpty(lpErr))
                {
                    if (IsFatalLoopbackError(lpErr))
                    {
                        _failClosedReason = lpErr;
                        _snapshot = new HdmiPassthroughSnapshot(
                            Enabled: true,
                            State: "preflight-blocked",
                            Reason: lpErr,
                            LoopbackActive: false,
                            EdidHooked: _edidHooked,
                            ActivePort: activePort,
                            PmState: pmState,
                            Vermagic: _plan.Vermagic,
                            FailClosedReason: lpErr);
                        return _snapshot;
                    }
                    _lastTransientLpErr = lpErr;
                    _nextLpRetryUtc = nowUtc.AddSeconds(TransientRetryCooldownSeconds);
                }
                else
                {
                    _lastTransientLpErr = "";
                    _nextLpRetryUtc = DateTime.MinValue;
                }
            }
        }
        else if (!wantLoopback)
        {
            _lastTransientLpErr = "";
            _nextLpRetryUtc = DateTime.MinValue;
            if (_loopbackActive)
                SetLoopback(false, activePort);
        }

        string curState = _loopbackActive ? "loopback-active" : "armed-idle";
        string curReason = _loopbackActive
            ? $"hdmi{activePort}"
            : (!activePort.HasValue
                ? "tv-app-source"
                : (!tvAudioIdle
                    ? $"tv-audio-{activePath}"
                    : (!string.IsNullOrEmpty(_lastTransientLpErr) ? _lastTransientLpErr : "idle")));

        _snapshot = new HdmiPassthroughSnapshot(
            Enabled: true,
            State: curState,
            Reason: curReason,
            LoopbackActive: _loopbackActive,
            EdidHooked: _edidHooked,
            ActivePort: activePort,
            PmState: pmState,
            Vermagic: _plan.Vermagic,
            FailClosedReason: "");
        return _snapshot;
    }

    private string? InstallEdidHook(int? activePort)
    {
        if (_plan == null || !_plan.Ok) return "no-plan";
        if (_sys.IsModuleLoaded(KoHollower.ModNameEdid))
        {
            _edidHooked = true;
            _sys.PersistStateFile(_edidHooked, _loopbackActive, activePort);
            return null;
        }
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
        TriggerGuardedEdidReload(activePort, out bool hpdHandled);
        if (activePort.HasValue && hpdHandled)
            _hpdRefreshedPorts.Add(activePort.Value);
        return null;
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
        if (_sys.IsModuleLoaded(KoHollower.ModNameEdid))
        {
            _sys.DeleteModule(KoHollower.ModNameEdid, out _);
        }
        _edidHooked = _sys.IsModuleLoaded(KoHollower.ModNameEdid);
        ResetHpdTracking();
        if (_edidHooked || _loopbackActive)
            _sys.PersistStateFile(_edidHooked, _loopbackActive, activePort);
        else
            _sys.DeleteStateFileAndKmodDir();

        if (!_edidHooked && pmState == 1)
            TriggerGuardedEdidReload(activePort, out _);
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

    // Guarded one-shot 1.5 s HPD pulse for a single HDMI port (1..4) inside sdp-hdmi/get..put.
    // Returns true if HPD pulsed (-ENOENT / 0) OR port was dynamically identified as earc_port_on_board (-EACCES).
    internal bool TriggerGuardedHpdPulse(int port, out int errno)
    {
        errno = 0;
        if (_plan == null || !_plan.Ok || !_plan.HasHpdToggleSym || !_plan.HasEarcPortGuard || port < 1 || port > 4)
            return false;
        if (string.IsNullOrEmpty(_sdpGetPath) || string.IsNullOrEmpty(_sdpPutPath))
            return false;
        if (_sys.GetPmState() != 1)
            return false;

        if (!_sys.WriteSysfsOne(_sdpGetPath))
            return false;
        try
        {
            byte[] hpdKo = KoHollower.BuildHpdModule(_plan, port - 1, 1500);
            int rc = _sys.FinitModule(KoHollower.ModNameHpd, hpdKo, out errno);
            return rc == 0 || errno == ERRNO_ENOENT || errno == ERRNO_EACCES;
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

    // Strict try/finally around sdp-hdmi/get .. VIDIOC_S_CTRL DATA_RELOAD .. HPD pulse .. sdp-hdmi/put
    // Prevents any sdp-hdmi power refcount leak (which would cause SIGBUS / MICOM WDC reboot in standby!)
    internal bool TriggerGuardedEdidReload(int? activePort) => TriggerGuardedEdidReload(activePort, out _);

    internal bool TriggerGuardedEdidReload(int? activePort, out bool hpdHandled)
    {
        hpdHandled = false;
        if (string.IsNullOrEmpty(_videoDev) || string.IsNullOrEmpty(_sdpGetPath) || string.IsNullOrEmpty(_sdpPutPath))
            return false;
        if (_sys.GetPmState() != 1)
            return false;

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
                if (!_plan.HasHpdToggleSym || !_plan.HasEarcPortGuard)
                {
                    hpdHandled = true;
                }
                else
                {
                    int portIdx = activePort.Value - 1;
                    if (portIdx >= 0 && portIdx <= 3)
                    {
                        byte[] hpdKo = KoHollower.BuildHpdModule(_plan, portIdx, 1500);
                        int rc = _sys.FinitModule(KoHollower.ModNameHpd, hpdKo, out int hpdErrno);
                        hpdHandled = rc == 0 || hpdErrno == ERRNO_ENOENT || hpdErrno == ERRNO_EACCES;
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

    public bool RestoreAll()
    {
        bool ok = true;
        int? pmState = (_everActive || _edidHooked || _loopbackActive) ? _sys.GetPmState() : null;
        int? liveSrc = (_everActive || _edidHooked) ? _sys.GetSourceType() : null;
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
                // TV is in standby; skip MMIO safely (sdp_hdmi_init resets loopback on wake)
                _loopbackActive = false;
            }
        }

        if (_edidHooked || _sys.IsModuleLoaded(KoHollower.ModNameEdid))
        {
            _sys.DeleteModule(KoHollower.ModNameEdid, out _);
            _edidHooked = _sys.IsModuleLoaded(KoHollower.ModNameEdid);
            if (_edidHooked) ok = false;
            else if (pmState == 1) TriggerGuardedEdidReload(activePort, out _);
        }

        ResetHpdTracking();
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
            plan = sys.RunDiscovery();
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

        if (modLoaded)
        {
            sys.DeleteModule(KoHollower.ModNameEdid, out _);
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
                        if (ioctlOk && activePort.HasValue)
                        {
                            plan ??= sys.RunDiscovery();
                            int portIdx = activePort.Value - 1;
                            if (plan.Ok && plan.HasHpdToggleSym && plan.HasEarcPortGuard && portIdx >= 0 && portIdx <= 3)
                            {
                                byte[] hpdKo = KoHollower.BuildHpdModule(plan, portIdx, 1500);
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

        sys.DeleteStateFileAndKmodDir();
        return ok;
    }
}
