using System.Runtime.InteropServices;

namespace AmpTray.Linux;

/// <summary>The few libc calls the Linux side needs: file descriptors, flock(2) and poll(2).</summary>
internal static class Libc
{
    public const int O_RDONLY = 0;
    public const int O_RDWR = 2;
    public const int O_CREAT = 0x40;
    public const int O_CLOEXEC = 0x80000;

    public const int LOCK_SH = 1;
    public const int LOCK_EX = 2;
    public const int LOCK_NB = 4;
    public const int LOCK_UN = 8;

    public const int ENOENT = 2;
    public const int EINTR = 4;
    public const int EAGAIN = 11; // == EWOULDBLOCK

    [DllImport("libc", SetLastError = true)]
    public static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

    [DllImport("libc", SetLastError = true)]
    public static extern int flock(int fd, int operation);

    [DllImport("libc", SetLastError = true)]
    public static extern int close(int fd);

    public const short POLLIN = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int Fd;
        public short Events, Revents;
    }

    /// <summary>Sleeps until one of the descriptors has something, or for <paramref name="timeout"/> ms (-1: for ever).</summary>
    [DllImport("libc", SetLastError = true)]
    public static extern int poll([In, Out] PollFd[] fds, nuint count, int timeout);

    [DllImport("libc", SetLastError = true)]
    public static extern int pipe2([Out] int[] fds, int flags);

    [DllImport("libc")]
    public static extern void free(System.IntPtr memory);

    /// <summary>glibc only: hands the memory it keeps after free() back to the system.</summary>
    [DllImport("libc")]
    public static extern int malloc_trim(nuint keep);

    public static int LastErrno() => Marshal.GetLastPInvokeError();

    public static string Describe(int errno) => Marshal.GetPInvokeErrorMessage(errno);
}
