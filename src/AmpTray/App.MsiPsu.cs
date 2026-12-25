using System;
using System.Collections.Generic;
using System.Linq;
using AmpTray.Platform;
using AmpTray.Psu;
using AmpTray.Service;
using AmpTray.Logging;
using System.Windows.Threading;

namespace AmpTray;

public partial class App : IMsiPsuSettingsHost
{
    // Internal injection seam used by the VM harness; no command-line or environment bypass of consent.
    internal static Func<IMsiPsuAccess> MsiPsuAccessFactory { get; set; } = () => new WindowsMsiPsuAccess();
    private IMsiPsuAccess? _msiPsuAccess;
    private MsiPsuMonitor? _msiPsuMonitor;
    private MsiPsuWindow? _msiPsuWindow;
    private System.Windows.Forms.ToolStripMenuItem? _psuShowItem, _mainShowItem;
    private System.Windows.Forms.ContextMenuStrip? _psuMenu;
    private readonly MsiPsuProtection _psuProtection = new();
    private DispatcherTimer? _psuTimer;
    private bool _psuCanRun, _psuFromService;
    private MsiPsuState _psuServiceState = new(false, null, "");
    // The service's publication is read on a thread of its own; this thread only judges and shows it.
    private readonly LatestValue<MsiPsuServiceFeed?> _psuFeedReader = new(MsiPsuServiceFeed.Load, "PSU feed");
    private UiPost? _psuFeedArrived, _psuServiceAnswered;
    private readonly PsuOwnership _psuOwner = ServiceManager.NewPsuOwnership();
    /// <summary>Test rigs only: stands in for the rule of who reads the PSU (true: the service).</summary>
    internal static Func<bool>? PsuServiceRunning { get; set; }

    public IReadOnlyList<MsiPsuDevice> DiscoverMsiPsus() =>
        (_msiPsuAccess ??= MsiPsuAccessFactory()).Discover();
    public MsiPsuState MsiPsuState => !_psuCanRun ? new(false, null, "")
        : _psuFromService ? _psuServiceState : _msiPsuMonitor?.State ?? new(false, null, "");

    /// <summary>
    /// Who reads the PSU, and what it says now. <paramref name="tick"/>: called by the timer, which
    /// asks for a fresh read of the service's publication and leaves showing it to its arrival
    /// (<see cref="ShowPsuFeed"/>, a moment later). Otherwise, and when a read is still running from an
    /// earlier tick (a slow or blocked file), what there is is judged at once, so that settings that
    /// changed take effect now and an unrefreshed publication ages into "waiting".
    /// </summary>
    private void RefreshPsuMonitoring(bool tick = false)
    {
        if (!_psuCanRun) return;
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.UiPsu);
        // The widget opens the PSU only on the system's word, newer than its wish to, that no service
        // is there; until then, and whenever that is not known, the device is the service's.
        _psuFromService = PsuServiceRunning?.Invoke() ?? _psuOwner.ServiceReads(_settings.MsiPsu.DeviceId ?? "");
        _msiPsuMonitor?.Configure(_psuFromService ? new() : _settings.MsiPsu, _settings.PollMs);
        if (_psuFromService && _psuFeedReader.Request() && tick) return;
        ShowPsuFeed();
    }

    private void ShowPsuFeed()
    {
        if (!_psuCanRun) return;
        if (_psuFromService)
        {
            _psuFeedReader.TryGet(out var feed, out _);
            _psuServiceState = MsiPsuServiceFeed.Evaluate(feed, _settings.MsiPsu, _settings.Shutdown, _settings.PollMs, DateTime.Now);
        }
        UpdatePsuProtection();
    }

    private void UpdatePsuProtection()
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.ServicePsu, _psuFromService ? 1 : 0);
        _msiPsuWindow?.Update(MsiPsuState);
        _psuProtection.MaxGap = TimeSpan.FromSeconds(Math.Max(10, _settings.PollMs * 4 / 1000.0));
        UpdateAlerts(false, false);
        EvaluateShutdown(false, false);
    }

    private void ApplyMsiPsu()
    {
        var options = _settings.MsiPsu;
        bool present = false;
        if (options.CanMonitor)
        {
            try
            {
                foreach (var device in DiscoverMsiPsus())
                    if (string.Equals(device.Id, options.DeviceId, StringComparison.OrdinalIgnoreCase)) present = true;
            }
            catch { /* Unknown presence is not permission to expose or open the saved device. */ }
        }
        if (!options.CanMonitor || !present)
        {
            _psuCanRun = false;
            _psuOwner.Release();
            _psuTimer?.Stop();
            // Keep an accepted preference across temporary disconnection, but no worker/panel on a
            // PC where the selected PSU is absent. Discovery never opens a device.
            _settings.PsuWidgetAvailable = false;
            _msiPsuMonitor?.Configure(new MsiPsuSettings(), _settings.PollMs);
            if (_settingsWindow?.Owner != null && ReferenceEquals(_settingsWindow.Owner, _msiPsuWindow?.DialogOwner))
                _settingsWindow.Owner = null;
            _msiPsuWindow?.CloseForDisable();
            _msiPsuWindow = null;
            UpdatePsuProtection();
            return;
        }
        _psuCanRun = true;
        _settings.PsuWidgetAvailable = options.ShowPanel;
        if (_msiPsuMonitor == null)
        {
            _msiPsuMonitor = new(_msiPsuAccess ??= MsiPsuAccessFactory());
            _msiPsuMonitor.Changed += () =>
            {
                if (!Dispatcher.HasShutdownStarted)
                    Dispatcher.BeginInvoke(() =>
                    {
                        // Read current state, so a queued sample cannot resurrect a disabled panel.
                        UpdatePsuProtection();
                    });
            };
        }
        if (_psuTimer == null)
        {
            _psuTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _psuTimer.Tick += (_, _) => RefreshPsuMonitoring(tick: true);
            // Read current state when it arrives: a publication that comes in after the service stopped
            // being the reader, or after the PSU was switched off, changes nothing.
            _psuFeedArrived = new UiPost(Dispatcher, () => { if (_psuFromService) ShowPsuFeed(); });
            _psuFeedReader.Updated += _psuFeedArrived.Post;
            // An answer to "is the service running" decides who reads the PSU: act on it when it
            // arrives, not a timer tick later.
            _psuServiceAnswered = new UiPost(Dispatcher, () => RefreshPsuMonitoring());
            ServiceManager.StatusUpdated += _psuServiceAnswered.Post;
        }
        RefreshPsuMonitoring();
        _psuTimer.Start();
        if (_msiPsuWindow == null)
        {
            if (options.Left == null && _window != null && double.IsFinite(_window.Left) && double.IsFinite(_window.Top))
            {
                // Start beside the main card. Saved physical placement is restored by the card itself.
                var source = System.Windows.PresentationSource.FromVisual(_window)?.CompositionTarget;
                var scale = source?.TransformToDevice ?? System.Windows.Media.Matrix.Identity;
                options.Left = Math.Max(System.Windows.SystemParameters.VirtualScreenLeft * scale.M11,
                    (_window.Left - Ui.ColumnFlow.WidgetWidth(false, options.Look.TextScale) - 12) * scale.M11);
                options.Top = _window.Top * scale.M22;
            }
            _msiPsuWindow = new(options);
            _msiPsuWindow.HideRequested += () => SetPsuShown(false);
            _msiPsuWindow.SettingsRequested += () => OpenSettings("PSU");
            _msiPsuWindow.PositionSaved += () => _settings.Save();
            _msiPsuWindow.ExpandToggleRequested += () => { options.Expanded = !options.Expanded; ApplySettings(); };
            _msiPsuWindow.ViewRequested += (view, monitor) =>
            {
                options.View = view;
                options.FullScreenMonitor = monitor;
                ApplySettings();
            };
            _msiPsuWindow.MenuRequested += ShowPsuMenu;
            _msiPsuWindow.AcknowledgeRequested += Acknowledge;
            _msiPsuWindow.ShutdownCancelRequested += CancelPendingShutdown;
        }
        _msiPsuWindow.ApplyLook(_settings.ClickThrough, _settings.ShowFps);
        _msiPsuWindow.ShowGpu(_lastGpu, _gpuStats);
        _msiPsuWindow.Update(MsiPsuState);
        _msiPsuWindow.SetShutdownArmed(_settings.Shutdown.Enabled, ArmedRules());
        if (_alerting) _msiPsuWindow.ShowAlert(_alertMessage, _settings.FlashWidget);
        else _msiPsuWindow.HideAlert();
        _msiPsuWindow.ShowShutdownPending(_pending.OrderBy(p => p.Remaining).FirstOrDefault(), Math.Max(0, _pending.Count - 1));
        ShowMsiPsu();
    }

    private void ShowMsiPsu(bool restore = false)
    {
        if (_msiPsuWindow == null) return;
        if (_settings.MsiPsu.CanMonitor && _settings.MsiPsu.ShowPanel && _settings.Visible)
        {
            bool settingsActive = _settingsWindow?.IsActive == true;
            _msiPsuWindow.Reveal(restore);
            // Revealing a non-topmost card raises it without activation. Keep the active Settings
            // window above it, so its next switch is not covered by the card just switched on.
            if (settingsActive && _settingsWindow is { } dialog)
            {
                KeepInFront(dialog, activate: false);
                Native.SetWindowPos(new System.Windows.Interop.WindowInteropHelper(dialog).Handle,
                    dialog.Topmost ? Native.HWND_TOPMOST : IntPtr.Zero, 0, 0, 0, 0, 0x1 | 0x2 | 0x10);
            }
        }
        else
        {
            if (_settingsWindow?.Owner != null && ReferenceEquals(_settingsWindow.Owner, _msiPsuWindow.DialogOwner))
                _settingsWindow.Owner = null;
            _msiPsuWindow.Conceal();
        }
    }

    private void SetPsuShown(bool shown) { _settings.MsiPsu.ShowPanel = shown; ApplySettings(); }

    private void RefreshPsuItems()
    {
        if (_menu == null) return;
        if (_psuShowItem == null)
        {
            _mainShowItem = new();
            _mainShowItem.Click += (_, _) => { _settings.MainWidgetShown = !_settings.MainWidgetShows; ApplySettings(); };
            _psuShowItem = new();
            _psuShowItem.Click += (_, _) => SetPsuShown(!_settings.MsiPsu.ShowPanel);
            _menu.Items.Insert(1, _mainShowItem);
            _menu.Items.Insert(2, _psuShowItem);
        }
        _mainShowItem!.Text = Loc.T("Show WireView / GPU card");
        _mainShowItem.Checked = _settings.MainWidgetShows;
        _mainShowItem.Enabled = _settings.PsuWidgetAvailable || _settings.ExtraCards.Exists(c => c.Shows);
        _psuShowItem.Text = Loc.T("Show PSU card");
        _psuShowItem.Checked = _settings.MsiPsu.ShowPanel;
        _mainShowItem.Visible = _psuShowItem.Visible = _msiPsuWindow != null;
    }

    private void ShowPsuMenu()
    {
        _psuMenu?.Dispose();
        var menu = _psuMenu = new System.Windows.Forms.ContextMenuStrip();
        void Item(string label, bool selected, Action action)
        {
            var item = new System.Windows.Forms.ToolStripMenuItem(Loc.T(label)) { Checked = selected };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        var s = _settings.MsiPsu;
        Item("Expanded view", s.Expanded, () => { s.Expanded = !s.Expanded; ApplySettings(); });
        foreach (var (label, view) in new[] { ("Floating widget", Ui.ViewModes.Widget), ("Window", Ui.ViewModes.Window), ("Full screen", Ui.ViewModes.FullScreen) })
            Item(label, s.View == view, () => { s.View = view; ApplySettings(); });
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        Item("PSU settings", false, () => OpenSettings("PSU"));
        Item("Show WireView / GPU card", _settings.MainWidgetShows, () => { _settings.MainWidgetShown = !_settings.MainWidgetShows; ApplySettings(); });
        Item("Hide PSU card", false, () => SetPsuShown(false));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        Item("Exit", false, Shutdown);
        // Keep items alive through their click dispatch: Closed can precede Click.
        // The next open or application Exit disposes this menu.
        menu.Show(System.Windows.Forms.Cursor.Position);
    }

    private void CloseMsiPsu()
    {
        _psuTimer?.Stop();
        if (_psuServiceAnswered != null) ServiceManager.StatusUpdated -= _psuServiceAnswered.Post;
        _psuFeedReader.Dispose();
        _psuMenu?.Dispose();
        _psuMenu = null;
        _msiPsuMonitor?.Dispose();
        // Give cancelled overlapped I/O time to release the shared mutex before process teardown.
        // Opening a native device is not interruptible, so application Exit remains bounded.
        try { _msiPsuMonitor?.Completion.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _msiPsuWindow?.CloseForDisable();
        _msiPsuWindow = null;
    }
}
