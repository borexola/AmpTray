using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AmpTray.Device;
using AmpTray.Ui;

namespace AmpTray.Avalonia;

/// <summary>The floating widget, a 1:1 port of the WPF WidgetWindow. The controller (App) feeds it samples.</summary>
public partial class WidgetWindow : Window
{
    private const double CompactWidth = 292;
    private static readonly string[] TempLabels = { "IN", "OUT", "TS1", "TS2" };
    private static readonly string[] PinHeaderKeys = { "AMPS", "VOLTS", "WATTS", "PEAK" };

    private readonly PinRow[] _pins = new PinRow[SensorSnapshot.PinCount];
    private readonly TempCell[] _temps = new TempCell[4];
    private readonly (Ellipse Dot, TextBlock State)[] _faultCells = new (Ellipse, TextBlock)[6];
    private readonly TextBlock[] _faultNames = new TextBlock[6];
    private readonly TextBlock[] _pinHeaderCells = new TextBlock[PinHeaderKeys.Length];
    private bool _expanded, _topmost = true, _opaqueOnHover = true;
    private double _baseOpacity = 1;
    private SensorSnapshot? _last;
    private SessionStats? _stats;
    private string _port = "";
    private UpdateInfo? _update;

    private readonly DispatcherTimer _moveSettle = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private double _lastWidth;

    // Screen care (OLED): the widget walks around its own position (the anchor) and dims when nothing needs the eye.
    private readonly DispatcherTimer _care = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly IdleDimmer _dimmer = new();
    private bool _pixelShift, _dimWhenIdle, _dimmed, _hover, _placed;
    private PixelPoint _anchor, _shift;
    private long _ownMoveUntil;

    public event Action? MenuRequested;
    /// <summary>The window has settled at a new position (logical pixels).</summary>
    public event Action<double, double>? Moved;
    public event Action? ExpandToggleRequested;
    public event Action? SettingsRequested;
    public event Action? AcknowledgeRequested;
    public event Action? ClearFaultsRequested;
    public event Action? ResetStatsRequested;
    public event Action? ShutdownCancelRequested;
    public event Action? UpdateDownloadRequested;
    public event Action? UpdateDismissed;
    public event Action? HiddenByUser;

    public WidgetWindow()
    {
        InitializeComponent();
        BuildPinHeader();
        BuildPinRows();
        BuildTempCells();
        BuildFaultTable();
        BuildGpuRows();
        BuildGpuDetails();
        ApplyLanguage();

        _moveSettle.Tick += (_, _) =>
        {
            _moveSettle.Stop();
            // The anchor is what gets saved: the pixel shift must not creep into the settings.
            double s = RenderScaling;
            Moved?.Invoke(_anchor.X / s, _anchor.Y / s);
        };
        PositionChanged += (_, e) =>
        {
            // Our own moves (placement, pixel shift) and the window manager's answer to them are not the user's.
            if (Environment.TickCount64 < _ownMoveUntil) return;
            if (InWindow || !IsVisible) return; // the widget is put away: nothing here is its position
            _anchor = e.Point - _shift;
            _placed = true;
            _moveSettle.Stop();
            _moveSettle.Start();
        };
        _care.Tick += (_, _) => { StepShift(); UpdateDim(); };
        _care.Start();
        OpenWidgets.Add(this);
        // Running timers and the list of widgets would keep a closed widget (another card's) alive.
        Closed += (_, _) =>
        {
            _care.Stop();
            _moveSettle.Stop();
            OpenWidgets.Remove(this);
        };

        PointerPressed += OnPointerPressed;
        PointerReleased += OnPointerReleased;
        // Hover buttons take no header space while hidden, so badges like ARMED aren't clipped.
        PointerEntered += (_, _) => SetHover(true);
        PointerExited += (_, _) => SetHover(false);

        ExpandIcon.Data = StreamGeometry.Parse(ViewModes.ExpandIcon);
        SettingsIcon.Data = StreamGeometry.Parse(ViewModes.SettingsIcon);
        ExpandButton.Click += (_, _) => ExpandToggleRequested?.Invoke();
        SettingsButton.Click += (_, _) => SettingsRequested?.Invoke();
        AckButton.Click += (_, _) => AcknowledgeRequested?.Invoke();
        ClearFaultsButton.Click += (_, _) => ClearFaultsRequested?.Invoke();
        ResetStatsButton.Click += (_, _) => ResetStatsRequested?.Invoke();
        ShutdownCancelButton.Click += (_, _) => ShutdownCancelRequested?.Invoke();
        UpdateDownloadButton.Click += (_, _) => UpdateDownloadRequested?.Invoke();
        UpdateDismissButton.Click += (_, _) => { HideUpdate(); UpdateDismissed?.Invoke(); };
        Panel.SizeChanged += KeepRightEdgeAnchored;
        InitView();
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Properties;
        if (!p.IsLeftButtonPressed) return;
        if (IsInteractive(e.Source)) return; // buttons and the graph handle their own clicks
        if (e.ClickCount == 2)
        {
            ExpandToggleRequested?.Invoke();
            e.Handled = true;
            return;
        }
        BeginMoveDrag(e);
        e.Handled = true;
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right) return;
        MenuRequested?.Invoke();
        ContextMenu?.Open(this);
        e.Handled = true;
    }

    private static bool IsInteractive(object? source)
    {
        for (var v = source as Visual; v != null; v = v.GetVisualParent())
            if (v is Button) return true;
        return false;
    }

    /// <summary>
    /// When the widget sits on the right half of its monitor, grow/shrink leftwards so expanding
    /// doesn't push it off screen.
    /// </summary>
    private void KeepRightEdgeAnchored(object? sender, SizeChangedEventArgs e)
    {
        double old = _lastWidth;
        _lastWidth = e.NewSize.Width;
        if (InWindow) { _lastWidth = 0; return; } // the panel is as wide as its window there
        if (old <= 0 || Math.Abs(e.NewSize.Width - old) < 0.5 || !IsVisible) return;

        double s = RenderScaling;
        int oldCenter = Position.X + (int)(old * s / 2);
        var screen = Screens.ScreenFromPoint(new PixelPoint(oldCenter, Position.Y + (int)(20 * s)));
        if (screen == null) return;
        double screenCenter = screen.WorkingArea.X + screen.WorkingArea.Width / 2.0;
        if (oldCenter > screenCenter)
        {
            if (!_placed) { _anchor = Position - _shift; _placed = true; }
            _anchor = new PixelPoint(_anchor.X - (int)Math.Round((e.NewSize.Width - old) * s), _anchor.Y);
            MoveToAnchor();
            _moveSettle.Stop();
            _moveSettle.Start(); // the left edge moved: save it
        }
    }

    // ===== Window behaviour =====
    /// <summary>On top: stays above everything. Not on top: an ordinary window that drops behind others.</summary>
    public void SetTopmost(bool on)
    {
        _topmost = on;
        Topmost = on;
        if (_host != null) _host.Topmost = on;
    }

    /// <summary>
    /// Resting opacity (down to almost invisible) of the floating widget and of the full-screen view,
    /// and whether hovering brings it back to full. A window with a title bar is always solid.
    /// </summary>
    public void SetOpacity(double opacity, bool opaqueOnHover)
    {
        _baseOpacity = opacity;
        _opaqueOnHover = opaqueOnHover;
        RefreshAlpha();
    }

    /// <summary>The opacity of the view that is shown, while the pointer is elsewhere.</summary>
    private double RestOpacity => InWindow && !CoversScreen ? 1 : _baseOpacity;

    private void RefreshAlpha() => ApplyAlpha(_opaqueOnHover && ((InWindow ? _hover : IsPointerOver) || OtherHovered) ? 1 : RestOpacity);

    /// <summary>Every widget that is not closed (card 1's and the other cards'): they share one panel colour.</summary>
    private static readonly List<WidgetWindow> OpenWidgets = new();

    /// <summary>
    /// The pointer is over another card's widget. The panel colour is the app's, not this window's, so hovering any
    /// widget makes them all solid; one widget deciding alone would undo the hover of the one under the pointer.
    /// </summary>
    private bool OtherHovered => !OwnColours && OpenWidgets.Any(w => !ReferenceEquals(w, this) && !w.OwnColours && w._hover && w.Shown);

    /// <summary>
    /// A card besides card 1: its panel colour is this window's own, so its opacity (and its hover) are its own too.
    /// Card 1's widget never sets it and keeps the application's colours, which its window and full-screen views share.
    /// </summary>
    public bool OwnColours { get; private set; }
    private double _ownAlpha = -1;

    public void UseOwnColours()
    {
        OwnColours = true;
        RefreshAlpha();
    }

    /// <summary>
    /// Fades only the panel background; text, bars, gauges and banners keep their full colour.
    /// In full screen the window behind the panel is made see-through with it, so the desktop shows.
    /// </summary>
    private void ApplyAlpha(double opacity)
    {
        opacity = Math.Clamp(opacity, 0, 1);
        if (OwnColours)
        {
            if (opacity == _ownAlpha) return;
            _ownAlpha = opacity;
            AppTheme.SetPanelAlpha(this, opacity);
            Graph.InvalidateVisual();
            GpuGauge.InvalidateVisual();
            return;
        }
        AppTheme.SetPanelAlpha(opacity);
        _host?.SetSeeThrough(InWindow && opacity < 1);
    }

    // ===== Screen care (OLED) =====
    /// <summary>Pixel shift walks the widget around its position; dim-when-idle fades the content after a few quiet minutes.</summary>
    public void SetScreenCare(bool pixelShift, bool dimWhenIdle)
    {
        _pixelShift = pixelShift;
        _dimWhenIdle = dimWhenIdle;
        _dimmer.Reset(); // a settings change shows at full brightness first
        StepShift();
        UpdateDim();
    }

    /// <summary>Where the pixel shift puts the widget right now, relative to its anchor (device pixels).</summary>
    private PixelPoint CurrentShift()
    {
        if (!_pixelShift) return default;
        var (dx, dy) = PixelOrbit.OffsetAt(PixelOrbit.StepAt(DateTime.UtcNow));
        // One step is one device pixel, or more on a scaled screen where every stroke is that much wider.
        int unit = Math.Max(1, (int)Math.Round(RenderScaling));
        return new PixelPoint(dx * unit, dy * unit);
    }

    /// <summary>Moves on to the clock's current step. Not under the pointer or mid-drag: the widget must not slip away from a click.</summary>
    private void StepShift()
    {
        if (InWindow)
        {
            if (!_hover) ApplyContentShift();
            return;
        }
        if (!IsVisible || _hover || _moveSettle.IsEnabled) return;
        var target = CurrentShift();
        if (target == _shift) return;
        if (!_placed) { _anchor = Position - _shift; _placed = true; }
        _shift = target;
        MoveToAnchor();
    }

    private void MoveToAnchor()
    {
        _ownMoveUntil = Environment.TickCount64 + 600;
        Position = _anchor + _shift;
    }

    /// <summary>
    /// Dims the content (not the panel) once nothing has needed the eye for a while. Fading content into
    /// the panel behind it only lowers the light on a dark theme, so a light theme is left alone.
    /// </summary>
    private void UpdateDim()
    {
        bool busy = _hover || AlertBanner.IsVisible || ShutdownBanner.IsVisible
            || (_last != null && OverallLevel(_last) != Levels.Ok);
        bool dim = _dimmer.Update(Environment.TickCount64, _dimWhenIdle && AppTheme.IsDarkApplied(), busy);
        if (dim == _dimmed) return;
        _dimmed = dim;
        Body.Opacity = dim ? IdleDimmer.DimOpacity : 1;
    }

    /// <summary>Raises the widget above other windows once, without pinning it there.</summary>
    public void BringToFront()
    {
        if (InWindow)
        {
            Reveal();
            _host?.Activate();
            return;
        }
        if (!IsVisible) Show();
        if (_topmost) return;
        Topmost = true;
        Topmost = false;
    }

    /// <summary>
    /// A window that sizes itself to its content is not allowed to get larger than the desktop's
    /// "largest" screen, which Avalonia picks by width plus height. Next to an ordinary monitor, a
    /// wide and low one (a 2560 × 720 sensor panel) is that screen, and the widget was cut off at its
    /// height. The widget is measured again against the tallest screen and takes that size if it is
    /// more; where nothing was cut, the second measure gives the same size and changes nothing.
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        if (InWindow || Screens.All.Count < 2) return size;
        double room = 0;
        foreach (var screen in Screens.All) room = Math.Max(room, screen.WorkingArea.Height / screen.Scaling);
        if (!(room > size.Height + 0.5)) return size;
        Root.Measure(new Size(double.PositiveInfinity, room));
        var free = Root.DesiredSize;
        return free.Height > size.Height + 0.5 ? new Size(Math.Max(size.Width, free.Width), free.Height) : size;
    }

    /// <summary>Puts the window at a saved position, or near the top-right of the primary screen, always on a screen.</summary>
    public void PlaceWindow(double? left, double? top)
    {
        double s = RenderScaling;
        var screen = Screens.Primary ?? (Screens.All.Count > 0 ? Screens.All[0] : null);
        var area = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);

        int w = (int)Math.Round((Panel.Bounds.Width > 0 ? Panel.Bounds.Width : CompactWidth) * s);
        int h = (int)Math.Round((Bounds.Height > 0 ? Bounds.Height : 200) * s);
        int x = left is double l ? (int)Math.Round(l * s) : area.Right - w - (int)(24 * s);
        int y = top is double t ? (int)Math.Round(t * s) : area.Y + (int)(24 * s);

        // Keep at least a hand's width of the widget on some screen.
        bool onAScreen = false;
        foreach (var sc in Screens.All)
        {
            var r = sc.Bounds;
            if (x + w - 40 > r.X && x + 40 < r.Right && y + 40 > r.Y && y + 40 < r.Bottom) { onAScreen = true; break; }
        }
        if (!onAScreen)
        {
            x = Math.Clamp(x, area.X, Math.Max(area.X, area.Right - w));
            y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Bottom - h));
        }
        _anchor = new PixelPoint(x, y);
        _placed = true;
        _shift = CurrentShift();
        MoveToAnchor();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Closing (Alt+F4, the window manager) only hides the widget; Exit in the menu quits.
        if (!e.IsProgrammatic)
        {
            e.Cancel = true;
            Hide();
            HiddenByUser?.Invoke();
        }
        base.OnClosing(e);
    }

    // ===== Configuration =====
    /// <summary>Assigns every fixed text in the current language and re-renders the live values.</summary>
    public void ApplyLanguage()
    {
        ToolTip.SetTip(SettingsButton, Loc.T("Settings"));
        if (FullScreenIcon.Data != null) UpdateViewTexts(); // not yet during construction
        ArmedText.Text = Loc.T("ARMED");
        AckButton.Content = Loc.T("Acknowledge");
        ToolTip.SetTip(AckButton, Loc.T("Stop the flashing and alarm until a new fault occurs"));
        ShutdownCancelButton.Content = Loc.T("Cancel");
        ToolTip.SetTip(ShutdownCancelButton, Loc.T("Don't shut down for this condition until it clears"));
        WiresLabel.Text = Loc.T("WIRES");
        TempsLabel.Text = Loc.T("TEMPERATURES");
        ToolTip.SetTip(TempsSection, Loc.T("Measured by the WireView, not the graphics card. IN and OUT are the WireView's onboard sensors. TS1 and TS2 are its two external probe inputs."));
        GpuLabel.Text = Loc.T("GPU");
        PowerLabel.Text = Loc.T("POWER");
        FaultsLabel.Text = Loc.T("FAULTS");
        ClearFaultsButton.Content = Loc.T("Clear");
        ToolTip.SetTip(ClearFaultsButton, Loc.T("Clear the faults stored on the device. A fault whose cause is still present comes straight back. Nothing is cleared while a fault the device powers the PC off for is active."));
        UpdateDownloadButton.Content = Loc.T("Download");
        ToolTip.SetTip(UpdateDismissButton, Loc.T("Dismiss until next launch"));
        if (_update != null) ShowUpdate(_update);
        ResetStatsButton.Content = Loc.T("Reset");
        ToolTip.SetTip(ResetStatsButton, Loc.T("Reset session min/max/energy (widget only)"));
        GpuNone.Text = Loc.T("No NVIDIA GPU detected");
        ToolTip.SetTip(GpuPowerPath, Loc.T("Driver power is a ~1 s average; the WireView reading is near-instant, so small gaps are normal."));
        for (int i = 0; i < PinHeaderKeys.Length; i++) _pinHeaderCells[i].Text = Loc.T(PinHeaderKeys[i]);
        foreach (var f in Enum.GetValues<Fault>()) _faultNames[(int)f].Text = SensorSnapshot.Describe(f);
        ApplyGpuLanguage();

        SetExpanded(_expanded); // also re-renders a live sample
        if (_last == null) ShowDisconnected(null);
    }

    /// <summary>Whether the Clear button may appear at all (the user allowed it in Settings).</summary>
    public void SetClearFaultsAllowed(bool allowed)
    {
        if (_allowClear == allowed) return;
        _allowClear = allowed;
        InvalidateFaults();
        if (_last != null && _stats != null) ShowSample(_last, _port, _stats);
    }

    private bool _meterless;

    /// <summary>
    /// A card with no WireView: the header shows nothing about one (no status line, no meter power) and the GPU panel
    /// drops the cable sentence. Card 1 only while there are other cards and no meter is left for it.
    /// </summary>
    public void SetMeterless(bool on)
    {
        if (_meterless == on) return;
        _meterless = on;
        StatusDot.IsVisible = MeterTitle.IsVisible = TotalPower.IsVisible = StatusText.IsVisible = TotalCurrent.IsVisible = !on;
        GpuPowerPath.IsVisible = _expanded && !on;
    }

    public void SetPanels(bool wires, bool temps, bool graph, bool faults, bool gpu)
    {
        WiresSection.IsVisible = wires;
        TempsSection.IsVisible = temps;
        GraphSection.IsVisible = graph;
        FaultsSection.IsVisible = faults;
        GpuSection.IsVisible = gpu;
    }

    private double _textScale = 1, _windowTextScale = 1;

    /// <summary>
    /// Text size, 1 = as designed. The floating widget is drawn larger or smaller as a whole; in a
    /// window or on a full screen, where everything is scaled to fit, the columns get narrower or wider.
    /// </summary>
    public void SetTextScale(double widget, double window)
    {
        if (widget == _textScale && window == _windowTextScale) return;
        _textScale = widget;
        _windowTextScale = window;
        ApplyTextScale();
    }

    /// <summary>
    /// The columns of a window or full screen for its text size. Below 100 % everything is drawn
    /// that much smaller than the largest that fits; above, the columns may get narrower.
    /// </summary>
    private void SetColumns()
    {
        Body.ColumnWidth = ColumnFlow.Column(_expanded, 1);
        Body.NarrowColumnWidth = _windowTextScale > 1 ? ColumnFlow.Column(_expanded, _windowTextScale) : 0;
        Body.Zoom = Math.Min(1, _windowTextScale);
    }

    /// <summary>
    /// What the text size of a window or full screen came to in the last layout: how much larger or
    /// smaller than at 100 % everything is drawn, and whether fewer panels would leave room for
    /// more (the height is the limit, or there are several columns; a single column as wide as the
    /// window gains nothing from it). Null in the floating widget.
    /// </summary>
    public (double Gain, bool FewerPanelsHelp)? WindowTextSize => InWindow && Body.Fill ? (Body.TextGain, Body.HeightLimited || Body.Current.Columns > 1) : null;

    private void ApplyTextScale()
    {
        if (InWindow)
        {
            SetColumns();
        }
        else
        {
            Body.Zoom = _textScale;
            Panel.Width = ColumnFlow.WidgetWidth(_expanded, _textScale);
        }
    }

    public void SetExpanded(bool expanded)
    {
        _expanded = expanded;
        ApplyTextScale();
        ExpandIcon.Data = StreamGeometry.Parse(expanded ? ViewModes.CollapseIcon : ViewModes.ExpandIcon);
        ToolTip.SetTip(ExpandButton, expanded ? Loc.T("Compact view (double-click)") : Loc.T("Expanded view (double-click)"));

        PinHeader.IsVisible = expanded;
        foreach (var p in _pins)
        {
            p.Watts.IsVisible = expanded;
            p.Peak.IsVisible = expanded;
        }
        foreach (var t in _temps) t.Max.IsVisible = expanded;
        Graph.MinHeight = expanded ? 130 : 64;
        SessionRow.IsVisible = expanded;
        FaultPanel.IsVisible = !expanded;
        FaultTable.IsVisible = expanded;
        FaultEvents.IsVisible = expanded;
        SetGpuExpanded(expanded);

        InvalidateFaults();
        if (_last != null && _stats != null) ShowSample(_last, _port, _stats);
    }

    public void SetGraph(PowerHistory history, int windowSeconds, int pollMs)
    {
        Graph.History = history;
        Graph.WindowSeconds = windowSeconds;
        Graph.GapSeconds = Math.Max(5, pollMs * 4 / 1000.0);
        Graph.InvalidateVisual();
    }

    public void SetRecording(bool on, string? tooltip)
    {
        RecBadge.IsVisible = on;
        ToolTip.SetTip(RecBadge, tooltip);
    }

    /// <summary>Re-applies theme-derived values that are not resource references.</summary>
    public void RefreshTheme()
    {
        if (OwnColours)
        {
            _ownAlpha = -1; // the theme may be another one: this window's shades again
            RefreshAlpha();
        }
        Graph.InvalidateVisual();
        GpuGauge.InvalidateVisual();
        InvalidateFaults();
        if (_last != null && _stats != null) ShowSample(_last, _port, _stats);
        else ShowDisconnected(null);
        if (_lastGpu != null && _gpuStats != null) ShowGpu(_lastGpu, _gpuStats);
    }

    // ===== Auto shutdown =====
    public void SetShutdownArmed(bool armed, string? rules)
    {
        ArmedBadge.IsVisible = armed;
        ToolTip.SetTip(ArmedBadge, rules == null ? null : Loc.T("Auto shutdown armed:") + "\n" + rules);
    }

    /// <summary>Shows the countdown banner for the rule closest to firing, or hides it.</summary>
    public void ShowShutdownPending(PendingRule? next, int more)
    {
        if (next == null)
        {
            ShutdownBanner.IsVisible = false;
            UpdateDim();
            return;
        }
        var r = next.Remaining;
        string when = r <= TimeSpan.Zero ? Loc.T("now") : Loc.F("in {0}", $"{(int)r.TotalMinutes}:{r.Seconds:00}");
        ShutdownText.Text = Loc.F("PC shuts down {0}: {1}", when, next.Condition) + (more > 0 ? " " + Loc.F("(+{0} more)", more) : "");
        ShutdownBanner.IsVisible = true;
        UpdateDim();
    }

    // ===== Updates =====
    public void ShowUpdate(UpdateInfo info)
    {
        _update = info;
        UpdateText.Text = Loc.F("AmpTray {0} is available", info.Tag) + (info.Name != info.Tag ? $": {info.Name}" : "");
        UpdateBanner.IsVisible = true;
    }

    public void HideUpdate()
    {
        _update = null;
        UpdateBanner.IsVisible = false;
    }

    // ===== Alerts =====
    private CancellationTokenSource? _flash;

    public void ShowAlert(string message, bool flash)
    {
        AlertText.Text = "⚠  " + message;
        AlertBanner.IsVisible = true;
        UpdateDim();
        if (!flash) return;
        Ref(Panel, Border.BorderBrushProperty, "CritBrush");
        if (_flash != null) return;
        _flash = new CancellationTokenSource();
        var pulse = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(450),
            IterationCount = IterationCount.Infinite,
            PlaybackDirection = PlaybackDirection.Alternate,
            Easing = new SineEaseInOut(),
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0.0) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 0.32) } },
            },
        };
        _ = pulse.RunAsync(FlashLayer, _flash.Token);
    }

    public void HideAlert()
    {
        AlertBanner.IsVisible = false;
        Ref(Panel, Border.BorderBrushProperty, "PanelBorderBrush");
        _flash?.Cancel();
        _flash = null;
        FlashLayer.Opacity = 0;
        UpdateDim();
    }

    // ===== Data =====
    public void ShowDisconnected(string? reason)
    {
        if (_last != null) _dimmer.Reset(); // the device just went away: show that at full brightness
        _last = null;
        Ref(StatusDot, Shape.FillProperty, "IdleBrush");
        StatusText.Text = reason ?? Loc.T("Searching for device…");
        TotalPower.Text = "n/a";
        Ref(TotalPower, TextBlock.ForegroundProperty, "TextMuted");
        TotalCurrent.Text = "";
        ScaleText.Text = "";
        SpreadText.Text = "";
        GraphStatsText.Text = "";
        foreach (var p in _pins)
        {
            Animate(p.Fill, 0);
            Ref(p.FillBar, Border.BackgroundProperty, "IdleBrush");
            p.Amps.Text = "n/a";
            Ref(p.Amps, TextBlock.ForegroundProperty, "TextMuted");
            p.Volts.Text = p.Watts.Text = p.Peak.Text = "";
        }
        foreach (var t in _temps)
        {
            t.Value.Text = "n/a";
            Ref(t.Value, TextBlock.ForegroundProperty, "TextMuted");
            t.Max.Text = "";
        }
        InvalidateFaults();
        ClearFaultsButton.IsVisible = false;
        FaultPanel.Children.Clear();
        FaultPanel.Children.Add(Chip(Loc.T("No data"), "TextMuted", "TextMuted"));
        foreach (var (dot, state) in _faultCells)
        {
            Ref(dot, Shape.FillProperty, "IdleBrush");
            state.Text = "n/a";
        }
        UpdateGpuPowerPath();
        UpdateDim();
    }

    public void ShowSample(SensorSnapshot s, string port, SessionStats stats)
    {
        if (_last == null) _dimmer.Reset(); // the device just came back
        _last = s;
        _stats = stats;
        _port = port;

        Ref(StatusDot, Shape.FillProperty, OverallLevel(s));
        StatusText.Text = _expanded && s.CableRatingW > 0
            ? $"{port} · {s.Timestamp:HH:mm:ss} · " + Loc.F("Cable {0} W", s.CableRatingW)
            : $"{port} · {s.Timestamp:HH:mm:ss}";

        TotalPower.Text = $"{s.TotalPowerW:0.0} W";
        Ref(TotalPower, TextBlock.ForegroundProperty, "TextPrimary");
        TotalCurrent.Text = $"{s.TotalCurrentA:0.00} A · {s.PinVoltage.Average():0.00} V";

        UpdateWires(s, stats);
        UpdateTemps(s, stats);
        UpdateGraph(s, stats);
        UpdateFaults(s, stats);
        UpdateGpuPowerPath();
        UpdateDim();
    }

    private void UpdateWires(SensorSnapshot s, SessionStats stats)
    {
        // Full bar = what one wire may carry under the cable rating.
        double limit = WireLimitA(s);
        ScaleText.Text = s.CableRatingW > 0
            ? Loc.F("0 to {0} A per wire ({1} W cable)", limit.ToString("0.0#"), s.CableRatingW)
            : Loc.F("0 to {0} A per wire (pin rating)", limit.ToString("0.0"));
        double mean = s.PinCurrent.Average();

        for (int i = 0; i < _pins.Length; i++)
        {
            double a = s.PinCurrent[i];
            var p = _pins[i];
            string key = WireLevel(a, limit);
            Animate(p.Fill, Math.Clamp(a / limit, 0, 1));
            Ref(p.FillBar, Border.BackgroundProperty, key);
            p.Amps.Text = $"{a:0.00} A";
            Ref(p.Amps, TextBlock.ForegroundProperty, key == "OkBrush" ? "TextPrimary" : key);
            p.Volts.Text = $"{s.PinVoltage[i]:0.00} V";
            p.Watts.Text = $"{s.PinVoltage[i] * a:0.0} W";
            p.Peak.Text = $"{stats.PinMaxA[i]:0.00} A";
            ToolTip.SetTip(p.Row, mean > 0.05 ? Loc.F("Wire {0}: {1}% vs average", i + 1, ((a - mean) / mean * 100).ToString("+0;-0;0")) : null);
        }

        double spread = s.PinCurrent.Max() - s.PinCurrent.Min();
        SpreadText.Text = _expanded && mean > 0.05
            ? Loc.F("spread {0} A · max deviation {1}%", spread.ToString("0.00"), (s.PinCurrent.Max(a => Math.Abs(a - mean)) / mean * 100).ToString("0"))
            : Loc.F("spread {0} A", spread.ToString("0.00"));
    }

    private void UpdateTemps(SensorSnapshot s, SessionStats stats)
    {
        double[] temps = { s.TempInC, s.TempOutC, s.TempTs1C, s.TempTs2C };
        for (int i = 0; i < temps.Length; i++)
        {
            var t = _temps[i];
            if (!SensorSnapshot.IsTempPresent(temps[i]))
            {
                t.Value.Text = "n/a";
                Ref(t.Value, TextBlock.ForegroundProperty, "TextMuted");
                t.Max.Text = Loc.T("not connected");
                continue;
            }
            t.Value.Text = $"{temps[i]:0.0}°";
            Ref(t.Value, TextBlock.ForegroundProperty, _alertedTemps[i] ? Levels.Crit : TempLevel(temps[i]) ?? "TextPrimary");
            t.Max.Text = double.IsNaN(stats.TempMaxC[i]) ? "" : Loc.F("max {0}°", stats.TempMaxC[i].ToString("0.0"));
        }
    }

    private void UpdateGraph(SensorSnapshot s, SessionStats stats)
    {
        Graph.CableRatingW = s.CableRatingW;
        Graph.InvalidateVisual();
        var window = Graph.History?.Since(DateTime.Now.AddSeconds(-Graph.WindowSeconds)).ToList();
        if (window == null || window.Count == 0)
        {
            GraphStatsText.Text = "";
            return;
        }
        string span = Controls.PowerGraph.FormatSpan(Graph.WindowSeconds);
        GraphStatsText.Text = _expanded
            ? Loc.F("last {0} · avg {1} W · max {2} W", span, window.Average(p => p.W).ToString("0"), window.Max(p => p.W).ToString("0"))
            : Loc.F("last {0} · max {1} W", span, window.Max(p => p.W).ToString("0"));
        SessionText.Text = Loc.F("Since {0} · peak {1} W · avg {2} W · {3}", stats.Since.ToString("HH:mm"), stats.PeakPowerW.ToString("0"), stats.AvgPowerW.ToString("0"), FormatEnergy(stats.EnergyWh));
    }

    private int _faultKey = -1;
    private bool _allowClear;

    /// <summary>Forces the next sample to rebuild the fault chips (layout, language or theme changed).</summary>
    private void InvalidateFaults() => _faultKey = -1;

    private void UpdateFaults(SensorSnapshot s, SessionStats stats)
    {
        // Chips and the event list are only rebuilt when the fault state changes, not every second.
        int faultKey = (s.FaultStatus << 16) | s.FaultLog | (stats.FaultEvents.Count << 20);
        if (faultKey == _faultKey) return;
        _faultKey = faultKey;

        var active = SensorSnapshot.Decode(s.FaultStatus).ToList();
        var loggedOnly = SensorSnapshot.Decode((ushort)(s.FaultLog & ~s.FaultStatus)).ToList();
        ClearFaultsButton.IsVisible = _allowClear && (active.Count > 0 || loggedOnly.Count > 0);

        // Compact: chips.
        FaultPanel.Children.Clear();
        foreach (var f in active)
            FaultPanel.Children.Add(Chip(SensorSnapshot.Describe(f), "CritBrush", "CritBrush", filled: true));
        foreach (var f in loggedOnly)
        {
            var chip = Chip(SensorSnapshot.Describe(f) + " · " + Loc.T("logged"), "WarnBrush", "WarnBrush");
            ToolTip.SetTip(chip, _allowClear
                ? Loc.T("Occurred earlier and is latched in the device log until you press Clear.")
                : Loc.T("Occurred earlier and is latched in the device log. Clearing it from the widget is off; you can allow it in Settings."));
            FaultPanel.Children.Add(chip);
        }
        if (active.Count == 0 && loggedOnly.Count == 0)
            FaultPanel.Children.Add(Chip("✓  " + Loc.T("No faults"), "OkBrush", "OkBrush"));

        // Expanded: every fault with its state, plus recent transitions.
        foreach (var f in Enum.GetValues<Fault>())
        {
            var (dot, state) = _faultCells[(int)f];
            bool isActive = active.Contains(f), isLogged = loggedOnly.Contains(f);
            string key = isActive ? "CritBrush" : isLogged ? "WarnBrush" : "OkBrush";
            Ref(dot, Shape.FillProperty, key);
            state.Text = isActive ? Loc.T("ACTIVE") : isLogged ? Loc.T("logged") : Loc.T("ok");
            Ref(state, TextBlock.ForegroundProperty, isActive || isLogged ? key : "TextMuted");
        }

        FaultEvents.Children.Clear();
        var header = new TextBlock { Text = Loc.T("RECENT EVENTS") };
        header.Classes.Add("SectionLabel");
        FaultEvents.Children.Add(header);
        var recent = stats.FaultEvents.AsEnumerable().Reverse().Take(5).ToList();
        if (recent.Count == 0)
        {
            var none = new TextBlock { Text = Loc.T("No fault changes this session"), FontSize = 11 };
            Ref(none, TextBlock.ForegroundProperty, "TextMuted");
            FaultEvents.Children.Add(none);
        }
        foreach (var ev in recent)
        {
            var line = new TextBlock { FontSize = 11, Margin = new Thickness(0, 1, 0, 1) };
            line.Inlines!.Add(new Run($"{ev.Time:HH:mm:ss}   ") { Foreground = AppTheme.BrushOf(this, "TextMuted") });
            line.Inlines.Add(new Run($"{SensorSnapshot.Describe(ev.Fault)} {(ev.Active ? Loc.T("raised") : Loc.T("cleared"))}")
            {
                Foreground = AppTheme.BrushOf(this, ev.Active ? "CritBrush" : "TextSecondary"),
            });
            FaultEvents.Children.Add(line);
        }
    }

    // Thresholds and level keys are shared with the tray icon and the Windows widget (AmpTray.Ui.Levels).
    public static string OverallLevel(SensorSnapshot s) => Levels.OverallLevel(s);
    public static double WireLimitA(SensorSnapshot s) => Levels.WireLimitA(s);
    public static string WireLevel(double amps, double limitA) => Levels.WireLevel(amps, limitA);
    private static string? TempLevel(double c) => Levels.TempLevel(c);

    private bool[] _alertedTemps = new bool[4];

    /// <summary>The temperature cells (IN, OUT, TS1, TS2) one of the user's alerts is raised for: shown in the alert colour from the next reading on.</summary>
    public void SetAlertedTemps(bool[] alerted) => _alertedTemps = alerted;
    private static string FormatEnergy(double wh) => Readouts.FormatEnergy(wh);

    // ===== Layout construction =====
    private sealed class PinRow
    {
        public required Grid Row;
        public required ScaleTransform Fill;
        public required Border FillBar;
        public required TextBlock Amps, Volts, Watts, Peak;
    }

    private sealed class TempCell
    {
        public required TextBlock Value, Max;
    }

    private static Grid PinGrid()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition(14, GridUnitType.Pixel));
        g.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (int i = 0; i < 4; i++) g.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        return g;
    }

    private static TextBlock Cell(Grid g, int col, double minWidth, double size, string fgKey, bool bold = false)
    {
        var t = new TextBlock
        {
            FontSize = size,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            MinWidth = minWidth,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Ref(t, TextBlock.ForegroundProperty, fgKey);
        Grid.SetColumn(t, col);
        g.Children.Add(t);
        return t;
    }

    private void BuildPinHeader()
    {
        var g = PinGrid();
        double[] widths = { 58, 54, 58, 62 };
        for (int i = 0; i < PinHeaderKeys.Length; i++)
            _pinHeaderCells[i] = Cell(g, i + 2, widths[i], 9.5, "TextMuted");
        PinHeader.Children.Add(g);
    }

    private void BuildPinRows()
    {
        for (int i = 0; i < _pins.Length; i++)
        {
            var grid = PinGrid();
            grid.Margin = new Thickness(0, 2, 0, 2);
            grid.Background = Brushes.Transparent; // so the tooltip works across the whole row

            var label = new TextBlock { Text = (i + 1).ToString(), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            Ref(label, TextBlock.ForegroundProperty, "TextMuted");
            grid.Children.Add(label);

            var (track, fill, scale) = BuildBar(new Thickness(2, 0, 10, 0));
            Grid.SetColumn(track, 1);
            grid.Children.Add(track);

            _pins[i] = new PinRow
            {
                Row = grid,
                Fill = scale,
                FillBar = fill,
                Amps = Cell(grid, 2, 58, 13.5, "TextPrimary", bold: true),
                Volts = Cell(grid, 3, 54, 11.5, "TextSecondary"),
                Watts = Cell(grid, 4, 58, 11.5, "TextSecondary"),
                Peak = Cell(grid, 5, 62, 11.5, "TextMuted"),
            };
            _pins[i].Watts.IsVisible = _pins[i].Peak.IsVisible = false;
            PinRows.Children.Add(grid);
        }
    }

    /// <summary>A 6 px rounded track with a fill that scales from the left.</summary>
    private static (Grid Track, Border Fill, ScaleTransform Scale) BuildBar(Thickness margin)
    {
        var scale = new ScaleTransform(0, 1);
        var fill = new Border
        {
            CornerRadius = new CornerRadius(3),
            RenderTransformOrigin = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            RenderTransform = scale,
        };
        var trackBg = new Border { CornerRadius = new CornerRadius(3) };
        Ref(trackBg, Border.BackgroundProperty, "TrackBrush");
        var track = new Grid { Height = 6, Margin = margin, VerticalAlignment = VerticalAlignment.Center };
        track.Children.Add(trackBg);
        track.Children.Add(fill);
        return (track, fill, scale);
    }

    private void BuildTempCells()
    {
        for (int i = 0; i < TempLabels.Length; i++)
        {
            var cell = new StackPanel();
            var label = new TextBlock { Text = TempLabels[i], FontSize = 10 };
            Ref(label, TextBlock.ForegroundProperty, "TextMuted");
            var value = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold };
            var max = new TextBlock { FontSize = 10, IsVisible = false };
            Ref(max, TextBlock.ForegroundProperty, "TextMuted");
            cell.Children.Add(label);
            cell.Children.Add(value);
            cell.Children.Add(max);
            TempGrid.Children.Add(cell);
            _temps[i] = new TempCell { Value = value, Max = max };
        }
    }

    private void BuildFaultTable()
    {
        FaultTable.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        FaultTable.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (int r = 0; r < 3; r++) FaultTable.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        foreach (var f in Enum.GetValues<Fault>())
        {
            int i = (int)f;
            var cell = new Grid { Margin = new Thickness(0, 2, i % 2 == 0 ? 12 : 0, 2) };
            cell.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            cell.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            cell.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

            var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
            _faultNames[i] = name;
            var state = new TextBlock { FontSize = 10.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(name, 1);
            Grid.SetColumn(state, 2);
            cell.Children.Add(dot);
            cell.Children.Add(name);
            cell.Children.Add(state);

            Grid.SetRow(cell, i / 2);
            Grid.SetColumn(cell, i % 2);
            FaultTable.Children.Add(cell);
            _faultCells[i] = (dot, state);
        }
    }

    // ===== Helpers =====
    /// <summary>Binds a property to a theme resource so it follows theme changes (WPF's SetResourceReference).</summary>
    private static void Ref(AvaloniaObject e, AvaloniaProperty p, string key) => e[!p] = new DynamicResourceExtension(key);

    /// <summary>Bars move without animation: an animation would redraw the whole window at 60 fps for its duration.</summary>
    private static void Animate(ScaleTransform t, double to)
    {
        if (Math.Abs(t.ScaleX - to) < 0.002) return;
        t.ScaleX = to;
    }

    private static Border Chip(string text, string fgKey, string accentKey, bool filled = false)
    {
        var accent = AppTheme.ColorOf(accentKey, Colors.Gray);
        var label = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeight.SemiBold };
        if (filled) label.Foreground = Brushes.White;
        else Ref(label, TextBlock.ForegroundProperty, fgKey);
        return new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 4),
            Margin = new Thickness(0, 0, 6, 4),
            Background = new ImmutableSolidColorBrush(Color.FromArgb(filled ? (byte)0xE0 : (byte)0x22, accent.R, accent.G, accent.B)),
            Child = label,
        };
    }
}
