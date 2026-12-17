using System;
using System.Threading.Tasks;
using AmpTray.Logging;
using AmpTray.Platform;

namespace AmpTray.Ui;

/// <summary>
/// The hotkey as both apps use it: brings the saved one back at startup, tries a new one and goes
/// back to the old one when that fails, and says what the matter is. Lives on the UI thread, which
/// its awaits return to; the app passes the events of the <see cref="IGlobalHotkey"/> on over there.
/// </summary>
public sealed class HotkeyController : IDisposable
{
    private readonly IGlobalHotkey _hotkey;
    private readonly bool _windows;
    private readonly Func<string> _load;
    private readonly Action<string> _save;
    private readonly Action<Action> _post;
    private HotkeyResult _now = new(HotkeyState.Off);
    private string? _failure;
    private int _turn;
    private bool _paused, _disposed;

    /// <param name="load">The combo in the settings ("" = none).</param>
    /// <param name="save">Puts a combo into the settings and saves them.</param>
    /// <param name="post">Runs something on the UI thread.</param>
    public HotkeyController(IGlobalHotkey hotkey, bool windows, Func<string> load, Action<string> save, Action<Action> post)
    {
        _hotkey = hotkey;
        _windows = windows;
        _load = load;
        _save = save;
        _post = post;
        _hotkey.Pressed += () => _post(() => { if (!_disposed && !_paused) Pressed?.Invoke(); });
        _hotkey.Changed += r => _post(() => OnChangedByDesktop(r));
    }

    /// <summary>The user pressed the hotkey.</summary>
    public event Action? Pressed;

    /// <summary>Something the settings window or the menu shows has changed.</summary>
    public event Action? Changed;

    /// <summary>Set and working.</summary>
    public bool Works => _now.State == HotkeyState.Active;

    public HotkeyState State => _now.State;

    /// <summary>The desktop is asking the user about the combo right now.</summary>
    public bool Waiting { get; private set; }

    /// <summary>The combo it is asking about.</summary>
    public string Asked { get; private set; } = "";

    public bool DesktopConfirms => _hotkey.DesktopConfirms;

    /// <summary>The saved combo, "" when there is none.</summary>
    public string Combo => _load();

    /// <summary>Asks for the saved hotkey. One that another app has stays saved: it may be free next time.</summary>
    public async Task StartAsync()
    {
        if (!HotkeyCombo.TryParse(_load(), out var combo)) return;
        int turn = ++_turn;
        Waiting = DesktopConfirms;
        Asked = combo.ToString();
        var result = await _hotkey.SetAsync(combo, chosen: false);
        if (turn != _turn || _disposed) return;
        Waiting = false;
        Adopt(combo, result);
        if (Works) AppLog.Info("hotkey", "registered", "The hotkey is set");
        else AppLog.Warn("hotkey", "not-registered", "The hotkey could not be set", ("state", result.State.ToString()));
        Changed?.Invoke();
    }

    /// <summary>The user picked a combo (null: none). Kept only if it works; otherwise the one before it comes back.</summary>
    public async Task ChooseAsync(HotkeyCombo? combo)
    {
        _failure = null;
        _paused = false;
        if (combo != null && combo.Check(_windows) is var problem and not HotkeyProblem.None)
        {
            _failure = Text(problem);
            await RestoreAsync();
            return;
        }

        if (combo != null && Works && combo.ToString() == _load())
        {
            await RestoreAsync(); // the one it already is: nothing to confirm again
            return;
        }

        int turn = ++_turn;
        Waiting = combo != null && DesktopConfirms;
        Asked = combo?.ToString() ?? "";
        Changed?.Invoke();
        var result = await _hotkey.SetAsync(combo, chosen: true);
        if (turn != _turn || _disposed) return;
        Waiting = false;
        if (combo == null)
        {
            _now = new HotkeyResult(HotkeyState.Off);
            _save("");
        }
        else if (result.State is HotkeyState.Active or HotkeyState.Unassigned or HotkeyState.Cleared)
        {
            Adopt(combo, result);
        }
        else
        {
            AppLog.Info("hotkey", "refused", "The chosen hotkey could not be set", ("state", result.State.ToString()));
            _failure = Text(result.State);
            await RestoreAsync();
            return;
        }
        Changed?.Invoke();
    }

    /// <summary>While the user presses a new combo the hotkey is given up, so the old one can be pressed as well.</summary>
    public async Task PauseAsync()
    {
        bool held = Works || Waiting || State == HotkeyState.Unassigned;
        _failure = null;
        _paused = true;
        Waiting = false;
        ++_turn;
        Changed?.Invoke();
        if (held) await _hotkey.SetAsync(null, chosen: false);
    }

    /// <summary>The user left it at that: back to the hotkey as it was.</summary>
    public Task ResumeAsync()
    {
        if (!_paused) return Task.CompletedTask;
        return RestoreAsync();
    }

    private async Task RestoreAsync()
    {
        _paused = false;
        int turn = ++_turn;
        var combo = HotkeyCombo.TryParse(_load(), out var saved) ? saved : null;
        var result = await _hotkey.SetAsync(combo, chosen: false);
        if (turn != _turn || _disposed) return;
        if (combo == null) _now = new HotkeyResult(HotkeyState.Off);
        else Adopt(combo, result);
        Changed?.Invoke();
    }

    /// <summary>Takes on what came of asking for <paramref name="asked"/>, with the key the desktop settled on where it has a say.</summary>
    private void Adopt(HotkeyCombo asked, HotkeyResult result)
    {
        _now = result;
        switch (result.State)
        {
            case HotkeyState.Active:
                string combo = (HotkeyCombo.FromDescription(result.Description) ?? asked).ToString();
                if (combo != _load()) _save(combo);
                break;
            case HotkeyState.Unassigned:
                if (asked.ToString() != _load()) _save(asked.ToString());
                break;
            case HotkeyState.Declined: // not asked again at every start
            case HotkeyState.Cleared:
                if (_load() != "") _save("");
                break;
        }
    }

    private void OnChangedByDesktop(HotkeyResult result)
    {
        if (_disposed || _paused || !HotkeyCombo.TryParse(_load(), out var combo)) return;
        _failure = null;
        Adopt(combo, result);
        Changed?.Invoke();
    }

    /// <summary>What the settings window says about the hotkey, in English (see <see cref="HotkeyTexts"/>); null when all is well.</summary>
    public string? Problem => _failure ?? (_now.State == HotkeyState.Taken ? HotkeyTexts.Off : Text(_now.State));

    /// <summary>The desktop's own words for the key, where they do not say the same as <see cref="Combo"/>.</summary>
    public string? Reported => Works && !string.IsNullOrWhiteSpace(_now.Description) && HotkeyCombo.FromDescription(_now.Description) == null
        ? _now.Description : null;

    private static string? Text(HotkeyState state) => state switch
    {
        HotkeyState.Taken => HotkeyTexts.Taken,
        HotkeyState.Unassigned => HotkeyTexts.Unassigned,
        HotkeyState.Declined => HotkeyTexts.Declined,
        HotkeyState.Cleared => HotkeyTexts.Cleared,
        HotkeyState.Unavailable => HotkeyTexts.Unavailable,
        _ => null,
    };

    public static string? Text(HotkeyProblem problem) => problem switch
    {
        HotkeyProblem.NeedsModifier => HotkeyTexts.NeedsModifier,
        HotkeyProblem.WindowsKey => HotkeyTexts.WindowsKey,
        HotkeyProblem.DebuggerKey => HotkeyTexts.DebuggerKey,
        HotkeyProblem.FullScreenKey => HotkeyTexts.FullScreenKey,
        HotkeyProblem.SystemCombo => HotkeyTexts.SystemCombo,
        _ => null,
    };

    public void Dispose()
    {
        _disposed = true;
        _hotkey.Dispose();
    }
}

/// <summary>Every text about the hotkey, in one place for both apps. English is the key of the translation.</summary>
public static class HotkeyTexts
{
    public const string Label = "Hotkey to show and hide AmpTray";
    public const string Description = "Show and hide AmpTray";
    public const string None = "Not set";
    public const string PressNow = "Press the keys…";
    public const string Clear = "Remove";
    public const string Help = "Click the button, then press the keys. Esc cancels. Works while a game or another app is in front, and no other app gets this combo while AmpTray runs.";
    public const string DesktopHelp = "Your desktop asks you to confirm the combo and lists it in its own settings.";
    public const string Waiting = "Confirm the combo in the window your desktop has opened.";
    public const string Reported = "Set in your desktop's settings: {0}";
    public const string AltGr = "The combo is set. On your keyboard layout it also types a character (AltGr), and you cannot type that character while AmpTray runs.";

    public const string Silent = "No key arrived. If you did press a combo, another app or the system already uses it: try another one.";
    public const string Taken = "Another app already uses this combo. Choose another one.";
    public const string Off = "The hotkey is off: another app already uses this combo. Choose another one.";
    public const string Unassigned = "Your desktop has not given AmpTray a key yet. Assign one in the desktop's own shortcut settings.";
    public const string Declined = "The combo was not confirmed, so it was not set.";
    public const string Cleared = "The hotkey was removed in your desktop's settings.";
    public const string Unavailable = "The hotkey could not be set on this system.";
    public const string CommandHint = "You can bind the command “{0}” to a key in your desktop's keyboard settings instead.";

    public const string UnknownKey = "This key cannot be used. Choose another one, for example a letter with Ctrl or Alt, or a function key.";
    public const string NeedsModifier = "Add Ctrl or Alt: on its own this key is needed for typing. Pause, Scroll Lock and most function keys work alone.";
    public const string WindowsKey = "Windows keeps combos with the Windows key for itself. Choose another one.";
    public const string DebuggerKey = "Windows keeps F12 for itself. Choose another key.";
    public const string FullScreenKey = "F11 on its own switches full screen on and off. Add Ctrl, Alt or Shift.";
    public const string SystemCombo = "The system or most apps need this combo. Choose another one.";

    public static readonly string[] All =
    {
        Label, Description, None, PressNow, Clear, Help, DesktopHelp, Waiting, Reported, AltGr, Silent, Taken, Off, Unassigned, Declined, Cleared, Unavailable, CommandHint,
        UnknownKey, NeedsModifier, WindowsKey, DebuggerKey, FullScreenKey, SystemCombo,
    };
}
