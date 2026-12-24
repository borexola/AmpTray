namespace AmpTray.Avalonia;

/// <summary>What the settings window needs from the app. Every change is applied live.</summary>
public interface ISettingsHost
{
    void ApplySettings();
    /// <summary>Switches the view and shows it, also when the widget was hidden.</summary>
    void SetView(string view, string screen);
    void TestAlert();
    void TestShutdown();
    void PreviewOpacity();
    void PreviewTextSize();
    /// <summary>What the text size of a window or full screen came to in the last layout; null in the floating widget.</summary>
    (double Gain, bool FewerPanelsHelp)? WindowTextSize { get; }
    bool ServiceInstalled { get; }
    bool ServiceRunning { get; }
    /// <summary>Enables and starts, or stops and disables, the amptray-monitor service (asks for the password through pkexec).</summary>
    bool SetServiceInstalled(bool on);
    /// <summary>Whether this user may write the service's settings folder (group membership takes a re-login).</summary>
    bool ServiceSettingsWritable { get; }
    bool StartupEnabled { get; set; }
    string LogStatus { get; }
    string LinuxFpsStatus { get; }
    /// <summary>The NVIDIA GPUs found, for the picker; empty without a driver.</summary>
    System.Collections.Generic.IReadOnlyList<Gpu.GpuInfo> Gpus { get; }
    /// <summary>The key combo that shows and hides the widget.</summary>
    Ui.HotkeyController Hotkey { get; }
    bool AlarmAvailable { get; }
    bool NotificationsAvailable { get; }
    bool TrayAvailable { get; }
    /// <summary>A release found by a manual check: show it on the widget and in the tray menu as well.</summary>
    void ShowUpdate(UpdateInfo info);
    /// <summary>A meter whose power follows another GPU than its card's: (meter serial, GPU uuid), or null. Only a suggestion.</summary>
    (string Serial, string GpuUuid)? PairingSuggestion { get; }
    /// <summary>The serial of the meter card 1 is reading now, "" when none: with card 1 on "Any" that meter counts as card 1's.</summary>
    string MainMeterInUse { get; }
    /// <summary>Whether a card is reading this meter now (its port is open). Asked of what the app already knows: nothing goes to a meter.</summary>
    bool MeterConnected(string serial);
}
