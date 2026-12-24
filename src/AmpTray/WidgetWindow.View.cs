using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AmpTray.Ui;
using Forms = System.Windows.Forms;

namespace AmpTray;

/// <summary>
/// The ordinary window the widget's content moves into for window and full-screen mode: title bar,
/// resizable, in the task bar and Alt+Tab, so Windows snaps and tiles it like any other app. Nothing
/// of the floating widget's window tricks (no frame, click-through, never activated) applies here.
/// </summary>
public sealed class PanelWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
    private const int WM_SYSCOMMAND = 0x0112, SC_CLOSE = 0xF060;

    private const int SW_SHOWNOACTIVATE = 4, SW_RESTORE = 9;

    private bool _maximizedBefore, _closedByUser;
    private bool? _maximizedAtStart;

    /// <summary>For a window that starts in full screen: whether leaving it gives a maximized window, as it was when the app last ran.</summary>
    public void StartsFullScreen(bool wasMaximized) => _maximizedAtStart = wasMaximized;

    /// <summary>Back from the task bar, to whatever it was before: normal, maximized or full screen.</summary>
    public void Restore()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) ShowWindow(hwnd, Quiet ? SW_SHOWNOACTIVATE : SW_RESTORE);
    }

    /// <summary>While set, the window comes up and changes its state without taking the keyboard.</summary>
    public bool Quiet { get; set; }

    /// <summary>
    /// Shows the window, as Show does; if <see cref="Quiet"/>, without activating it. WPF refuses to show a
    /// maximized window that way (full screen is one). But a hidden window keeps its state in Windows whatever
    /// WPF calls it meanwhile: called normal it may be shown, and calling it maximized again then does nothing more.
    /// </summary>
    public void Reveal()
    {
        if (!Quiet) { Show(); return; }
        new WindowInteropHelper(this).EnsureHandle();
        var state = WindowState;
        WindowState = WindowState.Normal;
        ShowActivated = false;
        try { Show(); }
        finally { ShowActivated = true; }
        WindowState = state;
    }

    /// <summary>The user closed the window (its close button, Alt+F4): it is hidden, the app keeps running in the tray.</summary>
    public event Action? HiddenByUser;

    /// <summary>Covers a whole screen, without title bar or border.</summary>
    public bool IsFullScreen { get; private set; }

    public PanelWindow()
    {
        Title = "AmpTray";
        MinWidth = Settings.MinWindowWidth;
        MinHeight = Settings.MinWindowHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Typography.SetNumeralAlignment(this, FontNumeralAlignment.Tabular);
        // The content is scaled here, and text laid out for the pixel grid of its unscaled size would space badly.
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        SetResourceReference(BackgroundProperty, "PanelSolidBrush");
        SetResourceReference(ForegroundProperty, "TextPrimary");
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        (PresentationSource.FromVisual(this) as HwndSource)?.AddHook(WatchClose);
        ApplyTitleBarTheme();
        ApplySeeThrough();
    }

    private bool _seeThrough;

    /// <summary>
    /// The window's own background is dropped, so only the panel's (translucent) one is between the
    /// readouts and the desktop. Only for the borderless full-screen window: with a title bar the
    /// frame would show through instead of the desktop.
    /// </summary>
    public void SetSeeThrough(bool on)
    {
        if (on == _seeThrough) return;
        _seeThrough = on;
        if (on) Background = Brushes.Transparent;
        else SetResourceReference(BackgroundProperty, "PanelSolidBrush");
        // ClearType needs an opaque background behind the glyphs (see WidgetWindow.ApplyAlpha).
        TextOptions.SetTextRenderingMode(this, on ? TextRenderingMode.Grayscale : TextRenderingMode.Auto);
        ApplySeeThrough();
    }

    /// <summary>The same per-pixel transparency as the floating widget: a surface with alpha under a frame that covers the client area.</summary>
    private void ApplySeeThrough()
    {
        if (PresentationSource.FromVisual(this) is not HwndSource source || source.CompositionTarget == null) return;
        var solid = TryFindResource("PanelSolidBrush") is SolidColorBrush b ? b.Color : Colors.Black;
        source.CompositionTarget.BackgroundColor = _seeThrough ? Colors.Transparent : solid;
        Native.ExtendFrameIntoClientArea(source.Handle, _seeThrough);
    }

    /// <summary>
    /// The close button, Alt+F4, the window menu and the task bar all close a window through this
    /// command. The app exiting, the session ending or another program closing the window do not.
    /// </summary>
    private IntPtr WatchClose(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_SYSCOMMAND && ((long)wParam & 0xFFF0) == SC_CLOSE)
        {
            _closedByUser = true;
            // The close follows within this same message; should it not, the mark must not outlive it.
            Dispatcher.BeginInvoke(() => _closedByUser = false, DispatcherPriority.Background);
        }
        return IntPtr.Zero;
    }

    /// <summary>A dark title bar with a dark theme (Windows 10 20H1 and later; ignored before that).</summary>
    public void ApplyTitleBarTheme()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = Theme.IsDarkApplied() ? 1 : 0;
        try { Native.DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)); } catch { }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Closed by hand: only hidden, like the tray's "Show widget". Anything else (Exit in the menu, Windows
        // shutting down, an installer closing the app) really closes it, and must not be remembered as "hidden".
        if (_closedByUser)
        {
            _closedByUser = false;
            e.Cancel = true;
            Hide();
            HiddenByUser?.Invoke();
        }
        base.OnClosing(e);
    }

    /// <summary>
    /// Full screen on <paramref name="screen"/> (null: the screen the window is on), or back to a normal window.
    /// A maximized window with neither frame nor resize border covers its whole monitor, task bar included.
    /// </summary>
    public void SetFullScreen(bool on, Forms.Screen? screen)
    {
        if (!on)
        {
            if (!IsFullScreen) return;
            IsFullScreen = false;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            if (_maximizedBefore) WindowState = WindowState.Maximized;
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return; // not shown yet: asked again once it is
        var target = screen ?? Forms.Screen.FromHandle(hwnd);
        if (IsFullScreen && WindowState == WindowState.Maximized && Covers(hwnd, target)) return;

        if (!IsFullScreen) _maximizedBefore = _maximizedAtStart ?? WindowState == WindowState.Maximized;
        _maximizedAtStart = null;
        IsFullScreen = true;
        // Back to normal first: a window that is already maximized keeps its size when the frame goes.
        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        if (!Forms.Screen.FromHandle(hwnd).Equals(target))
        {
            // Maximizing happens on the monitor the window is on: put it in the middle of the one asked for (device pixels).
            GetWindowRect(hwnd, out var r);
            var b = target.Bounds;
            int w = Math.Min(r.R - r.L, b.Width), h = Math.Min(r.B - r.T, b.Height);
            SetWindowPos(hwnd, IntPtr.Zero, b.Left + (b.Width - w) / 2, b.Top + (b.Height - h) / 2, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
        WindowState = WindowState.Maximized;

        // Once Windows has settled (a move to a monitor with another scaling resizes the window on the way): cover it exactly.
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsFullScreen || !IsVisible) return;
            var b = target.Bounds;
            if (!Covers(hwnd, target)) SetWindowPos(hwnd, IntPtr.Zero, b.Left, b.Top, b.Width, b.Height, SWP_NOZORDER | SWP_NOACTIVATE);
        }, DispatcherPriority.ApplicationIdle);
    }

    private static bool Covers(IntPtr hwnd, Forms.Screen screen)
    {
        if (!GetWindowRect(hwnd, out var r)) return true; // cannot tell: leave it
        var b = screen.Bounds;
        return r.L == b.Left && r.T == b.Top && r.R == b.Right && r.B == b.Bottom;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Native.RECT rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);
}

/// <summary>Window and full-screen mode: the same content in a <see cref="PanelWindow"/>, laid out in columns.</summary>
public partial class WidgetWindow
{
    /// <summary>Where the window (not the floating widget) was left; the app loads and saves it.</summary>
    public readonly record struct Placement(double? Left, double? Top, double Width, double Height, bool Maximized);

    private PanelWindow? _host;
    private string _view = ViewModes.Widget, _monitor = "";
    private string _viewBeforeFullScreen = ViewModes.Window;
    private bool _hostPlaced, _applyingState;
    private readonly DispatcherTimer _hostSettle = new() { Interval = TimeSpan.FromMilliseconds(500) };
    // In a window the pointer may rest on the content for hours (a full screen has nowhere else for it): hovering ends when it stops moving.
    private readonly DispatcherTimer _hostIdle = new() { Interval = TimeSpan.FromSeconds(4) };
    private Point _hostPointer;

    // The floating widget's place while its content is away, so it comes back where it was.
    private double _widgetLeft = double.NaN, _widgetTop = double.NaN, _widgetWidth;
    private bool _widgetOnRight;

    /// <summary>The user asked for a view (button, F11, Escape): the view, and the screen for full screen.</summary>
    public event Action<string, string>? ViewRequested;
    /// <summary>The window settled at a new place or size.</summary>
    public event Action<Placement>? WindowMoved;
    /// <summary>The user closed the window; it is hidden.</summary>
    public event Action? HiddenByUser;

    public Placement Saved { get; set; } = new(null, null, 960, 540, false);

    private bool InWindow => _view != ViewModes.Widget;

    /// <summary>The full-screen view, once its window really covers a screen (not while it waits in a window for its screen).</summary>
    private bool CoversScreen => _view == ViewModes.FullScreen && _host is { IsFullScreen: true };

    /// <summary>
    /// The window the app's own dialogs belong to while the content is shown in it, so they open in front of it and stay there.
    /// None while it is held back over a fullscreen game: what belongs to a window that is off screen is off screen too.
    /// </summary>
    public Window? DialogOwner => InWindow && _host is { IsVisible: true } h && !TopmostKeeper.IsHeld(h) ? h : null;

    /// <summary>The window the dialogs would belong to is held back over a fullscreen game right now.</summary>
    public bool DialogOwnerHeld => InWindow && _host is { IsVisible: true } h && TopmostKeeper.IsHeld(h);

    /// <summary>On screen: shown and, for the window, not minimized.</summary>
    public bool Shown => InWindow ? _host is { IsVisible: true } h && h.WindowState != WindowState.Minimized : IsVisible;
    internal bool ViewVisible => InWindow ? _host?.IsVisible == true : IsVisible;

    internal void CloseViews()
    {
        FlushWindowSave();
        _host?.Close();
        Close();
    }

    private void InitView()
    {
        FullScreenButton.Click += (_, _) => ToggleFullScreen();
        _hostSettle.Tick += (_, _) => { _hostSettle.Stop(); SaveWindowPlacement(); };
        _hostIdle.Tick += (_, _) =>
        {
            _hostIdle.Stop();
            if (!InWindow || !_hover) return;
            if (HeaderButtons.IsMouseOver) _hostIdle.Start(); // about to be clicked
            else SetHover(false);
        };
        UpdateViewTexts();
    }

    private void UpdateViewTexts()
    {
        bool full = _view == ViewModes.FullScreen;
        // Only in a window: the floating widget's header stays as it always was (its menu has "Show as").
        FullScreenButton.Visibility = InWindow ? Visibility.Visible : Visibility.Collapsed;
        FullScreenIcon.Data = Geometry.Parse(full ? ViewModes.LeaveFullScreenIcon : ViewModes.EnterFullScreenIcon);
        FullScreenButton.ToolTip = full ? Loc.T("Leave full screen (F11 or Esc)") : Loc.T("Full screen on this screen (F11)");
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

        if (view == ViewModes.Widget)
        {
            _view = view;
            _monitor = monitor;
            UpdateViewTexts();
            MoveContentToWidget();
            if (visible) Show();
            return;
        }
        if (old == ViewModes.Widget)
        {
            // Full screen from the widget, with no screen named: the one the widget is on.
            var from = IsVisible ? ScreenOf(this) : null;
            RememberWidgetPlace();
            _view = view;
            _monitor = monitor;
            UpdateViewTexts();
            MoveContentToWindow();
            Hide();
            if (visible) ShowWindow(from);
            return;
        }
        _view = view;
        _monitor = monitor;
        UpdateViewTexts();
        ApplyWindowState(null);
    }

    /// <summary>Shows the widget or the window, whichever the view is, where it was left.</summary>
    public void Reveal()
    {
        if (InWindow) ShowWindow(null);
        else if (!IsVisible) Show();
    }

    /// <summary>
    /// Shows the content without giving it the keyboard, for the hotkey: whatever is in front, a game
    /// above all, keeps it. Where it is not always on top it is still raised once, or it would come up unseen.
    /// </summary>
    public void RevealQuietly()
    {
        if (InWindow && _host == null) MoveContentToWindow(); // closed for good meanwhile
        Window w = InWindow ? _host! : this;
        if (InWindow)
        {
            _host!.Quiet = true;
            try { Reveal(); }
            finally { _host.Quiet = false; }
        }
        else
        {
            bool activates = ShowActivated;
            ShowActivated = false;
            try { Reveal(); }
            finally { ShowActivated = activates; }
        }
        if (_topmost) return;
        w.Topmost = true;
        w.Topmost = false;
    }

    public void Conceal()
    {
        FlushWindowSave();
        if (InWindow) _host?.Hide();
        else Hide();
    }

    /// <summary>Device name of the screen the content is on, or "" when it is not shown.</summary>
    public string CurrentScreen()
    {
        Window w = InWindow && _host != null ? _host : this;
        return w.IsVisible ? ScreenOf(w)?.DeviceName ?? "" : "";
    }

    /// <summary>Screens were added, removed or changed: a full-screen view goes (back) to its screen.</summary>
    public void ScreensChanged()
    {
        if (_view == ViewModes.FullScreen) ApplyWindowState(null);
    }

    private static Forms.Screen? ScreenOf(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        return hwnd == IntPtr.Zero ? null : Forms.Screen.FromHandle(hwnd);
    }

    private void ToggleFullScreen()
    {
        if (_view == ViewModes.FullScreen) ViewRequested?.Invoke(_viewBeforeFullScreen, _monitor);
        else ViewRequested?.Invoke(ViewModes.FullScreen, CurrentScreen());
    }

    // ===== Moving the content =====
    private Panel[] Sections => _psuSummary == null
        ? new Panel[] { WiresSection, TempsSection, GpuSection, GraphSection, FaultsSection }
        : new Panel[] { WiresSection, TempsSection, GpuSection, GraphSection, FaultsSection, _psuSummary, _psuFirst!, _psuSecond! };

    /// <summary>Where the widget is and whether it hangs on the right half of its screen (it then grows leftwards, see KeepRightEdgeAnchored).</summary>
    private void RememberWidgetPlace()
    {
        _widgetLeft = AnchorLeft;
        _widgetTop = AnchorTop;
        _widgetWidth = Panel.Width;
        // Not shown yet: judged against the primary screen, where a first start puts it.
        var work = SystemParameters.WorkArea;
        _widgetOnRight = !double.IsNaN(Left) && Left + _widgetWidth / 2 > work.Left + work.Width / 2;
        var source = PresentationSource.FromVisual(this);
        if (!IsVisible || source?.CompositionTarget == null || double.IsNaN(Left)) return;
        var toDevice = source.CompositionTarget.TransformToDevice;
        double center = Left + ActualWidth / 2;
        var screen = Forms.Screen.FromPoint(new System.Drawing.Point((int)(center * toDevice.M11), (int)((Top + 20) * toDevice.M22)));
        _widgetOnRight = center > (screen.WorkingArea.Left + screen.WorkingArea.Width / 2.0) / toDevice.M11;
    }

    private void MoveContentToWindow()
    {
        ClearFloatingBounds();
        var host = _host ??= CreateHost();
        SetHalo(false, Colors.Black);
        Root.Children.Remove(Panel);
        host.Content = Panel;

        // No rounded card on a see-through window here: the panel is the window.
        Panel.Width = double.NaN;
        Panel.CornerRadius = default;
        Panel.BorderThickness = default;
        FlashLayer.CornerRadius = default;
        Body.Margin = default;
        Body.Flex = GraphSection;
        SetBodyZoom(1);
        SetColumns();
        Body.Fill = true;
        foreach (var s in Sections) s.Children[0].Visibility = Visibility.Collapsed; // the layout draws its own lines between panels
        SetHover(false);
        StepShift();
    }

    private ScrollViewer? _floatingScroll;

    /// <summary>Only cards that request it get a scrollable floating surface on small screens.</summary>
    protected void SetFloatingBounds(double width, double height)
    {
        if (InWindow) return;
        if (_floatingScroll == null)
        {
            var content = Panel.Child;
            Panel.Child = null;
            _floatingScroll = new ScrollViewer
            {
                Content = content,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Focusable = false,
                Padding = new Thickness(0),
            };
            _floatingScroll.SetResourceReference(StyleProperty, "CardScrollViewer");
            Panel.Child = _floatingScroll;
        }
        _floatingScroll.HorizontalScrollBarVisibility = Panel.Width > width
            ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        ((FrameworkElement)_floatingScroll.Content).MaxWidth =
            Math.Max(1, Panel.Width - Panel.BorderThickness.Left - Panel.BorderThickness.Right);
        Panel.MaxWidth = Math.Max(1, width);
        Panel.MaxHeight = Math.Max(1, height);
    }

    private void ClearFloatingBounds()
    {
        if (_floatingScroll == null) return;
        var content = (FrameworkElement)_floatingScroll.Content;
        content.MaxWidth = double.PositiveInfinity;
        _floatingScroll.Content = null;
        Panel.Child = content;
        _floatingScroll = null;
        Panel.MaxWidth = Panel.MaxHeight = double.PositiveInfinity;
    }

    private void MoveContentToWidget()
    {
        if (ReferenceEquals(Panel.Parent, Root)) return;
        _hostSettle.Stop();
        _hostIdle.Stop();
        SetHalo(false, Colors.Black); // one made for a see-through full screen has that layout's margins
        if (_host != null)
        {
            _host.Hide();
            _host.Content = null;
        }

        Body.Fill = false;
        Body.Shift = default;
        Body.Margin = new Thickness(14, 12, 14, 12);
        Body.NarrowColumnWidth = 0;
        SetBodyZoom(_textScale);
        Panel.Width = ColumnFlow.WidgetWidth(_expanded, _textScale);
        Panel.CornerRadius = new CornerRadius(12);
        Panel.BorderThickness = new Thickness(1);
        FlashLayer.CornerRadius = new CornerRadius(12);
        foreach (var s in Sections) s.Children[0].Visibility = Visibility.Visible;
        Root.Children.Add(Panel);

        // Where it was; a widget on the right half of its screen keeps its right edge if the layout changed meanwhile.
        if (!double.IsNaN(_widgetLeft))
        {
            _shiftX = _shiftY = 0;
            Left = _widgetLeft + (_widgetOnRight ? _widgetWidth - Panel.Width : 0);
            Top = _widgetTop;
            Moved?.Invoke();
        }
        // The outline of a see-through widget was taken away for the window: it is made again.
        _appliedAlpha = -1;
        SetHover(false);
        _host?.SetSeeThrough(false);
    }

    private PanelWindow CreateHost()
    {
        var host = new PanelWindow { Topmost = _topmost, Title = Title };
        host.MouseEnter += (_, e) => { _hostPointer = e.GetPosition(host); HostPointerMoved(); };
        host.MouseMove += (_, e) =>
        {
            // WPF also reports a "move" whenever the content under a resting pointer changes: only a real one counts.
            var at = e.GetPosition(host);
            if (at == _hostPointer) return;
            _hostPointer = at;
            HostPointerMoved();
        };
        host.MouseLeave += (_, _) => { _hostIdle.Stop(); SetHover(false); };
        host.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) ExpandToggleRequested?.Invoke(); };
        host.MouseRightButtonUp += (_, _) => MenuRequested?.Invoke();
        host.KeyDown += (_, e) =>
        {
            bool toggle = e.Key == Key.F11 || (e.Key == Key.Escape && _view == ViewModes.FullScreen);
            if (!toggle) return;
            if (!e.IsRepeat) ToggleFullScreen(); // a key held down switches once
            e.Handled = true;
        };
        // F11 and Esc only reach a window that holds the keyboard, and one that was shown behind
        // another app and clicked later may hold nothing: it takes the keyboard when it comes to the front.
        void TakeKeys() { if (host.IsActive && !host.IsKeyboardFocusWithin) Keyboard.Focus(host); }
        host.Activated += (_, _) => Dispatcher.BeginInvoke(TakeKeys, DispatcherPriority.Input);
        host.PreviewMouseDown += (_, _) => TakeKeys();
        host.HiddenByUser += () => HiddenByUser?.Invoke();
        host.LocationChanged += (_, _) => QueueWindowSave();
        host.SizeChanged += (_, _) => QueueWindowSave();
        host.StateChanged += (_, _) => OnWindowStateChanged();
        host.Closed += (_, _) =>
        {
            // Closed for good, by something other than the user: the content is let go, and a new window is made when it is next shown.
            if (!ReferenceEquals(_host, host)) return;
            _hostSettle.Stop();
            host.Content = null;
            _host = null;
            _hostPlaced = false;
        };
        TopmostKeeper.RegisterWidget(host);
        if (_topmost) TopmostKeeper.Register(host);
        return host;
    }

    // ===== The window: placement, full screen =====
    /// <summary><paramref name="fullScreenOn"/>: the screen to use for full screen when none is named.</summary>
    private void ShowWindow(Forms.Screen? fullScreenOn)
    {
        if (!InWindow) return;
        if (_host == null) MoveContentToWindow(); // the window was closed for good meanwhile
        var host = _host!;
        if (!host.IsVisible)
        {
            if (!_hostPlaced) PlaceHost();
            _hostPlaced = true;
            host.Reveal();
        }
        // Also right after showing it: a window closed while it was minimized comes back minimized.
        if (host.WindowState == WindowState.Minimized)
        {
            _applyingState = true;
            try { host.Restore(); }
            finally { _applyingState = false; }
        }
        ApplyWindowState(fullScreenOn);
    }

    /// <summary>First showing: the saved size and place, or the middle of the primary screen.</summary>
    private void PlaceHost()
    {
        var host = _host!;
        var work = SystemParameters.WorkArea;
        host.Width = Math.Min(Saved.Width, Math.Max(Settings.MinWindowWidth, work.Width));
        host.Height = Math.Min(Saved.Height, Math.Max(Settings.MinWindowHeight, work.Height));

        double left = Saved.Left ?? double.NaN, top = Saved.Top ?? double.NaN;
        // Where it was only if a hand's width of its title bar is still on the screens (they may have changed since); else the middle.
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double vr = vl + SystemParameters.VirtualScreenWidth, vb = vt + SystemParameters.VirtualScreenHeight;
        bool reachable = left + host.Width - 120 > vl && left + 120 < vr && top >= vt - 8 && top + 40 < vb; // false for NaN
        if (!reachable)
        {
            left = work.Left + (work.Width - host.Width) / 2;
            top = work.Top + (work.Height - host.Height) / 2;
        }
        host.Left = left;
        host.Top = top;
        if (_view == ViewModes.Window) { if (Saved.Maximized) host.WindowState = WindowState.Maximized; }
        else host.StartsFullScreen(Saved.Maximized);
    }

    private static Forms.Screen? FindScreen(string deviceName) =>
        string.IsNullOrEmpty(deviceName) ? null : Forms.Screen.AllScreens.FirstOrDefault(sc => sc.DeviceName == deviceName);

    /// <summary>
    /// Puts the shown window into the state the view asks for. While the screen chosen for full screen
    /// is not connected, the content waits in a normal window instead of covering some other screen.
    /// </summary>
    private void ApplyWindowState(Forms.Screen? fallback)
    {
        if (_host is not PanelWindow host || !host.IsVisible || !InWindow) return;
        _applyingState = true;
        try
        {
            var target = FindScreen(_monitor);
            bool full = _view == ViewModes.FullScreen && (_monitor.Length == 0 || target != null);
            if (!full) host.SetSeeThrough(false); // solid before the title bar comes back
            host.SetFullScreen(full, target ?? fallback);
        }
        finally
        {
            _applyingState = false;
        }
        RefreshAlpha(); // see-through only while it covers a screen
    }

    /// <summary>Windows changed the state (Win+Down on the full-screen window): follow it, so the view and the window agree.</summary>
    private void OnWindowStateChanged()
    {
        // A hidden window that changes state is not the user leaving full screen.
        if (_host is not PanelWindow host || !InWindow || !host.IsVisible) return;
        if (!_applyingState && _view == ViewModes.FullScreen && host.IsFullScreen && host.WindowState == WindowState.Normal)
            Dispatcher.BeginInvoke(() => { if (_view == ViewModes.FullScreen) ViewRequested?.Invoke(ViewModes.Window, _monitor); });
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
        if (_view != ViewModes.Window) return;
        _hostSettle.Stop();
        _hostSettle.Start();
    }

    /// <summary>Remembers where the window is. Only its normal place and size: full screen and maximized keep the last ones.</summary>
    private void SaveWindowPlacement()
    {
        if (_host is not PanelWindow { IsVisible: true, IsFullScreen: false } host || _view != ViewModes.Window) return;
        var before = Saved;
        if (host.WindowState == WindowState.Maximized) Saved = Saved with { Maximized = true };
        else if (host.WindowState == WindowState.Normal && !double.IsNaN(host.Left) && !double.IsNaN(host.Top))
            Saved = new Placement(host.Left, host.Top, host.ActualWidth, host.ActualHeight, false);
        if (Saved != before) WindowMoved?.Invoke(Saved);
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
        HeaderButtons.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        HeaderButtons.Opacity = on ? 1 : 0;
        // The other widgets first: the panel colour is shared, and this one's answer is the one the mouse just gave.
        foreach (var w in OpenWidgets)
            if (!ReferenceEquals(w, this)) w.RefreshAlpha();
        ApplyAlpha((on || OtherHovered) && _opaqueOnHover ? 1 : RestOpacity);
        UpdateDim();
    }
}
