using System;
using System.IO;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

public class SettingsNormalizeTests
{
    [Fact]
    public void Out_of_range_values_are_clamped()
    {
        var s = Settings.Normalize(new Settings { PollMs = 50, GraphWindowSeconds = 5, Opacity = 0.001, AlarmVolume = 0, GpuIndex = -2, LogIntervalSeconds = -9 });
        Assert.Equal(250, s.PollMs);
        Assert.Equal(30, s.GraphWindowSeconds);
        Assert.Equal(Settings.MinOpacity, s.Opacity);
        Assert.Equal(5, s.AlarmVolume);
        Assert.Equal(0, s.GpuIndex);
        Assert.Equal(0, s.LogIntervalSeconds);

        var big = Settings.Normalize(new Settings { PollMs = 99_999, GraphWindowSeconds = 99_999, Opacity = 7, AlarmVolume = 500 });
        Assert.Equal(5000, big.PollMs);
        Assert.Equal((int)PowerHistory.MaxAge.TotalSeconds, big.GraphWindowSeconds);
        Assert.Equal(1.0, big.Opacity);
        Assert.Equal(100, big.AlarmVolume);
    }

    [Fact]
    public void A_missing_or_padded_gpu_id_is_cleaned_up()
    {
        Assert.Equal("", Settings.Normalize(new Settings { GpuId = null! }).GpuId);
        Assert.Equal("GPU-1", Settings.Normalize(new Settings { GpuId = " GPU-1 " }).GpuId);
        Assert.Equal("", new Settings().GpuId); // nothing chosen: the GPU at GpuIndex, as before
    }

    [Fact]
    public void Non_finite_opacity_and_missing_objects_fall_back()
    {
        var s = Settings.Normalize(new Settings { Opacity = double.NaN, CustomColors = null!, Shutdown = null!, LogFolder = "  " });
        Assert.Equal(1.0, s.Opacity);
        Assert.NotNull(s.CustomColors);
        Assert.NotNull(s.Shutdown);
        Assert.Equal(Settings.DefaultLogFolder, s.LogFolder);
    }

    [Fact]
    public void Card_1s_widget_is_shown_unless_switched_off_with_other_cards_and_stays_out_of_the_service_file()
    {
        // A file from before the switch existed: shown, as an upgrade must find it.
        var old = System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"PollMs\": 1000}")!;
        Settings.Normalize(old);
        Assert.True(old.MainWidgetShown);
        Assert.True(old.MainWidgetOnScreen);

        // One card: the switch cannot keep the widget away, so the rule is "AmpTray is shown".
        Assert.True(new Settings { MainWidgetShown = false }.MainWidgetShows); // also before Normalize has put the switch back
        var one = Settings.Normalize(new Settings { MainWidgetShown = false });
        Assert.True(one.MainWidgetShown); // back on: there is no switch without other cards
        Assert.True(one.MainWidgetShows);
        Assert.True(one.MainWidgetOnScreen);
        one.Visible = false;
        Assert.False(one.MainWidgetOnScreen);

        // With another card the switch decides, while AmpTray is shown.
        var two = Settings.Normalize(new Settings { MainWidgetShown = false, ExtraCards = { new CardSettings { GpuId = "GPU-b", Show = true } } });
        Assert.False(two.MainWidgetShown);
        Assert.False(two.MainWidgetShows);
        Assert.False(two.MainWidgetOnScreen);
        two.MainWidgetShown = true;
        Assert.True(two.MainWidgetOnScreen);
        two.Visible = false;
        Assert.False(two.MainWidgetOnScreen);
        // The last other card removed: card 1's widget is back.
        two.Visible = true;
        two.MainWidgetShown = false;
        two.ExtraCards.Clear();
        Assert.True(two.MainWidgetOnScreen);

        // Saved and read back; never in the service's file, and not written as a computed value.
        string saved = System.Text.Json.JsonSerializer.Serialize(new Settings { MainWidgetShown = false });
        Assert.Contains("\"MainWidgetShown\":false", saved);
        Assert.DoesNotContain("MainWidgetShows", saved);
        Assert.DoesNotContain("MainWidgetOnScreen", saved);
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<Settings>(saved)!.MainWidgetShown);
        Assert.DoesNotContain("MainWidget", System.Text.Json.JsonSerializer.Serialize(ServiceSettings.FromUser(new Settings { MainWidgetShown = false })));
    }

    [Fact]
    public void Card_1s_widget_comes_back_on_for_good_when_no_other_card_shows_one()
    {
        // No other cards.
        var s = Settings.Normalize(new Settings { MainWidgetShown = false });
        Assert.True(s.MainWidgetShown);
        // A card with neither GPU nor meter is dropped, and does not count.
        Assert.True(Settings.Normalize(new Settings { MainWidgetShown = false, ExtraCards = { new CardSettings() } }).MainWidgetShown);

        // Other cards, none showing a widget: a GPU-only card (off by default) and one switched off.
        var none = Settings.Normalize(new Settings
        {
            MainWidgetShown = false,
            ExtraCards = { new CardSettings { GpuId = "GPU-b" }, new CardSettings { WireViewSerial = "S2", Show = false } },
        });
        Assert.True(none.MainWidgetShown);
        Assert.True(none.MainWidgetOnScreen);

        // One showing (switched on, or a meter card by default): the choice is kept.
        var on = Settings.Normalize(new Settings { MainWidgetShown = false, ExtraCards = { new CardSettings { GpuId = "GPU-b", Show = true } } });
        Assert.False(on.MainWidgetShown);
        var meter = Settings.Normalize(new Settings { MainWidgetShown = false, ExtraCards = { new CardSettings { WireViewSerial = "S2" } } });
        Assert.False(meter.MainWidgetShown);
        Assert.False(meter.MainWidgetOnScreen);

        // Card 1 off, the one card that showed a widget removed, and a card for the freed GPU added with its widget off
        // (as the app does): card 1 is on at once, and stays on when that card's widget is switched on later.
        meter.ExtraCards.Clear();
        meter.ExtraCards.Add(new CardSettings { GpuId = "GPU-b" });
        Assert.True(meter.MainWidgetShows); // already, before anything is normalized
        Settings.Normalize(meter);
        Assert.True(meter.MainWidgetShown);
        meter.ExtraCards[0].Show = true;
        Assert.True(Settings.Normalize(meter).MainWidgetOnScreen);

        // The last showing card switched off while card 1 is off: card 1 is back.
        on.ExtraCards[0].Show = false;
        Assert.True(on.MainWidgetShows);
        Assert.True(Settings.Normalize(on).MainWidgetShown);
    }

    [Fact]
    public void The_in_game_overlay_is_off_until_chosen_and_stays_out_of_the_service_file()
    {
        // A file from before the overlay existed has none of these: the defaults are what an upgrade gets.
        var s = System.Text.Json.JsonSerializer.Deserialize<Settings>("{\"PollMs\": 1000}")!;
        Settings.Normalize(s);
        Assert.False(s.OverlayEnabled);
        Assert.Equal("max", s.OverlayWires);
        Assert.True(s.OverlayTemp);
        Assert.True(s.OverlayGpuTemp);

        Assert.Equal("all", Settings.Normalize(new Settings { OverlayWires = "all" }).OverlayWires);
        Assert.Equal("max", Settings.Normalize(new Settings { OverlayWires = "ALL" }).OverlayWires);
        Assert.Equal("max", Settings.Normalize(new Settings { OverlayWires = null! }).OverlayWires);

        string json = System.Text.Json.JsonSerializer.Serialize(ServiceSettings.FromUser(new Settings { OverlayEnabled = true }));
        Assert.DoesNotContain("Overlay", json);
    }

    [Fact]
    public void A_hand_edited_view_falls_back_to_something_that_can_be_shown()
    {
        var s = Settings.Normalize(new Settings { View = "Kiosk", FullScreenMonitor = null!, WindowWidth = 3, WindowHeight = double.NaN, WindowLeft = double.NaN, WindowTop = double.PositiveInfinity });
        Assert.Equal(Ui.ViewModes.Widget, s.View);
        Assert.Equal("", s.FullScreenMonitor);
        Assert.Equal(Settings.MinWindowWidth, s.WindowWidth);
        Assert.Equal(540, s.WindowHeight);
        Assert.Null(s.WindowLeft);
        Assert.Null(s.WindowTop);

        var kept = Settings.Normalize(new Settings { View = Ui.ViewModes.FullScreen, FullScreenMonitor = "DP-2", WindowLeft = -1200, WindowTop = 40 });
        Assert.Equal(Ui.ViewModes.FullScreen, kept.View);
        Assert.Equal("DP-2", kept.FullScreenMonitor);
        Assert.Equal(-1200, kept.WindowLeft); // a screen to the left of the primary one has negative coordinates
    }

    [Fact]
    public void Defaults_are_safe()
    {
        var s = new Settings();
        Assert.False(s.Shutdown.Enabled);
        Assert.False(s.ClickThrough);
        Assert.True(s.Topmost);
        Assert.Equal(1.0, s.Opacity);
        Assert.Equal(Loc.Auto, s.Language);
        Assert.False(s.LogEnabled);
        Assert.Equal(Ui.ViewModes.Widget, s.View);
        Assert.False(s.ClearFaultsRiskAccepted);
        Assert.False(s.AllowClearFaults);
        Assert.False(s.CanClearFaults);
    }

    [Fact]
    public void Clearing_faults_needs_the_risk_accepted_and_the_switch_on()
    {
        Assert.False(new Settings { ClearFaultsRiskAccepted = true }.CanClearFaults);
        Assert.False(new Settings { AllowClearFaults = true }.CanClearFaults);
        Assert.True(new Settings { ClearFaultsRiskAccepted = true, AllowClearFaults = true }.CanClearFaults);

        // A hand-edited file cannot switch clearing on without the acceptance.
        var edited = Settings.Normalize(new Settings { AllowClearFaults = true });
        Assert.False(edited.AllowClearFaults);
        Assert.False(edited.CanClearFaults);
        Assert.True(Settings.Normalize(new Settings { ClearFaultsRiskAccepted = true, AllowClearFaults = true }).CanClearFaults);
    }

    [Fact]
    public void The_derived_clear_permission_is_not_written_to_the_file()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new Settings { ClearFaultsRiskAccepted = true, AllowClearFaults = true });
        Assert.Contains("\"ClearFaultsRiskAccepted\":true", json);
        Assert.Contains("\"AllowClearFaults\":true", json);
        Assert.DoesNotContain("CanClearFaults", json);
    }
}

public class SettingsFileTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly string _originalPath = Settings.FilePath;
    private readonly string _originalLegacy = Settings.LegacyFilePath;

    public SettingsFileTests()
    {
        Settings.FilePath = _dir.File("settings.json");
        Settings.LegacyFilePath = Path.Combine(_dir.Path, "legacy", "settings.json");
    }

    public void Dispose()
    {
        Settings.FilePath = _originalPath;
        Settings.LegacyFilePath = _originalLegacy;
        _dir.Dispose();
    }

    [Fact]
    public void Save_then_load_round_trips_and_leaves_no_temp_file()
    {
        var s = new Settings { PollMs = 500, ThemeName = "Ember", Opacity = 0.4, Language = "pl" };
        s.Shutdown.Enabled = true;
        s.Shutdown.TempAboveC = 77;
        s.Save();

        Assert.True(File.Exists(Settings.FilePath));
        Assert.False(File.Exists(Settings.FilePath + ".tmp"));

        var loaded = Settings.Load();
        Assert.Equal(500, loaded.PollMs);
        Assert.Equal("Ember", loaded.ThemeName);
        Assert.Equal(0.4, loaded.Opacity);
        Assert.Equal("pl", loaded.Language);
        Assert.True(loaded.Shutdown.Enabled);
        Assert.Equal(77, loaded.Shutdown.TempAboveC);
    }

    [Fact]
    public void Text_sizes_start_at_100_percent_and_stay_in_range()
    {
        var fresh = new Settings();
        Assert.Equal((1.0, 1.0, false), (fresh.TextScale, fresh.WindowTextScale, fresh.ExpandedUsesPanelChoices));
        var s = Settings.Normalize(new Settings { TextScale = 9, WindowTextScale = 0.01 });
        Assert.Equal((Settings.MaxTextScale, Settings.MinTextScale), (s.TextScale, s.WindowTextScale));
        s = Settings.Normalize(new Settings { TextScale = double.NaN, WindowTextScale = double.PositiveInfinity });
        Assert.Equal((1.0, 1.0), (s.TextScale, s.WindowTextScale));
    }

    [Theory]
    [InlineData(false, false, Ui.ViewModes.Widget, true)]      // compact: always the chosen panels
    [InlineData(false, true, Ui.ViewModes.FullScreen, true)]
    [InlineData(true, false, Ui.ViewModes.FullScreen, false)]  // expanded: everything, as before
    [InlineData(true, true, Ui.ViewModes.Widget, false)]       // the floating widget is left as it was
    [InlineData(true, true, Ui.ViewModes.Window, true)]
    [InlineData(true, true, Ui.ViewModes.FullScreen, true)]
    public void Panel_choices_reach_the_expanded_view_only_in_a_window_and_only_when_asked(bool expanded, bool asked, string view, bool apply)
    {
        Assert.Equal(apply, new Settings { Expanded = expanded, ExpandedUsesPanelChoices = asked, View = view }.PanelChoicesApply());
    }

    [Fact]
    public void Custom_alerts_are_saved_and_a_hand_edited_list_is_cleaned_on_load()
    {
        Assert.Empty(new Settings().CustomAlerts);

        var s = new Settings();
        s.CustomAlerts.Add(new AlertRule { Name = "GPU connector", Reading = AlertReading.TempTs1, Value = 65, Seconds = 5 });
        s.CustomAlerts.Add(new AlertRule { Reading = AlertReading.WireVoltage, Below = true, Value = 11.2, Enabled = false });
        s.Save();
        var loaded = Settings.Load().CustomAlerts;
        Assert.Equal(2, loaded.Count);
        Assert.Equal(("GPU connector", AlertReading.TempTs1, 65d, 5d, true, false), (loaded[0].Name, loaded[0].Reading, loaded[0].Value, loaded[0].Seconds, loaded[0].Enabled, loaded[0].Below));
        Assert.Equal((AlertReading.WireVoltage, 11.2, false, true), (loaded[1].Reading, loaded[1].Value, loaded[1].Enabled, loaded[1].Below));
        Assert.Equal(s.CustomAlerts[0].Id, loaded[0].Id);

        // By hand: a reading this version does not know, a limit far out of range, no list at all.
        File.WriteAllText(Settings.FilePath, """{ "CustomAlerts": [ { "Reading": "Humidity", "Value": 3 }, { "Reading": "TempTs2", "Value": 9999, "Seconds": -4 }, null ] }""");
        var cleaned = Settings.Load().CustomAlerts;
        Assert.Single(cleaned);
        Assert.Equal((AlertReading.TempTs2, 150d, 0d), (cleaned[0].Reading, cleaned[0].Value, cleaned[0].Seconds));
        File.WriteAllText(Settings.FilePath, """{ "CustomAlerts": null }""");
        Assert.Empty(Settings.Load().CustomAlerts);
    }

    [Fact]
    public void Missing_or_corrupt_file_gives_defaults()
    {
        Assert.Equal(1000, Settings.Load().PollMs);
        File.WriteAllText(Settings.FilePath, "{ not json");
        Assert.Equal(1000, Settings.Load().PollMs);
    }

    [Fact]
    public void A_hand_edited_file_is_clamped_on_load()
    {
        File.WriteAllText(Settings.FilePath, "{\"PollMs\": 10, \"Opacity\": 3, \"Shutdown\": null}");
        var s = Settings.Load();
        Assert.Equal(250, s.PollMs);
        Assert.Equal(1.0, s.Opacity);
        Assert.NotNull(s.Shutdown);
    }

    [Fact]
    public void The_settings_window_size_is_absent_until_the_user_resizes_it()
    {
        // A file written by 0.0.21 has neither member.
        File.WriteAllText(Settings.FilePath, """{ "PollMs": 500, "WindowWidth": 800, "ThemeName": "Ember" }""");
        var old = Settings.Load();
        Assert.Null(old.SettingsWidth);
        Assert.Null(old.SettingsHeight);
        Assert.Equal(Settings.DefaultSettingsSize, Settings.SettingsSideToOpen(old.SettingsWidth, Settings.MinSettingsWidth, 300)); // today's size, on any screen

        // A window closed at the size it opened with records nothing; one the user resized does.
        Assert.False(old.KeepSettingsSize(640, 640, 640.4, 639.8));
        Assert.Null(old.SettingsWidth);
        Assert.True(old.KeepSettingsSize(640, 640, 900.3, 640));
        Assert.Equal(900, old.SettingsWidth);
        Assert.Equal(640, old.SettingsHeight);
        Assert.False(old.KeepSettingsSize(640, 640, double.NaN, 700));
        Assert.Equal(900, old.SettingsWidth);
    }

    [Fact]
    public void A_saved_settings_window_size_round_trips_and_is_clamped_on_load()
    {
        new Settings { SettingsWidth = 1100, SettingsHeight = 900 }.Save();
        var loaded = Settings.Load();
        Assert.Equal(1100, loaded.SettingsWidth);
        Assert.Equal(900, loaded.SettingsHeight);

        File.WriteAllText(Settings.FilePath, """{ "SettingsWidth": 5, "SettingsHeight": 99999 }""");
        loaded = Settings.Load();
        Assert.Equal(Settings.MinSettingsWidth, loaded.SettingsWidth);
        Assert.Equal(Settings.MaxSettingsSize, loaded.SettingsHeight);

        File.WriteAllText(Settings.FilePath, """{ "SettingsWidth": null, "SettingsHeight": 700 }""");
        loaded = Settings.Load();
        Assert.Null(loaded.SettingsWidth);
        Assert.Equal(700, loaded.SettingsHeight);

        var odd = Settings.Normalize(new Settings { SettingsWidth = double.NaN, SettingsHeight = double.PositiveInfinity });
        Assert.Null(odd.SettingsWidth);
        Assert.Null(odd.SettingsHeight);

        // As it opens: never below the minimum, never above the work area of the screen (when that is known).
        Assert.Equal(1000, Settings.SettingsSideToOpen(1100, Settings.MinSettingsWidth, 1000));
        Assert.Equal(1100, Settings.SettingsSideToOpen(1100, Settings.MinSettingsWidth, 1920));
        Assert.Equal(Settings.MinSettingsHeight, Settings.SettingsSideToOpen(900, Settings.MinSettingsHeight, 400)); // a screen smaller than the minimum
        Assert.Equal(900, Settings.SettingsSideToOpen(900, Settings.MinSettingsHeight, double.NaN));
    }

    [Fact]
    public void The_settings_window_size_stays_out_of_the_service_file()
    {
        string json = System.Text.Json.JsonSerializer.Serialize(ServiceSettings.FromUser(new Settings { SettingsWidth = 1100, SettingsHeight = 900 }));
        Assert.DoesNotContain("SettingsWidth", json);
        Assert.DoesNotContain("SettingsHeight", json);
    }

    [Fact]
    public void Settings_from_the_old_product_name_are_carried_over_once()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Settings.LegacyFilePath)!);
        File.WriteAllText(Settings.LegacyFilePath, "{\"PollMs\": 2000}");
        Assert.Equal(2000, Settings.Load().PollMs);
        Assert.True(File.Exists(Settings.FilePath));
    }
}

public class ServiceSettingsTests : IDisposable
{
    private readonly TempDir _dir = new();

    public ServiceSettingsTests() => ServiceSettings.FolderOverride = _dir.File("service");

    public void Dispose()
    {
        ServiceSettings.FolderOverride = null;
        _dir.Dispose();
    }

    [Fact]
    public void FromUser_copies_what_the_service_needs()
    {
        var user = new Settings { PollMs = 500, GpuIndex = 1, GpuId = "GPU-abc", WireViewSerial = "W1", LogEnabled = true, LogIntervalSeconds = 5, LogFolder = @"C:\logs" };
        user.ExtraCards.Add(new CardSettings { Id = "c1", GpuId = "GPU-x" });
        user.Shutdown.Enabled = true;
        var svc = ServiceSettings.FromUser(user);
        Assert.Equal(500, svc.PollMs);
        Assert.Equal(1, svc.GpuIndex);
        Assert.Equal("GPU-abc", svc.GpuId);
        Assert.Equal("W1", svc.WireViewSerial);
        var card = Assert.Single(svc.ExtraCards);
        Assert.True(CardSettings.SameList(user.ExtraCards, svc.ExtraCards));
        Assert.Equal("c1", card.Id);
        Assert.Equal("GPU-x", card.GpuId);
        Assert.NotSame(user.ExtraCards[0], svc.ExtraCards[0]);
        Assert.True(svc.LogEnabled);
        Assert.Equal(5, svc.LogIntervalSeconds);
        Assert.Equal(@"C:\logs", svc.LogFolder);
        Assert.True(svc.Shutdown.Enabled);
    }

    [Fact]
    public void Save_fails_quietly_without_the_folder_and_works_once_it_exists()
    {
        Assert.False(new ServiceSettings().TrySave());
        Directory.CreateDirectory(ServiceSettings.Folder);
        var s = new ServiceSettings { PollMs = 2000 };
        s.Shutdown.Enabled = true;
        Assert.True(s.TrySave());
        Assert.False(File.Exists(ServiceSettings.FilePath + ".tmp"));

        var loaded = ServiceSettings.Load();
        Assert.Equal(2000, loaded.PollMs);
        Assert.True(loaded.Shutdown.Enabled);
    }

    [Fact]
    public void Missing_or_broken_file_runs_disarmed_with_defaults()
    {
        Assert.False(ServiceSettings.Load().Shutdown.Enabled);
        Directory.CreateDirectory(ServiceSettings.Folder);
        File.WriteAllText(ServiceSettings.FilePath, "garbage");
        Assert.Equal(1000, ServiceSettings.Load().PollMs);
        File.WriteAllText(ServiceSettings.FilePath, "{\"PollMs\": 1, \"LogFolder\": \"\", \"Shutdown\": null, \"GpuId\": null, \"WireViewSerial\": null, \"ExtraCards\": null}");
        var s = ServiceSettings.Load();
        Assert.Equal("", s.GpuId);
        Assert.Empty(s.ExtraCards);
        Assert.Equal("", s.WireViewSerial);
        Assert.Equal(250, s.PollMs);
        Assert.Equal(Path.Combine(ServiceSettings.Folder, "Logs"), s.LogFolder);
        Assert.NotNull(s.Shutdown);
    }
}
