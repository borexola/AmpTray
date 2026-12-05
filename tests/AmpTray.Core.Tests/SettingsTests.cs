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
        var s = Settings.Normalize(new Settings { PollMs = 50, GraphWindowSeconds = 5, Opacity = 0.001, FullScreenOpacity = -3, AlarmVolume = 0, GpuIndex = -2, LogIntervalSeconds = -9 });
        Assert.Equal(250, s.PollMs);
        Assert.Equal(30, s.GraphWindowSeconds);
        Assert.Equal(Settings.MinOpacity, s.Opacity);
        Assert.Equal(Settings.MinOpacity, s.FullScreenOpacity);
        Assert.Equal(5, s.AlarmVolume);
        Assert.Equal(0, s.GpuIndex);
        Assert.Equal(0, s.LogIntervalSeconds);

        var big = Settings.Normalize(new Settings { PollMs = 99_999, GraphWindowSeconds = 99_999, Opacity = 7, FullScreenOpacity = 7, AlarmVolume = 500 });
        Assert.Equal(5000, big.PollMs);
        Assert.Equal((int)PowerHistory.MaxAge.TotalSeconds, big.GraphWindowSeconds);
        Assert.Equal(1.0, big.Opacity);
        Assert.Equal(1.0, big.FullScreenOpacity);
        Assert.Equal(100, big.AlarmVolume);
    }

    [Fact]
    public void Non_finite_opacity_and_missing_objects_fall_back()
    {
        var s = Settings.Normalize(new Settings { Opacity = double.NaN, FullScreenOpacity = double.NaN, CustomColors = null!, Shutdown = null!, LogFolder = "  " });
        Assert.Equal(1.0, s.Opacity);
        Assert.Equal(1.0, s.FullScreenOpacity);
        // A full screen stays solid until its own slider is moved, whatever the widget's opacity is.
        Assert.Equal(1.0, new Settings { Opacity = 0.3 }.FullScreenOpacity);
        Assert.NotNull(s.CustomColors);
        Assert.NotNull(s.Shutdown);
        Assert.Equal(Settings.DefaultLogFolder, s.LogFolder);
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
        var user = new Settings { PollMs = 500, GpuIndex = 1, LogEnabled = true, LogIntervalSeconds = 5, LogFolder = @"C:\logs" };
        user.Shutdown.Enabled = true;
        var svc = ServiceSettings.FromUser(user);
        Assert.Equal(500, svc.PollMs);
        Assert.Equal(1, svc.GpuIndex);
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
        File.WriteAllText(ServiceSettings.FilePath, "{\"PollMs\": 1, \"LogFolder\": \"\", \"Shutdown\": null}");
        var s = ServiceSettings.Load();
        Assert.Equal(250, s.PollMs);
        Assert.Equal(Path.Combine(ServiceSettings.Folder, "Logs"), s.LogFolder);
        Assert.NotNull(s.Shutdown);
    }
}
