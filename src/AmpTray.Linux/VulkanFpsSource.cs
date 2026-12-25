using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AmpTray.Service;

namespace AmpTray.Linux;

/// <summary>
/// Per-login-session receiver for the implicit Vulkan layer. This belongs to the desktop app,
/// not the root hardware monitor: games and the widget share XDG_RUNTIME_DIR.
/// </summary>
public sealed class VulkanFpsSource : IDisposable
{
    private readonly Socket _socket;
    private readonly Thread _thread;
    private readonly VulkanFpsTally _tally;
    private volatile bool _stopped;

    public VulkanFpsSource(string runtimeDirectory) : this(runtimeDirectory, null) { }

    internal VulkanFpsSource(string runtimeDirectory, Func<int, string?>? processName)
    {
        _tally = new VulkanFpsTally(processName);
        if (!Path.IsPathFullyQualified(runtimeDirectory) || !Directory.Exists(runtimeDirectory))
            throw new IOException("A login-session runtime directory is required.");
        string endpoint = EndpointName(runtimeDirectory);
        // The layer's limit: sun_path (108) less its formatting terminator.
        if (Encoding.UTF8.GetByteCount(endpoint) > 107)
            throw new IOException("The login-session runtime path is too long.");
        _socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
        try
        {
            int passCredentials = 1;
            if (setsockopt(_socket.Handle.ToInt32(), 1, 16, ref passCredentials, sizeof(int)) != 0)
                throw new IOException("Cannot identify FPS senders.");
            // Abstract sockets live in the network namespace, not the filesystem. Steam's
            // pressure-vessel shares our network but hides arbitrary XDG_RUNTIME_DIR files.
            // Keep the runtime path in the name to isolate sessions; SO_PASSCRED checks UID.
            try
            {
                _socket.Bind(new UnixDomainSocketEndPoint(endpoint));
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                throw new IOException("Another FPS receiver is already running.", ex);
            }
            _thread = new Thread(Read) { IsBackground = true, Name = "Vulkan FPS" };
            _thread.Start();
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The abstract address (leading NUL) both sides derive from XDG_RUNTIME_DIR. It must match
    /// fps_layer.c byte for byte: trailing slashes dropped, then "/amptray-fps.sock".
    /// </summary>
    internal static string EndpointName(string runtimeDirectory)
    {
        string directory = runtimeDirectory.TrimEnd('/');
        return "\0" + directory + "/amptray-fps.sock";
    }

    public IReadOnlyList<FpsEntry> Snapshot() => _tally.Snapshot(Stopwatch.GetTimestamp());

    private unsafe void Read()
    {
        // SCM_CREDENTIALS translates the sender's PID into our namespace. In particular, a
        // Steam pressure-vessel game reports a different getpid() from the desktop's /proc PID.
        byte* buffer = stackalloc byte[256];
        byte* control = stackalloc byte[32];
        var vector = new IoVector { Base = (IntPtr)buffer, Length = 256 };
        var descriptor = new PollDescriptor { File = _socket.Handle.ToInt32(), Events = 1 };
        while (!_stopped)
        {
            if (poll(ref descriptor, 1, 500) <= 0 || _stopped) continue;
            var message = new MessageHeader
            {
                Vectors = (IntPtr)(&vector), VectorCount = 1,
                Control = (IntPtr)control, ControlLength = 32
            };
            nint count = recvmsg(descriptor.File, ref message, 0x40); // MSG_DONTWAIT after poll
            if (count < 0) { if (!_stopped) Thread.Sleep(100); continue; }
            if (count == 0 || count >= 256 || message.Flags != 0 || message.ControlLength < 28) continue;
            // cmsghdr: size_t length, int level, int type; then ucred: pid, uid, gid.
            if (*(nuint*)control != 28 || *(int*)(control + 8) != 1 || *(int*)(control + 12) != 2
                || *(uint*)(control + 20) != getuid()) continue;
            int pid = *(int*)(control + 16);
            _tally.Add(Encoding.ASCII.GetString(buffer, (int)count), Stopwatch.GetTimestamp(), pid);
        }
    }

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        // poll has a finite wait; don't close/reuse its descriptor underneath the reader.
        _thread.Join(1500);
        _socket.Dispose();
        // The kernel releases an abstract address when the socket closes, including on a crash.
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVector { public IntPtr Base; public nuint Length; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor { public int File; public short Events; public short Returned; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MessageHeader
    {
        public IntPtr Name;
        public uint NameLength;
        public IntPtr Vectors;
        public nuint VectorCount;
        public IntPtr Control;
        public nuint ControlLength;
        public int Flags;
    }
    [DllImport("libc", SetLastError = true)]
    private static extern int setsockopt(int socket, int level, int option, ref int value, uint length);
    [DllImport("libc", SetLastError = true)]
    private static extern nint recvmsg(int socket, ref MessageHeader message, int flags);
    [DllImport("libc", SetLastError = true)]
    private static extern int poll(ref PollDescriptor descriptor, nuint count, int timeout);
    [DllImport("libc")]
    private static extern uint getuid();
}

/// <summary>Bounded, monotonic-time tally. Multiple swapchains are never added together.</summary>
internal sealed class VulkanFpsTally
{
    private sealed record Sample(int Pid, string Name, double Fps, long At);
    private readonly Dictionary<(int Pid, ulong Device, ulong Chain), Sample> _samples = new();
    private readonly object _gate = new();
    private readonly Func<int, string?> _name;
    internal VulkanFpsTally(Func<int, string?>? name = null) => _name = name ?? ProcessName;

    internal void Add(string message, long now, int? senderPid = null)
    {
        var parts = message.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 6 || parts[0] != "ATFPS1"
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0
            || !ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out ulong device)
            || !ulong.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out ulong chain)
            || !ulong.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out ulong frames)
            || !ulong.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out ulong ns)
            || device == 0 || chain == 0 || frames == 0 || frames > 1_000_000
            || ns < 250_000_000 || ns > 5_000_000_000)
            return;
        double fps = frames * 1_000_000_000.0 / ns;
        if (fps > 100_000) return;
        if (senderPid is { } actual)
        {
            if (actual <= 0) return;
            pid = actual;
        }
        lock (_gate)
        {
            Prune(now);
            var key = (pid, device, chain);
            if (_samples.Count >= 256 && !_samples.ContainsKey(key)) return;
            string? name = _samples.TryGetValue(key, out var prior) ? prior.Name : _name(pid);
            if (string.IsNullOrWhiteSpace(name)) return; // gone, inaccessible or the widget itself
            _samples[key] = new Sample(pid, name, fps, now);
        }
    }

    internal IReadOnlyList<FpsEntry> Snapshot(long now)
    {
        lock (_gate)
        {
            Prune(now);
            return _samples.Values.GroupBy(s => s.Pid)
                .Select(g => g.MaxBy(s => s.Fps)!)
                .OrderByDescending(s => s.Fps).ThenBy(s => s.Pid).Take(16)
                .Select(s => new FpsEntry(s.Pid, s.Name, s.Fps)).ToArray();
        }
    }

    private void Prune(long now)
    {
        foreach (var key in _samples.Where(p => now < p.Value.At
                     || Stopwatch.GetElapsedTime(p.Value.At, now).TotalSeconds >= 2).Select(p => p.Key).ToArray())
            _samples.Remove(key);
    }

    private static string? ProcessName(int pid)
    {
        if (pid == Environment.ProcessId) return null;
        try
        {
            string name = File.ReadAllText($"/proc/{pid}/comm").Trim();
            return new string(name.Where(c => !char.IsControl(c)).Take(80).ToArray());
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
