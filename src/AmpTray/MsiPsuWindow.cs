using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using AmpTray.Psu;

namespace AmpTray;

/// <summary>A PSU card in the same widget/view shell as the GPU and WireView cards.</summary>
internal sealed class MsiPsuWindow : WidgetWindow
{
    private readonly MsiPsuSettings _settings;
    private bool _closing, _fitting, _moving, _fitQueued, _closedByUser;
    internal event Action? HideRequested;
    internal event Action? PositionSaved;

    internal MsiPsuWindow(MsiPsuSettings settings)
    {
        _settings = settings;
        Title = "AmpTray — MSI PSU";
        ShowActivated = false;
        UseOwnColours();
        ConfigureMsiPsu(settings);
        var area = SystemParameters.WorkArea;
        Left = settings.Left ?? area.Left + 30;
        Top = settings.Top ?? area.Top + 60;
        HiddenByUser += () => HideRequested?.Invoke();
        Closing += (_, e) =>
        {
            // Alt+F4 on a floating card hides it; application shutdown preserves the preference.
            if (_closing || !_closedByUser) return;
            _closedByUser = false;
            e.Cancel = true;
            SavePosition();
            HideRequested?.Invoke();
        };
        LocationChanged += (_, _) => QueueFit();
        SizeChanged += (_, _) => QueueFit();
        Loaded += (_, _) => QueueFit();
        SourceInitialized += (_, _) =>
        {
            (PresentationSource.FromVisual(this) as HwndSource)?.AddHook(WatchMove);
            if (settings.Left is double x && settings.Top is double y)
                Native.SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero,
                    (int)Math.Clamp(x, int.MinValue, int.MaxValue), (int)Math.Clamp(y, int.MinValue, int.MaxValue),
                    0, 0, 0x1 | 0x4 | 0x10);
        };
        Moved += SavePosition;
        WindowMoved += p =>
        {
            settings.WindowLeft = p.Left;
            settings.WindowTop = p.Top;
            settings.WindowWidth = p.Width;
            settings.WindowHeight = p.Height;
            settings.WindowMaximized = p.Maximized;
            PositionSaved?.Invoke();
        };
        Saved = new(settings.WindowLeft, settings.WindowTop, settings.WindowWidth, settings.WindowHeight, settings.WindowMaximized);
    }

    internal void ApplyLook(bool locked, bool fps)
    {
        var look = _settings.Look;
        SetTopmost(look.Topmost);
        SetClickThrough(locked);
        SetOpacity(look.Opacity, look.OpaqueOnHover);
        SetTextScale(look.TextScale, 1);
        SetScreenCare(look.PixelShift, look.DimWhenIdle);
        SetExpanded(_settings.Expanded);
        SetTopBar(look.ShowGpuTemp, fps);
        ConfigureMsiPsu(_settings);
        SetView(_settings.View, _settings.FullScreenMonitor);
        RefreshTheme();
    }

    private IntPtr WatchMove(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0231) _moving = true;
        if (message == 0x0232) { _moving = false; QueueFit(); }
        if (message == 0x02E0) QueueFit();
        if (message == 0x0112 && ((long)wParam & 0xFFF0) == 0xF060)
        {
            _closedByUser = true;
            Dispatcher.BeginInvoke(() => _closedByUser = false, DispatcherPriority.Background);
        }
        return IntPtr.Zero;
    }

    internal void QueueFit()
    {
        ScreensChanged();
        if (_settings.View != Ui.ViewModes.Widget || _moving || _fitting || _closing || _fitQueued || !IsLoaded || !IsVisible) return;
        _fitQueued = true;
        Dispatcher.BeginInvoke(() => { _fitQueued = false; FitToScreen(); }, DispatcherPriority.Loaded);
    }

    private void FitToScreen()
    {
        if (_settings.View != Ui.ViewModes.Widget || _moving || _fitting || _closing || !IsVisible) return;
        if (PresentationSource.FromVisual(this)?.CompositionTarget is not { } target) return;
        _fitting = true;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var area = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
            var scale = target.TransformToDevice;
            SetFloatingBounds(area.Width / scale.M11, area.Height / scale.M22);
            UpdateLayout();
            if (GetWindowRect(hwnd, out var rect))
            {
                var shift = new Vector((Left - AnchorLeft) * scale.M11, (Top - AnchorTop) * scale.M22);
                var position = FitPosition(new Rect(rect.L - shift.X, rect.T - shift.Y, rect.R - rect.L, rect.B - rect.T),
                    new Rect(area.Left, area.Top, area.Width, area.Height));
                position += shift;
                if (position.X != rect.L || position.Y != rect.T)
                    Native.SetWindowPos(hwnd, IntPtr.Zero, (int)Math.Round(position.X), (int)Math.Round(position.Y),
                        0, 0, 0x1 | 0x4 | 0x10);
                RefreshPixelShift();
            }
            SavePosition();
        }
        finally { _fitting = false; }
    }

    protected override Vector ConstrainPixelShift(Vector shift)
    {
        if (PresentationSource.FromVisual(this)?.CompositionTarget is not { } target) return shift;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!GetWindowRect(hwnd, out var rect)) return shift;
        var scale = target.TransformToDevice;
        var area = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
        var anchor = new Rect(rect.L - (Left - AnchorLeft) * scale.M11,
            rect.T - (Top - AnchorTop) * scale.M22, rect.R - rect.L, rect.B - rect.T);
        var fitted = FitShift(anchor, new Rect(area.Left, area.Top, area.Width, area.Height),
            new Vector(shift.X * scale.M11, shift.Y * scale.M22));
        return new Vector(fitted.X / scale.M11, fitted.Y / scale.M22);
    }

    // Limit the temporary orbit, never the anchor. A display/layout change is fitted separately.
    internal static Vector FitShift(Rect anchor, Rect area, Vector shift) => new(
        Math.Clamp(shift.X, Math.Min(0, area.Left - anchor.Left), Math.Max(0, area.Right - anchor.Right)),
        Math.Clamp(shift.Y, Math.Min(0, area.Top - anchor.Top), Math.Max(0, area.Bottom - anchor.Bottom)));

    private void SavePosition()
    {
        if (_settings.View != Ui.ViewModes.Widget || !IsLoaded || WindowState != WindowState.Normal) return;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget == null || !GetWindowRect(new WindowInteropHelper(this).Handle, out var rect)) return;
        // Screen care moves around the saved anchor; never save the temporary pixel shift.
        var scale = source.CompositionTarget.TransformToDevice;
        double left = rect.L - (Left - AnchorLeft) * scale.M11;
        double top = rect.T - (Top - AnchorTop) * scale.M22;
        if (_settings.Left == left && _settings.Top == top) return;
        _settings.Left = left;
        _settings.Top = top;
        PositionSaved?.Invoke();
    }

    internal static Point FitPosition(Rect bounds, Rect workArea) => new(
        Math.Clamp(bounds.Left, workArea.Left, Math.Max(workArea.Left, workArea.Right - bounds.Width)),
        Math.Clamp(bounds.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - bounds.Height)));

    internal void Reveal(bool restore)
    {
        if (!ViewVisible || restore) RevealQuietly(); // the common view engine restores minimized window hosts
        QueueFit();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out Native.RECT rect);

    internal void CloseForDisable()
    {
        SavePosition();
        _closing = true;
        CloseViews();
    }

    internal void Update(MsiPsuState state) => ShowMsiPsu(state);
}
