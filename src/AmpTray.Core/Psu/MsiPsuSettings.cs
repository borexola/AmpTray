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
    }
}
