using System.Runtime.InteropServices;
using System.Text;

namespace AudioBridge;

[Flags]
public enum AlsaWakeKind
{
    None = 0,
    Stream = 1,
    Routing = 2,
    Dsp = 4,
    Telemetry = 8,
    SceneTelemetry = 16
}

public readonly record struct AlsaWakeDecision(
    bool ShouldProbe,
    bool ShouldFullSinkScan,
    bool HasPendingDeferred);

public sealed class AlsaWakeCoalescer
{
    public const int DspCoalesceWindowMs = 2000;
    public const int TelemetryCoalesceWindowMs = 5000;

    private DateTime _lastProbeUtc = DateTime.MinValue;
    private DateTime _lastTelemetryProbeUtc = DateTime.MinValue;
    private bool _pendingDsp;
    private DateTime _pendingDspSinceUtc = DateTime.MinValue;
    private bool _pendingTelemetry;
    private DateTime _pendingTelemetrySinceUtc = DateTime.MinValue;

    public bool HasPendingDsp => _pendingDsp;

    public int GetNextDeferredWaitMs(DateTime nowUtc)
    {
        int waitMs = int.MaxValue;
        if (_pendingDsp)
        {
            double rem = _lastProbeUtc == DateTime.MinValue
                ? 0
                : DspCoalesceWindowMs - (nowUtc - _lastProbeUtc).TotalMilliseconds;
            waitMs = Math.Min(waitMs, Math.Max(50, (int)Math.Ceiling(rem)));
        }
        if (_pendingTelemetry)
        {
            double rem = _lastTelemetryProbeUtc == DateTime.MinValue
                ? 0
                : TelemetryCoalesceWindowMs - (nowUtc - _lastTelemetryProbeUtc).TotalMilliseconds;
            waitMs = Math.Min(waitMs, Math.Max(100, (int)Math.Ceiling(rem)));
        }
        return waitMs;
    }

    public void NotifyProbeCompleted(DateTime completedUtc, DateTime? probeStartedUtc = null)
    {
        DateTime effectiveStart = (probeStartedUtc.HasValue && probeStartedUtc.Value != DateTime.MinValue)
            ? probeStartedUtc.Value
            : completedUtc;
        _lastProbeUtc = completedUtc;
        _lastTelemetryProbeUtc = completedUtc;
        if (_pendingDsp && effectiveStart >= _pendingDspSinceUtc)
        {
            _pendingDsp = false;
            _pendingDspSinceUtc = DateTime.MinValue;
        }
        if (_pendingTelemetry && effectiveStart >= _pendingTelemetrySinceUtc)
        {
            _pendingTelemetry = false;
            _pendingTelemetrySinceUtc = DateTime.MinValue;
        }
    }

    public AlsaWakeDecision Evaluate(AlsaWakeKind incoming, DateTime nowUtc, bool allowTelemetryWake = true, bool? allowSceneTelemetryWake = null)
    {
        bool allowScene = allowSceneTelemetryWake ?? allowTelemetryWake;
        bool critical = (incoming & (AlsaWakeKind.Stream | AlsaWakeKind.Routing)) != AlsaWakeKind.None;
        if (critical)
        {
            _lastProbeUtc = nowUtc;
            _lastTelemetryProbeUtc = nowUtc;
            _pendingDsp = false;
            _pendingDspSinceUtc = DateTime.MinValue;
            _pendingTelemetry = false;
            _pendingTelemetrySinceUtc = DateTime.MinValue;
            return new AlsaWakeDecision(ShouldProbe: true, ShouldFullSinkScan: true, HasPendingDeferred: false);
        }

        if ((incoming & AlsaWakeKind.Dsp) != AlsaWakeKind.None)
        {
            _pendingDsp = true;
            _pendingDspSinceUtc = nowUtc;
        }
        bool incomingTelAllowed =
            (allowTelemetryWake && (incoming & AlsaWakeKind.Telemetry) != AlsaWakeKind.None) ||
            (allowScene && (incoming & AlsaWakeKind.SceneTelemetry) != AlsaWakeKind.None);
        bool anyTelAllowed = allowTelemetryWake || allowScene;
        if (incomingTelAllowed)
        {
            _pendingTelemetry = true;
            _pendingTelemetrySinceUtc = nowUtc;
        }
        else if (!anyTelAllowed)
        {
            _pendingTelemetry = false;
            _pendingTelemetrySinceUtc = DateTime.MinValue;
        }

        if (_pendingDsp &&
            (_lastProbeUtc == DateTime.MinValue || (nowUtc - _lastProbeUtc).TotalMilliseconds >= DspCoalesceWindowMs))
        {
            _lastProbeUtc = nowUtc;
            _lastTelemetryProbeUtc = nowUtc;
            _pendingDsp = false;
            _pendingDspSinceUtc = DateTime.MinValue;
            _pendingTelemetry = false;
            _pendingTelemetrySinceUtc = DateTime.MinValue;
            return new AlsaWakeDecision(ShouldProbe: true, ShouldFullSinkScan: false, HasPendingDeferred: false);
        }

        if (anyTelAllowed && _pendingTelemetry &&
            (_lastTelemetryProbeUtc == DateTime.MinValue || (nowUtc - _lastTelemetryProbeUtc).TotalMilliseconds >= TelemetryCoalesceWindowMs))
        {
            _lastProbeUtc = nowUtc;
            _lastTelemetryProbeUtc = nowUtc;
            _pendingDsp = false;
            _pendingDspSinceUtc = DateTime.MinValue;
            _pendingTelemetry = false;
            _pendingTelemetrySinceUtc = DateTime.MinValue;
            return new AlsaWakeDecision(ShouldProbe: true, ShouldFullSinkScan: false, HasPendingDeferred: false);
        }

        return new AlsaWakeDecision(
            ShouldProbe: false,
            ShouldFullSinkScan: false,
            HasPendingDeferred: _pendingDsp || (anyTelAllowed && _pendingTelemetry));
    }
}

public static class NativeAlsa
{
    private const string LibAsound = "libasound.so.2";
    private const int SND_CTL_NONBLOCK = 1;
    private const int SND_CTL_ELEM_IFACE_MIXER = 2;
    private const int SND_CTL_ELEM_TYPE_BOOLEAN = 1;
    private const int SND_CTL_ELEM_TYPE_INTEGER = 2;
    private const int SND_CTL_ELEM_TYPE_ENUMERATED = 3;
    private const int SND_CTL_EVENT_ELEM = 0;

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_open(out IntPtr ctl, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int mode);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_close(IntPtr ctl);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_subscribe_events(IntPtr ctl, int subscribe);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_wait(IntPtr ctl, int timeoutMs);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_read(IntPtr ctl, IntPtr ev);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_id_malloc(out IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_id_free(IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_id_clear(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_id_set_interface(IntPtr obj, int val);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_id_set_name(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string val);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_info_malloc(out IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_info_free(IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_info_clear(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_info_set_id(IntPtr obj, IntPtr id);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_info(IntPtr ctl, IntPtr info);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint snd_ctl_elem_info_get_numid(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_info_get_type(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint snd_ctl_elem_info_get_count(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint snd_ctl_elem_info_get_items(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_info_set_item(IntPtr obj, uint val);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snd_ctl_elem_info_get_item_name(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_value_malloc(out IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_value_free(IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_value_clear(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_value_set_id(IntPtr obj, IntPtr id);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_value_set_numid(IntPtr obj, uint val);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_read(IntPtr ctl, IntPtr data);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_write(IntPtr ctl, IntPtr data);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_value_get_boolean(IntPtr obj, uint idx);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern nint snd_ctl_elem_value_get_integer(IntPtr obj, uint idx);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint snd_ctl_elem_value_get_enumerated(IntPtr obj, uint idx);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_value_set_boolean(IntPtr obj, uint idx, nint val);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_value_set_integer(IntPtr obj, uint idx, nint val);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_event_malloc(out IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_event_free(IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_event_get_type(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snd_ctl_event_elem_get_name(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint snd_ctl_event_elem_get_mask(IntPtr obj);

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    private const short POLLIN = 0x0001;
    private const short POLLERR = 0x0008;
    private const short POLLHUP = 0x0010;
    private const short POLLNVAL = 0x0020;
    private const int EINTR = 4;
    private const int EFD_NONBLOCK = 0x800;
    private const int EFD_CLOEXEC = 0x80000;
    private const int IN_NONBLOCK = 0x800;
    private const int IN_CLOEXEC = 0x80000;
    private const uint IN_CLOSE_WRITE = 0x00000008u;
    private const uint IN_CLOSE_NOWRITE = 0x00000010u;
    private const uint IN_OPEN = 0x00000020u;
    private const uint IN_COMPR_MASK = IN_OPEN | IN_CLOSE_WRITE | IN_CLOSE_NOWRITE;

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_poll_descriptors_count(IntPtr ctl);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_poll_descriptors(IntPtr ctl, [In, Out] PollFd[] pfds, uint space);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_poll_descriptors_revents(IntPtr ctl, [In, Out] PollFd[] pfds, uint nfds, out ushort revents);

    [DllImport("libc", SetLastError = true)]
    private static extern int eventfd(uint initval, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int inotify_init1(int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int inotify_add_watch(int fd, [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, uint mask);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern IntPtr NativeReadBytes(int fd, [Out] byte[] buf, IntPtr count);

    [DllImport("libc", SetLastError = true)]
    private static extern int poll([In, Out] PollFd[] fds, uint nfds, int timeoutMs);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern IntPtr NativeWriteU64(int fd, ref ulong val, IntPtr count);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int NativeClose(int fd);

    private sealed record CachedElem(uint NumId, int Type, uint Count, string[]? EnumNames);

    private static readonly object _ctlLock = new();
    private static IntPtr _ctl = IntPtr.Zero;
    private static IntPtr _sharedId = IntPtr.Zero;
    private static IntPtr _sharedInfo = IntPtr.Zero;
    private static IntPtr _sharedVal = IntPtr.Zero;
    private static readonly Dictionary<string, CachedElem> _elemCache = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _missingOptionalElems = new(StringComparer.Ordinal);
    private static bool _probeFailed;

    public static bool IsAvailable
    {
        get
        {
            if (!Compat.IsLinux()) return false;
            lock (_ctlLock)
            {
                if (_ctl != IntPtr.Zero) return true;
                if (_probeFailed) return false;
                return EnsureOpenLocked();
            }
        }
    }

    public static int CachedElementCount
    {
        get
        {
            lock (_ctlLock) return _elemCache.Count;
        }
    }

    private static bool EnsureOpenLocked()
    {
        if (_ctl != IntPtr.Zero) return true;
        try
        {
            int rc = snd_ctl_open(out IntPtr h, "hw:0", 0);
            if (rc == 0 && h != IntPtr.Zero)
            {
                _ctl = h;
                return true;
            }
        }
        catch
        {
            _probeFailed = true;
        }
        return false;
    }

    private static bool EnsureScratchLocked()
    {
        if (_sharedId != IntPtr.Zero && _sharedInfo != IntPtr.Zero && _sharedVal != IntPtr.Zero)
            return true;
        try
        {
            if (_sharedId == IntPtr.Zero && (snd_ctl_elem_id_malloc(out _sharedId) != 0 || _sharedId == IntPtr.Zero))
            {
                FreeScratchLocked();
                return false;
            }
            if (_sharedInfo == IntPtr.Zero && (snd_ctl_elem_info_malloc(out _sharedInfo) != 0 || _sharedInfo == IntPtr.Zero))
            {
                FreeScratchLocked();
                return false;
            }
            if (_sharedVal == IntPtr.Zero && (snd_ctl_elem_value_malloc(out _sharedVal) != 0 || _sharedVal == IntPtr.Zero))
            {
                FreeScratchLocked();
                return false;
            }
            return true;
        }
        catch
        {
            FreeScratchLocked();
            return false;
        }
    }

    private static void FreeScratchLocked()
    {
        if (_sharedId != IntPtr.Zero)
        {
            try { snd_ctl_elem_id_free(_sharedId); } catch { }
            _sharedId = IntPtr.Zero;
        }
        if (_sharedInfo != IntPtr.Zero)
        {
            try { snd_ctl_elem_info_free(_sharedInfo); } catch { }
            _sharedInfo = IntPtr.Zero;
        }
        if (_sharedVal != IntPtr.Zero)
        {
            try { snd_ctl_elem_value_free(_sharedVal); } catch { }
            _sharedVal = IntPtr.Zero;
        }
    }

    private static void ResetHandleLocked()
    {
        _elemCache.Clear();
        _missingOptionalElems.Clear();
        FreeScratchLocked();
        if (_ctl != IntPtr.Zero)
        {
            try { snd_ctl_close(_ctl); } catch { }
            _ctl = IntPtr.Zero;
        }
    }

    public static void Close()
    {
        lock (_ctlLock)
        {
            ResetHandleLocked();
        }
    }

    private static bool IsNonFatalElemError(int rc) =>
        rc is -2 or -1 or -13 or -22; // -ENOENT, -EPERM, -EACCES, -EINVAL

    private static bool ResolveAndReadLocked(string name, out CachedElem meta, out IntPtr val, bool cacheMissingEnoent = false)
    {
        meta = default!;
        val = IntPtr.Zero;

        if (cacheMissingEnoent && _missingOptionalElems.Contains(name))
            return false;

        // Fast path: O(1) kernel lookup by cached numid with zero malloc/free and zero snd_ctl_elem_info ioctls
        if (_elemCache.TryGetValue(name, out CachedElem? cached) && cached.NumId > 0)
        {
            try
            {
                if (EnsureOpenLocked() && EnsureScratchLocked())
                {
                    snd_ctl_elem_value_clear(_sharedVal);
                    snd_ctl_elem_value_set_numid(_sharedVal, cached.NumId);
                    int rcFast = snd_ctl_elem_read(_ctl, _sharedVal);
                    if (rcFast >= 0)
                    {
                        meta = cached;
                        val = _sharedVal;
                        return true;
                    }
                    _elemCache.Remove(name);
                    if (!IsNonFatalElemError(rcFast)) ResetHandleLocked();
                }
            }
            catch
            {
                _probeFailed = true;
                ResetHandleLocked();
                return false;
            }
        }

        // Slow path: resolve numid + type + count + enum item names once, then cache
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!EnsureOpenLocked() || !EnsureScratchLocked()) return false;
            try
            {
                snd_ctl_elem_id_clear(_sharedId);
                snd_ctl_elem_id_set_interface(_sharedId, SND_CTL_ELEM_IFACE_MIXER);
                snd_ctl_elem_id_set_name(_sharedId, name);
                snd_ctl_elem_info_clear(_sharedInfo);
                snd_ctl_elem_info_set_id(_sharedInfo, _sharedId);

                int rcInfo = snd_ctl_elem_info(_ctl, _sharedInfo);
                if (rcInfo < 0)
                {
                    // Missing/restricted control on this card; no need to drop handle or flush cached numids
                    if (cacheMissingEnoent && rcInfo == -2) _missingOptionalElems.Add(name);
                    if (IsNonFatalElemError(rcInfo)) return false;
                    ResetHandleLocked();
                    continue;
                }

                uint numId = snd_ctl_elem_info_get_numid(_sharedInfo);
                int type = snd_ctl_elem_info_get_type(_sharedInfo);
                uint count = snd_ctl_elem_info_get_count(_sharedInfo);
                string[]? enumNames = null;
                if (type == SND_CTL_ELEM_TYPE_ENUMERATED)
                {
                    uint items = Math.Min(snd_ctl_elem_info_get_items(_sharedInfo), 256u);
                    if (items > 0)
                    {
                        enumNames = new string[items];
                        for (uint i = 0; i < items; i++)
                        {
                            snd_ctl_elem_info_set_item(_sharedInfo, i);
                            if (snd_ctl_elem_info(_ctl, _sharedInfo) == 0)
                            {
                                IntPtr ptr = snd_ctl_elem_info_get_item_name(_sharedInfo);
                                string? s = ptr != IntPtr.Zero ? Marshal.PtrToStringUTF8(ptr) : null;
                                enumNames[i] = !string.IsNullOrEmpty(s) ? s : i.ToString();
                            }
                            else
                            {
                                enumNames[i] = i.ToString();
                            }
                        }
                    }
                }

                snd_ctl_elem_value_clear(_sharedVal);
                if (numId > 0)
                    snd_ctl_elem_value_set_numid(_sharedVal, numId);
                else
                    snd_ctl_elem_value_set_id(_sharedVal, _sharedId);

                int rcRead = snd_ctl_elem_read(_ctl, _sharedVal);
                if (rcRead < 0)
                {
                    if (IsNonFatalElemError(rcRead)) return false;
                    ResetHandleLocked();
                    continue;
                }

                meta = new CachedElem(numId, type, count, enumNames);
                if (numId > 0)
                    _elemCache[name] = meta;
                val = _sharedVal;
                return true;
            }
            catch
            {
                _probeFailed = true;
                ResetHandleLocked();
                return false;
            }
        }
        return false;
    }

    public static bool TryReadBool(string name, out bool value) =>
        TryReadBoolInternal(name, cacheMissingEnoent: false, out value);

    public static bool TryReadOptionalBool(string name, out bool value) =>
        TryReadBoolInternal(name, cacheMissingEnoent: true, out value);

    private static bool TryReadBoolInternal(string name, bool cacheMissingEnoent, out bool value)
    {
        value = false;
        if (!Compat.IsLinux()) return false;
        lock (_ctlLock)
        {
            if (!ResolveAndReadLocked(name, out CachedElem meta, out IntPtr val, cacheMissingEnoent) || meta.Count == 0)
                return false;
            value = meta.Type switch
            {
                SND_CTL_ELEM_TYPE_BOOLEAN => snd_ctl_elem_value_get_boolean(val, 0) != 0,
                SND_CTL_ELEM_TYPE_INTEGER => snd_ctl_elem_value_get_integer(val, 0) != 0,
                SND_CTL_ELEM_TYPE_ENUMERATED => snd_ctl_elem_value_get_enumerated(val, 0) != 0,
                _ => false
            };
            return meta.Type is SND_CTL_ELEM_TYPE_BOOLEAN or SND_CTL_ELEM_TYPE_INTEGER or SND_CTL_ELEM_TYPE_ENUMERATED;
        }
    }

    public static bool TryReadInt(string name, out int value) =>
        TryReadIntInternal(name, cacheMissingEnoent: false, out value);

    public static bool TryReadOptionalInt(string name, out int value) =>
        TryReadIntInternal(name, cacheMissingEnoent: true, out value);

    private static bool TryReadIntInternal(string name, bool cacheMissingEnoent, out int value)
    {
        value = 0;
        if (!Compat.IsLinux()) return false;
        lock (_ctlLock)
        {
            if (!ResolveAndReadLocked(name, out CachedElem meta, out IntPtr val, cacheMissingEnoent) || meta.Count == 0)
                return false;
            switch (meta.Type)
            {
                case SND_CTL_ELEM_TYPE_INTEGER:
                    value = (int)snd_ctl_elem_value_get_integer(val, 0);
                    return true;
                case SND_CTL_ELEM_TYPE_ENUMERATED:
                    value = (int)snd_ctl_elem_value_get_enumerated(val, 0);
                    return true;
                case SND_CTL_ELEM_TYPE_BOOLEAN:
                    value = snd_ctl_elem_value_get_boolean(val, 0) != 0 ? 1 : 0;
                    return true;
                default:
                    return false;
            }
        }
    }

    public static bool TryReadEnumName(string name, out string itemName, out int index) =>
        TryReadEnumNameInternal(name, cacheMissingEnoent: false, out itemName, out index);

    public static bool TryReadOptionalEnumName(string name, out string itemName, out int index) =>
        TryReadEnumNameInternal(name, cacheMissingEnoent: true, out itemName, out index);

    private static bool TryReadEnumNameInternal(string name, bool cacheMissingEnoent, out string itemName, out int index)
    {
        itemName = "unknown";
        index = -1;
        if (!Compat.IsLinux()) return false;
        lock (_ctlLock)
        {
            if (!ResolveAndReadLocked(name, out CachedElem meta, out IntPtr val, cacheMissingEnoent) || meta.Count == 0)
                return false;
            if (meta.Type == SND_CTL_ELEM_TYPE_ENUMERATED)
            {
                uint idx = snd_ctl_elem_value_get_enumerated(val, 0);
                index = (int)idx;
                if (meta.EnumNames != null && idx < (uint)meta.EnumNames.Length)
                {
                    itemName = meta.EnumNames[idx];
                    return true;
                }
                itemName = index.ToString();
                return true;
            }
            if (meta.Type == SND_CTL_ELEM_TYPE_INTEGER)
            {
                index = (int)snd_ctl_elem_value_get_integer(val, 0);
                itemName = index.ToString();
                return true;
            }
            if (meta.Type == SND_CTL_ELEM_TYPE_BOOLEAN)
            {
                index = snd_ctl_elem_value_get_boolean(val, 0) != 0 ? 1 : 0;
                itemName = index != 0 ? "on" : "off";
                return true;
            }
            return false;
        }
    }

    public static bool TryReadIntVector(string name, out string csv) =>
        TryReadIntVectorInternal(name, cacheMissingEnoent: false, out csv);

    public static bool TryReadOptionalIntVector(string name, out string csv) =>
        TryReadIntVectorInternal(name, cacheMissingEnoent: true, out csv);

    private static bool TryReadIntVectorInternal(string name, bool cacheMissingEnoent, out string csv)
    {
        csv = "";
        if (!Compat.IsLinux()) return false;
        lock (_ctlLock)
        {
            if (!ResolveAndReadLocked(name, out CachedElem meta, out IntPtr val, cacheMissingEnoent) || meta.Count == 0 || meta.Type != SND_CTL_ELEM_TYPE_INTEGER)
                return false;
            var sb = new StringBuilder((int)meta.Count * 4);
            for (uint i = 0; i < meta.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append((int)snd_ctl_elem_value_get_integer(val, i));
            }
            csv = sb.ToString();
            return true;
        }
    }

    public static bool TryReadMainOutSource(out int src) => TryReadInt("main out source select", out src);
    public static bool TryReadDec0Locked(out bool locked) => TryReadBool("dec0 out lock state", out locked);

    public static bool TryWriteBool(string name, bool value)
    {
        if (!Compat.IsLinux()) return false;
        lock (_ctlLock)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!EnsureOpenLocked() || !EnsureScratchLocked()) return false;
                try
                {
                    snd_ctl_elem_value_clear(_sharedVal);
                    CachedElem? cached = null;
                    bool usedCache = attempt == 0 && _elemCache.TryGetValue(name, out cached) && cached.NumId > 0;
                    if (usedCache && cached != null)
                    {
                        snd_ctl_elem_value_set_numid(_sharedVal, cached.NumId);
                    }
                    else
                    {
                        snd_ctl_elem_id_clear(_sharedId);
                        snd_ctl_elem_id_set_interface(_sharedId, SND_CTL_ELEM_IFACE_MIXER);
                        snd_ctl_elem_id_set_name(_sharedId, name);
                        snd_ctl_elem_value_set_id(_sharedVal, _sharedId);
                    }
                    snd_ctl_elem_value_set_boolean(_sharedVal, 0, value ? (nint)1 : (nint)0);
                    int rc = snd_ctl_elem_write(_ctl, _sharedVal);
                    if (rc >= 0) return true;
                    if (usedCache)
                    {
                        _elemCache.Remove(name);
                        if (!IsNonFatalElemError(rc)) ResetHandleLocked();
                        continue;
                    }
                    if (IsNonFatalElemError(rc)) return false;
                    ResetHandleLocked();
                }
                catch
                {
                    _probeFailed = true;
                    ResetHandleLocked();
                    return false;
                }
            }
            return false;
        }
    }

    public static bool TryWriteIntVector(string name, int[] values)
    {
        if (!Compat.IsLinux() || values == null || values.Length == 0) return false;
        lock (_ctlLock)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!EnsureOpenLocked() || !EnsureScratchLocked()) return false;
                try
                {
                    snd_ctl_elem_value_clear(_sharedVal);
                    CachedElem? cached = null;
                    bool usedCache = attempt == 0 && _elemCache.TryGetValue(name, out cached) && cached.NumId > 0;
                    if (usedCache && cached != null)
                    {
                        snd_ctl_elem_value_set_numid(_sharedVal, cached.NumId);
                    }
                    else
                    {
                        snd_ctl_elem_id_clear(_sharedId);
                        snd_ctl_elem_id_set_interface(_sharedId, SND_CTL_ELEM_IFACE_MIXER);
                        snd_ctl_elem_id_set_name(_sharedId, name);
                        snd_ctl_elem_value_set_id(_sharedVal, _sharedId);
                    }
                    for (uint i = 0; i < (uint)values.Length; i++)
                        snd_ctl_elem_value_set_integer(_sharedVal, i, (nint)values[i]);
                    int rc = snd_ctl_elem_write(_ctl, _sharedVal);
                    if (rc >= 0) return true;
                    if (usedCache)
                    {
                        _elemCache.Remove(name);
                        if (!IsNonFatalElemError(rc)) ResetHandleLocked();
                        continue;
                    }
                    if (IsNonFatalElemError(rc)) return false;
                    ResetHandleLocked();
                }
                catch
                {
                    _probeFailed = true;
                    ResetHandleLocked();
                    return false;
                }
            }
            return false;
        }
    }

    public sealed class AlsaEventMonitor : IDisposable
    {
        private static readonly Dictionary<string, AlsaWakeKind> ControlKinds = new(StringComparer.Ordinal)
        {
            // Stream / decoder lifecycle: immediate OutputDetector.Probe() + full muse-server sink scan
            ["main out source select"] = AlsaWakeKind.Stream,
            ["main out mute"] = AlsaWakeKind.Stream,
            ["dec0 out lock state"] = AlsaWakeKind.Stream,
            ["audio info dec0 codec"] = AlsaWakeKind.Stream,
            ["atmos present info"] = AlsaWakeKind.Stream,

            // Output routing / digital format: immediate OutputDetector.Probe() + full sink scan
            ["earc out enable"] = AlsaWakeKind.Routing,
            ["arc out enable"] = AlsaWakeKind.Routing,
            ["symphony sound enable"] = AlsaWakeKind.Routing,
            ["wifi symphony tv enable"] = AlsaWakeKind.Routing,
            ["wifi speaker connected"] = AlsaWakeKind.Routing,
            ["bt kernel out buffer enable"] = AlsaWakeKind.Routing,
            ["pass through out"] = AlsaWakeKind.Routing,
            ["spdif out format"] = AlsaWakeKind.Routing,

            // TV DSP state: coalesced OutputDetector.Probe(), never triggers full /proc/<pid>/fd sink scan
            ["sound mode"] = AlsaWakeKind.Dsp,
            ["dnse auto vol"] = AlsaWakeKind.Dsp,
            ["dnse 3d sound enable"] = AlsaWakeKind.Dsp,
            ["dnse ai sound"] = AlsaWakeKind.Dsp,

            // High-frequency / telemetry controls: gated/coalesced, never triggers full sink scan
            // [QS1]: Separate TV-speaker-only dnse scene info (SceneTelemetry) from external/Q-Symphony telemetry
            ["dnse scene info"] = AlsaWakeKind.SceneTelemetry,
            ["mch pcm output channel"] = AlsaWakeKind.Telemetry,
            ["symphony sound mode"] = AlsaWakeKind.Telemetry,
            ["symphony stereo mode"] = AlsaWakeKind.Telemetry
        };

        public static AlsaWakeKind ClassifyControl(string? name) =>
            !string.IsNullOrEmpty(name) && ControlKinds.TryGetValue(name, out AlsaWakeKind kind)
                ? kind
                : AlsaWakeKind.None;

        private IntPtr _evCtl;
        private IntPtr _ev;
        private int _stopEventFd = -1;
        private int _comprInotifyFd = -1;
        private int _ctlFdCount;
        private int _comprPfdIdx = -1;
        private int _stopPfdIdx = -1;
        private PollFd[]? _pfds;
        private readonly byte[] _inotifyDrainBuf = new byte[512];
        private int _stopSignaled;
        private bool _disposed;

        public bool IsActive => !_disposed && _evCtl != IntPtr.Zero && _ev != IntPtr.Zero;
        public bool SupportsEventFdWake => _stopEventFd >= 0 && _pfds != null && _ctlFdCount > 0;
        public bool HasComprInotify => !_disposed && _comprInotifyFd >= 0 && _comprPfdIdx >= 0;

        private static int TryOpenComprInotify()
        {
            try
            {
                if (!Directory.Exists("/dev/snd")) return -1;
                string[] comprNodes = Directory.GetFiles("/dev/snd", "compr*");
                if (comprNodes.Length == 0) return -1;
                Array.Sort(comprNodes, StringComparer.Ordinal);
                int ifd = inotify_init1(IN_NONBLOCK | IN_CLOEXEC);
                if (ifd < 0) return -1;
                int watched = 0;
                int limit = Math.Min(comprNodes.Length, 16);
                for (int i = 0; i < limit; i++)
                {
                    if (inotify_add_watch(ifd, comprNodes[i], IN_COMPR_MASK) >= 0)
                        watched++;
                }
                if (watched > 0) return ifd;
                try { NativeClose(ifd); } catch { }
            }
            catch { }
            return -1;
        }

        public AlsaEventMonitor()
        {
            if (!Compat.IsLinux()) return;
            try
            {
                if (snd_ctl_open(out IntPtr h, "hw:0", SND_CTL_NONBLOCK) != 0 || h == IntPtr.Zero)
                    return;
                if (snd_ctl_subscribe_events(h, 1) < 0)
                {
                    snd_ctl_close(h);
                    return;
                }
                if (snd_ctl_event_malloc(out IntPtr ev) != 0 || ev == IntPtr.Zero)
                {
                    snd_ctl_close(h);
                    return;
                }
                _evCtl = h;
                _ev = ev;

                // Prefer direct poll(ctl_fds [+ /dev/snd/compr* inotify] + eventfd, -1) for 0 idle wakeups,
                // <1 ms comprC2D* open/close detection (Card 2 sinks emit no Card 0 ctl event!), and S3 POLLHUP safety.
                int cnt = snd_ctl_poll_descriptors_count(h);
                if (cnt > 0 && cnt <= 8)
                {
                    int efd = eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC);
                    if (efd >= 0)
                    {
                        var ctlPfds = new PollFd[cnt];
                        int filled = snd_ctl_poll_descriptors(h, ctlPfds, (uint)cnt);
                        if (filled > 0 && filled <= cnt)
                        {
                            int ifd = TryOpenComprInotify();
                            int extra = ifd >= 0 ? 2 : 1;
                            var pfds = new PollFd[filled + extra];
                            Array.Copy(ctlPfds, pfds, filled);
                            int nextIdx = filled;
                            if (ifd >= 0)
                            {
                                _comprInotifyFd = ifd;
                                _comprPfdIdx = nextIdx;
                                pfds[nextIdx++] = new PollFd { fd = ifd, events = POLLIN, revents = 0 };
                            }
                            _stopEventFd = efd;
                            _stopPfdIdx = nextIdx;
                            pfds[nextIdx] = new PollFd { fd = efd, events = POLLIN, revents = 0 };
                            _ctlFdCount = filled;
                            _pfds = pfds;
                        }
                        else
                        {
                            try { NativeClose(efd); } catch { }
                        }
                    }
                }
            }
            catch
            {
                Dispose();
            }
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
                    NativeWriteU64(efd, ref one, (IntPtr)sizeof(ulong));
                }
                catch { }
            }
        }

        public AlsaWakeKind WaitForEvents(int timeoutMs, IDictionary<string, int>? rawControlCounts = null)
        {
            if (!IsActive || Volatile.Read(ref _stopSignaled) != 0) return AlsaWakeKind.None;
            try
            {
                AlsaWakeKind combined = AlsaWakeKind.None;
                bool readCtlEvents = true;
                if (_pfds != null && _ctlFdCount > 0 && _stopPfdIdx >= 0)
                {
                    for (int i = 0; i < _pfds.Length; i++) _pfds[i].revents = 0;
                    int pr = poll(_pfds, (uint)_pfds.Length, timeoutMs);
                    if (pr < 0)
                    {
                        if (Marshal.GetLastWin32Error() == EINTR) return AlsaWakeKind.None;
                        Thread.Sleep(50);
                        return AlsaWakeKind.None;
                    }
                    if (pr == 0) return AlsaWakeKind.None;
                    if ((_pfds[_stopPfdIdx].revents & POLLIN) != 0)
                        return AlsaWakeKind.None;

                    if (_comprPfdIdx >= 0 && (_pfds[_comprPfdIdx].revents & POLLIN) != 0)
                    {
                        while (NativeReadBytes(_comprInotifyFd, _inotifyDrainBuf, (IntPtr)_inotifyDrainBuf.Length).ToInt64() > 0) { }
                        combined |= AlsaWakeKind.Stream;
                    }

                    if (snd_ctl_poll_descriptors_revents(_evCtl, _pfds, (uint)_ctlFdCount, out ushort ctlRevents) < 0)
                    {
                        if (combined != AlsaWakeKind.None) return combined;
                        Thread.Sleep(50);
                        return AlsaWakeKind.None;
                    }
                    if ((ctlRevents & (POLLERR | POLLHUP | POLLNVAL)) != 0)
                    {
                        if (combined != AlsaWakeKind.None) return combined;
                        // Guard against S3 suspend/disconnect POLLHUP livelock
                        Thread.Sleep(100);
                        return AlsaWakeKind.None;
                    }
                    readCtlEvents = (ctlRevents & POLLIN) != 0;
                    if (!readCtlEvents) return combined;
                }
                else
                {
                    int effectiveTimeout = timeoutMs < 0 ? 500 : timeoutMs;
                    int w = snd_ctl_wait(_evCtl, effectiveTimeout);
                    if (w < 0)
                    {
                        // Back off on wait errors so the AboveNormal ALSA monitor thread can never busy-spin
                        Thread.Sleep(50);
                        return AlsaWakeKind.None;
                    }
                    if (w == 0) return AlsaWakeKind.None;
                }

                int drained = 0;
                for (int i = 0; i < 256; i++)
                {
                    int r = snd_ctl_read(_evCtl, _ev);
                    if (r <= 0) break;
                    drained++;
                    if (snd_ctl_event_get_type(_ev) == SND_CTL_EVENT_ELEM &&
                        snd_ctl_event_elem_get_mask(_ev) != 0)
                    {
                        IntPtr namePtr = snd_ctl_event_elem_get_name(_ev);
                        string? name = namePtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(namePtr) : null;
                        if (rawControlCounts != null)
                        {
                            string key = string.IsNullOrEmpty(name) ? "(unnamed)" : name;
                            rawControlCounts[key] = rawControlCounts.TryGetValue(key, out int prev) ? prev + 1 : 1;
                        }
                        combined |= ClassifyControl(name);
                    }
                }
                if (drained == 0 && combined == AlsaWakeKind.None)
                {
                    // Guard against POLLERR/POLLHUP where poll returns >0 but snd_ctl_read yields nothing
                    Thread.Sleep(50);
                }
                return combined;
            }
            catch
            {
                return AlsaWakeKind.None;
            }
        }

        public bool WaitForRelevantEvent(int timeoutMs) =>
            (WaitForEvents(timeoutMs) & (AlsaWakeKind.Stream | AlsaWakeKind.Routing | AlsaWakeKind.Dsp)) != AlsaWakeKind.None;

        public void Dispose()
        {
            if (_disposed) return;
            SignalStop();
            _disposed = true;
            if (_ev != IntPtr.Zero)
            {
                try { snd_ctl_event_free(_ev); } catch { }
                _ev = IntPtr.Zero;
            }
            if (_evCtl != IntPtr.Zero)
            {
                try { snd_ctl_close(_evCtl); } catch { }
                _evCtl = IntPtr.Zero;
            }
            if (_stopEventFd >= 0)
            {
                try { NativeClose(_stopEventFd); } catch { }
                _stopEventFd = -1;
            }
            if (_comprInotifyFd >= 0)
            {
                try { NativeClose(_comprInotifyFd); } catch { }
                _comprInotifyFd = -1;
            }
            _pfds = null;
            _ctlFdCount = 0;
            _comprPfdIdx = -1;
            _stopPfdIdx = -1;
        }
    }
}
