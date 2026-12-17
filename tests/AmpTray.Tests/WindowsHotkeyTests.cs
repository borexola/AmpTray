using System;
using System.Runtime.InteropServices;
using AmpTray.Platform;
using AmpTray.Ui;
using Xunit;

namespace AmpTray.Tests;

public class WindowsHotkeyTests
{
    private static HotkeyCombo Combo(string text) => HotkeyCombo.TryParse(text, out var c) ? c : throw new ArgumentException(text);

    private static HotkeyState Set(WindowsHotkey hotkey, string? combo) =>
        hotkey.SetAsync(combo == null ? null : Combo(combo), chosen: true).Result.State;

    [Fact]
    public void A_combo_can_be_held_once_and_is_free_again_when_given_up() => Sta.Run(() =>
    {
        // Nobody has these on a build machine.
        const string one = "Ctrl+Alt+Shift+F23", two = "Ctrl+Alt+Shift+F24";
        using var a = new WindowsHotkey();
        using var b = new WindowsHotkey();
        Assert.Equal(HotkeyState.Active, Set(a, one));
        Assert.Equal(HotkeyState.Taken, Set(b, one));
        Assert.Equal(HotkeyState.Active, Set(b, two));
        Assert.Equal(HotkeyState.Active, Set(a, one)); // asking again for one's own is fine

        Assert.Equal(HotkeyState.Off, Set(a, null));
        Assert.Equal(HotkeyState.Active, Set(b, one));
        b.Dispose();
        Assert.Equal(HotkeyState.Active, Set(a, one));
    });

    [Fact]
    public void Letters_typed_with_AltGr_are_recognised() => Sta.Run(() =>
    {
        IntPtr polish = LoadKeyboardLayout("00000415", 0), us = LoadKeyboardLayout("00000409", 0);
        // LoadKeyboardLayout answers with another layout where the one asked for is not installed.
        if (((long)polish & 0xFFFF) == 0x0415)
        {
            Assert.True(WindowsHotkey.TypesCharacter(Combo("Ctrl+Alt+E"), polish)); // ę
            Assert.False(WindowsHotkey.TypesCharacter(Combo("Ctrl+Alt+F9"), polish));
        }
        if (((long)us & 0xFFFF) == 0x0409) Assert.False(WindowsHotkey.TypesCharacter(Combo("Ctrl+Alt+E"), us));
        Assert.False(WindowsHotkey.TypesCharacter(Combo("Ctrl+Shift+E"), polish));
    });

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadKeyboardLayout(string id, uint flags);
}
