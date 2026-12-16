using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace AudioBridge;

/// <summary>
/// Cross-shard advisory mutex on /tmp/vetro-hdmi-edid.lock shared between vetro-audio-bridge
/// and vetro-lldv-bridge. Uses Linux kernel flock(2) so any crash / SIGKILL automatically releases the lock.
/// On non-Linux hosts (Windows unit tests), falls back to an exclusive FileStream lock for faithful concurrency testing.
/// </summary>
public sealed class CrossShardLock : IDisposable
{
    public const string DefaultLockPath = "/tmp/vetro-hdmi-edid.lock";
    public const int DefaultTimeoutMs = 10000;
    public const int RestoreTimeoutMs = 4000;
    private const int PollStepMs = 50;

    private const int O_CREAT = 0x40;
    private const int O_RDWR = 0x02;
    private const int O_CLOEXEC = 0x80000;
    private const int LOCK_EX = 2;
    private const int LOCK_NB = 4;
    private const int LOCK_UN = 8;
    private const int EWOULDBLOCK = 11; // EAGAIN on Linux ARMv7/x86_64
    private const int EINTR = 4;

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int NativeOpen([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int NativeFlock(int fd, int operation);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int NativeClose(int fd);

    private int _fd = -1;
    private FileStream? _fallbackStream;
    private bool _disposed;

    public string LockPath { get; }

    private CrossShardLock(string path, int fd, FileStream? fallbackStream)
    {
        LockPath = path;
        _fd = fd;
        _fallbackStream = fallbackStream;
    }

    public static bool TryAcquire(
        string lockPath,
        int timeoutMs,
        out CrossShardLock? acquired,
        out string error)
    {
        acquired = null;
        error = "";
        int effectiveTimeout = Math.Max(0, timeoutMs);
        long deadlineMs = Compat.MonotonicMs() + effectiveTimeout;

        if (Compat.IsLinux())
        {
            int fd = NativeOpen(lockPath, O_CREAT | O_RDWR | O_CLOEXEC, 0x1A4 /* 0644 */);
            if (fd < 0)
            {
                int err = Marshal.GetLastWin32Error();
                error = $"lock-open-failed(errno={err})";
                return false;
            }

            while (true)
            {
                int rc = NativeFlock(fd, LOCK_EX | LOCK_NB);
                if (rc == 0)
                {
                    acquired = new CrossShardLock(lockPath, fd, null);
                    return true;
                }
                int errno = Marshal.GetLastWin32Error();
                if (errno == EINTR) continue;
                if (errno != EWOULDBLOCK)
                {
                    NativeClose(fd);
                    error = $"lock-flock-failed(errno={errno})";
                    return false;
                }
                if (Compat.MonotonicMs() >= deadlineMs)
                {
                    NativeClose(fd);
                    error = "edid-lock-timeout";
                    return false;
                }
                Thread.Sleep(PollStepMs);
            }
        }
        else
        {
            // Non-Linux (Windows host tests): exclusive FileShare.None FileStream lock
            string? dir = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            while (true)
            {
                try
                {
                    var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    acquired = new CrossShardLock(lockPath, -1, fs);
                    return true;
                }
                catch (IOException)
                {
                    if (Compat.MonotonicMs() >= deadlineMs)
                    {
                        error = "edid-lock-timeout";
                        return false;
                    }
                    Thread.Sleep(PollStepMs);
                }
                catch (Exception ex)
                {
                    error = "lock-open-failed:" + ex.Message;
                    return false;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_fd >= 0)
        {
            try { NativeFlock(_fd, LOCK_UN); } catch { }
            try { NativeClose(_fd); } catch { }
            _fd = -1;
        }
        if (_fallbackStream != null)
        {
            try { _fallbackStream.Dispose(); } catch { }
            _fallbackStream = null;
        }
    }
}
