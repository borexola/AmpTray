using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using AmpTray.Ui;

namespace AmpTray.Avalonia;

/// <summary>
/// The ordinary window the widget's content moves into for window and full-screen mode: title bar,
/// resizable, in the task bar, so the desktop tiles and snaps it like any other app.
/// </summary>
public sealed class PanelWindow : Window
{
    /// <summary>The user closed the window (its close button, Alt+F4): it is hidden, the app keeps running.</summary>
    public event Action? HiddenByUser;

    public PanelWindow()
    {
        Title = "AmpTray";
        MinWidth = Settings.MinWindowWidth;
        MinHeight = Settings.MinWindowHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        _solid = Bind(BackgroundProperty, this.GetResourceObservable("PanelSolidBrush"));
        this[!ForegroundProperty] = new DynamicResourceExtension("TextPrimary");
        // Only used in full screen with an opacity below 100 %: until then the background above covers everything.
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        try
        {
            using var icon = AssetLoader.Open(new Uri("avares://amptray/Assets/app.png"));
            Icon = new WindowIcon(icon);
        }
        catch
        {
            // No icon in the task bar, nothing else.
        }
    }

    private bool _seeThrough;
    private IDisposable? _solid;

    /// <summary>The window's own background is dropped, so only the panel's (translucent) one is between the readouts and the desktop.</summary>
    public void SetSeeThrough(bool on)
    {
        if (on == _seeThrough) return;
        _seeThrough = on;
        // The binding has to go, not just be covered by a value: it would put the solid colour back
        // the next time the theme's brushes are refreshed, which every change of opacity does.
        _solid?.Dispose();
        _solid = null;
        if (on) Background = Brushes.Transparent;
        else _solid = Bind(BackgroundProperty, this.GetResourceObservable("PanelSolidBrush"));
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Closed by hand (or by anything but the app or the session ending): hidden, to be shown again later.
        if (e.CloseReason == WindowCloseReason.WindowClosing)
        {
            e.Cancel = true;
            Hide();
            HiddenByUser?.Invoke();
        }
        base.OnClosing(e);
    }
}

/// <summary>
/// Keys go to the one element that holds the keyboard, and that is one for the whole app, not one
/// per window: a window that is clicked where nothing takes the keyboard would leave it in the
/// window used before, and its own keys (F11, Esc) would act there. A window set up here takes the
/// keyboard itself when it comes to the front or is clicked and nothing in it has it.
/// </summary>
internal static class KeyboardHome
{
    public static void Attach(Window window)
    {
        window.Focusable = true;
        window.FocusAdorner = null;
        void Take()
        {
            if (!window.IsVisible) return;
            if (window.FocusManager?.GetFocusedElement() is Visual v && ReferenceEquals(TopLevel.GetTopLevel(v), window)) return;
            window.Focus();
        }
        window.Activated += (_, _) => Dispatcher.UIThread.Post(Take, DispatcherPriority.Input);
        window.AddHandler(InputElement.PointerPressedEvent, (_, _) => Dispatcher.UIThread.Post(Take, DispatcherPriority.Input), global::Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
    }
}

/// <summary>Names for the screens: what goes into the settings file and what the menus show.</summary>
public static class ScreenNames
{
    /// <summary>The output's name (DP-1, HDMI-2) where the desktop gives one, else its position.</summary>
    public static string Key(Screen s) => string.IsNullOrEmpty(s.DisplayName) ? $"{s.Bounds.X},{s.Bounds.Y}" : s.DisplayName!;

    public static string Label(Screen s, int index) =>
        $"{index + 1}: {s.Bounds.Width}×{s.Bounds.Height}" + (s.IsPrimary ? " (" + Loc.T("primary") + ")" : "");
}

/// <summary>Window and full-screen mode: the same content in a <see cref="PanelWindow"/>, laid out in columns.</summary>
public partial class WidgetWindow
{
    /// <summary>Where the floating widget and the window were left; the app loads and saves it.</summary>
    public readonly record struct Placement(double? Left, double? Top, double? WindowLeft, double? WindowTop,
        double WindowWidth, double WindowHeight, bool WindowMaximized);

    private PanelWindow? _host;
    private string _view = ViewModes.Widget, _monitor = "";
    private string _viewBeforeFullScreen = ViewModes.Window;
    private long _ownStateUntil;
    private bool _hostPlaced;
    private readonly DispatcherTimer _hostSettle = new() { Interval = TimeSpan.FromMilliseconds(500) };
    // In a window the pointer may rest on the content for hours (a full screen has nowhere else for it): hovering ends when it stops moving.
    private readonly DispatcherTimer _hostIdle = new() { Interval = TimeSpan.FromSeconds(4) };
    private Point _hostPointer;
    private long _lastKeyToggle;

    // The floating widget while its content is away: how wide it was and whether it hung on the right half of its screen.
    private double _widgetWidth;
    private bool _widgetOnRight;

    /// <summary>The user asked for a view (button, F11, Escape, the window manager): the view and the screen for full screen.</summary>
    public event Action<string, string>? ViewRequested;
    /// <summary>The window settled at a new place or size.</summary>
    public event Action<Placement>? WindowMoved;

    public Placement Saved { get; set; } = new(null, null, null, null, 960, 540, false);

    private bool InWindow => _view != ViewModes.Widget;

    /// <summary>The full-screen view, once its window really covers a screen (not while it waits in a window for its screen).</summary>
    private bool CoversScreen => _view == ViewModes.FullScreen && _host is { WindowState: WindowState.FullScreen };

    /// <summary>The window the content is in right now.</summary>
    public Window Surface => InWindow && _host != null ? _host : this;

    /// <summary>The window the app's own dialogs have to stay in front of while the content is shown in it.</summary>
    public Window? DialogOwner => InWindow && _host is { IsVisible: true } h ? h : null;

    /// <summary>On screen: shown and, for the window, not minimized.</summary>
    public bool Shown => InWindow ? _host is { IsVisible: true } h && h.WindowState != WindowState.Minimized : IsVisible;

    private void InitView()
    {
        FullScreenButton.Click += (_, _) => ToggleFullScreen();
        BodyLines.Source = Body;
        _hostSettle.Tick += (_, _) => { _hostSettle.Stop(); SaveWindowPlacement(); };
        _hostIdle.Tick += (_, _) =>
        {
            _hostIdle.Stop();
            if (!InWindow || !_hover) return;
            if (HeaderButtons.IsPointerOver) _hostIdle.Start(); // about to be clicked
            else SetHover(false);
        };
        UpdateViewTexts();
    }

    private void UpdateViewTexts()
    {
        bool full = _view == ViewModes.FullScreen;
        // Only in a window: the floating widget's header stays as it always was (its menu has "Show as").
        FullScreenButton.IsVisible = InWindow;
        FullScreenIcon.Data = StreamGeometry.Parse(full ? ViewModes.LeaveFullScreenIcon : ViewModes.EnterFullScreenIcon);
        ToolTip.SetTip(FullScreenButton, full ? Loc.T("Leave full screen (F11 or Esc)") : Loc.T("Full screen on this screen (F11)"));
    }

    /// <summary>Shows the content as the floating widget, in a window, or over a whole screen (<paramref name="monitor"/>, "" = where it is).</summary>
    public void SetView(string view, string monitor)
    {
        view = ViewModes.Normalize(view);
        monitor ??= "";
        if (view == _view && monitor == _monitor) return;
        FlushWindowSave();

        bool visible = InWindow ? _host?.IsVisible == true : IsVisible;
        string old = _view;
        // Leaving full screen goes back to the view it was entered from; one the app started in leaves to a window.
        if (view == ViewModes.FullScreen && old != ViewModes.FullScreen && visible) _viewBeforeFullScreen = old;
        _view = view;
        _monitor = monitor;
        UpdateViewTexts();

        if (view == ViewModes.Widget)
        {
            MoveContentToWidget();
            if (!visible) return;
            ShowWidgetWindow();
            // Back where it was, not where the settings file last had it.
            if (_placed) MoveToAnchor(); else PlaceWindow(Saved.Left, Saved.Top);
            return;
        }
        if (old == ViewModes.Widget)
        {
            // Full screen from the widget, with no screen named: the one the widget is on.
            var from = IsVisible ? Screens.ScreenFromWindow(this) : null;
            RememberWidgetPlace(from);
            MoveContentToWindow();
            Hide();
            if (visible) ShowWindow(from);
            return;
        }
        ApplyWindowState();
        RefreshAlpha();
    }

    /// <summary>Shows the widget or the window, whichever the view is, where it was left.</summary>
    public void Reveal()
    {
        if (InWindow)
        {
            ShowWindow(null);
            return;
        }
        if (IsVisible) return;
        ShowWidgetWindow();
        PlaceWindow(Saved.Left, Saved.Top);
    }

    /// <summary>
    /// Shows the content without giving it the keyboard, for the hotkey: whatever is in front, a game
    /// above all, keeps it. The desktop puts a window that does not take the keyboard behind the one that
    /// has it, so where it is not always on top it is so for the moment in which it appears. GNOME also
    /// announces such a window ("AmpTray is ready") unless it is one without a place in the task bar.
    /// A minimized window is only brought back by taking the keyboard, so it is hidden and shown anew.
    /// </summary>
    public void Quietly(Action reveal)
    {
        Window w = Surface;
        bool activates = w.ShowActivated;
        w.ShowActivated = false;
        if (!_topmost) w.Topmost = true;
        if (InWindow) w.ShowInTaskbar = false;
        if (w.IsVisible)
        {
            w.Hide();
            w.WindowState = WindowState.Normal; // what the desktop makes of a hidden window; maximized and full screen are asked for again
        }
        try { reveal(); }
        finally { w.ShowActivated = activates; }
        DispatcherTimer.RunOnce(() =>
        {
            if (!_topmost) w.Topmost = false;
            if (!ReferenceEquals(w, this)) w.ShowInTaskbar = true;
        }, TimeSpan.FromMilliseconds(500));
    }

    /// <summary>Shows the floating widget again. The desktop forgets "not in the task bar" and "always on top" for a window that was hidden, so it is told again.</summary>
    private void ShowWidgetWindow()
    {
        Show();
        ShowInTaskbar = true;
        ShowInTaskbar = false;
        Reassert(this);
    }

    private void Reassert(Window window)
    {
        if (!_topmost) return;
        window.Topmost = false;
        window.Topmost = true;
    }

    public void Conceal()
    {
        FlushWindowSave();
        if (InWindow) _host?.Hide();
        else Hide();
    }

    /// <summary>Key of the screen the content is on (see <see cref="ScreenNames.Key"/>), or "" when it is not shown.</summary>
    public string CurrentScreen()
    {
        var w = Surface;
        var screen = w.IsVisible ? w.Screens.ScreenFromWindow(w) : null;
        return screen == null ? "" : ScreenNames.Key(screen);
    }

    private void ToggleFullScreen()
    {
        if (_view == ViewModes.FullScreen) ViewRequested?.Invoke(_viewBeforeFullScreen, _monitor);
        else ViewRequested?.Invoke(ViewModes.FullScreen, CurrentScreen());
    }

    // ===== Moving the content =====
    private Panel[] Sections => new Panel[] { WiresSection, TempsSection, GpuSection, GraphSection, FaultsSection };

    /// <summary>A widget on the right half of its screen grows leftwards (see KeepRightEdgeAnchored); that has to hold across a stay in a window too.</summary>
    private void RememberWidgetPlace(Screen? screen)
    {
        _widgetWidth = Panel.Width;
        _widgetOnRight = false;
        if (screen == null) return;
        double center = Position.X + Panel.Bounds.Width * RenderScaling / 2;
        _widgetOnRight = center > screen.WorkingArea.X + screen.WorkingArea.Width / 2.0;
    }

    private void MoveContentToWindow()
    {
        var host = _host ??= CreateHost();
        Root.Children.Remove(Panel);
        host.Content = Panel;

        // No rounded card on a see-through window here: the panel is the window.
        Panel.Width = double.NaN;
        Panel.CornerRadius = default;
        Panel.BorderThickness = default;
        FlashLayer.CornerRadius = default;
        Body.Margin = default;
        Body.Flex = GraphSection;
        SetColumns();
        Body.Fill = true;
        foreach (var s in Sections) s.Children[0].IsVisible = false; // the layout draws its own lines between panels
        SetHover(false);
        ApplyContentShift();
    }

    private void MoveContentToWidget()
    {
        if (_host == null || !ReferenceEquals(_host.Content, Panel)) return;
        _hostSettle.Stop();
        _hostIdle.Stop();
        _host.Hide();
        _host.Content = null;
        // A window keeps a list of the controls it still has to lay out, and taking the panel out
        // puts the panel's texts on it (they lose the window's font). Left there, they are laid out
        // by the wrong window after the move, and Avalonia throws once one of them is visible where
        // it was hidden before. Worked off now, while they belong to no window, they are dropped.
        _host.UpdateLayout();

        Body.Fill = false;
        Body.Shift = default;
        Body.Margin = new Thickness(14, 12, 14, 12);
        Body.NarrowColumnWidth = 0;
        Body.Zoom = _textScale;
        Panel.Width = ColumnFlow.WidgetWidth(_expanded, _textScale);
        if (_placed && _widgetOnRight && Panel.Width != _widgetWidth)
        {
            // The layout changed while it was away: keep the right edge, and save the new left one.
            _anchor = new PixelPoint(_anchor.X - (int)Math.Round((Panel.Width - _widgetWidth) * RenderScaling), _anchor.Y);
            _moveSettle.Stop();
            _moveSettle.Start();
        }
        Panel.CornerRadius = new CornerRadius(12);
        Panel.BorderThickness = new Thickness(1);
        FlashLayer.CornerRadius = new CornerRadius(12);
        foreach (var s in Sections) s.Children[0].IsVisible = true;
        Root.Children.Add(Panel);
        SetHover(false);
    }

    private PanelWindow CreateHost()
    {
        var host = new PanelWindow { FontFamily = FontFamily, FontSize = FontSize, Topmost = _topmost };
        TextElement.SetFontFeatures(host, TextElement.GetFontFeatures(this));
        KeyboardHome.Attach(host); // F11 and Esc, also when Settings was used last

        host.PointerEntered += (_, e) => { _hostPointer = e.GetPosition(host); HostPointerMoved(); };
        host.PointerMoved += (_, e) =>
        {
            var at = e.GetPosition(host);
            if (at == _hostPointer) return;
            _hostPointer = at;
            HostPointerMoved();
        };
        host.PointerExited += (_, _) => { _hostIdle.Stop(); SetHover(false); };
        host.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(host).Properties.IsLeftButtonPressed || IsInteractive(e.Source)) return;
            if (e.ClickCount == 2)
            {
                ExpandToggleRequested?.Invoke();
                e.Handled = true;
            }
        };
        host.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Right) return;
            MenuRequested?.Invoke();
            host.ContextMenu?.Open(host);
            e.Handled = true;
        };
        host.KeyDown += (_, e) =>
        {
            bool toggle = e.Key == Key.F11 || (e.Key == Key.Escape && _view == ViewModes.FullScreen);
            if (!toggle) return;
            e.Handled = true;
            // A key held down repeats: one switch, not a dozen.
            long now = Environment.TickCount64;
            if (now - _lastKeyToggle < 400) { _lastKeyToggle = now; return; }
            _lastKeyToggle = now;
            ToggleFullScreen();
        };
        host.HiddenByUser += () => HiddenByUser?.Invoke();
        host.PositionChanged += (_, _) => QueueWindowSave();
        host.Resized += (_, _) => QueueWindowSave();
        host.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty) OnWindowStateChanged();
        };
        // A screen was plugged in or taken away: a full-screen view goes (back) to its screen.
        host.Screens.Changed += (_, _) => Dispatcher.UIThread.Post(() => { if (_view == ViewModes.FullScreen) ApplyWindowState(); });
        return host;
    }

    // ===== The window: placement, full screen =====
    /// <summary><paramref name="fullScreenOn"/>: the screen to use for full screen when none is named.</summary>
    private void ShowWindow(Screen? fullScreenOn)
    {
        if (_host is not PanelWindow host) return;
        if (!host.IsVisible)
        {
            // The first time, and when a window that was hidden while it filled a screen comes back as an
            // ordinary window: it still has that screen's size. A full screen comes back as it was, where it was.
            bool place = !_hostPlaced || (_view != ViewModes.FullScreen &&
                (Math.Abs(host.ClientSize.Width - Saved.WindowWidth) > 1 || Math.Abs(host.ClientSize.Height - Saved.WindowHeight) > 1));
            PixelPoint? at = place ? PlaceHost(fullScreenOn) : null;
            _hostPlaced = true;
            host.Show();
            // A window manager may put a new window where it likes, whatever the window asked for: ask again now that it is on screen.
            if (at is PixelPoint p) host.Position = p;
            Reassert(host);
        }
        // Also right after showing it: a window closed while it was minimized comes back minimized.
        if (host.WindowState == WindowState.Minimized)
        {
            _ownStateUntil = Environment.TickCount64 + 1000;
            host.WindowState = WindowState.Normal;
        }
        ApplyWindowState(restore: true);
    }

    /// <summary>Before showing: the saved size and place, or the middle of the screen the widget was on.</summary>
    private PixelPoint PlaceHost(Screen? preferred)
    {
        var host = _host!;
        double s = RenderScaling;
        host.Width = Saved.WindowWidth;
        host.Height = Saved.WindowHeight;
        int w = (int)Math.Round(Saved.WindowWidth * s), h = (int)Math.Round(Saved.WindowHeight * s);

        PixelPoint? at = null;
        if (preferred == null && Saved.WindowLeft is double l && Saved.WindowTop is double t)
        {
            var p = new PixelPoint((int)Math.Round(l * s), (int)Math.Round(t * s));
            // Only where a hand's width of the title bar is still on some screen.
            foreach (var sc in Screens.All)
            {
                var r = sc.Bounds;
                if (p.X + w - 80 > r.X && p.X + 80 < r.Right && p.Y + 20 > r.Y && p.Y + 40 < r.Bottom) { at = p; break; }
            }
        }
        if (at == null)
        {
            var screen = preferred ?? Screens.Primary ?? (Screens.All.Count > 0 ? Screens.All[0] : null);
            var area = screen?.WorkingArea ?? new PixelRect(0, 0, 1920, 1080);
            at = new PixelPoint(area.X + Math.Max(0, (area.Width - w) / 2), area.Y + Math.Max(0, (area.Height - h) / 2));
        }
        host.Position = at.Value;
        return at.Value;
    }

    private Screen? FindScreen(string key) =>
        string.IsNullOrEmpty(key) ? null : Screens.All.FirstOrDefault(sc => ScreenNames.Key(sc) == key);

    /// <summary>Puts the shown window into the state the view asks for; a full-screen view first moves it to its screen.</summary>
    /// <param name="restore">The window was just shown: a hidden window loses its maximized state on some desktops, so it is asked for again.</param>
    private void ApplyWindowState(bool restore = false)
    {
        if (_host is not PanelWindow host || !host.IsVisible || !InWindow) return;
        _ownStateUntil = Environment.TickCount64 + 1000;

        if (_view != ViewModes.FullScreen)
        {
            var want = Saved.WindowMaximized ? WindowState.Maximized : WindowState.Normal;
            if (host.WindowState == WindowState.FullScreen) LeaveFullScreen(host, want);
            else if (restore && host.WindowState == WindowState.Normal && want != WindowState.Normal) host.WindowState = want;
            return;
        }

        var target = FindScreen(_monitor);
        if (_monitor.Length > 0 && target == null)
        {
            // The screen chosen for full screen is not connected: wait in a normal window instead of covering another one.
            if (host.WindowState == WindowState.FullScreen) LeaveFullScreen(host, WindowState.Normal);
            return;
        }
        var here = host.Screens.ScreenFromWindow(host);
        if (target != null && here != null && target.Bounds != here.Bounds)
        {
            // The window manager makes a window full screen on the screen it is on: go there first, then ask.
            if (host.WindowState != WindowState.Normal) host.WindowState = WindowState.Normal;
            host.Position = new PixelPoint(target.WorkingArea.X + target.WorkingArea.Width / 8, target.WorkingArea.Y + target.WorkingArea.Height / 8);
            string asked = _monitor;
            DispatcherTimer.RunOnce(() =>
            {
                if (_view != ViewModes.FullScreen || _monitor != asked || _host is not { IsVisible: true } h) return;
                _ownStateUntil = Environment.TickCount64 + 1000;
                h.WindowState = WindowState.FullScreen;
            }, TimeSpan.FromMilliseconds(250));
            return;
        }
        if (host.WindowState != WindowState.FullScreen) host.WindowState = WindowState.FullScreen;
    }

    /// <summary>
    /// Takes the window out of full screen. A window that was hidden while it filled a screen comes
    /// back from it as large as that screen, so its own size is given back when the desktop didn't.
    /// </summary>
    private void LeaveFullScreen(PanelWindow host, WindowState want)
    {
        var saved = Saved;
        host.WindowState = want;
        if (want != WindowState.Normal) return;
        DispatcherTimer.RunOnce(() =>
        {
            if (!ReferenceEquals(_host, host) || !host.IsVisible || host.WindowState != WindowState.Normal) return;
            if (Math.Abs(host.ClientSize.Width - saved.WindowWidth) < 2 && Math.Abs(host.ClientSize.Height - saved.WindowHeight) < 2) return;

            double s = host.RenderScaling;
            int w = (int)Math.Round(saved.WindowWidth * s), h = (int)Math.Round(saved.WindowHeight * s);
            var screen = host.Screens.ScreenFromWindow(host);
            host.Width = saved.WindowWidth;
            host.Height = saved.WindowHeight;
            if (screen == null) return;
            // Where it was, when that is on this screen; otherwise the middle of the screen it is on.
            var area = screen.WorkingArea;
            var at = new PixelPoint(area.X + Math.Max(0, (area.Width - w) / 2), area.Y + Math.Max(0, (area.Height - h) / 2));
            if (saved.WindowLeft is double l && saved.WindowTop is double t)
            {
                var p = new PixelPoint((int)Math.Round(l * s), (int)Math.Round(t * s));
                if (screen.Bounds.Contains(new PixelPoint(p.X + w / 2, p.Y + 20))) at = p;
            }
            // In its own turn: a move asked for together with a resize is dropped.
            DispatcherTimer.RunOnce(() =>
            {
                if (ReferenceEquals(_host, host) && host.IsVisible && host.WindowState == WindowState.Normal) host.Position = at;
            }, TimeSpan.FromMilliseconds(150));
        }, TimeSpan.FromMilliseconds(300));
    }

    /// <summary>The window manager (or its shortcut) changed the state: follow it, so the view and the window agree.</summary>
    private void OnWindowStateChanged()
    {
        RefreshAlpha(); // see-through only while it covers a screen
        // A hidden window is taken out of full screen (and out of maximized) by the desktop: that is not the user leaving it.
        if (_host is not PanelWindow host || !InWindow || !host.IsVisible) return;
        if (Environment.TickCount64 >= _ownStateUntil)
        {
            var state = host.WindowState;
            bool waiting = _monitor.Length > 0 && FindScreen(_monitor) == null; // full screen asked for, its screen away
            if (state == WindowState.FullScreen && _view != ViewModes.FullScreen)
                ViewRequested?.Invoke(ViewModes.FullScreen, CurrentScreen());
            else if (state != WindowState.FullScreen && state != WindowState.Minimized && _view == ViewModes.FullScreen && !waiting)
                ViewRequested?.Invoke(ViewModes.Window, _monitor);
        }
        QueueWindowSave();
    }

    /// <summary>A move that has not been saved yet is saved now, before the window goes away or changes its view.</summary>
    private void FlushWindowSave()
    {
        if (!_hostSettle.IsEnabled) return;
        _hostSettle.Stop();
        SaveWindowPlacement();
    }

    private void QueueWindowSave()
    {
        if (!InWindow) return;
        _hostSettle.Stop();
        _hostSettle.Start();
    }

    /// <summary>Remembers where the window is. Only its normal place and size: full screen and maximized keep the last ones.</summary>
    private void SaveWindowPlacement()
    {
        if (_host is not PanelWindow { IsVisible: true } host || _view != ViewModes.Window) return;
        var before = Saved;
        if (host.WindowState == WindowState.Maximized) Saved = Saved with { WindowMaximized = true };
        else if (host.WindowState == WindowState.Normal)
        {
            double s = host.RenderScaling;
            Saved = Saved with
            {
                WindowLeft = host.Position.X / s,
                WindowTop = host.Position.Y / s,
                WindowWidth = host.ClientSize.Width,
                WindowHeight = host.ClientSize.Height,
                WindowMaximized = false,
            };
        }
        if (Saved != before) WindowMoved?.Invoke(Saved);
    }

    /// <summary>The pixel shift of a window that fills a screen: the content moves inside it instead.</summary>
    private void ApplyContentShift()
    {
        if (!InWindow) return;
        double s = Surface.RenderScaling;
        var shift = CurrentShift();
        Body.Shift = new Vector(shift.X / s, shift.Y / s);
    }

    private void HostPointerMoved()
    {
        if (!_hover) SetHover(true);
        _hostIdle.Stop();
        _hostIdle.Start();
    }

    private void SetHover(bool on)
    {
        _hover = on;
        HeaderButtons.IsVisible = on;
        // The other widgets first: the panel colour is shared, and this one's answer is the one the pointer just gave.
        foreach (var w in OpenWidgets)
            if (!ReferenceEquals(w, this)) w.RefreshAlpha();
        ApplyAlpha((on || OtherHovered) && _opaqueOnHover ? 1 : RestOpacity);
        UpdateDim();
    }
}
