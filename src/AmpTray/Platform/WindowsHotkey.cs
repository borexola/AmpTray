using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Interop;
using AmpTray.Logging;
using AmpTray.Ui;

namespace AmpTray.Platform;

/// <summary>
/// The hotkey on Windows: RegisterHotKey on a window that is never shown. Windows itself watches for
/// the combo and posts one message when it is pressed; no other key reaches the app, there is no
/// keyboard hook, and nothing runs in between. Use from the UI thread only.
/// </summary>
public sealed class WindowsHotkey : IGlobalHotkey
{
    private const int Id = 1;
    private const int WM_HOTKEY = 0x0312;
    private const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private HwndSource? _window; // only while there is a hotkey

    public event Action? Pressed;
    public event Action<HotkeyResult>? Changed { add { } remove { } }
    public bool DesktopConfirms => false;

    public Task<HotkeyResult> SetAsync(HotkeyCombo? combo, bool chosen) => Task.FromResult(Set(combo));

    private HotkeyResult Set(HotkeyCombo? combo)
    {
        Release();
        if (combo == null) return new(HotkeyState.Off);
        try
        {
            _window = new HwndSource(new HwndSourceParameters("AmpTray hotkey") { ParentWindow = HWND_MESSAGE, WindowStyle = 0, Width = 0, Height = 0 });
            _window.AddHook(OnMessage);
            if (RegisterHotKey(_window.Handle, Id, Modifiers(combo) | MOD_NOREPEAT, (uint)combo.Key.VirtualKey)) return new(HotkeyState.Active);

            int error = Marshal.GetLastWin32Error();
            Release();
            if (error == ERROR_HOTKEY_ALREADY_REGISTERED) return new(HotkeyState.Taken);
            AppLog.Warn("hotkey", "failed", "Windows refused the hotkey", ("code", error));
        }
        catch (Exception ex)
        {
            Release();
            AppLog.Warn("hotkey", "failed", "Could not set the hotkey", ("error", ex.Message));
        }
        return new(HotkeyState.Unavailable);
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WM_HOTKEY || wParam.ToInt64() != Id) return IntPtr.Zero;
        handled = true;
        Pressed?.Invoke();
        return IntPtr.Zero;
    }

    private void Release()
    {
        if (_window == null) return;
        UnregisterHotKey(_window.Handle, Id);
        _window.RemoveHook(OnMessage);
        _window.Dispose();
        _window = null;
    }

    public void Dispose() => Release();

    private static uint Modifiers(HotkeyCombo combo) =>
        (combo.Modifiers.HasFlag(HotkeyModifiers.Ctrl) ? MOD_CONTROL : 0) |
        (combo.Modifiers.HasFlag(HotkeyModifiers.Alt) ? MOD_ALT : 0) |
        (combo.Modifiers.HasFlag(HotkeyModifiers.Shift) ? MOD_SHIFT : 0);

    /// <summary>
    /// On many layouts AltGr is Ctrl+Alt to Windows, so a hotkey such as Ctrl+Alt+E takes a letter away
    /// (Polish ę, the euro sign). True when the combo types something on the layout in use.
    /// </summary>
    public static bool TypesCharacter(HotkeyCombo combo) => TypesCharacter(combo, GetKeyboardLayout(0));

    internal static bool TypesCharacter(HotkeyCombo combo, IntPtr layout)
    {
        if (!combo.Modifiers.HasFlag(HotkeyModifiers.Ctrl | HotkeyModifiers.Alt)) return false;
        const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;
        var down = new byte[256];
        down[VK_CONTROL] = down[VK_MENU] = 0x80;
        if (combo.Modifiers.HasFlag(HotkeyModifiers.Shift)) down[VK_SHIFT] = 0x80;
        uint vk = (uint)combo.Key.VirtualKey;
        var text = new StringBuilder(8);
        // Flag 4: leave the keyboard state alone, or asking about a dead key would change what is typed next.
        int n = ToUnicodeEx(vk, MapVirtualKeyEx(vk, 0, layout), down, text, text.Capacity, 4, layout);
        return n < 0 || (n > 0 && !char.IsControl(text[0]));
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint MapVirtualKeyEx(uint code, uint type, IntPtr layout);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, StringBuilder text, int size, uint flags, IntPtr layout);
}
