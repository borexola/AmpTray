using System;
using System.Threading.Tasks;
using Avalonia.Threading;
using AmpTray.Linux;
using AmpTray.Platform;
using AmpTray.Ui;

namespace AmpTray.Avalonia;

/// <summary>The hotkey that shows and hides the widget, through whatever this desktop offers for it.</summary>
public partial class App
{
    private HotkeyController? _hotkey;

    public HotkeyController Hotkey => _hotkey!;

    private void InitHotkey()
    {
        _hotkey = new HotkeyController(CreateHotkey(), windows: false,
            () => _settings.ToggleHotkey, v => { _settings.ToggleHotkey = v; _settings.Save(); }, run => Dispatcher.UIThread.Post(run));
        _hotkey.Pressed += ToggleByHotkey;
        _hotkey.Changed += () =>
        {
            RefreshMenu(); // without a tray, hiding is offered only while the hotkey works
            if (_settings.ToggleHotkey == "") ShowIfLost(); // removed while the widget was hidden
        };
    }

    private IGlobalHotkey CreateHotkey()
    {
        if (!OperatingSystem.IsLinux()) return new NoGlobalHotkey();
        // The widget itself runs through XWayland there, but the X server only hears keys meant for its own windows.
        bool wayland = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
                       Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland";
        return wayland
            ? new PortalHotkey(() => _settings.HotkeyRequest, n => { _settings.HotkeyRequest = n; _settings.Save(); }, SettingsWindowName)
            : new X11Hotkey();
    }

    /// <summary>Settings in the portal's terms, so the desktop's own window opens in front of it.</summary>
    private string SettingsWindowName() =>
        _settingsWindow?.TryGetPlatformHandle() is { HandleDescriptor: "XID" } h ? "x11:" + h.Handle.ToString("x") : "";

    private async Task StartHotkeyAsync()
    {
        bool expected = _settings.ToggleHotkey != "";
        await _hotkey!.StartAsync();
        if (expected && !_hotkey.Works) ShowIfLost();
    }

    /// <summary>Hidden, with neither a hotkey nor a tray icon: nothing would bring it back.</summary>
    private void ShowIfLost()
    {
        if (TrayAvailable || _window is not { Shown: false }) return;
        // Card 1's widget switched off and no other card's on screen either: it is card 1's that comes back.
        if (!System.Linq.Enumerable.Any(_cardWidgets.Values, w => w.Shown)) WantMainWidget();
        SetVisible(true);
    }

    /// <summary>The hotkey: what a click on the tray icon does, but the game or app in front keeps the keyboard.</summary>
    private void ToggleByHotkey()
    {
        if (_window == null) return;
        bool minimized = OperatingSystem.IsLinux() && _window.Surface.TryGetPlatformHandle() is { HandleDescriptor: "XID" } h && X11Hotkey.IsMinimized((uint)h.Handle);
        SetVisible(!AppShown || (minimized && !MainOff), quietly: true);
    }
}
