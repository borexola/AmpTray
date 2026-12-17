using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AmpTray.Platform;
using AmpTray.Ui;
using Xunit;

namespace AmpTray.Tests;

public class HotkeyComboTests
{
    private static HotkeyCombo Combo(string text)
    {
        Assert.True(HotkeyCombo.TryParse(text, out var combo), text);
        return combo;
    }

    [Theory]
    [InlineData("Ctrl+Alt+W", "Ctrl+Alt+W")]
    [InlineData("alt + CONTROL + w", "Ctrl+Alt+W")]
    [InlineData("shift+f9", "Shift+F9")]
    [InlineData("Super+Page_Down", "Super+PageDown")]
    [InlineData("F24", "F24")]
    public void A_combo_is_read_in_any_order_and_written_in_one(string text, string written) =>
        Assert.Equal(written, Combo(text).ToString());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Ctrl")]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl+W+Q")]
    [InlineData("Ctrl+F25")]
    [InlineData("Ctrl+Enter")]
    [InlineData("Ctrl+Alt+W; rm")]
    public void Anything_else_is_not_a_combo(string? text) => Assert.False(HotkeyCombo.TryParse(text, out _));

    [Theory]
    [InlineData("Ctrl+Alt+W", HotkeyProblem.None, HotkeyProblem.None)]
    [InlineData("F9", HotkeyProblem.None, HotkeyProblem.None)]
    [InlineData("Pause", HotkeyProblem.None, HotkeyProblem.None)]
    [InlineData("W", HotkeyProblem.NeedsModifier, HotkeyProblem.NeedsModifier)]
    [InlineData("Shift+W", HotkeyProblem.NeedsModifier, HotkeyProblem.NeedsModifier)]
    [InlineData("Left", HotkeyProblem.NeedsModifier, HotkeyProblem.NeedsModifier)]
    [InlineData("Super+F9", HotkeyProblem.WindowsKey, HotkeyProblem.None)]
    [InlineData("F12", HotkeyProblem.DebuggerKey, HotkeyProblem.None)]
    [InlineData("Ctrl+Shift+F12", HotkeyProblem.DebuggerKey, HotkeyProblem.None)]
    [InlineData("F11", HotkeyProblem.FullScreenKey, HotkeyProblem.FullScreenKey)]
    [InlineData("Ctrl+F11", HotkeyProblem.None, HotkeyProblem.None)]
    [InlineData("Alt+F4", HotkeyProblem.SystemCombo, HotkeyProblem.SystemCombo)]
    [InlineData("Ctrl+C", HotkeyProblem.SystemCombo, HotkeyProblem.SystemCombo)]
    [InlineData("Ctrl+Pause", HotkeyProblem.SystemCombo, HotkeyProblem.SystemCombo)]
    [InlineData("Ctrl+Alt+Delete", HotkeyProblem.SystemCombo, HotkeyProblem.SystemCombo)]
    [InlineData("Super+L", HotkeyProblem.WindowsKey, HotkeyProblem.SystemCombo)]
    [InlineData("Ctrl+Alt+F3", HotkeyProblem.None, HotkeyProblem.SystemCombo)]
    public void Combos_that_would_get_in_the_way_are_refused(string text, HotkeyProblem windows, HotkeyProblem linux)
    {
        Assert.Equal(windows, Combo(text).Check(windows: true));
        Assert.Equal(linux, Combo(text).Check(windows: false));
    }

    [Fact]
    public void Every_key_has_its_own_name_in_each_system()
    {
        var keys = HotkeyKey.All;
        Assert.Equal(26 + 10 + 24 + 13, keys.Count);
        Assert.Equal(keys.Count, keys.Select(k => k.VirtualKey).Distinct().Count());
        Assert.Equal(keys.Count, keys.Select(k => k.KeySym).Distinct().Count());
        Assert.Equal(keys.Count, keys.Select(k => k.PortalName).Distinct().Count());

        var w = HotkeyKey.Find("w")!;
        Assert.Equal((0x57, 0x77u, "w"), (w.VirtualKey, w.KeySym, w.PortalName));
        var f9 = HotkeyKey.Find("F9")!;
        Assert.Equal((0x78, 0xFFC6u), (f9.VirtualKey, f9.KeySym));
        Assert.Same(f9, HotkeyKey.Find(0x78));
    }

    [Theory]
    [InlineData("Ctrl+Alt+W", "CTRL+ALT+w")]
    [InlineData("Super+Shift+F9", "SHIFT+LOGO+F9")]
    [InlineData("Alt+PageUp", "ALT+Page_Up")]
    public void The_portal_gets_it_in_its_own_spelling(string text, string trigger) => Assert.Equal(trigger, Combo(text).ToPortalTrigger());

    [Theory]
    [InlineData("Press <Control><Alt>w", "Ctrl+Alt+W")] // GNOME 50
    [InlineData("Press <Super>F9", "Super+F9")]
    [InlineData("<Shift><Control>Page_Up", "Ctrl+Shift+PageUp")]
    [InlineData("Press F9", "F9")]
    [InlineData("Ctrl+Alt+W", "Ctrl+Alt+W")]
    [InlineData("Press a", null)]
    [InlineData("Press <Control>Return", null)]
    [InlineData("swipe > left <", null)]
    [InlineData("", null)]
    public void What_a_desktop_says_is_understood_where_it_can_be(string text, string? combo) =>
        Assert.Equal(combo, HotkeyCombo.FromDescription(text)?.ToString());

    [Fact]
    public void A_hand_edited_file_gives_a_usable_combo_or_none()
    {
        Assert.Equal("", new Settings().ToggleHotkey); // off until the user sets one
        Assert.Equal("Ctrl+Alt+W", Settings.Normalize(new Settings { ToggleHotkey = " alt+ctrl+w" }).ToggleHotkey);
        Assert.Equal("", Settings.Normalize(new Settings { ToggleHotkey = "W" }).ToggleHotkey);
        Assert.Equal("", Settings.Normalize(new Settings { ToggleHotkey = "what?" }).ToggleHotkey);
        Assert.Equal("", Settings.Normalize(new Settings { ToggleHotkey = null! }).ToggleHotkey);
        Assert.Equal(0, Settings.Normalize(new Settings { HotkeyRequest = -3 }).HotkeyRequest);
    }
}

public class HotkeyGateTests
{
    [Fact]
    public void Holding_the_keys_counts_once()
    {
        var gate = new HotkeyGate();
        Assert.True(gate.Press(10_000));
        for (long t = 10_500; t < 14_000; t += 30) Assert.False(gate.Press(t));
        gate.Release(14_000);
        Assert.True(gate.Press(14_100)); // and a quick second press counts again
    }

    [Fact]
    public void A_repeat_reported_as_release_and_press_counts_once()
    {
        var gate = new HotkeyGate(repeatsAsRelease: true);
        Assert.True(gate.Press(0));
        for (long t = 500; t < 2_000; t += 30)
        {
            gate.Release(t);
            Assert.False(gate.Press(t));
        }
    }

    [Fact]
    public void Presses_that_are_only_heard_of_together_all_count()
    {
        // The app was busy for a moment and reads four presses at once.
        var gate = new HotkeyGate();
        for (int i = 0; i < 4; i++)
        {
            Assert.True(gate.Press(7_000));
            gate.Release(7_000);
        }
    }

    [Fact]
    public void A_release_that_was_never_reported_does_not_lock_the_hotkey()
    {
        var gate = new HotkeyGate();
        Assert.True(gate.Press(0));
        Assert.True(gate.Press(3_000));
    }
}

public class HotkeyControllerTests
{
    /// <summary>Answers as told, and remembers what it was asked.</summary>
    private sealed class FakeHotkey : IGlobalHotkey
    {
        public readonly List<string> Asked = new();
        public readonly Dictionary<string, HotkeyResult> Answers = new();
        public TaskCompletionSource<HotkeyResult>? Hold;
        public string Held = "";
        public bool DesktopConfirms { get; set; }
        public event Action? Pressed;
        public event Action<HotkeyResult>? Changed;

        public Task<HotkeyResult> SetAsync(HotkeyCombo? combo, bool chosen)
        {
            string name = combo?.ToString() ?? "";
            Asked.Add(name + (chosen ? "!" : ""));
            if (combo != null && Hold != null) return Hold.Task;
            var result = combo == null ? new HotkeyResult(HotkeyState.Off) : Answers.GetValueOrDefault(name, new HotkeyResult(HotkeyState.Active));
            Held = result.State == HotkeyState.Active ? name : "";
            return Task.FromResult(result);
        }

        public void Press() => Pressed?.Invoke();
        public void Change(HotkeyResult r) => Changed?.Invoke(r);
        public void Dispose() { }
    }

    private readonly FakeHotkey _fake = new();
    private string _saved = "";
    private int _presses;

    private HotkeyController Make(string saved = "")
    {
        _saved = saved;
        var c = new HotkeyController(_fake, windows: false, () => _saved, v => _saved = v, run => run());
        c.Pressed += () => _presses++;
        return c;
    }

    private static HotkeyCombo Combo(string text) => HotkeyCombo.TryParse(text, out var c) ? c : throw new ArgumentException(text);

    [Fact]
    public async Task Without_a_hotkey_nothing_is_asked_of_the_system()
    {
        var c = Make();
        await c.StartAsync();
        Assert.Empty(_fake.Asked);
        Assert.False(c.Works);
        Assert.Null(c.Problem);
    }

    [Fact]
    public async Task The_saved_one_comes_back_at_startup_without_counting_as_chosen()
    {
        var c = Make("Ctrl+Alt+W");
        await c.StartAsync();
        Assert.Equal(new[] { "Ctrl+Alt+W" }, _fake.Asked);
        Assert.True(c.Works);
        _fake.Press();
        Assert.Equal(1, _presses);
    }

    [Fact]
    public async Task One_that_is_taken_at_startup_stays_saved_and_is_reported()
    {
        _fake.Answers["Ctrl+Alt+W"] = new(HotkeyState.Taken);
        var c = Make("Ctrl+Alt+W");
        await c.StartAsync();
        Assert.Equal("Ctrl+Alt+W", _saved);
        Assert.False(c.Works);
        Assert.Equal(HotkeyTexts.Off, c.Problem);
    }

    [Fact]
    public async Task A_new_one_that_is_taken_leaves_the_old_one_working()
    {
        _fake.Answers["Ctrl+Alt+Q"] = new(HotkeyState.Taken);
        var c = Make("Ctrl+Alt+W");
        await c.StartAsync();
        await c.PauseAsync();
        await c.ChooseAsync(Combo("Ctrl+Alt+Q"));
        Assert.Equal("Ctrl+Alt+W", _saved);
        Assert.Equal("Ctrl+Alt+W", _fake.Held);
        Assert.True(c.Works);
        Assert.Equal(HotkeyTexts.Taken, c.Problem);
    }

    [Fact]
    public async Task One_that_may_not_be_used_is_never_asked_for()
    {
        var c = Make("Ctrl+Alt+W");
        await c.StartAsync();
        await c.PauseAsync();
        await c.ChooseAsync(Combo("W"));
        Assert.DoesNotContain("W!", _fake.Asked);
        Assert.Equal("Ctrl+Alt+W", _fake.Held);
        Assert.Equal(HotkeyTexts.NeedsModifier, c.Problem);
    }

    [Fact]
    public async Task While_a_new_one_is_being_pressed_the_old_one_does_nothing_and_then_comes_back()
    {
        var c = Make("Ctrl+Alt+W");
        await c.StartAsync();
        await c.PauseAsync();
        Assert.Equal("", _fake.Held);
        _fake.Press();
        Assert.Equal(0, _presses);
        await c.ResumeAsync();
        Assert.Equal("Ctrl+Alt+W", _fake.Held);
        _fake.Press();
        Assert.Equal(1, _presses);

        // Pressing the one it already is asks the desktop for nothing new.
        await c.PauseAsync();
        await c.ChooseAsync(Combo("Ctrl+Alt+W"));
        Assert.DoesNotContain("Ctrl+Alt+W!", _fake.Asked);
        Assert.True(c.Works);
    }

    [Fact]
    public async Task Removing_it_saves_that_and_gives_it_up()
    {
        var c = Make("Ctrl+Alt+W");
        await c.StartAsync();
        await c.ChooseAsync(null);
        Assert.Equal("", _saved);
        Assert.Equal("", _fake.Held);
        Assert.Equal(HotkeyState.Off, c.State);
    }

    [Fact]
    public async Task The_key_the_desktop_settled_on_is_the_one_saved()
    {
        _fake.DesktopConfirms = true;
        _fake.Answers["Ctrl+Alt+Q"] = new(HotkeyState.Active, "Press <Control><Alt>e");
        var c = Make();
        await c.ChooseAsync(Combo("Ctrl+Alt+Q"));
        Assert.Equal("Ctrl+Alt+E", _saved);

        _fake.Change(new(HotkeyState.Active, "Press <Super>F9"));
        Assert.Equal("Super+F9", _saved);
        Assert.Null(c.Reported);

        _fake.Change(new(HotkeyState.Active, "three-finger tap"));
        Assert.Equal("Super+F9", _saved);
        Assert.Equal("three-finger tap", c.Reported);

        _fake.Change(new(HotkeyState.Cleared));
        Assert.Equal("", _saved);
        Assert.Equal(HotkeyTexts.Cleared, c.Problem);
    }

    [Fact]
    public async Task Saying_no_to_the_desktop_keeps_the_old_one_and_at_startup_switches_it_off()
    {
        _fake.DesktopConfirms = true;
        _fake.Answers["Ctrl+Alt+Q"] = new(HotkeyState.Declined);
        var c = Make("Ctrl+Alt+W");
        await c.StartAsync();
        await c.ChooseAsync(Combo("Ctrl+Alt+Q"));
        Assert.Equal("Ctrl+Alt+W", _saved);
        Assert.True(c.Works);
        Assert.Equal(HotkeyTexts.Declined, c.Problem);

        _fake.Answers["Ctrl+Alt+W"] = new(HotkeyState.Declined);
        var next = Make("Ctrl+Alt+W");
        await next.StartAsync();
        Assert.Equal("", _saved); // not asked again at every start
    }

    [Fact]
    public async Task An_answer_that_comes_after_the_user_moved_on_is_ignored()
    {
        _fake.DesktopConfirms = true;
        var c = Make("Ctrl+Alt+W");
        await c.StartAsync();
        _fake.Hold = new TaskCompletionSource<HotkeyResult>();
        var choosing = c.ChooseAsync(Combo("Ctrl+Alt+Q"));
        Assert.True(c.Waiting);
        var held = _fake.Hold;
        _fake.Hold = null;
        await c.PauseAsync();
        Assert.False(c.Waiting);
        held.SetResult(new HotkeyResult(HotkeyState.Active));
        await choosing;
        await c.ResumeAsync();
        Assert.Equal("Ctrl+Alt+W", _saved);
        Assert.Equal("Ctrl+Alt+W", _fake.Held);
    }

    [Fact]
    public void Every_text_is_translated()
    {
        foreach (string lang in Loc.Languages.Select(l => l.Code).Where(c => c != "en"))
        {
            using var stream = typeof(Loc).Assembly.GetManifestResourceStream($"AmpTray.Resources.Strings.{lang}.json")!;
            var strings = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
            Assert.All(HotkeyTexts.All, text => Assert.True(strings.ContainsKey(text), $"{lang}: {text}"));
        }
        foreach (HotkeyProblem p in Enum.GetValues<HotkeyProblem>())
            if (p != HotkeyProblem.None) Assert.Contains(HotkeyController.Text(p), HotkeyTexts.All);
    }
}
