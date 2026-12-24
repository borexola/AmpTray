using System.Text.Json;
using AmpTray.Psu;
using Xunit;

namespace AmpTray.Tests;

public sealed class MsiPsuCardTests
{
    [Fact]
    public void SavedPsuOnlyChoiceCannotConcealMainCardUntilPresenceIsConfirmed()
    {
        var settings = new Settings { MainWidgetShown = false, MsiPsu = new()
            { Enabled = true, AcceptedNotice = MsiPsuSettings.CurrentConsent, DeviceId = "fixture" } };
        Assert.True(settings.MainWidgetShows);
        settings.PsuWidgetAvailable = true;
        Assert.False(settings.MainWidgetShows);
        settings.PsuWidgetAvailable = false; // disconnect, disable or hiding the last other card
        Assert.True(settings.MainWidgetShows);
    }

    [Fact]
    public void RuntimePresenceCannotBePersistedOrInjectedThroughSettings()
    {
        var settings = new Settings { MainWidgetShown = false, PsuWidgetAvailable = true };
        string json = JsonSerializer.Serialize(settings);
        Assert.DoesNotContain("PsuWidgetAvailable", json);
        var restored = JsonSerializer.Deserialize<Settings>("{\"MainWidgetShown\":false,\"PsuWidgetAvailable\":true}")!;
        Assert.False(restored.PsuWidgetAvailable);
        Assert.True(restored.MainWidgetShows);
    }

    [Fact]
    public void PsuViewAndLookRoundTripWithoutSharingMainGpuCardChoices()
    {
        var settings = new Settings { Opacity = 0.7, TextScale = 1, MsiPsu = new()
            { View = Ui.ViewModes.Window, Expanded = true, WindowWidth = 840, Look = new() { Opacity = 0.4, TextScale = 1.2 } } };
        var restored = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings))!;
        Assert.Equal(Ui.ViewModes.Window, restored.MsiPsu.View);
        Assert.True(restored.MsiPsu.Expanded);
        Assert.Equal(840, restored.MsiPsu.WindowWidth);
        restored.MsiPsu.Look.Opacity = 0.2;
        Assert.Equal(0.7, restored.Opacity);
        Assert.Equal(1.2, restored.MsiPsu.Look.TextScale);
    }

    [Fact]
    public void MalformedCardLookAndPlacementNormalizeWithoutEnablingMonitoring()
    {
        var settings = new MsiPsuSettings { Look = null!, View = "unknown", WindowWidth = double.NaN,
            WindowHeight = double.PositiveInfinity, WindowLeft = double.NaN, WindowTop = double.NegativeInfinity };
        settings.Normalize();
        Assert.NotNull(settings.Look);
        Assert.Equal(Ui.ViewModes.Widget, settings.View);
        Assert.Equal(960, settings.WindowWidth);
        Assert.Equal(540, settings.WindowHeight);
        Assert.Null(settings.WindowLeft);
        Assert.Null(settings.WindowTop);
        Assert.False(settings.CanMonitor);
    }
}
