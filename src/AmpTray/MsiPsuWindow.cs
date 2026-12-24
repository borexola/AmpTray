using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using AmpTray.Psu;

namespace AmpTray;

/// <summary>A separate, opt-in PSU panel. It never changes the default WireView widget's layout.</summary>
internal sealed class MsiPsuWindow : Window
{
    private readonly StackPanel _body = new() { Margin = new Thickness(14) };
    private readonly MsiPsuSettings _settings;
    private readonly StackPanel _readings = new();
    private readonly TextBlock _title = new() { FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _subtitle = new();
    private readonly Button _settingsButton = new() { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 8) };
    private int _row;
    private bool _closing;
    private bool _closedByUser;
    private bool _fitting;
    private bool _moving;
    private bool _fitQueued;
    internal event Action? HideRequested;
    internal event Action? SettingsRequested;
    internal event Action? PositionSaved;

    internal MsiPsuWindow(MsiPsuSettings settings)
    {
        _settings = settings;
        Title = "AmpTray — MSI PSU";
        Width = 340;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        ShowActivated = false;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        FontSize = 12;
        SetResourceReference(BackgroundProperty, "PanelSolidBrush");
        SetResourceReference(ForegroundProperty, "TextPrimary");
        _body.Children.Add(_title);
        _body.Children.Add(_subtitle);
        _settingsButton.SetResourceReference(StyleProperty, "PillButton");
        _settingsButton.Click += (_, _) => SettingsRequested?.Invoke();
        _body.Children.Add(_settingsButton);
        _body.Children.Add(_readings);
        Content = new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var area = SystemParameters.WorkArea;
        MaxHeight = area.Height;
        // Keep saved virtual-desktop coordinates, including secondary/negative-coordinate monitors.
        // Once the HWND has its actual monitor and DPI, constrain it to that monitor's work area.
        Left = settings.Left ?? area.Left + 30;
        Top = settings.Top ?? area.Top + 60;
        Closing += (_, e) =>
        {
            if (_closing || !_closedByUser) return;
            _closedByUser = false;
            e.Cancel = true;
            SavePosition();
            HideRequested?.Invoke();
        };
        LocationChanged += (_, _) => QueueFit();
        SizeChanged += (_, _) => QueueFit();
        StateChanged += (_, _) => QueueFit();
        Loaded += (_, _) => QueueFit();
        SourceInitialized += (_, _) =>
        {
            (PresentationSource.FromVisual(this) as HwndSource)?.AddHook(WatchClose);
            // Restore persisted physical screen coordinates before layout chooses the monitor/DPI.
            // WPF Left/Top are scaled for this HWND and cannot identify a mixed-DPI desktop position
            // reliably when a new HWND starts with the primary monitor's scale.
            if (settings.Left is double x && settings.Top is double y)
                Native.SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero,
                    (int)Math.Clamp(x, int.MinValue, int.MaxValue), (int)Math.Clamp(y, int.MinValue, int.MaxValue),
                    0, 0, 0x1 | 0x4 | 0x10);
        };
    }

    private IntPtr WatchClose(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0231) _moving = true; // WM_ENTERSIZEMOVE
        if (message == 0x0232) { _moving = false; QueueFit(); } // WM_EXITSIZEMOVE
        if (message == 0x02E0) QueueFit(); // WM_DPICHANGED; use the final DPI/layout, after this message
        // Only a user's title-bar close/Alt+F4 means "hide panel". Application Exit must preserve the preference.
        if (message == 0x0112 && ((long)wParam & 0xFFF0) == 0xF060)
        {
            _closedByUser = true;
            Dispatcher.BeginInvoke(() => _closedByUser = false, System.Windows.Threading.DispatcherPriority.Background);
        }
        return IntPtr.Zero;
    }

    internal void QueueFit()
    {
        if (_moving || _fitting || _closing || _fitQueued || !IsLoaded || !IsVisible || WindowState != WindowState.Normal) return;
        _fitQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _fitQueued = false;
            FitToScreen();
        }, DispatcherPriority.Loaded);
    }

    private void FitToScreen()
    {
        if (_moving || _fitting || _closing || !IsVisible || WindowState != WindowState.Normal) return;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget == null) return;
        _fitting = true;
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var area = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
            var transform = source.CompositionTarget.TransformFromDevice;
            MaxHeight = area.Height * transform.M22;
            MaxWidth = area.Width * transform.M11;
            UpdateLayout();
            // Move in physical coordinates. Scaling desktop origins as though they were local
            // distances is incorrect on mixed-DPI displays.
            if (GetWindowRect(hwnd, out var rect))
            {
                var position = FitPosition(new Rect(rect.L, rect.T, rect.R - rect.L, rect.B - rect.T),
                    new Rect(area.Left, area.Top, area.Width, area.Height));
                if (position.X != rect.L || position.Y != rect.T)
                    Native.SetWindowPos(hwnd, IntPtr.Zero, (int)position.X, (int)position.Y, 0, 0, 0x1 | 0x4 | 0x10);
            }
            SavePosition();
        }
        finally { _fitting = false; }
    }

    private void SavePosition()
    {
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        if (!GetWindowRect(new WindowInteropHelper(this).Handle, out var rect)) return;
        if (_settings.Left == rect.L && _settings.Top == rect.T) return;
        _settings.Left = rect.L;
        _settings.Top = rect.T;
        PositionSaved?.Invoke();
    }

    internal static Point FitPosition(Rect bounds, Rect workArea) => new(
        Math.Clamp(bounds.Left, workArea.Left, Math.Max(workArea.Left, workArea.Right - bounds.Width)),
        Math.Clamp(bounds.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - bounds.Height)));

    internal void Reveal(bool restore)
    {
        if (!IsVisible) { Show(); restore = true; }
        if (restore && WindowState == WindowState.Minimized)
            ShowWindow(new WindowInteropHelper(this).Handle, 4); // SW_SHOWNOACTIVATE
        QueueFit();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out Native.RECT rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    internal void CloseForDisable()
    {
        _closing = true;
        SavePosition();
        Close();
    }

    internal void Update(MsiPsuState state)
    {
        _row = 0;
        _title.Text = "MSI MPG Ai1300TS PCIE5";
        _subtitle.Text = Loc.T("Experimental • read-only");
        _settingsButton.Content = Loc.T("PSU settings");
        var sample = state.Sample;
        if (sample == null) Add(Loc.T(state.Status));
        if (_settings.ShowSummary)
        {
            Add(Loc.T("Whole PSU"), true);
            Add(Loc.T("Output") + ": " + Value(sample?.OutputPowerW, "0.0", "W") + "   " +
                Loc.T("Efficiency") + ": " + Value(sample?.EfficiencyPercent, "0.0", "%"));
            Add(Loc.T("Internal temperature") + ": " + Value(sample?.TemperatureC, "0.0", "°C"));
            Add(Loc.T("Fan") + ": " + Value(sample?.FanRpm, "0", "RPM"));
            Add("+12 V: " + Value(sample?.Voltage12V, "0.000", "V") + "   +5 V: " + Value(sample?.Voltage5V, "0.000", "V"));
            Add("+3.3 V: " + Value(sample?.Voltage3V3, "0.000", "V"));
        }
        if (_settings.ShowConnector1) Connector(Loc.T("Connector 1 — PSU-side currents"), sample?.Connector1Amps);
        if (_settings.ShowConnector2) Connector(Loc.T("Connector 2 — PSU-side currents"), sample?.Connector2Amps);
        Add(Loc.T("No connector temperature or per-pin voltage sensors."));
        while (_readings.Children.Count > _row) _readings.Children.RemoveAt(_readings.Children.Count - 1);
    }

    private void Connector(string title, IReadOnlyList<double>? amps)
    {
        Add(title, true);
        for (int i = 0; i < 6; i++)
            Add(Loc.F("Pin {0}", i + 1) + "     " + Value(amps?[i], "0.000", "A"));
    }

    private void Add(string text, bool header = false)
    {
        if (_row == _readings.Children.Count)
            _readings.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap });
        var t = (TextBlock)_readings.Children[_row++];
        t.Text = text;
        t.Margin = new Thickness(0, header ? 9 : 2, 0, 0);
        t.FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private static string Value(double? value, string format, string unit) =>
        value is double v && double.IsFinite(v) ? v.ToString(format, CultureInfo.CurrentCulture) + " " + unit : Loc.T("n/a");
}
