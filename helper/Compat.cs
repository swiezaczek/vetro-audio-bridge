global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}

namespace AudioBridge
{
internal static class Compat
{
    private static readonly bool _isLinux = RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
    private static readonly bool _isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
    private static readonly int _pid = Process.GetCurrentProcess().Id;

    public static bool IsLinux() => _isLinux;
    public static bool IsWindows() => _isWindows;
    public static int ProcessId => _pid;

    public static int InterlockedOr(ref int location, int value)
    {
        int current, next;
        do
        {
            current = Volatile.Read(ref location);
            next = current | value;
        } while (Interlocked.CompareExchange(ref location, next, current) != current);
        return current;
    }

    public static long MonotonicMs()
    {
        return (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
    }

    public static byte[] FromHexString(string hex)
    {
        if (string.IsNullOrEmpty(hex)) return Array.Empty<byte>();
        if ((hex.Length & 1) != 0) throw new FormatException("Invalid hex string length");
        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = byte.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }
        return bytes;
    }

    public static string ToHexString(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return string.Empty;
        var sb = new StringBuilder(data.Length * 2);
        for (int i = 0; i < data.Length; i++)
        {
            sb.Append(data[i].ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    public static string ToHexStringLower(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return string.Empty;
        var sb = new StringBuilder(data.Length * 2);
        for (int i = 0; i < data.Length; i++)
        {
            sb.Append(data[i].ToString("x2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    public static byte[] Sha256Hash(byte[] data)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(data);
    }

    public static byte[] Sha256Hash(byte[] data, int offset, int count)
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(data, offset, count);
    }

    public static string Sha256HexLower(byte[] data)
    {
        return ToHexStringLower(Sha256Hash(data));
    }

    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static extern IntPtr ReadLinkNative([MarshalAs(UnmanagedType.LPStr)] string path, byte[] buf, IntPtr bufsiz);

    public static string? ReadLinkTarget(string path)
    {
        if (!_isLinux) return null;
        try
        {
            var buf = new byte[4096];
            long n = ReadLinkNative(path, buf, (IntPtr)buf.Length).ToInt64();
            if (n <= 0) return null;
            return Encoding.UTF8.GetString(buf, 0, (int)n);
        }
        catch
        {
            return null;
        }
    }

    public static string Invariant(FormattableString s)
    {
        return FormattableString.Invariant(s);
    }
}
}
