using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Threading;
using AmpTray.Device;
using AmpTray.Gpu;
using AmpTray.Logging;
using AmpTray.Ui;

namespace AmpTray.Avalonia;

/// <summary>
/// Cards 2+: a floating widget for every card that shows one, and the meter pairing suggestion. Card 1's widget is
/// <see cref="_window"/> and is not handled here.
/// </summary>
public partial class App
{
    /// <summary>The floating widget of each other card that shows one (UI thread only).</summary>
    private readonly Dictionary<CardWatch, WidgetWindow> _cardWidgets = new();

    private readonly MeterPairing _pairing = new();
    /// <summary>(meter serial, GPU uuid) pairs already suggested in this run.</summary>
    private readonly HashSet<(string Serial, string Uuid)> _pairingSuggested = new();

    /// <summary>Card 1's widget, then every other card's.</summary>
    private IEnumerable<WidgetWindow> AllWidgets =>
        (_window == null ? Enumerable.Empty<WidgetWindow>() : new[] { _window }).Concat(_cardWidgets.Values);

    /// <summary>The card in the settings that a watcher serves (the watcher holds a copy).</summary>
    private CardSettings? SettingsCard(CardWatch w) => _settings.ExtraCards.FirstOrDefault(c => c.Id == w.Card.Id);

    /// <summary>How a card's widget looks: the card's own look in the settings (the watcher holds a copy of the card).</summary>
    private IWidgetLook LookOf(CardWatch w) => SettingsCard(w) is { } card ? _settings.LookOf(card) : w.Card.Look ?? (IWidgetLook)_settings;

    /// <summary>
    /// Opens a widget for every other card that shows one, closes the others' (a removed card's too), gives each its card's
    /// look and shows or hides them with card 1's (Settings.Visible). Runs after every Reconcile and at every ApplySettings.
    /// </summary>
    private void SyncCardWidgets()
    {
        foreach (var (w, win) in _cardWidgets.ToList())
        {
            if (_extras.Contains(w) && w.Card.Shows) continue;
            _cardWidgets.Remove(w);
            CloseCardWidget(win);
        }
        if (_window == null) return;
        foreach (var w in _extras)
        {
            if (!w.Card.Shows) continue;
            if (!_cardWidgets.TryGetValue(w, out var win))
            {
                win = CreateCardWidget(w);
                _cardWidgets[w] = win;
                AppLog.Info("cards", "widget", "Widget opened for " + w.Label, ("card", w.Card.Id));
            }
            StyleCardWidget(w, win);
            if (_settings.Visible) RevealCardWidget(w, win, quietly: false);
            else win.Conceal();
        }
    }

    private WidgetWindow CreateCardWidget(CardWatch w)
    {
        var win = new WidgetWindow();
        win.UseOwnColours(); // its own opacity, whatever card 1's is
        // Always the floating widget: the window and full screen views are card 1's.
        win.Saved = win.Saved with { Left = w.Card.Left, Top = w.Card.Top };
        win.MenuRequested += () => win.Surface.ContextMenu = MenuModel.ToContextMenu(BuildMenuModel(fromWidget: true, card: w));
        win.Moved += (l, t) =>
        {
            if (!_cardWidgets.ContainsKey(w)) return;
            w.Card.Left = l;
            w.Card.Top = t;
            if (SettingsCard(w) is { } card) { card.Left = l; card.Top = t; }
            win.Saved = win.Saved with { Left = l, Top = t };
            _settings.Save();
        };
        win.ViewRequested += (_, _) => { }; // the floating widget offers no view buttons; views are card 1's
        win.ExpandToggleRequested += () => ToggleCardExpanded(w);
        win.SettingsRequested += () => OpenSettings(SettingsWindow.CardPrefix + w.Card.Id); // its own page
        win.AcknowledgeRequested += Acknowledge;
        win.ShutdownCancelRequested += CancelPendingShutdown;
        // Clearing faults is card 1's only (its button is never shown here); the update banner is card 1's.
        win.HiddenByUser += () =>
        {
            if (SettingsCard(w) is { } card) card.Show = false;
            w.Card.Show = false;
            _settings.Save();
            // Not inside the window's own closing: close it once that is over.
            Dispatcher.UIThread.Post(ApplySettings);
        };
        win.ResetStatsRequested += () =>
        {
            w.ResetStats();
            ShowCardData(w, win);
        };

        win.SetView(ViewModes.Widget, "");
        win.SetClearFaultsAllowed(false);
        win.SetGraph(w.History, LookOf(w).GraphWindowSeconds, _settings.PollMs);
        win.SetGpuGraph(w.GpuHistory);
        // What every widget shows: the alert, the pending shutdown, the armed badge.
        if (_alerting) win.ShowAlert(_alertMessage, _settings.FlashWidget);
        var next = _pending.OrderBy(p => p.Remaining).FirstOrDefault();
        win.ShowShutdownPending(next, Math.Max(0, _pending.Count - 1));
        win.SetShutdownArmed(_settings.Shutdown.Enabled, ArmedRules());
        win.SetRecording(_settings.LogEnabled, RecordingTip());
        ShowCardData(w, win);
        return win;
    }

    /// <summary>Compact or expanded, for one other card's widget: from its own button and from its right-click menu.</summary>
    private void ToggleCardExpanded(CardWatch w)
    {
        if (!_cardWidgets.TryGetValue(w, out var win)) return;
        bool expanded = !w.Card.Expanded;
        w.Card.Expanded = expanded;
        if (SettingsCard(w) is { } card) card.Expanded = expanded;
        ApplyCardPanels(w, win);
        win.SetExpanded(expanded);
        _settings.Save();
    }

    /// <summary>The card's own look at every ApplySettings (panels, top bar, text size, opacity, on top, screen care, graph), and the theme.</summary>
    private void StyleCardWidget(CardWatch w, WidgetWindow win)
    {
        var s = LookOf(w);
        win.SetTopmost(s.Topmost);
        win.SetOpacity(Math.Clamp(s.Opacity, Settings.MinOpacity, 1.0), s.OpaqueOnHover);
        win.SetScreenCare(s.PixelShift, s.DimWhenIdle);
        win.SetTextScale(CardScale(w), Math.Clamp(_settings.WindowTextScale, Settings.MinTextScale, Settings.MaxTextScale));
        ApplyCardPanels(w, win);
        win.SetTopBar(s.ShowGpuTemp);
        win.SetGraph(w.History, s.GraphWindowSeconds, _settings.PollMs);
        win.SetGpuGraph(w.GpuHistory);
        win.SetClearFaultsAllowed(false);
        win.SetExpanded(w.Card.Expanded);
        win.RefreshTheme();
    }

    /// <summary>The text size of a card's widget.</summary>
    private double CardScale(CardWatch w) => Math.Clamp(LookOf(w).TextScale, Settings.MinTextScale, Settings.MaxTextScale);

    /// <summary>
    /// As card 1's floating widget, with the card's own choices: the panel choices in the compact view, everything when
    /// expanded. A card without a WireView shows only what it has: no wires, temperatures, faults or meter header.
    /// </summary>
    private void ApplyCardPanels(CardWatch w, WidgetWindow win)
    {
        var s = LookOf(w);
        bool meter = w.Card.WireViewSerial.Length > 0;
        if (!w.Card.Expanded) win.SetPanels(meter && s.ShowWires, meter && s.ShowTemps, s.ShowGraph, meter && s.ShowFaults, s.ShowGpu);
        else win.SetPanels(meter, meter, true, meter, true);
        win.SetMeterless(!meter);
    }

    /// <summary>
    /// Shows a card's widget where it was left; one not placed yet goes beside card 1's widget, to its left, in the first
    /// place (one widget's width and a gap apart) where it covers no other widget, on the screen.
    /// </summary>
    private void RevealCardWidget(CardWatch w, WidgetWindow win, bool quietly)
    {
        if (win.Shown) return;
        win.Saved = win.Saved with { Left = w.Card.Left, Top = w.Card.Top };
        if (quietly) win.Quietly(win.Reveal);
        else win.Reveal();
        if (w.Card.Left != null && w.Card.Top != null) return;

        double s = win.RenderScaling;
        double scale = Math.Clamp(_settings.TextScale, Settings.MinTextScale, Settings.MaxTextScale); // card 1's
        // Not the window's Bounds: right after Show the window still has the size the platform gives a new window
        // (on X11 three quarters of the screen's width) until its first layout, and that put the widget far to the left.
        double width = ColumnFlow.WidgetWidth(w.Card.Expanded, CardScale(w));
        // Where card 1's widget is (or where it would be: the same default place this one just got).
        PixelPoint from = win.Position;
        var taken = new List<Spot>();
        if (_window is { Shown: true } main && _settings.View == ViewModes.Widget)
        {
            from = main.Position;
            taken.Add(SpotOf(main, ColumnFlow.WidgetWidth(false, scale)));
        }
        else
        {
            if (_settings.Left is double l && _settings.Top is double t) from = new PixelPoint((int)Math.Round(l * s), (int)Math.Round(t * s));
            taken.Add(new Spot(from.X, from.Y, ColumnFlow.WidgetWidth(false, scale) * s, UnknownHeight * s));
        }
        // The other cards' widgets: those shown where they are, those about to be shown at their saved place.
        foreach (var other in _extras)
        {
            if (ReferenceEquals(other, w) || !other.Card.Shows) continue;
            double otherWidth = ColumnFlow.WidgetWidth(other.Card.Expanded, CardScale(other));
            if (_cardWidgets.TryGetValue(other, out var ow) && ow.Shown) taken.Add(SpotOf(ow, otherWidth));
            else if (other.Card.Left is double ol && other.Card.Top is double ot)
                taken.Add(new Spot(ol * s, ot * s, otherWidth * s, UnknownHeight * s));
        }

        double height = (win.Panel.Bounds.Height > 0 ? win.Panel.Bounds.Height : UnknownHeight) * s;
        var screen = win.Screens.ScreenFromPoint(from) ?? win.Screens.Primary;
        var area = screen?.WorkingArea;
        var (x, y) = FreeSpot(from.X, from.Y, width * s, height, 12 * s, 100 * s,
            area?.X ?? double.MinValue / 4, area?.Y ?? double.MinValue / 4,
            area?.Right ?? double.MaxValue / 4, area?.Bottom ?? double.MaxValue / 4, taken);
        win.PlaceWindow(Math.Round(x) / s, Math.Round(y) / s);
    }

    /// <summary>The height taken for a widget that has not been laid out yet (DIPs).</summary>
    private const double UnknownHeight = 200;

    /// <summary>A widget's place on the desktop (device pixels).</summary>
    private readonly record struct Spot(double X, double Y, double W, double H)
    {
        public bool Overlaps(Spot o) => X < o.X + o.W && o.X < X + W && Y < o.Y + o.H && o.Y < Y + H;
    }

    /// <summary>Where a shown widget is: its position, and its content's size once laid out (else <paramref name="width"/> DIPs wide).</summary>
    private static Spot SpotOf(WidgetWindow win, double width)
    {
        double s = win.RenderScaling;
        var b = win.Panel.Bounds;
        return new Spot(win.Position.X, win.Position.Y, (b.Width > 0 ? b.Width : width) * s, (b.Height > 0 ? b.Height : UnknownHeight) * s);
    }

    /// <summary>
    /// The first place left of (<paramref name="fromX"/>, <paramref name="fromY"/>), one widget's width and a gap apart, that
    /// covers none of <paramref name="taken"/>, on the working area. A row that reaches the area's left edge goes on below the
    /// tallest widget in it. With no such place left: one not exactly on another widget.
    /// </summary>
    private static (double X, double Y) FreeSpot(double fromX, double fromY, double w, double h, double gap, double keep,
        double left, double top, double right, double bottom, IReadOnlyList<Spot> taken)
    {
        double maxX = Math.Max(left, right - w), maxY = Math.Max(top, bottom - keep);
        double y = Math.Clamp(fromY, top, maxY);
        for (int row = 0; row < 100; row++)
        {
            for (int slot = row == 0 ? 1 : 0; slot < 1000; slot++)
            {
                double raw = fromX - slot * (w + gap);
                double x = Math.Clamp(raw, left, maxX);
                var spot = new Spot(x, y, w, h);
                if (!taken.Any(spot.Overlaps)) return (x, y);
                if (raw <= left) break; // the row is full up to the left edge
            }
            double next = y + h;
            foreach (var r in taken)
                if (r.Y < y + h && r.Y + r.H > y && r.X < fromX + w && r.X + r.W > left) next = Math.Max(next, r.Y + r.H);
            if (next + gap > maxY) break;
            y = next + gap;
        }
        double fx = Math.Clamp(fromX - (w + gap), left, maxX), fy = Math.Clamp(fromY, top, maxY);
        for (int i = 0; i < 1000 && taken.Any(r => Math.Abs(r.X - fx) < 1 && Math.Abs(r.Y - fy) < 1); i++)
        {
            fy += 2 * gap;
            if (fy > maxY) { fy = top; fx = Math.Clamp(fx - 2 * gap, left, maxX); }
        }
        return (fx, fy);
    }

    /// <summary>Shows or hides every other card's widget with card 1's.</summary>
    private void SetCardWidgetsVisible(bool on, bool quietly)
    {
        foreach (var w in _extras)
        {
            if (!_cardWidgets.TryGetValue(w, out var win)) continue;
            if (on) RevealCardWidget(w, win, quietly);
            else win.Conceal();
        }
    }

    private static void CloseCardWidget(WidgetWindow win)
    {
        try { win.Close(); } catch (Exception ex) { AppLog.Warn("cards", "widget-close", "Could not close a card's widget", ("error", ex.Message)); }
    }

    private void CloseCardWidgets()
    {
        foreach (var win in _cardWidgets.Values) CloseCardWidget(win);
        _cardWidgets.Clear();
    }

    /// <summary>The card's latest readings on its widget.</summary>
    private static void ShowCardData(CardWatch w, WidgetWindow win)
    {
        if (w.Last is { } s) win.ShowSample(s, w.Port ?? "?", w.Stats);
        else win.ShowDisconnected(null);
        win.ShowGpu(w.LastGpu, w.GpuStats);
    }

    /// <summary>A reading of another card on its widget (after <see cref="CardWatch.Record"/>).</summary>
    private void ShowCardReading(CardWatch w, bool deviceFresh, bool gpuFresh)
    {
        if (!_cardWidgets.TryGetValue(w, out var win)) return;
        if (deviceFresh && w.Last is { } s) win.ShowSample(s, w.Port ?? "?", w.Stats);
        if (deviceFresh) return;
        win.ShowGpu(w.LastGpu, w.GpuStats);
        // A connection change, or the GPU went away: no meter reading means the meter part shows it is searching.
        if (!gpuFresh && w.Last == null) win.ShowDisconnected(null);
    }

    // ===== Meter pairing suggestion =====
    /// <summary>
    /// The meter on a card whose power follows another GPU than that card's: (meter serial, GPU uuid), or null. Only a
    /// suggestion; the settings are never changed for it.
    /// </summary>
    public (string Serial, string GpuUuid)? PairingSuggestion
    {
        get
        {
            foreach (var (serial, gpu) in MetersAndGpus())
                if (_pairing.Follows(serial) is { } uuid && !string.Equals(uuid, gpu, StringComparison.OrdinalIgnoreCase))
                    return (serial, uuid);
            return null;
        }
    }

    /// <summary>For Settings: the meter card 1 is connected to now, "" when none.</summary>
    public string MainMeterInUse => _poller?.Serial is { Length: > 0 } serial && _port != null ? serial : "";

    /// <summary>For Settings: whether a card is reading this meter now (card 1's poller or another card's has its port open). Nothing is sent to a meter for it.</summary>
    public bool MeterConnected(string serial) =>
        serial.Length > 0
        && ((_port != null && string.Equals(_poller?.Serial, serial, StringComparison.OrdinalIgnoreCase))
            || _extras.Any(w => w.Port != null && string.Equals(w.Card.WireViewSerial, serial, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Every connected meter with the GPU of the card it is on ("" = none).</summary>
    private IEnumerable<(string Serial, string Gpu)> MetersAndGpus()
    {
        if (_poller?.Serial is { Length: > 0 } main && _port != null) yield return (main, MainGpuUuid);
        foreach (var w in _extras)
            if (w.Last != null && w.Card.WireViewSerial.Length > 0) yield return (w.Card.WireViewSerial, w.Card.GpuId);
    }

    /// <summary>The GPU card 1 is paired with: the chosen one, else the one it reads.</summary>
    private string MainGpuUuid => _settings.GpuId.Length > 0 ? _settings.GpuId : _lastGpuId ?? "";

    /// <summary>One fresh meter sample for the pairing, with every GPU's power read fresh now; suggests a better pairing once.</summary>
    private void AddPairingSample(string serial, SensorSnapshot s, string cardGpu)
    {
        if (Gpus.Count(g => g.Uuid.Length > 0) < MeterPairing.MinGpus) return; // one GPU: nothing to tell apart
        if (string.IsNullOrWhiteSpace(serial)) return;
        var now = DateTime.Now;
        var power = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (_lastGpu is { } g && (now - g.Timestamp).TotalSeconds < 10 && g.Uuid.Length > 0) power[g.Uuid] = g.PowerW;
        foreach (var w in _extras)
            if (w.FreshGpu(now) is { } wg && wg.Uuid.Length > 0) power[wg.Uuid] = wg.PowerW;
        _pairing.Add(serial, s.Timestamp, s.TotalPowerW, power, Gpus.Count(i => i.Uuid.Length > 0));

        if (_pairing.Follows(serial) is not { } uuid || string.Equals(uuid, cardGpu, StringComparison.OrdinalIgnoreCase)) return;
        if (!_pairingSuggested.Add((serial.ToUpperInvariant(), uuid.ToUpperInvariant()))) return;
        string label = Gpus.FirstOrDefault(i => string.Equals(i.Uuid, uuid, StringComparison.OrdinalIgnoreCase))?.Label ?? uuid;
        AppLog.Info("cards", "pairing", "The WireView's power follows another GPU: " + label, ("serial", serial), ("gpu", uuid));
        if (_settings.Notify)
            Notifier.Send(Loc.T("WireView pairing"),
                string.Format(Loc.T("The WireView's power follows {0}. Open Settings to pair them."), label),
                Notifier.Urgency.Normal, 10000);
    }

    // ===== Card 1 without a meter =====
    private bool _mainMeterless;
    private long _meterCheckAt;

    /// <summary>
    /// Whether card 1 has no meter to show right now (<see cref="CardSettings.MainMeterless"/>): with other cards, on "Any",
    /// when every plugged-in meter is another card's. Lists USB devices only; nothing is sent to a meter. With one card it is
    /// false without looking.
    /// </summary>
    private bool MainMeterlessNow() =>
        _settings.ExtraCards.Count > 0 && _settings.WireViewSerial.Length == 0 && _port == null
        && CardSettings.MainMeterless(_settings.ExtraCards, _settings.WireViewSerial, _port != null, MainGpuUuid.Length > 0,
            WireViewReader.Present().Select(p => p.Serial));

    /// <summary>
    /// Card 1's panels. Without a meter left for it (only ever with other cards): what a GPU-only card shows, with card 1's
    /// choices. Otherwise as always: the panel choices in the compact view; expanded shows everything, unless the user asked
    /// otherwise for a window.
    /// </summary>
    private void ApplyMainPanels()
    {
        if (_window == null) return;
        var s = _settings;
        _mainMeterless = MainMeterlessNow();
        _meterCheckAt = Environment.TickCount64;
        if (_mainMeterless)
        {
            if (s.PanelChoicesApply()) _window.SetPanels(false, false, s.ShowGraph, false, s.ShowGpu);
            else _window.SetPanels(false, false, true, false, true);
        }
        else if (s.PanelChoicesApply()) _window.SetPanels(s.ShowWires, s.ShowTemps, s.ShowGraph, s.ShowFaults, s.ShowGpu);
        else _window.SetPanels(true, true, true, true, true);
        _window.SetMeterless(_mainMeterless);
    }

    /// <summary>
    /// A meter came or went: card 1's widget follows. <paramref name="now"/> false is the regular look (every few seconds,
    /// from the GPU's readings), which only happens with other cards and card 1 on "Any" with nothing connected.
    /// </summary>
    private void RecheckMainMeter(bool now)
    {
        if (_window == null || (_settings.ExtraCards.Count == 0 && !_mainMeterless)) return;
        if (!now)
        {
            if (_port != null || _settings.WireViewSerial.Length > 0 || Environment.TickCount64 - _meterCheckAt < 5000) return;
        }
        _meterCheckAt = Environment.TickCount64;
        if (MainMeterlessNow() != _mainMeterless) ApplyMainPanels();
    }
}
