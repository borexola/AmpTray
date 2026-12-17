using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using AmpTray.Logging;
using AmpTray.Platform;
using AmpTray.Ui;

namespace AmpTray.Linux;

/// <summary>
/// The hotkey in an X11 session: a passive grab of that one combo on the root window. The X server
/// reports it whatever has the keyboard, and no other key. One thread, only while there is a hotkey,
/// asleep in poll(2) until the server has something to say.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class X11Hotkey : IGlobalHotkey
{
    private Grab? _grab;

    public event Action? Pressed;
    public event Action<HotkeyResult>? Changed;
    public bool DesktopConfirms => false;

    public async Task<HotkeyResult> SetAsync(HotkeyCombo? combo, bool chosen)
    {
        Release();
        if (combo == null) return new(HotkeyState.Off);
        var grab = _grab = new Grab(combo, () => Pressed?.Invoke(), () => Changed?.Invoke(new(HotkeyState.Unavailable)));
        var state = await grab.Started;
        if (state != HotkeyState.Active && ReferenceEquals(_grab, grab)) Release();
        return new(state);
    }

    private void Release()
    {
        _grab?.Stop();
        _grab = null;
    }

    public void Dispose() => Release();

    /// <summary>
    /// Whether the window manager says a window is out of sight: minimized. Asked of the X server, for the
    /// toolkit tells only of a minimized window that is neither maximized nor full screen.
    /// </summary>
    public static bool IsMinimized(uint window)
    {
        const uint AnyType = 0, MaxWords = 64;
        IntPtr c = IntPtr.Zero;
        try
        {
            c = xcb_connect(IntPtr.Zero, IntPtr.Zero);
            if (xcb_connection_has_error(c) != 0) return false;
            uint state = Atom(c, "_NET_WM_STATE"), hidden = Atom(c, "_NET_WM_STATE_HIDDEN");
            if (state == 0 || hidden == 0) return false;
            IntPtr reply = xcb_get_property_reply(c, xcb_get_property(c, 0, window, state, AnyType, 0, MaxWords), IntPtr.Zero);
            if (reply == IntPtr.Zero) return false;
            bool found = false;
            IntPtr words = xcb_get_property_value(reply);
            for (int i = xcb_get_property_value_length(reply) / 4 - 1; i >= 0; i--) found |= (uint)Marshal.ReadInt32(words, i * 4) == hidden;
            Libc.free(reply);
            return found;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
        finally
        {
            if (c != IntPtr.Zero) xcb_disconnect(c);
        }
    }

    private static uint Atom(IntPtr c, string name)
    {
        IntPtr reply = xcb_intern_atom_reply(c, xcb_intern_atom(c, 1, (ushort)name.Length, name), IntPtr.Zero);
        if (reply == IntPtr.Zero) return 0;
        uint atom = (uint)Marshal.ReadInt32(reply, 8);
        Libc.free(reply);
        return atom;
    }

    /// <summary>The connection to the X server and the thread that owns it.</summary>
    private sealed class Grab
    {
        private const byte KeyPress = 2, KeyRelease = 3, MappingNotify = 34, BadAccess = 10;
        private const int MinKeycodeAt = 34, MaxKeycodeAt = 35; // in xcb_setup_t

        // Caps Lock and Num Lock count as modifiers to the server; the hotkey has to work with them on.
        private static readonly ushort[] Locks = { 0, 2, 16, 2 | 16 };

        private readonly HotkeyCombo _combo;
        private readonly Action _pressed, _lost;
        private readonly TaskCompletionSource<HotkeyState> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread _thread;
        private readonly int _wakeRead = -1, _wakeWrite = -1;
        private List<byte> _codes = new(); // the keys that are taken

        public Grab(HotkeyCombo combo, Action pressed, Action lost)
        {
            _combo = combo;
            _pressed = pressed;
            _lost = lost;
            var pipe = new int[2];
            if (Libc.pipe2(pipe, Libc.O_CLOEXEC) == 0) (_wakeRead, _wakeWrite) = (pipe[0], pipe[1]);
            _thread = new Thread(Run, 128 * 1024) { IsBackground = true, Name = "hotkey" };
            _thread.Start();
        }

        public Task<HotkeyState> Started => _started.Task;

        /// <summary>Ends the thread, and with its connection the grab.</summary>
        public void Stop()
        {
            if (_wakeWrite >= 0) Libc.close(_wakeWrite); // the thread sees its end of the pipe hang up
            if (!_thread.Join(2000)) return;
            if (_wakeRead >= 0) Libc.close(_wakeRead);
        }

        private void Run()
        {
            IntPtr c = IntPtr.Zero;
            try
            {
                if (_wakeRead < 0) { _started.TrySetResult(HotkeyState.Unavailable); return; }
                c = xcb_connect(IntPtr.Zero, IntPtr.Zero);
                if (xcb_connection_has_error(c) != 0) { _started.TrySetResult(HotkeyState.Unavailable); return; }
                IntPtr setup = xcb_get_setup(c);
                uint root = (uint)Marshal.ReadInt32(xcb_setup_roots_iterator(setup).Data);
                var state = Take(c, Keycodes(c, setup), root);
                if (state != HotkeyState.Active) { _started.TrySetResult(state); return; }
                _started.TrySetResult(state);
                Listen(c, setup, root);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                AppLog.Warn("hotkey", "xcb", "libxcb is missing", ("error", ex.Message));
                _started.TrySetResult(HotkeyState.Unavailable);
            }
            finally
            {
                if (c != IntPtr.Zero) xcb_disconnect(c);
            }
        }

        private void Listen(IntPtr c, IntPtr setup, uint root)
        {
            var gate = new HotkeyGate(repeatsAsRelease: true);
            var wait = new[] { new Libc.PollFd { Fd = xcb_get_file_descriptor(c), Events = Libc.POLLIN }, new Libc.PollFd { Fd = _wakeRead, Events = Libc.POLLIN } };
            while (true)
            {
                bool mapped = false;
                for (IntPtr e = xcb_poll_for_event(c); e != IntPtr.Zero; e = xcb_poll_for_event(c))
                {
                    int type = Marshal.ReadByte(e) & 0x7F;
                    uint time = (uint)Marshal.ReadInt32(e, 4);
                    Libc.free(e);
                    // The server's own clock: a held key comes as release and press with the same time.
                    if (type == KeyRelease) gate.Release(time);
                    else if (type == KeyPress) { if (gate.Press(time)) _pressed(); }
                    else if (type == MappingNotify) mapped = true;
                }
                if (xcb_connection_has_error(c) != 0) { _lost(); return; }
                if (mapped)
                {
                    // Another keyboard layout, and the letter may be on another key now. Or only another keyboard, which
                    // the server says with that keyboard's first key: letting go of the combo then would miss the press.
                    var codes = Keycodes(c, setup);
                    if (!codes.SequenceEqual(_codes))
                    {
                        xcb_ungrab_key(c, 0, root, 0x8000);
                        if (Take(c, codes, root) != HotkeyState.Active) { _lost(); return; }
                    }
                    continue; // asking the server may have read events
                }
                if (Libc.poll(wait, 2, -1) < 0 && Libc.LastErrno() != Libc.EINTR) { _lost(); return; }
                if (wait[1].Revents != 0) return;
            }
        }

        private HotkeyState Take(IntPtr c, List<byte> codes, uint root)
        {
            if (codes.Count == 0) return HotkeyState.Unavailable;
            ushort mods = (ushort)((_combo.Modifiers.HasFlag(HotkeyModifiers.Shift) ? 1 : 0) | (_combo.Modifiers.HasFlag(HotkeyModifiers.Ctrl) ? 4 : 0) |
                                   (_combo.Modifiers.HasFlag(HotkeyModifiers.Alt) ? 8 : 0) | (_combo.Modifiers.HasFlag(HotkeyModifiers.Super) ? 64 : 0));
            foreach (byte code in codes)
                foreach (ushort locks in Locks)
                {
                    IntPtr error = xcb_request_check(c, xcb_grab_key_checked(c, 1, root, (ushort)(mods | locks), code, 1, 1));
                    if (error == IntPtr.Zero) continue;
                    byte why = Marshal.ReadByte(error, 1);
                    Libc.free(error);
                    xcb_ungrab_key(c, 0, root, 0x8000);
                    return why == BadAccess ? HotkeyState.Taken : HotkeyState.Unavailable;
                }
            _codes = codes;
            return HotkeyState.Active;
        }

        /// <summary>The keys that give the combo's symbol: by the first layout if it has it, else by any other one that is set up.</summary>
        private List<byte> Keycodes(IntPtr c, IntPtr setup)
        {
            byte min = Marshal.ReadByte(setup, MinKeycodeAt), max = Marshal.ReadByte(setup, MaxKeycodeAt);
            var codes = new List<byte>();
            IntPtr reply = xcb_get_keyboard_mapping_reply(c, xcb_get_keyboard_mapping(c, min, (byte)(max - min + 1)), IntPtr.Zero);
            if (reply == IntPtr.Zero) return codes;
            int per = Marshal.ReadByte(reply, 1);
            IntPtr syms = xcb_get_keyboard_mapping_keysyms(reply);
            for (int column = 0; column < per && codes.Count == 0; column++)
                for (int key = 0; key <= max - min; key++)
                    if ((uint)Marshal.ReadInt32(syms, (key * per + column) * 4) == _combo.Key.KeySym) codes.Add((byte)(min + key));
            Libc.free(reply);
            return codes;
        }
    }

    private const string Xcb = "libxcb.so.1";

    [StructLayout(LayoutKind.Sequential)] private struct Cookie { public uint Sequence; }
    [StructLayout(LayoutKind.Sequential)] private struct ScreenIterator { public IntPtr Data; public int Rem; public int Index; }

    [DllImport(Xcb)] private static extern IntPtr xcb_connect(IntPtr display, IntPtr screen);
    [DllImport(Xcb)] private static extern void xcb_disconnect(IntPtr c);
    [DllImport(Xcb)] private static extern int xcb_connection_has_error(IntPtr c);
    [DllImport(Xcb)] private static extern int xcb_get_file_descriptor(IntPtr c);
    [DllImport(Xcb)] private static extern IntPtr xcb_get_setup(IntPtr c);
    [DllImport(Xcb)] private static extern ScreenIterator xcb_setup_roots_iterator(IntPtr setup);
    [DllImport(Xcb)] private static extern IntPtr xcb_poll_for_event(IntPtr c);
    [DllImport(Xcb)] private static extern IntPtr xcb_request_check(IntPtr c, Cookie cookie);
    [DllImport(Xcb)] private static extern Cookie xcb_grab_key_checked(IntPtr c, byte ownerEvents, uint window, ushort modifiers, byte key, byte pointerMode, byte keyboardMode);
    [DllImport(Xcb)] private static extern Cookie xcb_ungrab_key(IntPtr c, byte key, uint window, ushort modifiers);
    [DllImport(Xcb)] private static extern Cookie xcb_intern_atom(IntPtr c, byte onlyIfExists, ushort length, [MarshalAs(UnmanagedType.LPStr)] string name);
    [DllImport(Xcb)] private static extern IntPtr xcb_intern_atom_reply(IntPtr c, Cookie cookie, IntPtr error);
    [DllImport(Xcb)] private static extern Cookie xcb_get_property(IntPtr c, byte delete, uint window, uint property, uint type, uint offset, uint length);
    [DllImport(Xcb)] private static extern IntPtr xcb_get_property_reply(IntPtr c, Cookie cookie, IntPtr error);
    [DllImport(Xcb)] private static extern IntPtr xcb_get_property_value(IntPtr reply);
    [DllImport(Xcb)] private static extern int xcb_get_property_value_length(IntPtr reply);
    [DllImport(Xcb)] private static extern Cookie xcb_get_keyboard_mapping(IntPtr c, byte first, byte count);
    [DllImport(Xcb)] private static extern IntPtr xcb_get_keyboard_mapping_reply(IntPtr c, Cookie cookie, IntPtr error);
    [DllImport(Xcb)] private static extern IntPtr xcb_get_keyboard_mapping_keysyms(IntPtr reply);
}
