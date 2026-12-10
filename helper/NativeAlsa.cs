using System.Runtime.InteropServices;
using System.Text;

namespace AudioBridge;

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
    private static extern void snd_ctl_elem_id_set_interface(IntPtr obj, int val);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_id_set_name(IntPtr obj, [MarshalAs(UnmanagedType.LPUTF8Str)] string val);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_info_malloc(out IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_info_free(IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_info_set_id(IntPtr obj, IntPtr id);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_info(IntPtr ctl, IntPtr info);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_info_get_type(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint snd_ctl_elem_info_get_count(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_info_set_item(IntPtr obj, uint val);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr snd_ctl_elem_info_get_item_name(IntPtr obj);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern int snd_ctl_elem_value_malloc(out IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_value_free(IntPtr ptr);

    [DllImport(LibAsound, CallingConvention = CallingConvention.Cdecl)]
    private static extern void snd_ctl_elem_value_set_id(IntPtr obj, IntPtr id);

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

    private static readonly object _ctlLock = new();
    private static IntPtr _ctl = IntPtr.Zero;
    private static bool _probeFailed;

    public static bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return false;
            lock (_ctlLock)
            {
                if (_ctl != IntPtr.Zero) return true;
                if (_probeFailed) return false;
                return EnsureOpenLocked();
            }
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

    private static void ResetHandleLocked()
    {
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

    private static bool ReadInfoAndValueLocked(
        string name,
        out int type,
        out uint count,
        out IntPtr info,
        out IntPtr val)
    {
        type = 0;
        count = 0;
        info = IntPtr.Zero;
        val = IntPtr.Zero;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!EnsureOpenLocked()) return false;

            IntPtr id = IntPtr.Zero;
            IntPtr locInfo = IntPtr.Zero;
            IntPtr locVal = IntPtr.Zero;
            try
            {
                if (snd_ctl_elem_id_malloc(out id) != 0 || id == IntPtr.Zero) return false;
                if (snd_ctl_elem_info_malloc(out locInfo) != 0 || locInfo == IntPtr.Zero) return false;
                if (snd_ctl_elem_value_malloc(out locVal) != 0 || locVal == IntPtr.Zero) return false;

                snd_ctl_elem_id_set_interface(id, SND_CTL_ELEM_IFACE_MIXER);
                snd_ctl_elem_id_set_name(id, name);
                snd_ctl_elem_info_set_id(locInfo, id);

                int rcInfo = snd_ctl_elem_info(_ctl, locInfo);
                if (rcInfo < 0)
                {
                    // -ENOENT (-2) means control doesn't exist on this card; no need to reopen
                    if (rcInfo == -2) return false;
                    ResetHandleLocked();
                    continue;
                }

                snd_ctl_elem_value_set_id(locVal, id);
                int rcRead = snd_ctl_elem_read(_ctl, locVal);
                if (rcRead < 0)
                {
                    ResetHandleLocked();
                    continue;
                }

                type = snd_ctl_elem_info_get_type(locInfo);
                count = snd_ctl_elem_info_get_count(locInfo);
                info = locInfo;
                val = locVal;
                locInfo = IntPtr.Zero;
                locVal = IntPtr.Zero;
                return true;
            }
            catch
            {
                _probeFailed = true;
                ResetHandleLocked();
                return false;
            }
            finally
            {
                if (id != IntPtr.Zero) snd_ctl_elem_id_free(id);
                if (locInfo != IntPtr.Zero) snd_ctl_elem_info_free(locInfo);
                if (locVal != IntPtr.Zero) snd_ctl_elem_value_free(locVal);
            }
        }
        return false;
    }

    public static bool TryReadBool(string name, out bool value)
    {
        value = false;
        if (!OperatingSystem.IsLinux()) return false;
        lock (_ctlLock)
        {
            if (!ReadInfoAndValueLocked(name, out int type, out uint count, out IntPtr info, out IntPtr val))
                return false;
            try
            {
                if (count == 0) return false;
                value = type switch
                {
                    SND_CTL_ELEM_TYPE_BOOLEAN => snd_ctl_elem_value_get_boolean(val, 0) != 0,
                    SND_CTL_ELEM_TYPE_INTEGER => snd_ctl_elem_value_get_integer(val, 0) != 0,
                    SND_CTL_ELEM_TYPE_ENUMERATED => snd_ctl_elem_value_get_enumerated(val, 0) != 0,
                    _ => false
                };
                return type is SND_CTL_ELEM_TYPE_BOOLEAN or SND_CTL_ELEM_TYPE_INTEGER or SND_CTL_ELEM_TYPE_ENUMERATED;
            }
            finally
            {
                snd_ctl_elem_info_free(info);
                snd_ctl_elem_value_free(val);
            }
        }
    }

    public static bool TryReadInt(string name, out int value)
    {
        value = 0;
        if (!OperatingSystem.IsLinux()) return false;
        lock (_ctlLock)
        {
            if (!ReadInfoAndValueLocked(name, out int type, out uint count, out IntPtr info, out IntPtr val))
                return false;
            try
            {
                if (count == 0) return false;
                switch (type)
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
            finally
            {
                snd_ctl_elem_info_free(info);
                snd_ctl_elem_value_free(val);
            }
        }
    }

    public static bool TryReadEnumName(string name, out string itemName, out int index)
    {
        itemName = "unknown";
        index = -1;
        if (!OperatingSystem.IsLinux()) return false;
        lock (_ctlLock)
        {
            if (!ReadInfoAndValueLocked(name, out int type, out uint count, out IntPtr info, out IntPtr val))
                return false;
            try
            {
                if (count == 0) return false;
                if (type == SND_CTL_ELEM_TYPE_ENUMERATED)
                {
                    uint idx = snd_ctl_elem_value_get_enumerated(val, 0);
                    index = (int)idx;
                    snd_ctl_elem_info_set_item(info, idx);
                    if (snd_ctl_elem_info(_ctl, info) == 0)
                    {
                        IntPtr ptr = snd_ctl_elem_info_get_item_name(info);
                        string? s = ptr != IntPtr.Zero ? Marshal.PtrToStringUTF8(ptr) : null;
                        itemName = !string.IsNullOrEmpty(s) ? s : index.ToString();
                        return true;
                    }
                    itemName = index.ToString();
                    return true;
                }
                if (type == SND_CTL_ELEM_TYPE_INTEGER)
                {
                    index = (int)snd_ctl_elem_value_get_integer(val, 0);
                    itemName = index.ToString();
                    return true;
                }
                if (type == SND_CTL_ELEM_TYPE_BOOLEAN)
                {
                    index = snd_ctl_elem_value_get_boolean(val, 0) != 0 ? 1 : 0;
                    itemName = index != 0 ? "on" : "off";
                    return true;
                }
                return false;
            }
            finally
            {
                snd_ctl_elem_info_free(info);
                snd_ctl_elem_value_free(val);
            }
        }
    }

    public static bool TryReadIntVector(string name, out string csv)
    {
        csv = "";
        if (!OperatingSystem.IsLinux()) return false;
        lock (_ctlLock)
        {
            if (!ReadInfoAndValueLocked(name, out int type, out uint count, out IntPtr info, out IntPtr val))
                return false;
            try
            {
                if (count == 0 || type != SND_CTL_ELEM_TYPE_INTEGER) return false;
                var sb = new StringBuilder((int)count * 4);
                for (uint i = 0; i < count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append((int)snd_ctl_elem_value_get_integer(val, i));
                }
                csv = sb.ToString();
                return true;
            }
            finally
            {
                snd_ctl_elem_info_free(info);
                snd_ctl_elem_value_free(val);
            }
        }
    }

    public static bool TryReadMainOutSource(out int src) => TryReadInt("main out source select", out src);
    public static bool TryReadDec0Locked(out bool locked) => TryReadBool("dec0 out lock state", out locked);

    public static bool TryWriteBool(string name, bool value)
    {
        if (!OperatingSystem.IsLinux()) return false;
        lock (_ctlLock)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!EnsureOpenLocked()) return false;
                IntPtr id = IntPtr.Zero;
                IntPtr val = IntPtr.Zero;
                try
                {
                    if (snd_ctl_elem_id_malloc(out id) != 0 || id == IntPtr.Zero) return false;
                    if (snd_ctl_elem_value_malloc(out val) != 0 || val == IntPtr.Zero) return false;
                    snd_ctl_elem_id_set_interface(id, SND_CTL_ELEM_IFACE_MIXER);
                    snd_ctl_elem_id_set_name(id, name);
                    snd_ctl_elem_value_set_id(val, id);
                    snd_ctl_elem_value_set_boolean(val, 0, value ? (nint)1 : (nint)0);
                    int rc = snd_ctl_elem_write(_ctl, val);
                    if (rc >= 0) return true;
                    if (rc == -2) return false;
                    ResetHandleLocked();
                }
                catch
                {
                    _probeFailed = true;
                    ResetHandleLocked();
                    return false;
                }
                finally
                {
                    if (id != IntPtr.Zero) snd_ctl_elem_id_free(id);
                    if (val != IntPtr.Zero) snd_ctl_elem_value_free(val);
                }
            }
            return false;
        }
    }

    public static bool TryWriteIntVector(string name, int[] values)
    {
        if (!OperatingSystem.IsLinux() || values == null || values.Length == 0) return false;
        lock (_ctlLock)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!EnsureOpenLocked()) return false;
                IntPtr id = IntPtr.Zero;
                IntPtr val = IntPtr.Zero;
                try
                {
                    if (snd_ctl_elem_id_malloc(out id) != 0 || id == IntPtr.Zero) return false;
                    if (snd_ctl_elem_value_malloc(out val) != 0 || val == IntPtr.Zero) return false;
                    snd_ctl_elem_id_set_interface(id, SND_CTL_ELEM_IFACE_MIXER);
                    snd_ctl_elem_id_set_name(id, name);
                    snd_ctl_elem_value_set_id(val, id);
                    for (uint i = 0; i < (uint)values.Length; i++)
                        snd_ctl_elem_value_set_integer(val, i, (nint)values[i]);
                    int rc = snd_ctl_elem_write(_ctl, val);
                    if (rc >= 0) return true;
                    if (rc == -2) return false;
                    ResetHandleLocked();
                }
                catch
                {
                    _probeFailed = true;
                    ResetHandleLocked();
                    return false;
                }
                finally
                {
                    if (id != IntPtr.Zero) snd_ctl_elem_id_free(id);
                    if (val != IntPtr.Zero) snd_ctl_elem_value_free(val);
                }
            }
            return false;
        }
    }

    public sealed class AlsaEventMonitor : IDisposable
    {
        private static readonly HashSet<string> MonitoredControls = new(StringComparer.Ordinal)
        {
            "main out source select",
            "main out mute",
            "dec0 out lock state",
            "audio info dec0 codec",
            "sound mode",
            "dnse auto vol",
            "dnse scene info",
            "dnse 3d sound enable",
            "dnse ai sound",
            "earc out enable",
            "arc out enable",
            "symphony sound enable",
            "wifi speaker connected",
            "bt kernel out buffer enable",
            "pass through out",
            "spdif out format",
            "atmos present info"
        };

        private IntPtr _evCtl;
        private IntPtr _ev;
        private bool _disposed;

        public bool IsActive => !_disposed && _evCtl != IntPtr.Zero && _ev != IntPtr.Zero;

        public AlsaEventMonitor()
        {
            if (!OperatingSystem.IsLinux()) return;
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
            }
            catch
            {
                Dispose();
            }
        }

        public bool WaitForRelevantEvent(int timeoutMs)
        {
            if (!IsActive) return false;
            try
            {
                int w = snd_ctl_wait(_evCtl, timeoutMs);
                if (w <= 0) return false;

                bool relevant = false;
                for (int i = 0; i < 64; i++)
                {
                    int r = snd_ctl_read(_evCtl, _ev);
                    if (r <= 0) break;
                    if (snd_ctl_event_get_type(_ev) == SND_CTL_EVENT_ELEM)
                    {
                        IntPtr namePtr = snd_ctl_event_elem_get_name(_ev);
                        string? name = namePtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(namePtr) : null;
                        if (!string.IsNullOrEmpty(name) && MonitoredControls.Contains(name))
                            relevant = true;
                    }
                }
                return relevant;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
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
        }
    }
}
