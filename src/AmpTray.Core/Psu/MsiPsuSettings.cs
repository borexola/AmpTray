using System.Text.Json.Serialization;

namespace AmpTray.Psu;

/// <summary>Separate from WireView settings and never copied to the background service.</summary>
public sealed class MsiPsuSettings
{
    public const int CurrentConsent = 1;
    public bool Enabled { get; set; }
    public int AcceptedNotice { get; set; }
    public string DeviceId { get; set; } = "";
    public bool ShowPanel { get; set; } = true;
    public bool ShowSummary { get; set; } = true;
    public bool ShowConnector1 { get; set; } = true;
    public bool ShowConnector2 { get; set; } = true;
    public bool Expanded { get; set; }
    public WidgetLook Look { get; set; } = new();
    public string View { get; set; } = Ui.ViewModes.Widget;
    public string FullScreenMonitor { get; set; } = "";
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 960;
    public double WindowHeight { get; set; } = 540;
    public bool WindowMaximized { get; set; }
    /// <summary>Normal panel position in physical virtual-desktop pixels, independent of monitor DPI.</summary>
    public double? Left { get; set; }
    public double? Top { get; set; }

    [JsonIgnore]
    public bool CanMonitor => Enabled && AcceptedNotice == CurrentConsent && !string.IsNullOrWhiteSpace(DeviceId);

    public void Disable()
    {
        Enabled = false;
        AcceptedNotice = 0;
    }

    public void Normalize()
    {
        DeviceId = (DeviceId ?? "").Trim();
        if (!CanMonitor) Disable();
        if (Left is double x && !double.IsFinite(x)) Left = null;
        if (Top is double y && !double.IsFinite(y)) Top = null;
        Look = WidgetLook.Normalize(Look ?? new());
        View = Ui.ViewModes.Normalize(View);
        FullScreenMonitor ??= "";
        if (WindowLeft is double wl && !double.IsFinite(wl)) WindowLeft = null;
        if (WindowTop is double wt && !double.IsFinite(wt)) WindowTop = null;
        WindowWidth = double.IsFinite(WindowWidth) ? System.Math.Clamp(WindowWidth, 320, 7680) : 960;
        WindowHeight = double.IsFinite(WindowHeight) ? System.Math.Clamp(WindowHeight, 240, 4320) : 540;
    }
}
