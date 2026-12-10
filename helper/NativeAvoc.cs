using System.Runtime.InteropServices;

namespace AudioBridge;

public static class NativeAvoc
{
    private const string LibSystemd = "libsystemd.so.0";
    private const string AvocDest = "org.tizen.tv.avoc";
    private const string AvocPath = "/org/tizen/tv/avoc";
    private const string AvocIface = "org.tizen.tv.avoc.AvOutputControl";
    private const ulong CallTimeoutUsec = 2_000_000UL;

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_bus_open_system(out IntPtr bus);

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sd_bus_flush_close_unref(IntPtr bus);

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_bus_message_new_method_call(
        IntPtr bus,
        out IntPtr m,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string iface,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string member);

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sd_bus_message_append_basic")]
    private static extern int sd_bus_message_append_u32(IntPtr m, byte type, ref uint val);

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sd_bus_message_append_basic")]
    private static extern int sd_bus_message_append_i32(IntPtr m, byte type, ref int val);

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_bus_call(IntPtr bus, IntPtr m, ulong usec, IntPtr retError, out IntPtr reply);

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_bus_message_peek_type(IntPtr m, out byte type, out IntPtr contents);

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sd_bus_message_read_basic")]
    private static extern int sd_bus_message_read_u32(IntPtr m, byte type, out uint val);

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sd_bus_message_read_basic")]
    private static extern int sd_bus_message_read_i32(IntPtr m, byte type, out int val);

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sd_bus_message_unref(IntPtr m);

    private static readonly object _busLock = new();
    private static IntPtr _bus = IntPtr.Zero;
    private static bool _probeFailed;

    public static bool IsAvailable
    {
        get
        {
            if (!Compat.IsLinux()) return false;
            lock (_busLock)
            {
                if (_bus != IntPtr.Zero) return true;
                if (_probeFailed) return false;
                return EnsureOpenLocked();
            }
        }
    }

    private static bool EnsureOpenLocked()
    {
        if (_bus != IntPtr.Zero) return true;
        try
        {
            int rc = sd_bus_open_system(out IntPtr b);
            if (rc >= 0 && b != IntPtr.Zero)
            {
                _bus = b;
                return true;
            }
        }
        catch
        {
            _probeFailed = true;
        }
        return false;
    }

    private static void ResetBusLocked()
    {
        if (_bus != IntPtr.Zero)
        {
            try { sd_bus_flush_close_unref(_bus); } catch { }
            _bus = IntPtr.Zero;
        }
    }

    public static void Close()
    {
        lock (_busLock)
        {
            ResetBusLocked();
        }
    }

    private static bool CallLocked(string member, Func<IntPtr, bool> appendArgs, Func<IntPtr, bool> readReply)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!EnsureOpenLocked()) return false;
            IntPtr msg = IntPtr.Zero;
            IntPtr reply = IntPtr.Zero;
            try
            {
                if (sd_bus_message_new_method_call(_bus, out msg, AvocDest, AvocPath, AvocIface, member) < 0 || msg == IntPtr.Zero)
                {
                    ResetBusLocked();
                    continue;
                }
                if (!appendArgs(msg))
                    return false;
                int rc = sd_bus_call(_bus, msg, CallTimeoutUsec, IntPtr.Zero, out reply);
                if (rc < 0 || reply == IntPtr.Zero)
                {
                    ResetBusLocked();
                    continue;
                }
                return readReply(reply);
            }
            catch
            {
                _probeFailed = true;
                ResetBusLocked();
                return false;
            }
            finally
            {
                if (reply != IntPtr.Zero) sd_bus_message_unref(reply);
                if (msg != IntPtr.Zero) sd_bus_message_unref(msg);
            }
        }
        return false;
    }

    private static bool TryReadIntOrUint(IntPtr r, out int value)
    {
        value = 0;
        if (sd_bus_message_peek_type(r, out byte type, out _) <= 0) return false;
        if (type == (byte)'u')
        {
            if (sd_bus_message_read_u32(r, (byte)'u', out uint u) <= 0) return false;
            value = (int)u;
            return true;
        }
        if (type == (byte)'i')
        {
            return sd_bus_message_read_i32(r, (byte)'i', out value) > 0;
        }
        return false;
    }

    public static bool TryGetSoundMode(uint saveType, out int value)
    {
        int outVal = -1;
        value = -1;
        if (!Compat.IsLinux()) return false;
        lock (_busLock)
        {
            bool ok = CallLocked(
                "GetSoundMode",
                m => { uint a0 = saveType; return sd_bus_message_append_u32(m, (byte)'u', ref a0) >= 0; },
                r =>
                {
                    if (!TryReadIntOrUint(r, out int v)) return false;
                    if (sd_bus_message_read_i32(r, (byte)'i', out int rc) <= 0) return false;
                    if (rc != 0) return false;
                    outVal = v;
                    return true;
                });
            if (ok) value = outVal;
            return ok;
        }
    }

    public static bool TryGetAutoVolume(uint saveType, out int value)
    {
        int outVal = -1;
        value = -1;
        if (!Compat.IsLinux()) return false;
        lock (_busLock)
        {
            bool ok = CallLocked(
                "GetAutoVolume",
                m => { uint a0 = saveType; return sd_bus_message_append_u32(m, (byte)'u', ref a0) >= 0; },
                r =>
                {
                    if (!TryReadIntOrUint(r, out int v)) return false;
                    if (sd_bus_message_read_i32(r, (byte)'i', out int rc) <= 0) return false;
                    if (rc != 0) return false;
                    outVal = v;
                    return true;
                });
            if (ok) value = outVal;
            return ok;
        }
    }

    public static bool TryGetAiAudioSceneBased(out int value)
    {
        int outVal = -1;
        value = -1;
        if (!Compat.IsLinux()) return false;
        lock (_busLock)
        {
            bool ok = CallLocked(
                "GetAiAudioSceneBased",
                _ => true,
                r =>
                {
                    if (!TryReadIntOrUint(r, out int v)) return false;
                    if (sd_bus_message_read_i32(r, (byte)'i', out int rc) <= 0) return false;
                    if (rc != 0) return false;
                    outVal = v;
                    return true;
                });
            if (ok) value = outVal;
            return ok;
        }
    }

    public static bool TryGet7bandEqualizer(uint band, uint saveType, out int value)
    {
        int outVal = -1;
        value = -1;
        if (!Compat.IsLinux()) return false;
        lock (_busLock)
        {
            bool ok = CallLocked(
                "Get7bandEqualizer",
                m =>
                {
                    uint a0 = band, a1 = saveType;
                    return sd_bus_message_append_u32(m, (byte)'u', ref a0) >= 0 &&
                           sd_bus_message_append_u32(m, (byte)'u', ref a1) >= 0;
                },
                r =>
                {
                    if (!TryReadIntOrUint(r, out int v)) return false;
                    if (sd_bus_message_read_i32(r, (byte)'i', out int rc) <= 0) return false;
                    if (rc != 0) return false;
                    outVal = v;
                    return true;
                });
            if (ok) value = outVal;
            return ok;
        }
    }

    public static bool TrySetSoundMode(uint mode, uint saveType)
    {
        if (!Compat.IsLinux()) return false;
        lock (_busLock)
        {
            return CallLocked(
                "SetSoundMode",
                m =>
                {
                    uint a0 = mode, a1 = saveType;
                    return sd_bus_message_append_u32(m, (byte)'u', ref a0) >= 0 &&
                           sd_bus_message_append_u32(m, (byte)'u', ref a1) >= 0;
                },
                r => sd_bus_message_read_i32(r, (byte)'i', out int rc) > 0 && rc == 0);
        }
    }

    public static bool TrySetAutoVolume(uint av, uint saveType)
    {
        if (!Compat.IsLinux()) return false;
        lock (_busLock)
        {
            return CallLocked(
                "SetAutoVolume",
                m =>
                {
                    uint a0 = av, a1 = saveType;
                    return sd_bus_message_append_u32(m, (byte)'u', ref a0) >= 0 &&
                           sd_bus_message_append_u32(m, (byte)'u', ref a1) >= 0;
                },
                r => sd_bus_message_read_i32(r, (byte)'i', out int rc) > 0 && rc == 0);
        }
    }

    public static bool TrySetAiAudioSceneBased(int ai, int saveType)
    {
        if (!Compat.IsLinux()) return false;
        lock (_busLock)
        {
            return CallLocked(
                "SetAiAudioSceneBased",
                m =>
                {
                    int a0 = ai, a1 = saveType;
                    return sd_bus_message_append_i32(m, (byte)'i', ref a0) >= 0 &&
                           sd_bus_message_append_i32(m, (byte)'i', ref a1) >= 0;
                },
                r => sd_bus_message_read_i32(r, (byte)'i', out int rc) > 0 && rc == 0);
        }
    }

    public static bool TrySet7bandEqualizer(int band, int value, int saveType)
    {
        if (!Compat.IsLinux()) return false;
        lock (_busLock)
        {
            return CallLocked(
                "Set7bandEqualizer",
                m =>
                {
                    int a0 = band, a1 = value, a2 = saveType;
                    return sd_bus_message_append_i32(m, (byte)'i', ref a0) >= 0 &&
                           sd_bus_message_append_i32(m, (byte)'i', ref a1) >= 0 &&
                           sd_bus_message_append_i32(m, (byte)'i', ref a2) >= 0;
                },
                r => sd_bus_message_read_i32(r, (byte)'i', out int rc) > 0 && rc == 0);
        }
    }

    // #63: Probe supported SoundMode (returns 1 for supported, 2 for unsupported)
    public static bool TryCheckSoundModeByMode(uint mode, out bool supported)
    {
        supported = false;
        if (!Compat.IsLinux()) return false;
        int res = 0;
        lock (_busLock)
        {
            bool ok = CallLocked(
                "CheckSoundModeByMode",
                m =>
                {
                    uint a0 = mode;
                    return sd_bus_message_append_u32(m, (byte)'u', ref a0) >= 0;
                },
                r => sd_bus_message_read_i32(r, (byte)'i', out res) > 0);
            if (!ok) return false;
            supported = res == 1;
            return true;
        }
    }

    // #76: AVOC eARC fallback for non-Pontus TVs (Kant/MediaTek Crystal UHD, Tizen 6.0)
    public static bool TryGetEarcEnable(out bool enabled)
    {
        enabled = false;
        if (!Compat.IsLinux()) return false;
        int val = 0, rc = -1;
        lock (_busLock)
        {
            bool ok = CallLocked(
                "GetEarcEnable",
                _ => true,
                r => sd_bus_message_read_i32(r, (byte)'i', out val) > 0 &&
                     sd_bus_message_read_i32(r, (byte)'i', out rc) > 0 &&
                     rc == 0);
            if (!ok) return false;
            enabled = val != 0;
            return true;
        }
    }

    // #76: AVOC digital audio output format fallback (pass-through detection)
    public static bool TryGetNordigUserDigitalAudioOutputFormat(out int format)
    {
        format = 0;
        if (!Compat.IsLinux()) return false;
        int val = 0, rc = -1;
        lock (_busLock)
        {
            bool ok = CallLocked(
                "GetNordigUserDigitalAudioOutputFormat",
                _ => true,
                r => sd_bus_message_read_i32(r, (byte)'i', out val) > 0 &&
                     sd_bus_message_read_i32(r, (byte)'i', out rc) > 0 &&
                     rc == 0);
            if (!ok) return false;
            format = val;
            return true;
        }
    }

    // #80: Game Mode detection (GetRealGameMode / GetGameMode / GetCloudGameMode)
    public static bool TryGetGameMode(out bool gameModeActive)
    {
        gameModeActive = false;
        if (!Compat.IsLinux()) return false;
        string[] methods = { "GetRealGameMode", "GetGameMode", "GetCloudGameMode" };
        bool anyOk = false;
        lock (_busLock)
        {
            foreach (var method in methods)
            {
                int val = 0, rc = -1;
                bool ok = CallLocked(
                    method,
                    _ => true,
                    r => sd_bus_message_read_i32(r, (byte)'i', out val) > 0 &&
                         sd_bus_message_read_i32(r, (byte)'i', out rc) > 0 &&
                         rc == 0);
                if (ok)
                {
                    anyOk = true;
                    if (val == 1) { gameModeActive = true; return true; }
                }
            }
        }
        return anyOk;
    }
}
