using System;
using System.Threading.Tasks;
using AmpTray.Ui;

namespace AmpTray.Platform;

public enum HotkeyState
{
    /// <summary>No hotkey is set.</summary>
    Off,
    /// <summary>Set, and it reaches the app whatever has the keyboard.</summary>
    Active,
    /// <summary>The desktop knows about it but has given it no key; the user does that in the desktop's settings.</summary>
    Unassigned,
    /// <summary>Another app has this combo.</summary>
    Taken,
    /// <summary>The desktop asked for confirmation and the user said no.</summary>
    Declined,
    /// <summary>The user removed the key in the desktop's own window or settings.</summary>
    Cleared,
    /// <summary>This system or desktop offers no hotkeys to apps, or the request failed.</summary>
    Unavailable,
}

/// <summary>What came of asking for a hotkey. <paramref name="Description"/> is what the desktop says triggers it, where it decides that itself.</summary>
public readonly record struct HotkeyResult(HotkeyState State, string? Description = null);

/// <summary>
/// One system-wide hotkey. Only the combo asked for ever reaches the app: no implementation may
/// look at any other key, and none may poll.
/// </summary>
public interface IGlobalHotkey : IDisposable
{
    /// <summary>The combo was pressed (once per press, not while it is held). On any thread.</summary>
    event Action? Pressed;

    /// <summary>The desktop changed or removed the hotkey by itself. On any thread.</summary>
    event Action<HotkeyResult>? Changed;

    /// <summary>The desktop shows a window of its own in which the user confirms, or changes, the combo.</summary>
    bool DesktopConfirms { get; }

    /// <summary>
    /// Gives up the current hotkey and asks for <paramref name="combo"/> (null: none). Never throws.
    /// <paramref name="chosen"/>: the user has just picked it, as opposed to one set earlier that comes
    /// back, about which a desktop that confirms hotkeys does not ask again (unless it has forgotten it).
    /// </summary>
    Task<HotkeyResult> SetAsync(HotkeyCombo? combo, bool chosen);
}

/// <summary>For systems without one.</summary>
public sealed class NoGlobalHotkey : IGlobalHotkey
{
    public event Action? Pressed { add { } remove { } }
    public event Action<HotkeyResult>? Changed { add { } remove { } }
    public bool DesktopConfirms => false;
    public Task<HotkeyResult> SetAsync(HotkeyCombo? combo, bool chosen) =>
        Task.FromResult(new HotkeyResult(combo == null ? HotkeyState.Off : HotkeyState.Unavailable));
    public void Dispose() { }
}
