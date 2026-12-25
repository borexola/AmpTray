using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using AmpTray.Device;
using AmpTray.Gpu;
using AmpTray.Logging;
using AmpTray.Ui;

namespace AmpTray.Avalonia;

/// <summary>The tray icon (StatusNotifierItem) with its live six-bar icon, and the menu shared with the widget.</summary>
public partial class App
{
    private TrayIcon? _tray;
    private List<MenuEntry> _menu = new();
    /// <summary>What the tray's menu shows now (<see cref="MenuModel.Signature"/>); it is replaced only when this changes.</summary>
    private string _menuSignature = "";
    private string _iconKey = "";
    private RenderTargetBitmap? _iconBitmap;
    private DateTime _trayStamp = DateTime.MinValue;
    private string _trayText = "";

    /// <summary>True when a StatusNotifier host (GNOME's AppIndicator extension, KDE, …) is on the session bus.</summary>
    public bool TrayAvailable => _tray != null;

    private void BuildTray()
    {
        _menu = BuildMenuModel();
        if (!TrayHostPresent())
        {
            AppLog.Info("tray", "unavailable", "No status-notifier host on the session bus; the widget's own menu carries every command");
            return;
        }
        try
        {
            // Both before _tray is set, so the signature is of this very menu ("Show widget" looks at _tray).
            var menu = MenuModel.ToNativeMenu(_menu);
            _menuSignature = MenuModel.Signature(_menu);
            _tray = new TrayIcon { ToolTipText = "AmpTray", Menu = menu, IsVisible = true };
            _tray.Clicked += (_, _) => SetVisible(!AppShown);
            TrayIcon.SetIcons(this, new TrayIcons { _tray });
        }
        catch (Exception ex)
        {
            AppLog.Warn("tray", "failed", "Could not create the tray icon", ("error", ex.Message));
            _tray = null;
        }
        UpdateTray(force: true);
    }

    private void DisposeTray()
    {
        try { _tray?.Dispose(); } catch { }
        _tray = null;
        _iconBitmap?.Dispose();
        _iconBitmap = null;
    }

    /// <summary>
    /// The tray's menu follows what it shows. It is replaced only when that changed: this runs with every reading of
    /// every card, and a replaced menu makes the desktop's tray rebuild the one that is open (it flashed).
    /// </summary>
    private void RefreshMenu()
    {
        if (_tray == null) return;
        string signature = MenuModel.Signature(_menu);
        if (signature == _menuSignature) return;
        _menuSignature = signature;
        _tray.Menu = MenuModel.ToNativeMenu(_menu);
    }

    /// <summary>
    /// The app's menu. The tray's (no arguments) means card 1. A widget's right-click menu (<paramref name="fromWidget"/>,
    /// built fresh each time so texts and checks are current) means that widget's card: <paramref name="card"/>, null for
    /// card 1's widget.
    /// </summary>
    private List<MenuEntry> BuildMenuModel(bool fromWidget = false, CardWatch? card = null)
    {
        MenuEntry Toggle(string text, Func<bool> get, Action<bool> set, Func<bool>? visible = null) =>
            new() { Text = () => Loc.T(text), Checked = get, Visible = visible, Click = () => { set(!get()); ApplySettings(); } };
        // What acts on one widget's look only (layout, panels, on top) is offered where there is one widget to mean: on a
        // widget's own menu always, in the tray's while there is one card (with other cards, each card's page in Settings
        // has them too).
        bool PerWidget() => fromWidget || _settings.ExtraCards.Count == 0;
        // The look these act on, found when asked: card 1's, or the card's own in the settings. Null for a card that
        // has been removed since the menu opened, so that nothing of card 1's is changed in its place.
        IWidgetLook? Stored() => card == null ? _settings : SettingsCard(card) is { } c ? _settings.LookOf(c) : null;
        IWidgetLook Look() => Stored() ?? LookOf(card!);
        MenuEntry LookToggle(string text, Func<IWidgetLook, bool> get, Action<IWidgetLook, bool> set, Func<bool>? visible = null) =>
            Toggle(text, () => get(Look()), v => { if (Stored() is { } look) set(look, v); }, visible);

        var themes = new List<MenuEntry>();
        foreach (var name in AppTheme.Names)
        {
            string n = name;
            themes.Add(new MenuEntry
            {
                Text = () => n == AppTheme.Custom ? Loc.T("Custom") : n,
                Checked = () => _settings.ThemeName == n,
                Click = () => { _settings.ThemeName = n; ApplySettings(); },
            });
        }

        return new List<MenuEntry>
        {
            new() { Text = () => Loc.F("Update available: {0}", _update?.Tag ?? ""), Visible = () => _update != null, Click = OpenUpdatePage },
            new() { Text = () => Loc.T("Cancel pending shutdown"), Visible = () => _pending.Count > 0 || _countdown != null || _deferredToService, Click = CancelPendingShutdown },
            new() { Text = () => Loc.T("Acknowledge fault alert"), Visible = () => _alerting, Click = Acknowledge },
            new() { Text = () => Loc.T("Clear device faults"), Visible = () => _canClear, Click = ClearDeviceFaults },
            new()
            {
                // With card 1's widget switched off the item shows and hides the other cards' widgets, and says so.
                Text = () => MainOff ? Loc.T("Show widgets") : Loc.T("Show widget"),
                Checked = () => MainOff ? _settings.Visible : _window?.Shown ?? _settings.Visible,
                // Without a tray or a hotkey there is no way back to a hidden widget, so hiding is disabled there.
                Enabled = () => _tray != null || _hotkey is { Works: true } || !(_window == null || AppShown),
                Click = () => SetVisible(!AppShown),
            },
            new() { Text = () => "", InlineNow = CardWidgetEntries },
            card == null
                ? Toggle("Expanded view", () => _settings.Expanded, v => _settings.Expanded = v, PerWidget)
                : new()
                {
                    Text = () => Loc.T("Expanded view"),
                    Checked = () => SettingsCard(card)?.Expanded ?? card.Card.Expanded,
                    Visible = PerWidget,
                    Click = () => ToggleCardExpanded(card), // as the widget's own button
                },
            new() { Text = () => Loc.T("Show as"), ChildrenNow = ViewEntries },
            new()
            {
                Text = () => Loc.T("Panels"),
                Visible = PerWidget,
                Children = new List<MenuEntry>
                {
                    LookToggle("Wires", l => l.ShowWires, (l, v) => l.ShowWires = v),
                    LookToggle("Temperatures", l => l.ShowTemps, (l, v) => l.ShowTemps = v),
                    LookToggle("GPU", l => l.ShowGpu, (l, v) => l.ShowGpu = v),
                    LookToggle("Power graph", l => l.ShowGraph, (l, v) => l.ShowGraph = v),
                    LookToggle("Faults", l => l.ShowFaults, (l, v) => l.ShowFaults = v),
                },
            },
            new() { Text = () => Loc.T("Theme"), Children = themes },
            new() { IsSeparator = true, Text = () => "", Visible = PerWidget }, // goes with the one entry below it
            LookToggle("Always on top", l => l.Topmost, (l, v) => l.Topmost = v, PerWidget),
            MenuEntry.Separator,
            Toggle("Log data to CSV", () => _settings.LogEnabled, v => _settings.LogEnabled = v),
            new() { Text = () => Loc.T("Open log folder"), Click = () => Shell.Open(_settings.LogFolder) },
            MenuEntry.Separator,
            Toggle("Auto shutdown armed", () => _settings.Shutdown.Enabled, v => _settings.Shutdown.Enabled = v),
            MenuEntry.Separator,
            new() { Text = () => Loc.T("Settings…"), Click = () => OpenSettings(null) },
            new() { Text = () => Loc.T("Exit"), Click = ExitApp },
        };
    }

    /// <summary>One checkable "Show {card}" per other card, after card 1's show/hide entry; none without other cards.</summary>
    private List<MenuEntry> CardWidgetEntries()
    {
        var entries = new List<MenuEntry>();
        foreach (var w in _extras)
        {
            string id = w.Card.Id, label = w.Label;
            entries.Add(new MenuEntry
            {
                Text = () => string.Format(Loc.T("Show {0}"), label),
                Tag = id, // two cards can have the same label
                Checked = () => _settings.ExtraCards.FirstOrDefault(c => c.Id == id)?.Shows ?? false,
                Click = () =>
                {
                    if (_settings.ExtraCards.FirstOrDefault(c => c.Id == id) is not { } card) return;
                    card.Show = !card.Shows;
                    ApplySettings();
                },
            });
        }
        return entries;
    }

    /// <summary>Floating widget, window or full screen; with several screens, also which one to fill.</summary>
    private List<MenuEntry> ViewEntries()
    {
        MenuEntry View(string text, string view) => new()
        {
            Text = () => Loc.T(text),
            Checked = () => _settings.View == view,
            Click = () => SetView(view, view == ViewModes.FullScreen ? _window?.CurrentScreen() ?? "" : ""),
        };
        var entries = new List<MenuEntry>
        {
            View("Floating widget", ViewModes.Widget),
            View("Window", ViewModes.Window),
            View("Full screen", ViewModes.FullScreen),
        };
        var screens = _window?.Screens.All;
        if (screens is { Count: > 1 })
        {
            entries.Add(MenuEntry.Separator);
            for (int i = 0; i < screens.Count; i++)
            {
                string key = ScreenNames.Key(screens[i]), label = ScreenNames.Label(screens[i], i);
                entries.Add(new MenuEntry
                {
                    Text = () => Loc.F("Full screen on {0}", label),
                    Tag = key, // the same label can come to mean another screen
                    Checked = () => _settings.View == ViewModes.FullScreen && _settings.FullScreenMonitor == key,
                    Click = () => SetView(ViewModes.FullScreen, key),
                });
            }
        }
        return entries;
    }

    private void UpdateTray(bool force = false)
    {
        if (_tray == null) return;
        // The shell is told about the icon at most every 2 s; status changes still refresh it at once via force.
        if (!force && (DateTime.UtcNow - _trayStamp).TotalSeconds < 2) return;
        _trayStamp = DateTime.UtcNow;

        // The first connected WireView drives the tray, even when assigned to another GPU
        // or a hidden card. Card order is stable; disconnected watchers have no Last sample.
        var meter = _last ?? _extras.Select(w => w.Last).FirstOrDefault(s => s != null);
        // The main card has no fault but another card's meter has: the fault line names that card.
        var faulty = _extras.FirstOrDefault(w => w.FaultStatus != 0);
        string? otherFault = faulty == null ? null : Loc.T("FAULT:") + " " + faulty.Label + ": " + Names(faulty.FaultStatus);
        string text;
        if (meter == null)
        {
            text = "WireView: " + Loc.T("searching for device…");
            if (otherFault != null) text += "\n" + otherFault;
        }
        else
        {
            var s = meter;
            string temp = double.IsNaN(s.MaxTempC) ? "" : $" · {s.MaxTempC:0.0} °C";
            string faults = s.HasActiveFault ? Loc.T("FAULT:") + " " + Names(s.FaultStatus)
                : otherFault ?? (s.HasLoggedFault ? Loc.T("Faults logged earlier") : Loc.T("No faults"));
            text = "WireView: " + Loc.F("{0} W · peak wire {1} A", s.TotalPowerW.ToString("0"), s.MaxPinCurrentA.ToString("0.00")) + temp + "\n" + faults;
        }
        if (_lastGpu is GpuSnapshot g)
            text += $"\nGPU {g.TempC:0} °C · {g.LoadPct:0} % · {g.PowerW:0} W";
        if (text.Length > 127) text = text[..127];
        if (text != _trayText)
        {
            _trayText = text;
            _tray.ToolTipText = text;
        }

        RenderTrayIcon(meter);
    }

    /// <summary>Tiny live bar chart of the six wires, tinted by overall status, in theme colours.</summary>
    private void RenderTrayIcon(SensorSnapshot? s)
    {
        if (_tray == null) return;
        var color = AppTheme.ColorOf(TrayIconModel.ColorKey(s, _alerting), Colors.Gray);
        var background = AppTheme.ColorOf(TrayIconModel.BackgroundKey, Colors.Black);
        double limit = s == null ? 1 : Levels.WireLimitA(s);
        var heights = TrayIconModel.BarHeights(s, limit);

        string key = TrayIconModel.Key(color.ToUInt32(), background.ToUInt32(), heights);
        if (key == _iconKey) return;
        _iconKey = key;

        try
        {
            const int size = TrayIconModel.Size;
            var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
            using (var dc = rtb.CreateDrawingContext())
            {
                dc.DrawRectangle(new ImmutableSolidColorBrush(background), null, new RoundedRect(new Rect(0, 0, size - 1, size - 1), TrayIconModel.CornerRadius));
                var bar = new ImmutableSolidColorBrush(color);
                for (int i = 0; i < heights.Length; i++)
                    dc.FillRectangle(bar, new Rect(TrayIconModel.BarX(i), TrayIconModel.Bottom - heights[i], TrayIconModel.BarWidth, heights[i]));
            }
            _tray.Icon = new WindowIcon(rtb);
            _iconBitmap?.Dispose();
            _iconBitmap = rtb;
        }
        catch (Exception ex)
        {
            AppLog.Warn("tray", "icon-failed", "Could not render the tray icon", ("error", ex.Message));
        }
    }

    /// <summary>Asks the session bus whether anyone hosts status-notifier items (org.kde.StatusNotifierWatcher).</summary>
    private static bool TrayHostPresent()
    {
        string? gdbus = Notifier.Find("gdbus");
        if (gdbus == null) return true; // cannot tell: let Avalonia try
        try
        {
            var psi = new ProcessStartInfo(gdbus) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "call", "--session", "--dest", "org.freedesktop.DBus", "--object-path", "/org/freedesktop/DBus",
                                      "--method", "org.freedesktop.DBus.NameHasOwner", "org.kde.StatusNotifierWatcher" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return true;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return true; }
            return output.Contains("true", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }
}
