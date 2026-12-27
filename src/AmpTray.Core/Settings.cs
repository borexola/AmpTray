using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AmpTray;

public sealed class Settings : IWidgetLook
{
    // Window
    public double? Left { get; set; }
    public double? Top { get; set; }
    public bool Topmost { get; set; } = true;
    public bool HideInFullscreen { get; set; }      // Windows: every widget is held back while a fullscreen program is in front (issue #12)
    public bool ClickThrough { get; set; }
    public double Opacity { get; set; } = 1.0;      // 0.05 .. 1.0
    public bool OpaqueOnHover { get; set; } = true; // fade back to 100 % while the mouse is over the widget
    public bool PixelShift { get; set; } = true;    // walk the widget around a few pixels so OLED panels wear evenly
    public bool DimWhenIdle { get; set; }           // dim the content after a few quiet minutes (dark themes)
    public int PollMs { get; set; } = 1000;
    public bool Visible { get; set; } = true;
    public bool Expanded { get; set; }
    public string ToggleHotkey { get; set; } = "";   // "Ctrl+Alt+W": shows and hides the widget from anywhere; "" = none
    public int HotkeyRequest { get; set; }           // Linux, Wayland: counts the combos the user chose, so the desktop asks about a new one
    public string Language { get; set; } = Loc.Auto; // "auto", "en", "fr", "da", "pl"
    public bool CheckUpdates { get; set; } = true;   // one anonymous GitHub releases query per launch
    public bool StartupConfigured { get; set; }      // first run registers "Start with Windows" once; the user can turn it off

    // Window and full-screen mode: the same panels in an ordinary, resizable window, or over a whole screen.
    public string View { get; set; } = Ui.ViewModes.Widget; // "Widget", "Window" or "FullScreen"
    public string FullScreenMonitor { get; set; } = "";     // display the full-screen view goes to; "" = the one the window is on
    public double? WindowLeft { get; set; }                  // where the window (not the widget) was left
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 960;
    public double WindowHeight { get; set; } = 540;
    public bool WindowMaximized { get; set; }
    public double TextScale { get; set; } = 1.0;            // 0.7 .. 1.5: the floating widget, all of it, is drawn this much larger or smaller
    public double WindowTextScale { get; set; } = 1.0;      // 0.7 .. 1.5: text against the room it has in a window or on a full screen
    public double? SettingsWidth { get; set; }               // size the user gave the Settings window; null = DefaultSettingsSize
    public double? SettingsHeight { get; set; }

    // Panels
    public bool ShowWires { get; set; } = true;
    public bool ShowTemps { get; set; } = true;
    public bool ShowGraph { get; set; } = true;
    public bool ShowFaults { get; set; } = true;
    public bool ShowGpu { get; set; } = true;
    public bool ShowGpuTemp { get; set; } = true;  // top bar: GPU (and memory) temperature
    /// <summary>Off: the expanded view shows every panel. On: in a window or on a full screen it shows the chosen ones, which leaves the rest more room.</summary>
    public bool ExpandedUsesPanelChoices { get; set; }
    public bool ShowFps { get; set; } = true;      // top bar: FPS counter (needs the background service)
    public bool LinuxVulkanFps { get; set; }        // opt-in per-user automatic Vulkan layer; no service needed
    public int GpuIndex { get; set; } // which NVIDIA GPU, when there are several and none is chosen by GpuId
    public string GpuId { get; set; } = ""; // NVML UUID of the GPU chosen in Settings; "" = the one at GpuIndex
    public string WireViewSerial { get; set; } = ""; // USB serial of the main card's WireView; "" = any meter no other card claims
    /// <summary>Windows-only, explicitly consented PSU telemetry; independent of WireView and service rules.</summary>
    public Psu.MsiPsuSettings MsiPsu { get; set; } = new();
    /// <summary>Cards besides the main one; each gets the same rules, alerts and logging.</summary>
    public List<CardSettings> ExtraCards { get; set; } = new();
    /// <summary>
    /// Card 1's widget (the floating widget, the window or the full screen) is wanted on screen. Off only by the switch
    /// on card 1's page, and only while another card's widget is on; see <see cref="MainWidgetShows"/>.
    /// </summary>
    public bool MainWidgetShown { get; set; } = true;
    /// <summary>Whether card 1's widget may be on screen: always while no other card shows a widget, so that at least one widget is on.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool MainWidgetShows => MainWidgetShown || !(ExtraCards?.Any(c => c.Shows) == true || PsuWidgetAvailable);
    /// <summary>UI-only: a consented, detected PSU card is enabled for display. Never trusted from a settings file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PsuWidgetAvailable { get; set; }
    /// <summary>Whether card 1's widget is to be on screen now: AmpTray is shown, and so is card 1's widget.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool MainWidgetOnScreen => Visible && MainWidgetShows;
    public bool CardsConfigured { get; set; } // set the first time two GPUs are seen; decides nothing any more (a GPU without a card always gets one), kept for older versions
    public string Monitor { get; set; } = "";      // display device name the widget lives on; "" = wherever it was left
    public int GraphWindowSeconds { get; set; } = 300;

    // Theme
    public string ThemeName { get; set; } = "Graphite";
    public ThemeColors CustomColors { get; set; } = new();

    // Alerts
    public bool FlashScreen { get; set; } = true;
    public bool FlashWidget { get; set; } = true;
    public bool Notify { get; set; } = true;
    public bool BringToFront { get; set; } = true;
    public bool SoundAlarm { get; set; } = true;
    public int AlarmVolume { get; set; } = 60; // percent

    /// <summary>Alerts on readings the user picked (a probe above a temperature, a wire above a current); raised like a fault alert.</summary>
    public List<AlertRule> CustomAlerts { get; set; } = new();

    // Clearing the device's faults: off until the user has accepted the risk and switched it on.
    public bool ClearFaultsRiskAccepted { get; set; }
    public bool AllowClearFaults { get; set; }

    /// <summary>Whether the widget may offer (and send) a clear of the device's faults. Needs both switches.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanClearFaults => ClearFaultsRiskAccepted && AllowClearFaults;

    // Logging
    public bool LogEnabled { get; set; }
    public int LogIntervalSeconds { get; set; } // 0 = every sample
    public string LogFolder { get; set; } = DefaultLogFolder;

    // Automatic PC shutdown (off by default)
    public ShutdownSettings Shutdown { get; set; } = new();

    // In-game overlay through RivaTuner Statistics Server (Windows; off by default). Alerts and the countdown always show while it is on.
    public bool OverlayEnabled { get; set; }
    public string OverlayWires { get; set; } = OverlayWiresMax; // "max": the highest wire current; "all": all six on a second line
    public bool OverlayTemp { get; set; } = true;               // hottest WireView temperature
    public bool OverlayGpuTemp { get; set; } = true;
    public const string OverlayWiresMax = "max", OverlayWiresAll = "all";
    // What draws it: "rtss" = RivaTuner; "window" = AmpTray's own overlay window (experimental; needs the installer's overlay option).
    public string OverlayMode { get; set; } = OverlayModeRtss;
    public const string OverlayModeRtss = "rtss", OverlayModeWindow = "window";

    public const double MinOpacity = 0.05;
    public const double MinTextScale = 0.7, MaxTextScale = 1.5;

    /// <summary>Whether the panel choices apply right now: always in the compact view, in the expanded one only where the user asked for it.</summary>
    public bool PanelChoicesApply() => !Expanded || (ExpandedUsesPanelChoices && View != Ui.ViewModes.Widget);

    /// <summary>Smallest size of the window in window mode.</summary>
    public const double MinWindowWidth = 260, MinWindowHeight = 160;

    /// <summary>The Settings window: its size until the user changes it, the smallest it goes, and the largest a file can ask for.</summary>
    public const double DefaultSettingsSize = 640, MinSettingsWidth = 560, MinSettingsHeight = 460, MaxSettingsSize = 4000;

    /// <summary>
    /// One side of the Settings window as it opens: the default when the user never resized it (as it always was,
    /// whatever the screen), otherwise the saved size, no smaller than <paramref name="min"/> and no larger than the
    /// work area (<paramref name="room"/>, in the same units; not finite or not positive = unknown). The minimum wins on a smaller screen.
    /// </summary>
    public static double SettingsSideToOpen(double? saved, double min, double room)
    {
        if (saved is not double v || !double.IsFinite(v)) return DefaultSettingsSize;
        double max = double.IsFinite(room) && room > 0 ? Math.Max(min, Math.Min(room, MaxSettingsSize)) : MaxSettingsSize;
        return Math.Clamp(v, min, max);
    }

    /// <summary>
    /// Records the size the Settings window was left at, but only when the user changed it from the size it opened
    /// with (a whole unit or more). Returns whether anything was recorded and so has to be saved.
    /// </summary>
    public bool KeepSettingsSize(double openedWidth, double openedHeight, double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return false;
        if (Math.Abs(width - openedWidth) < 1 && Math.Abs(height - openedHeight) < 1) return false;
        SettingsWidth = Math.Clamp(Math.Round(width), MinSettingsWidth, MaxSettingsSize);
        SettingsHeight = Math.Clamp(Math.Round(height), MinSettingsHeight, MaxSettingsSize);
        return true;
    }

    // SpecialFolderOption.Create: on Linux GetFolderPath returns "" while ~/.config or ~/Documents
    // does not exist yet, which would put these files in the working directory. Windows always has them.
    public static string DefaultLogFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.Create), "AmpTray", "Logs");

    public static string AppDataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "AmpTray");

    /// <summary>Where settings live; tests point this at a scratch folder.</summary>
    internal static string FilePath { get; set; } = Path.Combine(AppDataFolder, "settings.json");

    /// <summary>Settings file of the early "WireView Widget" builds, carried over on first run.</summary>
    internal static string LegacyFilePath { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "WireViewWidget", "settings.json");

    public static Settings Load()
    {
        try
        {
            MigrateFromOldName();
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
                return Normalize(s);
            }
        }
        catch
        {
            // Corrupt file: fall back to defaults.
        }
        return new Settings();
    }

    /// <summary>Brings a loaded (possibly hand-edited) file back into the ranges the app can run with.</summary>
    internal static Settings Normalize(Settings s)
    {
        // A hand-edited file can null out nested objects; never let that crash startup.
        s.CustomColors ??= new ThemeColors();
        s.Shutdown ??= new ShutdownSettings();
        s.MsiPsu ??= new Psu.MsiPsuSettings();
        s.MsiPsu.Normalize();
        s.CustomAlerts = AlertRule.Normalize(s.CustomAlerts);
        if (string.IsNullOrWhiteSpace(s.LogFolder)) s.LogFolder = DefaultLogFolder;
        s.PollMs = Math.Clamp(s.PollMs, 250, 5000);
        s.GraphWindowSeconds = Math.Clamp(s.GraphWindowSeconds, 30, (int)PowerHistory.MaxAge.TotalSeconds);
        s.Opacity = double.IsFinite(s.Opacity) ? Math.Clamp(s.Opacity, MinOpacity, 1.0) : 1.0;
        s.TextScale = double.IsFinite(s.TextScale) ? Math.Clamp(s.TextScale, MinTextScale, MaxTextScale) : 1.0;
        s.WindowTextScale = double.IsFinite(s.WindowTextScale) ? Math.Clamp(s.WindowTextScale, MinTextScale, MaxTextScale) : 1.0;
        s.AlarmVolume = Math.Clamp(s.AlarmVolume, 5, 100);
        s.GpuIndex = Math.Max(0, s.GpuIndex);
        s.GpuId = s.GpuId?.Trim() ?? "";
        s.WireViewSerial = s.WireViewSerial?.Trim() ?? "";
        s.ExtraCards = CardSettings.Normalize(s.ExtraCards, s.WireViewSerial);
        // At least one widget is always on: with no other card showing one, card 1's is back on, for good (left off, it
        // would hide itself again when another card's widget is switched on later).
        // Preserve a PSU-only preference across restart. The UI must confirm device presence before it
        // may conceal card 1; MainWidgetShows still falls back to it until that confirmation.
        if (!s.ExtraCards.Any(c => c.Shows) && !(s.MsiPsu.CanMonitor && s.MsiPsu.ShowPanel)) s.MainWidgetShown = true;
        s.FillCardLooks(); // after the clamps above: a card saved before looks existed takes card 1's, as it was drawn until now
        s.LogIntervalSeconds = Math.Max(0, s.LogIntervalSeconds);
        s.View = Ui.ViewModes.Normalize(s.View);
        s.FullScreenMonitor ??= "";
        s.ToggleHotkey = Ui.HotkeyCombo.Normalize(s.ToggleHotkey, OperatingSystem.IsWindows());
        s.HotkeyRequest = Math.Max(0, s.HotkeyRequest);
        s.OverlayWires = s.OverlayWires == OverlayWiresAll ? OverlayWiresAll : OverlayWiresMax;
        s.OverlayMode = s.OverlayMode == OverlayModeWindow ? OverlayModeWindow : OverlayModeRtss;
        s.WindowWidth = double.IsFinite(s.WindowWidth) ? Math.Clamp(s.WindowWidth, MinWindowWidth, 20000) : 960;
        s.WindowHeight = double.IsFinite(s.WindowHeight) ? Math.Clamp(s.WindowHeight, MinWindowHeight, 20000) : 540;
        if (s.WindowLeft is double wl && !double.IsFinite(wl)) s.WindowLeft = null;
        if (s.WindowTop is double wt && !double.IsFinite(wt)) s.WindowTop = null;
        s.SettingsWidth = s.SettingsWidth is double sw && double.IsFinite(sw) ? Math.Clamp(sw, MinSettingsWidth, MaxSettingsSize) : null;
        s.SettingsHeight = s.SettingsHeight is double sh && double.IsFinite(sh) ? Math.Clamp(sh, MinSettingsHeight, MaxSettingsSize) : null;
        // Clearing faults is never on without the risk having been accepted.
        if (!s.ClearFaultsRiskAccepted) s.AllowClearFaults = false;
        return s;
    }

    /// <summary>
    /// Every other card has a look of its own: one without (saved before looks existed, or just added) gets a copy of
    /// card 1's as it is now. A stored look is brought into range.
    /// </summary>
    public void FillCardLooks()
    {
        foreach (var card in ExtraCards)
            card.Look = card.Look == null ? WidgetLook.From(this) : WidgetLook.Normalize(card.Look);
    }

    /// <summary>The look of a card: card 1's (null) is these settings, another card's is its own.</summary>
    public IWidgetLook LookOf(CardSettings? card) => card == null ? this : card.Look ??= WidgetLook.From(this);

    /// <summary>Early builds were called "WireView Widget"; carry their settings over once.</summary>
    private static void MigrateFromOldName()
    {
        if (File.Exists(FilePath)) return;
        string old = LegacyFilePath;
        if (!File.Exists(old)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.Copy(old, FilePath);
        }
        catch
        {
            // Start with defaults instead.
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            // Write-then-rename so a crash or power cut mid-write can't leave a truncated file.
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            // Non-fatal: settings just won't persist.
        }
    }
}
