using System;
using System.Collections.Generic;
using System.Linq;

namespace AmpTray.Ui;

[Flags]
public enum HotkeyModifiers { None = 0, Ctrl = 1, Alt = 2, Shift = 4, Super = 8 }

/// <summary>Why a combo cannot be used as the hotkey.</summary>
public enum HotkeyProblem { None, NeedsModifier, WindowsKey, DebuggerKey, FullScreenKey, SystemCombo }

/// <summary>A key the hotkey may use, under its name in each system: Windows virtual key, X11 keysym, and the name the desktop portal takes.</summary>
public sealed record HotkeyKey(string Name, int VirtualKey, uint KeySym, string PortalName)
{
    /// <summary>F1 to F24, Pause and Scroll Lock type nothing, so they may be used on their own.</summary>
    public bool WorksAlone => VirtualKey is >= 0x70 and <= 0x87 or 0x13 or 0x91;

    private static readonly Dictionary<string, HotkeyKey> ByName = Build().ToDictionary(k => k.Name, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<int, HotkeyKey> ByVirtualKey = ByName.Values.ToDictionary(k => k.VirtualKey);

    public static IReadOnlyCollection<HotkeyKey> All => ByName.Values;

    public static HotkeyKey? Find(string name) => ByName.GetValueOrDefault(name);

    public static HotkeyKey? Find(int virtualKey) => ByVirtualKey.GetValueOrDefault(virtualKey);

    private static IEnumerable<HotkeyKey> Build()
    {
        for (char c = 'A'; c <= 'Z'; c++) yield return new(c.ToString(), c, char.ToLowerInvariant(c), char.ToLowerInvariant(c).ToString());
        for (char c = '0'; c <= '9'; c++) yield return new(c.ToString(), c, c, c.ToString());
        for (int i = 1; i <= 24; i++) yield return new("F" + i, 0x6F + i, (uint)(0xFFBD + i), "F" + i);
        yield return new("Insert", 0x2D, 0xFF63, "Insert");
        yield return new("Delete", 0x2E, 0xFFFF, "Delete");
        yield return new("Home", 0x24, 0xFF50, "Home");
        yield return new("End", 0x23, 0xFF57, "End");
        yield return new("PageUp", 0x21, 0xFF55, "Page_Up");
        yield return new("PageDown", 0x22, 0xFF56, "Page_Down");
        yield return new("Left", 0x25, 0xFF51, "Left");
        yield return new("Up", 0x26, 0xFF52, "Up");
        yield return new("Right", 0x27, 0xFF53, "Right");
        yield return new("Down", 0x28, 0xFF54, "Down");
        yield return new("Space", 0x20, 0x20, "space");
        yield return new("Pause", 0x13, 0xFF13, "Pause");
        yield return new("ScrollLock", 0x91, 0xFF14, "Scroll_Lock");
    }
}

/// <summary>
/// The key combo that shows and hides the widget: what it may be, and how it is written, in the
/// settings file and on screen ("Ctrl+Alt+W").
/// </summary>
public sealed record HotkeyCombo(HotkeyModifiers Modifiers, HotkeyKey Key)
{
    public override string ToString()
    {
        var parts = new List<string>(5);
        foreach (var m in new[] { HotkeyModifiers.Ctrl, HotkeyModifiers.Alt, HotkeyModifiers.Shift, HotkeyModifiers.Super })
            if (Modifiers.HasFlag(m)) parts.Add(m.ToString());
        parts.Add(Key.Name);
        return string.Join("+", parts);
    }

    /// <summary>The way the desktop portal takes it: "CTRL+ALT+w", "LOGO+F9" (freedesktop shortcuts specification).</summary>
    public string ToPortalTrigger()
    {
        var parts = new List<string>(5);
        if (Modifiers.HasFlag(HotkeyModifiers.Ctrl)) parts.Add("CTRL");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("ALT");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("SHIFT");
        if (Modifiers.HasFlag(HotkeyModifiers.Super)) parts.Add("LOGO");
        parts.Add(Key.PortalName);
        return string.Join("+", parts);
    }

    /// <summary>Reads "Ctrl+Alt+W", in any order and case. False for anything else; whether it may be used is <see cref="Check"/>'s business.</summary>
    public static bool TryParse(string? text, out HotkeyCombo combo)
    {
        combo = null!;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 64) return false;
        var mods = HotkeyModifiers.None;
        HotkeyKey? key = null;
        foreach (var raw in text.Split('+'))
        {
            string part = raw.Trim();
            var mod = Modifier(part);
            if (mod != HotkeyModifiers.None) { mods |= mod; continue; }
            if (key != null || FindKey(part) is not { } found) return false;
            key = found;
        }
        if (key == null) return false;
        combo = new HotkeyCombo(mods, key);
        return true;
    }

    /// <summary>
    /// What a desktop says triggers the hotkey, if it can be read: GNOME answers
    /// "Press &lt;Control&gt;&lt;Alt&gt;w", others "Ctrl+Alt+W". The text is meant for people, so null is normal.
    /// </summary>
    public static HotkeyCombo? FromDescription(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (TryParse(text, out var plain)) return plain;
        int close = text.LastIndexOf('>');
        int open = text.IndexOf('<');
        if (close < 0)
        {
            // A key on its own: "Press F9", in whatever language.
            string last = text.Trim().Split(' ')[^1];
            return TryParse(last, out var single) && single.Key.WorksAlone ? single : null;
        }
        if (open < 0 || open > close) return null;
        string joined = text[(open + 1)..close].Replace("><", "+", StringComparison.Ordinal) + "+" + text[(close + 1)..];
        return TryParse(joined, out var combo) ? combo : null;
    }

    /// <summary>Whether this may be the hotkey on this system, and if not, why.</summary>
    public HotkeyProblem Check(bool windows)
    {
        var strong = Modifiers & (HotkeyModifiers.Ctrl | HotkeyModifiers.Alt | HotkeyModifiers.Super);
        if (windows && Modifiers.HasFlag(HotkeyModifiers.Super)) return HotkeyProblem.WindowsKey;
        if (windows && Key.Name == "F12") return HotkeyProblem.DebuggerKey; // Windows keeps it, with any modifier
        if (Key.Name == "F11" && Modifiers == HotkeyModifiers.None) return HotkeyProblem.FullScreenKey;
        // Anything that types, or moves the cursor, has to stay usable on its own.
        if (strong == HotkeyModifiers.None && !Key.WorksAlone) return HotkeyProblem.NeedsModifier;

        bool system = (strong, Key.Name) switch
        {
            (HotkeyModifiers.Alt, "F4" or "Space") => true,
            (HotkeyModifiers.Ctrl, "A" or "C" or "V" or "X" or "Z") => true,
            (HotkeyModifiers.Ctrl | HotkeyModifiers.Alt, "Delete") => true,
            (HotkeyModifiers.Super, "L") => true,
            _ => false,
        };
        // With Ctrl these two send Break, another key.
        if (Modifiers.HasFlag(HotkeyModifiers.Ctrl) && (Key.Name is "Pause" or "ScrollLock")) system = true;
        // Linux switches to a text console with these.
        if (!windows && strong == (HotkeyModifiers.Ctrl | HotkeyModifiers.Alt) && Key.VirtualKey is >= 0x70 and <= 0x7B) system = true;
        return system ? HotkeyProblem.SystemCombo : HotkeyProblem.None;
    }

    /// <summary>The combo as it is stored: in its usual spelling, or "" when it cannot be read or may not be used.</summary>
    public static string Normalize(string? text, bool windows) =>
        TryParse(text, out var combo) && combo.Check(windows) == HotkeyProblem.None ? combo.ToString() : "";

    private static HotkeyModifiers Modifier(string name) => name.ToLowerInvariant() switch
    {
        "ctrl" or "control" or "primary" => HotkeyModifiers.Ctrl,
        "alt" or "mod1" => HotkeyModifiers.Alt,
        "shift" => HotkeyModifiers.Shift,
        "super" or "meta" or "logo" or "win" or "mod4" => HotkeyModifiers.Super,
        _ => HotkeyModifiers.None,
    };

    private static HotkeyKey? FindKey(string name) =>
        HotkeyKey.Find(name) ?? HotkeyKey.All.FirstOrDefault(k => k.PortalName.Equals(name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// One action for each press, however long the keys are held: while they are down the system keeps
/// repeating the hotkey. Times are in milliseconds from any one clock.
/// </summary>
public sealed class HotkeyGate
{
    private readonly bool _repeatsAsRelease;

    /// <summary>A repeat comes well within this; after it, a release that was never reported no longer matters.</summary>
    private const long RepeatMs = 1000;

    /// <summary>No finger lets go and presses again within this.</summary>
    private const long SameMomentMs = 5;

    private bool _down;
    private long _pressed = long.MinValue / 2, _released = long.MinValue / 2;

    /// <param name="repeatsAsRelease">X11 reports a held key as release and press in the same moment; the times are then those of the events themselves.</param>
    public HotkeyGate(bool repeatsAsRelease = false) => _repeatsAsRelease = repeatsAsRelease;

    /// <summary>True when this is a new press and not the repeat of one.</summary>
    public bool Press(long now)
    {
        bool repeat = _down ? now - _pressed < RepeatMs : _repeatsAsRelease && now - _released < SameMomentMs;
        _down = true;
        _pressed = now;
        return !repeat;
    }

    public void Release(long now)
    {
        _down = false;
        _released = now;
    }
}
