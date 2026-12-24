using System.Text.Json.Serialization;
using System.Collections.Generic;
using System.Linq;

namespace AmpTray.Psu;

/// <summary>Separate PSU settings. Only consent, device selection and shutdown rules go to the service.</summary>
public sealed class MsiPsuSettings
{
    public const int CurrentConsent = 2;
    public bool Enabled { get; set; }
    public int AcceptedNotice { get; set; }
    public string DeviceId { get; set; } = "";
    public bool ShowPanel { get; set; } = true;
    public bool ShowSummary { get; set; } = true;
    public bool ShowConnector1 { get; set; } = true;
    public bool ShowConnector2 { get; set; } = true;
    public bool Expanded { get; set; }
    public List<AlertRule> Alerts { get; set; } = new();
    public List<AlertRule> ShutdownRules { get; set; } = new();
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
        Alerts = NormalizeRules(Alerts);
        ShutdownRules = NormalizeRules(ShutdownRules);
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

    private static List<AlertRule> NormalizeRules(List<AlertRule>? rules) =>
        AlertRule.Normalize(rules?.Where(r => r != null && AlertReading.Find(r.Reading)?.Psu == true).ToList());

    public MsiPsuServiceSettings ForService() => new()
    {
        Enabled = Enabled, AcceptedNotice = AcceptedNotice, DeviceId = DeviceId,
        ShutdownRules = ShutdownRules.Select(r => new AlertRule
        {
            Id = r.Id, Name = r.Name, Enabled = r.Enabled, Reading = r.Reading,
            Below = r.Below, Value = r.Value, Seconds = r.Seconds,
        }).ToList(),
    };
}

/// <summary>Machine-wide consent and protection only; no card layout or interactive alarms.</summary>
public sealed class MsiPsuServiceSettings
{
    public bool Enabled { get; set; }
    public int AcceptedNotice { get; set; }
    public string DeviceId { get; set; } = "";
    public List<AlertRule> ShutdownRules { get; set; } = new();
    [JsonIgnore]
    public bool CanMonitor => Enabled && AcceptedNotice == MsiPsuSettings.CurrentConsent && !string.IsNullOrWhiteSpace(DeviceId);

    public MsiPsuSettings ToSettings()
    {
        var result = new MsiPsuSettings
        {
            Enabled = Enabled, AcceptedNotice = AcceptedNotice, DeviceId = DeviceId, ShutdownRules = ShutdownRules,
        };
        result.Normalize();
        return result;
    }
}
