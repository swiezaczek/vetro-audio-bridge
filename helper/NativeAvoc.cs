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

    [StructLayout(LayoutKind.Sequential)]
    private struct SdBusError
    {
        public IntPtr Name;
        public IntPtr Message;
        public int NeedFree;
    }

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl)]
    private static extern int sd_bus_call(IntPtr bus, IntPtr m, ulong usec, ref SdBusError retError, out IntPtr reply);

    [DllImport(LibSystemd, CallingConvention = CallingConvention.Cdecl)]
    private static extern void sd_bus_error_free(ref SdBusError e);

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
    private static readonly HashSet<string> _unsupportedMembers = new(StringComparer.Ordinal);

    internal static bool IsUnknownMethodError(string? errorName)
        => !string.IsNullOrEmpty(errorName) &&
           (errorName.EndsWith(".UnknownMethod", StringComparison.Ordinal) ||
            errorName.EndsWith(".UnknownObject", StringComparison.Ordinal) ||
            errorName.EndsWith(".UnknownInterface", StringComparison.Ordinal) ||
            errorName.EndsWith(".UnknownProperty", StringComparison.Ordinal));

    // [D4]: Distinguish remote D-Bus errors (e.g. UnknownMethod on healthy socket) from transport/disconnect failures.
    internal static bool ShouldResetBusOnError(int rc, string? errorName)
    {
        if (!string.IsNullOrEmpty(errorName))
        {
            return errorName.EndsWith(".NoReply", StringComparison.Ordinal) ||
                   errorName.EndsWith(".Disconnected", StringComparison.Ordinal) ||
                   errorName.EndsWith(".TimedOut", StringComparison.Ordinal) ||
                   errorName.EndsWith(".ServiceUnknown", StringComparison.Ordinal);
        }
        return rc < 0;
    }

    private static int CallBusLocked(string member, IntPtr msg, out IntPtr reply, out bool shouldRetry)
    {
        reply = IntPtr.Zero;
        shouldRetry = false;
        SdBusError err = default;
        try
        {
            int rc = sd_bus_call(_bus, msg, CallTimeoutUsec, ref err, out reply);
            if (rc >= 0 && reply != IntPtr.Zero) return rc;
            string? errName = err.Name != IntPtr.Zero ? Marshal.PtrToStringUTF8(err.Name) : null;
            if (IsUnknownMethodError(errName))
                _unsupportedMembers.Add(member);
            if (ShouldResetBusOnError(rc, errName))
            {
                ResetBusLocked();
                shouldRetry = true;
            }
            return rc < 0 ? rc : -1;
        }
        finally
        {
            if (err.Name != IntPtr.Zero || err.Message != IntPtr.Zero || err.NeedFree != 0)
                sd_bus_error_free(ref err);
        }
    }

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
            _unsupportedMembers.Clear();
        }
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

    private static bool TryReadValAndZeroRc(IntPtr reply, out int value)
    {
        value = -1;
        if (!TryReadIntOrUint(reply, out int v)) return false;
        if (sd_bus_message_read_i32(reply, (byte)'i', out int rc) <= 0 || rc != 0) return false;
        value = v;
        return true;
    }

    private static bool TryReadI32AndZeroRc(IntPtr reply, out int value)
    {
        value = 0;
        if (sd_bus_message_read_i32(reply, (byte)'i', out int v) <= 0) return false;
        if (sd_bus_message_read_i32(reply, (byte)'i', out int rc) <= 0 || rc != 0) return false;
        value = v;
        return true;
    }

    private static bool TryCallNoArgGetLocked(string member, bool strictI32, out int value)
    {
        value = strictI32 ? 0 : -1;
        if (_unsupportedMembers.Contains(member)) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!EnsureOpenLocked()) return false;
            IntPtr msg = IntPtr.Zero, reply = IntPtr.Zero;
            try
            {
                if (sd_bus_message_new_method_call(_bus, out msg, AvocDest, AvocPath, AvocIface, member) < 0 || msg == IntPtr.Zero)
                {
                    ResetBusLocked();
                    continue;
                }
                if (CallBusLocked(member, msg, out reply, out bool retry) < 0)
                {
                    if (retry) continue;
                    return false;
                }
                return strictI32 ? TryReadI32AndZeroRc(reply, out value) : TryReadValAndZeroRc(reply, out value);
            }
            catch { _probeFailed = true; ResetBusLocked(); return false; }
            finally
            {
                if (reply != IntPtr.Zero) sd_bus_message_unref(reply);
                if (msg != IntPtr.Zero) sd_bus_message_unref(msg);
            }
        }
        return false;
    }

    private static bool TryCallU32GetLocked(string member, uint a0, bool singleI32Reply, out int value)
    {
        value = singleI32Reply ? 0 : -1;
        if (_unsupportedMembers.Contains(member)) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!EnsureOpenLocked()) return false;
            IntPtr msg = IntPtr.Zero, reply = IntPtr.Zero;
            try
            {
                if (sd_bus_message_new_method_call(_bus, out msg, AvocDest, AvocPath, AvocIface, member) < 0 || msg == IntPtr.Zero)
                {
                    ResetBusLocked();
                    continue;
                }
                uint arg0 = a0;
                if (sd_bus_message_append_u32(msg, (byte)'u', ref arg0) < 0) return false;
                if (CallBusLocked(member, msg, out reply, out bool retry) < 0)
                {
                    if (retry) continue;
                    return false;
                }
                return singleI32Reply
                    ? sd_bus_message_read_i32(reply, (byte)'i', out value) > 0
                    : TryReadValAndZeroRc(reply, out value);
            }
            catch { _probeFailed = true; ResetBusLocked(); return false; }
            finally
            {
                if (reply != IntPtr.Zero) sd_bus_message_unref(reply);
                if (msg != IntPtr.Zero) sd_bus_message_unref(msg);
            }
        }
        return false;
    }

    private static bool TryCallU32U32GetLocked(string member, uint a0, uint a1, out int value)
    {
        value = -1;
        if (_unsupportedMembers.Contains(member)) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!EnsureOpenLocked()) return false;
            IntPtr msg = IntPtr.Zero, reply = IntPtr.Zero;
            try
            {
                if (sd_bus_message_new_method_call(_bus, out msg, AvocDest, AvocPath, AvocIface, member) < 0 || msg == IntPtr.Zero)
                {
                    ResetBusLocked();
                    continue;
                }
                uint arg0 = a0, arg1 = a1;
                if (sd_bus_message_append_u32(msg, (byte)'u', ref arg0) < 0 ||
                    sd_bus_message_append_u32(msg, (byte)'u', ref arg1) < 0)
                    return false;
                if (CallBusLocked(member, msg, out reply, out bool retry) < 0)
                {
                    if (retry) continue;
                    return false;
                }
                return TryReadValAndZeroRc(reply, out value);
            }
            catch { _probeFailed = true; ResetBusLocked(); return false; }
            finally
            {
                if (reply != IntPtr.Zero) sd_bus_message_unref(reply);
                if (msg != IntPtr.Zero) sd_bus_message_unref(msg);
            }
        }
        return false;
    }

    private static bool TryCallSetU32U32Locked(string member, uint a0, uint a1)
    {
        if (_unsupportedMembers.Contains(member)) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!EnsureOpenLocked()) return false;
            IntPtr msg = IntPtr.Zero, reply = IntPtr.Zero;
            try
            {
                if (sd_bus_message_new_method_call(_bus, out msg, AvocDest, AvocPath, AvocIface, member) < 0 || msg == IntPtr.Zero)
                {
                    ResetBusLocked();
                    continue;
                }
                uint arg0 = a0, arg1 = a1;
                if (sd_bus_message_append_u32(msg, (byte)'u', ref arg0) < 0 ||
                    sd_bus_message_append_u32(msg, (byte)'u', ref arg1) < 0)
                    return false;
                if (CallBusLocked(member, msg, out reply, out bool retry) < 0)
                {
                    if (retry) continue;
                    return false;
                }
                return sd_bus_message_read_i32(reply, (byte)'i', out int callRc) > 0 && callRc == 0;
            }
            catch { _probeFailed = true; ResetBusLocked(); return false; }
            finally
            {
                if (reply != IntPtr.Zero) sd_bus_message_unref(reply);
                if (msg != IntPtr.Zero) sd_bus_message_unref(msg);
            }
        }
        return false;
    }

    private static bool TryCallSetI32Locked(string member, int a0, int a1, bool hasA2 = false, int a2 = 0)
    {
        if (_unsupportedMembers.Contains(member)) return false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!EnsureOpenLocked()) return false;
            IntPtr msg = IntPtr.Zero, reply = IntPtr.Zero;
            try
            {
                if (sd_bus_message_new_method_call(_bus, out msg, AvocDest, AvocPath, AvocIface, member) < 0 || msg == IntPtr.Zero)
                {
                    ResetBusLocked();
                    continue;
                }
                int arg0 = a0, arg1 = a1, arg2 = a2;
                if (sd_bus_message_append_i32(msg, (byte)'i', ref arg0) < 0 ||
                    sd_bus_message_append_i32(msg, (byte)'i', ref arg1) < 0 ||
                    (hasA2 && sd_bus_message_append_i32(msg, (byte)'i', ref arg2) < 0))
                    return false;
                if (CallBusLocked(member, msg, out reply, out bool retry) < 0)
                {
                    if (retry) continue;
                    return false;
                }
                return sd_bus_message_read_i32(reply, (byte)'i', out int callRc) > 0 && callRc == 0;
            }
            catch { _probeFailed = true; ResetBusLocked(); return false; }
            finally
            {
                if (reply != IntPtr.Zero) sd_bus_message_unref(reply);
                if (msg != IntPtr.Zero) sd_bus_message_unref(msg);
            }
        }
        return false;
    }

    public static bool TryGetSoundMode(uint saveType, out int value)
    {
        value = -1;
        if (!Compat.IsLinux()) return false;
        lock (_busLock) return TryCallU32GetLocked("GetSoundMode", saveType, singleI32Reply: false, out value);
    }

    public static bool TryGetAutoVolume(uint saveType, out int value)
    {
        value = -1;
        if (!Compat.IsLinux()) return false;
        lock (_busLock) return TryCallU32GetLocked("GetAutoVolume", saveType, singleI32Reply: false, out value);
    }

    public static bool TryGetAiAudioSceneBased(out int value)
    {
        value = -1;
        if (!Compat.IsLinux()) return false;
        lock (_busLock) return TryCallNoArgGetLocked("GetAiAudioSceneBased", strictI32: false, out value);
    }

    public static bool TryGet7bandEqualizer(uint band, uint saveType, out int value)
    {
        value = -1;
        if (!Compat.IsLinux()) return false;
        lock (_busLock) return TryCallU32U32GetLocked("Get7bandEqualizer", band, saveType, out value);
    }

    public static bool TrySetSoundMode(uint mode, uint saveType)
    {
        if (!Compat.IsLinux()) return false;
        lock (_busLock) return TryCallSetU32U32Locked("SetSoundMode", mode, saveType);
    }

    public static bool TrySetAutoVolume(uint av, uint saveType)
    {
        if (!Compat.IsLinux()) return false;
        lock (_busLock) return TryCallSetU32U32Locked("SetAutoVolume", av, saveType);
    }

    public static bool TrySetAiAudioSceneBased(int ai, int saveType)
    {
        if (!Compat.IsLinux()) return false;
        lock (_busLock) return TryCallSetI32Locked("SetAiAudioSceneBased", ai, saveType);
    }

    public static bool TrySet7bandEqualizer(int band, int value, int saveType)
    {
        if (!Compat.IsLinux()) return false;
        lock (_busLock) return TryCallSetI32Locked("Set7bandEqualizer", band, value, hasA2: true, a2: saveType);
    }

    // #63: Probe supported SoundMode (returns 1 for supported, 2 for unsupported)
    public static bool TryCheckSoundModeByMode(uint mode, out bool supported)
    {
        supported = false;
        if (!Compat.IsLinux()) return false;
        lock (_busLock)
        {
            if (!TryCallU32GetLocked("CheckSoundModeByMode", mode, singleI32Reply: true, out int res)) return false;
            supported = res == 1;
            return true;
        }
    }

    // #76: AVOC eARC fallback for non-Pontus TVs (Kant/MediaTek Crystal UHD, Tizen 6.0)
    public static bool TryGetEarcEnable(out bool enabled)
    {
        enabled = false;
        if (!Compat.IsLinux()) return false;
        lock (_busLock)
        {
            if (!TryCallNoArgGetLocked("GetEarcEnable", strictI32: true, out int val)) return false;
            enabled = val != 0;
            return true;
        }
    }

    // #76: AVOC digital audio output format fallback (pass-through detection)
    public static bool TryGetNordigUserDigitalAudioOutputFormat(out int format)
    {
        format = 0;
        if (!Compat.IsLinux()) return false;
        lock (_busLock) return TryCallNoArgGetLocked("GetNordigUserDigitalAudioOutputFormat", strictI32: true, out format);
    }

    private static readonly string[] GameModeMethods = { "GetRealGameMode", "GetGameMode", "GetCloudGameMode" };

    // #80: Game Mode detection (GetRealGameMode / GetGameMode / GetCloudGameMode)
    public static bool TryGetGameMode(out bool gameModeActive)
    {
        gameModeActive = false;
        if (!Compat.IsLinux()) return false;
        bool anyOk = false;
        lock (_busLock)
        {
            for (int i = 0; i < GameModeMethods.Length; i++)
            {
                if (TryCallNoArgGetLocked(GameModeMethods[i], strictI32: true, out int val))
                {
                    anyOk = true;
                    if (val == 1) { gameModeActive = true; return true; }
                }
            }
        }
        return anyOk;
    }
}
