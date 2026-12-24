using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using AmpTray.Device;

namespace AmpTray;

public partial class WidgetWindow : Window
{
    // 12V-2x6 terminals are rated 9.2 A each; warn a bit before that.
    public const double PinWarnA = 8.0;
    public const double PinCritA = 9.2;
    public const double TempWarnC = 65;
    public const double TempCritC = 80;

    /// <summary>Narrowest the widget gets (compact, at the smallest text size); anything below is a size from before the first layout.</summary>
    private static readonly double NarrowestWidth = Ui.ColumnFlow.WidgetWidth(false, Settings.MinTextScale);
    private static readonly string[] TempLabels = { "IN", "OUT", "TS1", "TS2" };

    private static readonly string[] PinHeaderKeys = { "AMPS", "VOLTS", "WATTS", "PEAK" };

    private readonly PinRow[] _pins = new PinRow[SensorSnapshot.PinCount];
    private readonly TempCell[] _temps = new TempCell[4];
    private readonly (Ellipse Dot, TextBlock State)[] _faultCells = new (Ellipse, TextBlock)[6];
    private readonly TextBlock[] _faultNames = new TextBlock[6];
    private readonly TextBlock[] _pinHeaderCells = new TextBlock[PinHeaderKeys.Length];
    private bool _expanded, _topmost = true, _clickThrough, _opaqueOnHover = true;
    private double _baseOpacity = 1;
    private SensorSnapshot? _last;
    private SessionStats? _stats;
    private string _port = "";

    public event Action? MenuRequested;
    public event Action? Moved;
    public event Action? ExpandToggleRequested;
    public event Action? SettingsRequested;
    public event Action? AcknowledgeRequested;
    public event Action? ClearFaultsRequested;
    public event Action? ResetStatsRequested;
    public event Action? ShutdownCancelRequested;
    public event Action? UpdateDownloadRequested;
    public event Action? UpdateDismissed;

    private UpdateInfo? _update;

    // Screen care (OLED): the widget walks around its own position and dims when nothing needs the eye.
    private readonly System.Windows.Threading.DispatcherTimer _care = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly Ui.IdleDimmer _dimmer = new();
    private bool _pixelShift, _dimWhenIdle, _dimmed, _hover;
    private double _shiftX, _shiftY; // where the pixel shift has put the window, relative to its own position (DIPs)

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

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                ExpandToggleRequested?.Invoke();
                return;
            }
            if (e.ButtonState != MouseButtonState.Pressed) return;
            DragMove();
            Moved?.Invoke();
        };
        MouseRightButtonUp += (_, _) => MenuRequested?.Invoke();
        // Hover buttons take no header space while hidden, so badges like ARMED aren't clipped.
        MouseEnter += (_, _) => SetHover(true);
        MouseLeave += (_, _) => SetHover(false);
        _care.Tick += (_, _) => { StepShift(); UpdateDim(); };
        _care.Start();
        OpenWidgets.Add(this);
        TopmostKeeper.RegisterWidget(this); // held back over a game in exclusive fullscreen, on top or not
        // A running timer and the list of widgets would keep a closed widget (another card's) alive.
        Closed += (_, _) =>
        {
            _care.Stop();
            OpenWidgets.Remove(this);
        };

        ExpandIcon.Data = Geometry.Parse(Ui.ViewModes.ExpandIcon);
        SettingsIcon.Data = Geometry.Parse(Ui.ViewModes.SettingsIcon);
        ExpandButton.Click += (_, _) => ExpandToggleRequested?.Invoke();
        SettingsButton.Click += (_, _) => SettingsRequested?.Invoke();
        AckButton.Click += (_, _) => AcknowledgeRequested?.Invoke();
        ClearFaultsButton.Click += (_, _) => ClearFaultsRequested?.Invoke();
        ResetStatsButton.Click += (_, _) => ResetStatsRequested?.Invoke();
        ShutdownCancelButton.Click += (_, _) => ShutdownCancelRequested?.Invoke();
        UpdateDownloadButton.Click += (_, _) => UpdateDownloadRequested?.Invoke();
        UpdateDismissButton.Click += (_, _) => { HideUpdate(); UpdateDismissed?.Invoke(); };
        SizeChanged += KeepRightEdgeAnchored;
        // WPF finishes setting up its render target on the first frame; re-check the lock style after it.
        ContentRendered += (_, _) => ApplyExStyle();
        InitView();
    }

    /// <summary>
    /// When the widget sits on the right half of its monitor, grow/shrink leftwards so expanding
    /// doesn't push it off screen.
    /// </summary>
    private void KeepRightEdgeAnchored(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.PreviousSize.Width <= 0) return;
        // Only between the widget's own two widths: not while its content is away in a window, nor when it comes back.
        if (InWindow || e.PreviousSize.Width < NarrowestWidth - 1 || e.NewSize.Width < NarrowestWidth - 1) return;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget == null) return;
        var toDevice = source.CompositionTarget.TransformToDevice;

        double oldCenter = Left + e.PreviousSize.Width / 2;
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(
            (int)(oldCenter * toDevice.M11), (int)((Top + 20) * toDevice.M22)));
        double screenCenter = (screen.WorkingArea.Left + screen.WorkingArea.Width / 2.0) / toDevice.M11;

        if (oldCenter > screenCenter)
        {
            Left -= e.NewSize.Width - e.PreviousSize.Width;
            Moved?.Invoke();
        }
    }

    // ===== Window behaviour =====
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // WPF strips WS_EX_LAYERED from windows that don't use AllowsTransparency, which silently
        // disables click-through. Our subclass runs after WPF's handling and puts the bit back.
        var hwnd = new WindowInteropHelper(this).Handle;
        _styleGuard = StyleGuard;
        SetWindowSubclass(hwnd, _styleGuard, IntPtr.Zero, IntPtr.Zero);
        ApplyExStyle();
        // Per-pixel transparency without a layered window: WPF draws into a surface with alpha and
        // DWM shows the desktop through it wherever the panel background is translucent.
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.CompositionTarget.BackgroundColor = Colors.Transparent;
            Native.ExtendFrameIntoClientArea(source.Handle);
        }
        ApplyAlpha(_baseOpacity);
    }

    /// <summary>
    /// On top: stays above everything and never steals focus.
    /// Not on top: an ordinary window that comes forward when clicked and drops behind others.
    /// </summary>
    public void SetTopmost(bool on)
    {
        _topmost = on;
        Topmost = on;
        ApplyExStyle();
        // Games claim the top spot for themselves; this puts the widget back above them.
        // Another card's widget (the one with its own colours) follows its own choice, whatever card 1's is.
        if (on) TopmostKeeper.Register(this, always: OwnColours); else TopmostKeeper.Unregister(this);
        if (_host != null)
        {
            _host.Topmost = on;
            if (on) TopmostKeeper.Register(_host); else TopmostKeeper.Unregister(_host);
        }
    }

    public void SetClickThrough(bool on)
    {
        _clickThrough = on;
        ApplyExStyle();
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

    /// <summary>The opacity of the view that is shown, while the mouse is elsewhere.</summary>
    private double RestOpacity => InWindow && !CoversScreen ? 1 : _baseOpacity;

    private void RefreshAlpha() => ApplyAlpha(_opaqueOnHover && ((InWindow ? _hover : IsMouseOver) || OtherHovered) ? 1 : RestOpacity);

    /// <summary>Every widget that is not closed (card 1's and the other cards'): they share one panel colour.</summary>
    private static readonly System.Collections.Generic.List<WidgetWindow> OpenWidgets = new();

    /// <summary>
    /// The mouse is over another card's widget. The panel colour is the app's, not this window's, so hovering any
    /// widget makes them all solid; one widget deciding alone would undo the hover of the one under the mouse.
    /// </summary>
    private bool OtherHovered => !OwnColours && OpenWidgets.Any(w => !ReferenceEquals(w, this) && !w.OwnColours && w._hover && w.Shown);

    /// <summary>
    /// A card besides card 1: its panel colour is this window's own, so its opacity (and its hover) are its own too.
    /// Card 1's widget never sets it and keeps the application's colours, which its window and full-screen views share.
    /// </summary>
    public bool OwnColours { get; private set; }
    internal ResourceDictionary CardResources => Panel.Resources;
    private double _ownAlpha = -1;

    public void UseOwnColours()
    {
        OwnColours = true;
        RefreshAlpha();
    }

    private double _appliedAlpha = -1;
    private bool _appliedDark;
    private readonly System.Collections.Generic.List<Rectangle> _halo = new();

    /// <summary>
    /// Fades only the panel background. Text, bars, gauges and banners keep their full colour, and
    /// once the background gets thin a one-pixel outline in the background colour is drawn behind
    /// everything so it stays legible over whatever is on the desktop behind the widget.
    /// In full screen the window behind the panel is made see-through with it, so the desktop shows.
    /// </summary>
    private void ApplyAlpha(double opacity)
    {
        opacity = Math.Clamp(opacity, 0, 1);
        if (OwnColours)
        {
            if (opacity != _ownAlpha)
            {
                _ownAlpha = opacity;
                Theme.SetPanelAlpha(this, opacity);
                Graph.InvalidateVisual();
                GpuGauge.InvalidateVisual();
            }
        }
        else Theme.SetPanelAlpha(opacity);
        _host?.SetSeeThrough(InWindow && opacity < 1);
        bool dark = Theme.IsDarkApplied();
        if (opacity == _appliedAlpha && dark == _appliedDark) return;
        _appliedAlpha = opacity;
        _appliedDark = dark;

        // ClearType needs an opaque background behind the glyphs; on the see-through surface it
        // would leave colour fringes, so switch to grayscale antialiasing while the panel is translucent.
        TextOptions.SetTextRenderingMode(this, opacity < 1 ? TextRenderingMode.Grayscale : TextRenderingMode.Auto);
        // Below this the tinted background no longer carries the contrast on its own.
        SetHalo(opacity < 0.6, dark ? Colors.Black : Colors.White);
    }

    /// <summary>
    /// Four silhouettes of the content, offset by one pixel in each direction and filled with a
    /// single colour, sit behind it and form a crisp outline. They are only present while the panel
    /// is translucent, so a solid widget renders exactly as before.
    /// </summary>
    private void SetHalo(bool on, Color color)
    {
        var host = (Grid)Body.Parent;
        if (!on)
        {
            if (_halo.Count == 0) return;
            Body.SizeChanged -= OnHaloContentSized;
            Body.LayoutUpdated -= OnHaloLayout;
            foreach (var r in _halo) host.Children.Remove(r);
            _halo.Clear();
            return;
        }
        if (_halo.Count == 0)
        {
            foreach (var (dx, dy) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) })
            {
                // Each fills the cell the content is in and asks for no room of its own: with a size
                // of its own (the content's) it kept the widget from ever getting smaller again.
                var r = new Rectangle
                {
                    IsHitTestVisible = false,
                    Margin = Body.Margin,
                    OpacityMask = new VisualBrush(Body)
                    {
                        Stretch = Stretch.None,
                        AlignmentX = AlignmentX.Left,
                        AlignmentY = AlignmentY.Top,
                        ViewboxUnits = BrushMappingMode.Absolute,
                        ViewportUnits = BrushMappingMode.Absolute,
                    },
                    RenderTransform = new TranslateTransform(dx, dy),
                    Tag = new Vector(dx, dy),
                };
                host.Children.Insert(0, r);
                _halo.Add(r);
            }
            Body.SizeChanged += OnHaloContentSized;
            Body.LayoutUpdated += OnHaloLayout;
            _haloWidth = 1;
            FitHalo();
        }
        var fill = new SolidColorBrush(color);
        fill.Freeze();
        foreach (var r in _halo) r.Fill = fill;
    }

    private void OnHaloContentSized(object sender, SizeChangedEventArgs e) => FitHalo();

    private double _haloWidth = 1;

    /// <summary>On a whole screen the content is drawn larger, and the outline grows with it.</summary>
    private void OnHaloLayout(object? sender, EventArgs e)
    {
        double width = InWindow ? Math.Max(1, Math.Round(Body.Current.Scale)) : 1;
        if (width == _haloWidth) return;
        _haloWidth = width;
        foreach (var r in _halo)
        {
            var d = (Vector)r.Tag;
            r.RenderTransform = new TranslateTransform(d.X * width, d.Y * width);
        }
    }

    /// <summary>
    /// The silhouettes show the content's whole box, from its top-left corner. Left to itself the
    /// brush starts at the first thing that is drawn, a few pixels in, and the outline sits that much off.
    /// </summary>
    private void FitHalo()
    {
        // The brush sees the content where it sits in its parent (after its margin).
        var at = VisualTreeHelper.GetOffset(Body);
        var size = new Size(Math.Max(1, Body.ActualWidth), Math.Max(1, Body.ActualHeight));
        foreach (var r in _halo)
        {
            var mask = (VisualBrush)r.OpacityMask;
            mask.Viewbox = new Rect(new Point(at.X, at.Y), size);
            mask.Viewport = new Rect(size);
        }
    }

    // ===== Screen care (OLED) =====
    /// <summary>The widget's own position, without the pixel shift; this is what gets saved.</summary>
    public double AnchorLeft => Left - _shiftX;
    public double AnchorTop => Top - _shiftY;

    /// <summary>Pixel shift walks the widget around its position; dim-when-idle fades the content after a few quiet minutes.</summary>
    public void SetScreenCare(bool pixelShift, bool dimWhenIdle)
    {
        _pixelShift = pixelShift;
        _dimWhenIdle = dimWhenIdle;
        _dimmer.Reset(); // a settings change shows at full brightness first
        StepShift();
        UpdateDim();
    }

    /// <summary>Moves on to the clock's current step. Not under the pointer: the widget must not slip away from a click or a drag.</summary>
    private void StepShift()
    {
        if (InWindow)
        {
            // A window that fills a screen cannot walk around: the content moves inside it instead.
            if (_hover || _host == null) return;
            var (cx, cy) = _pixelShift ? Ui.PixelOrbit.OffsetAt(Ui.PixelOrbit.StepAt(DateTime.UtcNow)) : (0, 0);
            var scale = VisualTreeHelper.GetDpi(_host);
            Body.Shift = new Vector(cx * Math.Max(1, Math.Round(scale.DpiScaleX)) / scale.DpiScaleX, cy * Math.Max(1, Math.Round(scale.DpiScaleY)) / scale.DpiScaleY);
            return;
        }
        if (!IsVisible || _hover || double.IsNaN(Left) || double.IsNaN(Top)) return;
        double x = 0, y = 0;
        if (_pixelShift)
        {
            var (dx, dy) = Ui.PixelOrbit.OffsetAt(Ui.PixelOrbit.StepAt(DateTime.UtcNow));
            // One step is one device pixel, or more on a scaled screen where every stroke is that much wider.
            var dpi = VisualTreeHelper.GetDpi(this);
            x = dx * Math.Max(1, Math.Round(dpi.DpiScaleX)) / dpi.DpiScaleX;
            y = dy * Math.Max(1, Math.Round(dpi.DpiScaleY)) / dpi.DpiScaleY;
        }
        var shift = ConstrainPixelShift(new Vector(x, y));
        x = shift.X;
        y = shift.Y;
        if (x == _shiftX && y == _shiftY) return;
        double left = AnchorLeft + x, top = AnchorTop + y;
        _shiftX = x;
        _shiftY = y;
        Left = left;
        Top = top;
    }

    protected virtual Vector ConstrainPixelShift(Vector shift) => shift;
    protected void RefreshPixelShift() => StepShift();

    /// <summary>
    /// Dims the content (not the panel) once nothing has needed the eye for a while. Fading content into
    /// the panel behind it only lowers the light on a dark theme, so a light theme is left alone.
    /// </summary>
    private void UpdateDim()
    {
        bool busy = _hover || AlertBanner.Visibility == Visibility.Visible || ShutdownBanner.Visibility == Visibility.Visible
            || (_last != null && OverallLevel(_last) != "OkBrush");
        bool dim = _dimmer.Update(Environment.TickCount64, _dimWhenIdle && Theme.IsDarkApplied(), busy);
        if (dim == _dimmed) return;
        _dimmed = dim;
        Body.Opacity = dim ? Ui.IdleDimmer.DimOpacity : 1;
    }

    /// <summary>Raises the widget above other windows once, without pinning it there.</summary>
    public void BringToFront()
    {
        if (InWindow)
        {
            Reveal();
            // Held back over a fullscreen game: it comes on screen when the hold ends; making it the window in front
            // now would take the keyboard from the game for a window nobody sees.
            if (_host != null && !TopmostKeeper.IsHeld(_host)) _host.Activate();
            return;
        }
        if (!IsVisible) Show();
        if (_topmost) return;
        Topmost = true;
        Topmost = false;
    }

    // ===== Click-through style guard =====
    private const int WM_STYLECHANGING = 0x007C, WM_STYLECHANGED = 0x007D;
    private SubclassProc? _styleGuard; // kept alive for as long as the window exists

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct STYLESTRUCT { public int StyleOld, StyleNew; }

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr refData);
    [System.Runtime.InteropServices.DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc proc, IntPtr id, IntPtr refData);
    [System.Runtime.InteropServices.DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private IntPtr StyleGuard(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr refData)
    {
        var result = DefSubclassProc(hWnd, msg, wParam, lParam); // WPF (and Windows) first
        // Safety net for any path that changed the style without asking first: put it back afterwards.
        if (msg == WM_STYLECHANGED && (int)wParam.ToInt64() == Native.GWL_EXSTYLE && _clickThrough)
        {
            const int need = Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED;
            if ((Native.GetWindowLong(hWnd, Native.GWL_EXSTYLE) & need) != need)
                Dispatcher.BeginInvoke(ApplyExStyle, System.Windows.Threading.DispatcherPriority.Send);
        }
        if (msg == WM_STYLECHANGING && (int)wParam.ToInt64() == Native.GWL_EXSTYLE && _clickThrough)
        {
            var s = System.Runtime.InteropServices.Marshal.PtrToStructure<STYLESTRUCT>(lParam);
            const int need = Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED;
            if ((s.StyleNew & need) != need)
            {
                s.StyleNew |= need;
                System.Runtime.InteropServices.Marshal.StructureToPtr(s, lParam, false);
            }
        }
        return result;
    }

    private void ApplyExStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int style = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) | Native.WS_EX_TOOLWINDOW;
        // Mouse input only passes through a top-level window when it is layered as well as transparent.
        style = _clickThrough ? style | Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED : style & ~(Native.WS_EX_TRANSPARENT | Native.WS_EX_LAYERED);
        style = _topmost ? style | Native.WS_EX_NOACTIVATE : style & ~Native.WS_EX_NOACTIVATE;
        Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, style);
        // A layered window is only shown once its attributes have been set; full alpha keeps the look unchanged.
        if (_clickThrough) Native.SetLayeredWindowAttributes(hwnd, 0, 255, Native.LWA_ALPHA);
    }

    // ===== Configuration =====
    /// <summary>Assigns every fixed text in the current language and re-renders the live values.</summary>
    public void ApplyLanguage()
    {
        SettingsButton.ToolTip = Loc.T("Settings");
        if (FullScreenIcon.Data != null) UpdateViewTexts(); // not yet during construction
        ArmedText.Text = Loc.T("ARMED");
        AckButton.Content = Loc.T("Acknowledge");
        AckButton.ToolTip = Loc.T("Stop the flashing and alarm until a new fault occurs");
        ShutdownCancelButton.Content = Loc.T("Cancel");
        ShutdownCancelButton.ToolTip = Loc.T("Don't shut down for this condition until it clears");
        WiresLabel.Text = Loc.T("WIRES");
        TempsLabel.Text = Loc.T("TEMPERATURES");
        TempsSection.ToolTip = Loc.T("Measured by the WireView, not the graphics card. IN and OUT are the WireView's onboard sensors. TS1 and TS2 are its two external probe inputs.");
        GpuLabel.Text = Loc.T("GPU");
        PowerLabel.Text = Loc.T("POWER");
        FaultsLabel.Text = Loc.T("FAULTS");
        ClearFaultsButton.Content = Loc.T("Clear");
        ClearFaultsButton.ToolTip = Loc.T("Clear the faults stored on the device. A fault whose cause is still present comes straight back. Nothing is cleared while a fault the device powers the PC off for is active.");
        UpdateDownloadButton.Content = Loc.T("Download");
        UpdateDismissButton.ToolTip = Loc.T("Dismiss until next launch");
        if (_update != null) ShowUpdate(_update);
        ResetStatsButton.Content = Loc.T("Reset");
        ResetStatsButton.ToolTip = Loc.T("Reset session min/max/energy (widget only)");
        GpuNone.Text = Loc.T("No NVIDIA GPU detected");
        GpuPowerPath.ToolTip = Loc.T("Driver power is a ~1 s average; the WireView reading is near-instant, so small gaps are normal.");
        for (int i = 0; i < PinHeaderKeys.Length; i++) _pinHeaderCells[i].Text = Loc.T(PinHeaderKeys[i]);
        foreach (var f in Enum.GetValues<Fault>()) _faultNames[(int)f].Text = SensorSnapshot.Describe(f);
        ApplyGpuLanguage();

        SetExpanded(_expanded); // also re-renders a live sample
        if (_last == null) ShowDisconnected(null);
        RenderMsiPsu();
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
        var vis = Vis(!on);
        StatusDot.Visibility = MeterTitle.Visibility = TotalPower.Visibility = StatusText.Visibility = TotalCurrent.Visibility = vis;
        GpuPowerPath.Visibility = Vis(_expanded && !on);
    }

    public void SetPanels(bool wires, bool temps, bool graph, bool faults, bool gpu)
    {
        WiresSection.Visibility = Vis(wires);
        TempsSection.Visibility = Vis(temps);
        GraphSection.Visibility = Vis(graph);
        FaultsSection.Visibility = Vis(faults);
        GpuSection.Visibility = Vis(gpu);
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
        Body.ColumnWidth = Ui.ColumnFlow.Column(_expanded, 1);
        Body.NarrowColumnWidth = _windowTextScale > 1 ? Ui.ColumnFlow.Column(_expanded, _windowTextScale) : 0;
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
            SetBodyZoom(_textScale);
            Panel.Width = Ui.ColumnFlow.WidgetWidth(_expanded, _textScale);
        }
    }

    /// <summary>
    /// Zooms the stacked panels. Text laid out for the pixel grid (the widget's normal mode) keeps
    /// its unscaled spacing under a zoom, so zoomed text is laid out the ideal way instead.
    /// </summary>
    private void SetBodyZoom(double zoom)
    {
        Body.Zoom = zoom;
        if (zoom == 1) Body.ClearValue(TextOptions.TextFormattingModeProperty);
        else TextOptions.SetTextFormattingMode(Body, TextFormattingMode.Ideal);
    }

    public void SetExpanded(bool expanded)
    {
        _expanded = expanded;
        ApplyTextScale();
        ExpandIcon.Data = Geometry.Parse(expanded ? Ui.ViewModes.CollapseIcon : Ui.ViewModes.ExpandIcon);
        ExpandButton.ToolTip = expanded ? Loc.T("Compact view (double-click)") : Loc.T("Expanded view (double-click)");

        PinHeader.Visibility = Vis(expanded);
        foreach (var p in _pins)
        {
            p.Watts.Visibility = Vis(expanded);
            p.Peak.Visibility = Vis(expanded);
        }
        foreach (var t in _temps) t.Max.Visibility = Vis(expanded);
        Graph.MinHeight = expanded ? 130 : 64;
        SessionRow.Visibility = Vis(expanded);
        FaultPanel.Visibility = Vis(!expanded);
        FaultTable.Visibility = Vis(expanded);
        FaultEvents.Visibility = Vis(expanded);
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
        RecBadge.Visibility = Vis(on);
        RecBadge.ToolTip = tooltip;
    }

    /// <summary>Re-applies theme-derived values that are not resource references.</summary>
    public void RefreshTheme()
    {
        if (OwnColours)
        {
            _ownAlpha = -1; // the theme may be another one: this window's shades again
            RefreshAlpha();
        }
        _host?.ApplyTitleBarTheme();
        Graph.InvalidateVisual();
        InvalidateFaults();
        if (_last != null && _stats != null) ShowSample(_last, _port, _stats);
        else ShowDisconnected(null);
        if (_lastGpu != null && _gpuStats != null) ShowGpu(_lastGpu, _gpuStats);
    }

    // ===== Auto shutdown =====
    public void SetShutdownArmed(bool armed, string? rules)
    {
        ArmedBadge.Visibility = Vis(armed);
        ArmedBadge.ToolTip = rules == null ? null : Loc.T("Auto shutdown armed:") + "\n" + rules;
    }

    /// <summary>Shows the countdown banner for the rule closest to firing, or hides it.</summary>
    public void ShowShutdownPending(PendingRule? next, int more)
    {
        if (next == null)
        {
            ShutdownBanner.Visibility = Visibility.Collapsed;
            UpdateDim();
            return;
        }
        var r = next.Remaining;
        string when = r <= TimeSpan.Zero ? Loc.T("now") : Loc.F("in {0}", $"{(int)r.TotalMinutes}:{r.Seconds:00}");
        ShutdownText.Text = Loc.F("PC shuts down {0}: {1}", when, next.Condition) + (more > 0 ? " " + Loc.F("(+{0} more)", more) : "");
        ShutdownBanner.Visibility = Visibility.Visible;
        UpdateDim();
    }

    // ===== Updates =====
    public void ShowUpdate(UpdateInfo info)
    {
        _update = info;
        UpdateText.Text = Loc.F("AmpTray {0} is available", info.Tag) + (info.Name != info.Tag ? $": {info.Name}" : "");
        UpdateBanner.Visibility = Visibility.Visible;
    }

    public void HideUpdate()
    {
        _update = null;
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    // ===== Alerts =====
    public void ShowAlert(string message, bool flash)
    {
        AlertText.Text = "⚠  " + message;
        AlertBanner.Visibility = Visibility.Visible;
        UpdateDim();
        if (flash)
        {
            Panel.SetResourceReference(Border.BorderBrushProperty, "CritBrush");
            FlashLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0.32, TimeSpan.FromMilliseconds(450))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });
        }
    }

    public void HideAlert()
    {
        AlertBanner.Visibility = Visibility.Collapsed;
        Panel.SetResourceReference(Border.BorderBrushProperty, "PanelBorderBrush");
        FlashLayer.BeginAnimation(OpacityProperty, null);
        FlashLayer.Opacity = 0;
        UpdateDim();
    }

    private bool[] _alertedTemps = new bool[4];

    /// <summary>The temperature cells (IN, OUT, TS1, TS2) one of the user's alerts is raised for: shown in the alert colour from the next reading on.</summary>
    public void SetAlertedTemps(bool[] alerted) => _alertedTemps = alerted;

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
        ClearFaultsButton.Visibility = Visibility.Collapsed;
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
            p.Row.ToolTip = mean > 0.05 ? Loc.F("Wire {0}: {1}% vs average", i + 1, ((a - mean) / mean * 100).ToString("+0;-0;0")) : null;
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
            Ref(t.Value, TextBlock.ForegroundProperty, _alertedTemps[i] ? "CritBrush" : TempLevel(temps[i]) ?? "TextPrimary");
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
        string span = PowerGraph.FormatSpan(Graph.WindowSeconds);
        GraphStatsText.Text = _expanded
            ? Loc.F("last {0} · avg {1} W · max {2} W", span, window.Average(p => p.W).ToString("0"), window.Max(p => p.W).ToString("0"))
            : Loc.F("last {0} · max {1} W", span, window.Max(p => p.W).ToString("0"));
        SessionText.Text = Loc.F("Since {0} · peak {1} W · avg {2} W · {3}", stats.Since.ToString("HH:mm"), stats.PeakPowerW.ToString("0"), stats.AvgPowerW.ToString("0"), FormatEnergy(stats.EnergyWh));
    }

    private int _faultKey = -1;

    /// <summary>Forces the next sample to rebuild the fault chips (layout, language or theme changed).</summary>
    private void InvalidateFaults() => _faultKey = -1;
    private bool _allowClear;

    private void UpdateFaults(SensorSnapshot s, SessionStats stats)
    {
        // Chips and the event list are only rebuilt when the fault state changes, not every second.
        int faultKey = (s.FaultStatus << 16) | s.FaultLog | (stats.FaultEvents.Count << 20);
        if (faultKey == _faultKey) return;
        _faultKey = faultKey;

        var active = SensorSnapshot.Decode(s.FaultStatus).ToList();
        var loggedOnly = SensorSnapshot.Decode((ushort)(s.FaultLog & ~s.FaultStatus)).ToList();
        ClearFaultsButton.Visibility = _allowClear && (active.Count > 0 || loggedOnly.Count > 0) ? Visibility.Visible : Visibility.Collapsed;

        // Compact: chips.
        FaultPanel.Children.Clear();
        foreach (var f in active)
            FaultPanel.Children.Add(Chip(SensorSnapshot.Describe(f), "CritBrush", "CritBrush", filled: true));
        foreach (var f in loggedOnly)
        {
            var chip = Chip(SensorSnapshot.Describe(f) + " · " + Loc.T("logged"), "WarnBrush", "WarnBrush");
            chip.ToolTip = _allowClear
                ? Loc.T("Occurred earlier and is latched in the device log until you press Clear.")
                : Loc.T("Occurred earlier and is latched in the device log. Clearing it from the widget is off; you can allow it in Settings.");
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
        FaultEvents.Children.Add(new TextBlock { Text = Loc.T("RECENT EVENTS"), Style = (Style)FindResource("SectionLabel") });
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
            var time = new System.Windows.Documents.Run($"{ev.Time:HH:mm:ss}   ");
            time.SetResourceReference(TextElement.ForegroundProperty, "TextMuted");
            var what = new System.Windows.Documents.Run($"{SensorSnapshot.Describe(ev.Fault)} {(ev.Active ? Loc.T("raised") : Loc.T("cleared"))}");
            what.SetResourceReference(TextElement.ForegroundProperty, ev.Active ? "CritBrush" : "TextSecondary");
            line.Inlines.Add(time);
            line.Inlines.Add(what);
            FaultEvents.Children.Add(line);
        }
    }

    public static string OverallLevel(SensorSnapshot s)
    {
        string wire = WireLevel(s.MaxPinCurrentA, WireLimitA(s));
        if (s.HasActiveFault || wire == "CritBrush" || s.MaxTempC >= TempCritC) return "CritBrush";
        if (s.HasLoggedFault || wire == "WarnBrush" || s.MaxTempC >= TempWarnC) return "WarnBrush";
        return "OkBrush";
    }

    /// <summary>
    /// Current one wire may carry: the cable rating spread over six 12 V wires
    /// (600 W → 8.33 A, 450 W → 6.25 A, 300 W → 4.17 A, 150 W → 2.08 A), never above the 9.2 A pin rating.
    /// Falls back to the pin rating when the device reports no cable rating.
    /// </summary>
    public static double WireLimitA(SensorSnapshot s) =>
        s.CableRatingW > 0 ? Math.Min(PinCritA, s.CableRatingW / 12.0 / SensorSnapshot.PinCount) : PinCritA;

    /// <summary>Amber from the wire's cable allowance (or 8 A, whichever is lower), red at the 9.2 A pin rating.</summary>
    public static string WireLevel(double amps, double limitA) =>
        amps >= PinCritA ? "CritBrush" : amps >= Math.Min(PinWarnA, limitA) ? "WarnBrush" : "OkBrush";

    private static string? TempLevel(double c) => c >= TempCritC ? "CritBrush" : c >= TempWarnC ? "WarnBrush" : null;

    private static string FormatEnergy(double wh) => wh >= 1000 ? $"{wh / 1000:0.00} kWh" : $"{wh:0.0} Wh";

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
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < 4; i++) g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        return g;
    }

    private static TextBlock Cell(Grid g, int col, double minWidth, double size, string fgKey, bool bold = false)
    {
        var t = new TextBlock
        {
            FontSize = size,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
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

            var scale = new ScaleTransform(0, 1);
            var fill = new Border
            {
                CornerRadius = new CornerRadius(3),
                RenderTransformOrigin = new Point(0, 0.5),
                RenderTransform = scale,
            };
            var trackBg = new Border { CornerRadius = new CornerRadius(3) };
            Ref(trackBg, Border.BackgroundProperty, "TrackBrush");
            var track = new Grid { Height = 6, Margin = new Thickness(2, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            track.Children.Add(trackBg);
            track.Children.Add(fill);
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
            _pins[i].Watts.Visibility = _pins[i].Peak.Visibility = Visibility.Collapsed;
            PinRows.Children.Add(grid);
        }
    }

    private void BuildTempCells()
    {
        for (int i = 0; i < TempLabels.Length; i++)
        {
            var cell = new StackPanel();
            var label = new TextBlock { Text = TempLabels[i], FontSize = 10 };
            Ref(label, TextBlock.ForegroundProperty, "TextMuted");
            var value = new TextBlock
            {
                FontSize = 15,
                FontWeight = FontWeights.SemiBold,
                FontFamily = (FontFamily)FindResource("DisplayFont"),
            };
            var max = new TextBlock { FontSize = 10, Visibility = Visibility.Collapsed };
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
        FaultTable.ColumnDefinitions.Add(new ColumnDefinition());
        FaultTable.ColumnDefinitions.Add(new ColumnDefinition());
        for (int r = 0; r < 3; r++) FaultTable.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        foreach (var f in Enum.GetValues<Fault>())
        {
            int i = (int)f;
            var cell = new Grid { Margin = new Thickness(0, 2, i % 2 == 0 ? 12 : 0, 2) };
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cell.ColumnDefinitions.Add(new ColumnDefinition());
            cell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
            _faultNames[i] = name;
            var state = new TextBlock { FontSize = 10.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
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
    private static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    private static void Ref(FrameworkElement e, DependencyProperty p, string key) => e.SetResourceReference(p, key);

    /// <summary>Bars move without animation: an animation would redraw the whole window at 60 fps for its duration.</summary>
    private static void Animate(ScaleTransform t, double to)
    {
        if (Math.Abs(t.ScaleX - to) < 0.002) return;
        t.ScaleX = to;
    }

    private static Border Chip(string text, string fgKey, string accentKey, bool filled = false)
    {
        var accent = ((SolidColorBrush)Application.Current.Resources[accentKey]).Color;
        var label = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        if (filled) label.Foreground = Brushes.White;
        else Ref(label, TextBlock.ForegroundProperty, fgKey);
        return new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3, 8, 4),
            Margin = new Thickness(0, 0, 6, 4),
            Background = new SolidColorBrush(Color.FromArgb(filled ? (byte)0xE0 : (byte)0x22, accent.R, accent.G, accent.B)),
            Child = label,
        };
    }
}
