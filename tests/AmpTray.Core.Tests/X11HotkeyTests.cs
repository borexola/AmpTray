using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using AmpTray.Linux;
using AmpTray.Platform;
using AmpTray.Ui;
using Xunit;

namespace AmpTray.Tests;

/// <summary>
/// Presses real keys, so only on an X server started for it (Xvfb): set AMPTRAY_TEST_X11=1 there.
/// Never on a desktop somebody is using.
/// </summary>
[SupportedOSPlatform("linux")]
public class X11HotkeyTests
{
    private static bool Skip => !OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("AMPTRAY_TEST_X11") != "1";

    private static HotkeyCombo Combo(string text) => HotkeyCombo.TryParse(text, out var c) ? c : throw new ArgumentException(text);

    [Fact]
    public async Task The_combo_is_heard_once_per_press_and_nobody_else_can_take_it()
    {
        if (Skip) return;

        IntPtr display = XOpenDisplay(IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, display);
        uint ctrl = XKeysymToKeycode(display, 0xFFE3), alt = XKeysymToKeycode(display, 0xFFE9), w = XKeysymToKeycode(display, 'w'), caps = XKeysymToKeycode(display, 0xFFE5);
        void Key(uint code, bool down) { XTestFakeKeyEvent(display, code, down, 0); XSync(display, false); }
        void Chord(int holdMs)
        {
            Key(ctrl, true); Key(alt, true); Key(w, true);
            Thread.Sleep(holdMs);
            Key(w, false); Key(alt, false); Key(ctrl, false);
            Thread.Sleep(150);
        }

        int presses = 0;
        using var hotkey = new X11Hotkey();
        hotkey.Pressed += () => Interlocked.Increment(ref presses);
        Assert.Equal(HotkeyState.Active, (await hotkey.SetAsync(Combo("Ctrl+Alt+W"), chosen: true)).State);

        Chord(30);
        Assert.Equal(1, presses);
        Chord(30);
        Assert.Equal(2, presses);
        Chord(1500); // long enough for the server to repeat it
        Assert.Equal(3, presses);

        Key(w, true); Key(w, false); // the letter alone is none of its business
        Thread.Sleep(150);
        Assert.Equal(3, presses);

        Key(caps, true); Key(caps, false);
        Chord(30);
        Key(caps, true); Key(caps, false);
        Assert.Equal(4, presses);

        using (var other = new X11Hotkey())
        {
            Assert.Equal(HotkeyState.Taken, (await other.SetAsync(Combo("Ctrl+Alt+W"), chosen: true)).State);
            Assert.Equal(HotkeyState.Active, (await other.SetAsync(Combo("Ctrl+Alt+Q"), chosen: true)).State);
            Assert.Equal(HotkeyState.Off, (await hotkey.SetAsync(null, chosen: false)).State);
            Chord(30);
            Assert.Equal(4, presses); // given up
            Assert.Equal(HotkeyState.Active, (await other.SetAsync(Combo("Ctrl+Alt+W"), chosen: true)).State);
        }
        Assert.Equal(HotkeyState.Active, (await hotkey.SetAsync(Combo("Ctrl+Alt+W"), chosen: false)).State);
        Chord(30);
        Assert.Equal(5, presses);
        XCloseDisplay(display);
    }

    [Fact]
    public async Task A_press_right_after_a_keyboard_change_is_not_lost()
    {
        if (Skip) return;

        IntPtr display = XOpenDisplay(IntPtr.Zero);
        Assert.NotEqual(IntPtr.Zero, display);
        uint ctrl = XKeysymToKeycode(display, 0xFFE3), alt = XKeysymToKeycode(display, 0xFFE9), w = XKeysymToKeycode(display, 'w');
        int presses = 0;
        using var hotkey = new X11Hotkey();
        hotkey.Pressed += () => Interlocked.Increment(ref presses);
        Assert.Equal(HotkeyState.Active, (await hotkey.SetAsync(Combo("Ctrl+Alt+W"), chosen: true)).State);

        // The server tells everyone "the keyboard changed", as it does when the next key comes from another keyboard.
        IntPtr changer = XOpenDisplay(IntPtr.Zero);
        bool done = false;
        var changes = new Thread(() =>
        {
            for (int n = 0; !Volatile.Read(ref done); n++)
            {
                XChangeKeyboardMapping(changer, 250, 1, new nuint[] { n % 2 == 0 ? 'x' : 'y' }, 1);
                XSync(changer, false);
            }
        });
        changes.Start();
        int heard = 0;
        for (int i = 0; i < 100; i++)
        {
            int before = Volatile.Read(ref presses);
            foreach (uint key in new[] { ctrl, alt, w }) XTestFakeKeyEvent(display, key, true, 0);
            XSync(display, false);
            Thread.Sleep(5);
            foreach (uint key in new[] { w, alt, ctrl }) XTestFakeKeyEvent(display, key, false, 0);
            XSync(display, false);
            if (SpinWait.SpinUntil(() => Volatile.Read(ref presses) == before + 1, 300)) heard++;
            Thread.Sleep(20); // sooner would be a held key that repeats
        }
        Volatile.Write(ref done, true);
        changes.Join();
        XCloseDisplay(changer);
        Assert.Equal(100, heard);

        // Another layout: the letter moves to another key, and the hotkey with it.
        void Press(uint letter)
        {
            foreach (uint key in new[] { ctrl, alt, letter }) XTestFakeKeyEvent(display, key, true, 0);
            foreach (uint key in new[] { letter, alt, ctrl }) XTestFakeKeyEvent(display, key, false, 0);
            XSync(display, false);
            Thread.Sleep(200);
        }
        uint q = XKeysymToKeycode(display, 'q');
        XChangeKeyboardMapping(display, (int)w, 2, new nuint[] { 'q', 'Q' }, 1);
        XChangeKeyboardMapping(display, (int)q, 2, new nuint[] { 'w', 'W' }, 1);
        XSync(display, false);
        Thread.Sleep(200);
        int soFar = Volatile.Read(ref presses);
        Press(w);
        Assert.Equal(soFar, presses);
        Press(q);
        Assert.Equal(soFar + 1, presses);
        XChangeKeyboardMapping(display, (int)w, 2, new nuint[] { 'w', 'W' }, 1);
        XChangeKeyboardMapping(display, (int)q, 2, new nuint[] { 'q', 'Q' }, 1);
        XCloseDisplay(display);
    }

    [Fact]
    public void The_toggle_command_counts_every_time_and_the_plain_one_still_shows()
    {
        if (!OperatingSystem.IsLinux()) return;

        using var tmp = new TempDir();
        string before = SingleInstance.Dir;
        SingleInstance.Dir = tmp.File("run");
        try
        {
            Assert.True(SingleInstance.TryAcquire());
            File.WriteAllText(SingleInstance.ToggleFlagPath, "from before"); // not meant for now
            int shows = 0, toggles = 0;
            using (SingleInstance.WatchShow(() => Interlocked.Increment(ref shows), () => Interlocked.Increment(ref toggles)))
            {
                for (int i = 1; i <= 3; i++)
                {
                    Assert.False(SingleInstance.TryAcquire(toggle: true));
                    // At once where the desktop has a file watch to give, within a second where it has not.
                    Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref toggles) == i, 5000), $"toggle {i}: {toggles}");
                }
                Assert.Equal(0, shows);
                Assert.False(SingleInstance.TryAcquire());
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref shows) == 1, 5000));
                Thread.Sleep(100);
                Assert.Equal(3, toggles);
            }
        }
        finally
        {
            SingleInstance.Release();
            SingleInstance.Dir = before;
        }
    }

    private const string X11 = "libX11.so.6";
    [DllImport(X11)] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(X11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(X11)] private static extern byte XKeysymToKeycode(IntPtr display, nuint keysym);
    [DllImport(X11)] private static extern int XChangeKeyboardMapping(IntPtr display, int firstKeycode, int symsPerKeycode, nuint[] syms, int codes);
    [DllImport(X11)] private static extern int XSync(IntPtr display, bool discard);
    [DllImport("libXtst.so.6")] private static extern int XTestFakeKeyEvent(IntPtr display, uint keycode, bool press, nuint delay);
}
