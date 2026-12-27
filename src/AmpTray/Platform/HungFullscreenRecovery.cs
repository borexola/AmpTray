using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AmpTray.Logging;

namespace AmpTray.Platform;

/// <summary>
/// A hung exclusive renderer can keep scanning out its last frame despite foreground/minimise requests.
/// Briefly switching to an empty desktop and back releases it. This is only an urgent-warning fallback,
/// on its own thread: never share input with the game, and never wait on the WPF dispatcher.
/// </summary>
internal sealed class HungFullscreenRecovery
{
    private readonly IntPtr _game;
    private readonly uint _gamePid;
    private readonly Thread _thread;
    private int _cancelled, _running = 1;

    internal IntPtr Warning { get; }
    internal bool Running => Volatile.Read(ref _running) != 0;

    internal HungFullscreenRecovery(IntPtr game, IntPtr warning)
    {
        _game = game;
        Warning = warning;
        GetWindowThreadProcessId(game, out _gamePid);
        _thread = new Thread(Run) { IsBackground = true, Name = "AmpTray warning desktop" };
        try { _thread.Start(); }
        catch { Volatile.Write(ref _running, 0); throw; }
    }

    internal void Cancel() => Volatile.Write(ref _cancelled, 1);

    /// <summary>Exit must give a switch already in progress time to return. The worker never needs the UI thread.</summary>
    internal void Stop()
    {
        Cancel();
        if (Running) _thread.Join(1500);
    }

    private bool StillNeeded()
    {
        GetWindowThreadProcessId(_game, out uint pid);
        GetWindowThreadProcessId(Warning, out uint owner);
        return Volatile.Read(ref _cancelled) == 0 && pid == _gamePid && _gamePid != 0
            && owner == (uint)Environment.ProcessId && IsWindowVisible(Warning)
            && GetForegroundWindow() == _game && IsHungAppWindow(_game)
            && TopmostKeeper.IsExclusiveFullscreenActive();
    }

    private void Run()
    {
        IntPtr original = IntPtr.Zero, temporary = IntPtr.Zero;
        // Not owned: SetThreadDesktop restores this thread's association before closing the new desktop.
        IntPtr threadDesktop = GetThreadDesktop(GetCurrentThreadId());
        string temporaryName = "AmpTray-warning-" + Guid.NewGuid().ToString("N");
        string? originalName = null;
        bool switched = false, restored = false;
        try
        {
            if (!StillNeeded()) return;
            original = OpenInputDesktop(0, false, DesktopSwitch);
            originalName = Name(original);
            if (originalName == null) return; // locked/secure desktop, or access refused
            temporary = CreateDesktop(temporaryName, IntPtr.Zero, IntPtr.Zero, 0, DesktopSwitch | DesktopCreateWindow, IntPtr.Zero);
            if (temporary == IntPtr.Zero) return;
            if (threadDesktop == IntPtr.Zero || !SetThreadDesktop(threadDesktop)) return;
            // The user may have switched away, cancelled the warning or locked the PC while this was queued.
            if (!StillNeeded() || InputName() != originalName) return;
            switched = SwitchDesktop(temporary);
            if (!switched) return;
            Thread.Sleep(250);
        }
        catch (Exception ex)
        {
            AppLog.Warn("window", "hung-recovery", "The emergency desktop switch failed", ex);
        }
        finally
        {
            // Cancellation after switching never skips restoration. Do not override a lock screen, UAC prompt
            // or a different desktop selected meanwhile: only switch back while our own empty desktop is input.
            if (switched)
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (InputName() != temporaryName) break;
                    if (SwitchDesktop(original)) { restored = true; break; }
                    Thread.Sleep(50);
                }
                string? input = InputName();
                if (input == temporaryName)
                    AppLog.Warn("window", "hung-recovery", "Windows refused to return from the emergency desktop");
                else
                    AppLog.Info("window", "hung-recovery", "Emergency desktop switch for a hung fullscreen game finished",
                        ("restored", restored), ("originalInput", input == originalName));
            }
            if (threadDesktop != IntPtr.Zero) SetThreadDesktop(threadDesktop);
            if (temporary != IntPtr.Zero) CloseDesktop(temporary);
            if (original != IntPtr.Zero) CloseDesktop(original);
            Volatile.Write(ref _running, 0);
        }
    }

    private static string? InputName()
    {
        IntPtr desktop = OpenInputDesktop(0, false, DesktopSwitch);
        try { return Name(desktop); }
        finally { if (desktop != IntPtr.Zero) CloseDesktop(desktop); }
    }

    private static string? Name(IntPtr desktop)
    {
        if (desktop == IntPtr.Zero) return null;
        var text = new StringBuilder(256);
        return GetUserObjectInformation(desktop, 2, text, text.Capacity * sizeof(char), out _) ? text.ToString() : null;
    }

    private const uint DesktopCreateWindow = 0x2, DesktopSwitch = 0x100;
    [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool SwitchDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder info, int bytes, out int needed);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
