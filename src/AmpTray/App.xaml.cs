using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AmpTray.Logging;
using Microsoft.Win32;
using AmpTray.Device;
using AmpTray.Gpu;
using AmpTray.Service;
using Forms = System.Windows.Forms;
using WpfBrush = System.Windows.Media.SolidColorBrush;

namespace AmpTray;

public partial class App : System.Windows.Application, ISettingsHost
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "AmpTray";

    private Mutex? _singleInstance;
    private EventWaitHandle? _showSignal;
    private Settings _settings = new();
    private WidgetWindow? _window;
    private SettingsWindow? _settingsWindow;
    private DevicePoller? _poller;
    private GpuPoller? _gpu;
    private readonly DataLogger _logger = new();
    private readonly PowerHistory _history = new();
    private readonly PowerHistory _gpuHistory = new();
    private readonly SessionStats _stats = new();
    private readonly GpuStats _gpuStats = new();
    private readonly FaultAlert _alert = new();
    private Ui.HotkeyController? _hotkey;

    private Forms.NotifyIcon? _tray;
    private Forms.ContextMenuStrip? _menu;
    private Forms.ToolStripMenuItem? _showItem, _expandedItem, _topmostItem, _clickThroughItem, _logItem, _ackItem, _clearFaultsItem;
    private Forms.ToolStripMenuItem? _wiresItem, _tempsItem, _graphItem, _faultsItem, _gpuItem, _themeMenu;
    private Forms.ToolStripMenuItem? _panelsMenu, _viewMenu, _openLogItem, _settingsItem, _exitItem, _updateItem;
    private UpdateInfo? _update;

    private string? _port;
    private SensorSnapshot? _last;
    private GpuSnapshot? _lastGpu;
    private readonly AlertTracker _alerts = new();
    private readonly AlertMonitor _customAlerts = new();
    private IReadOnlyList<ActiveAlert> _raised = Array.Empty<ActiveAlert>();
    private ushort _faultStatus;
    private bool _alerting, _testing;
    private bool _canClear, _clearSent;
    private string _alertMessage = "";
    private DispatcherTimer? _testTimer, _fpsTimer;
    private readonly ShutdownMonitor _shutdown = new();
    private readonly System.Collections.Generic.HashSet<ShutdownRule> _notifiedPending = new();
    private System.Collections.Generic.IReadOnlyList<PendingRule> _pending = Array.Empty<PendingRule>();
    private ShutdownCountdownWindow? _countdown;
    private ShutdownRule? _countdownRule;
    private bool _shutdownIssued, _mutexWarned, _deferredToService;
    private DateTime _shutdownRetryNotBefore = DateTime.MinValue;
    private Forms.ToolStripMenuItem? _armItem, _cancelShutdownItem;
    private string _iconKey = "";
    private IntPtr _iconHandle;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Second launch: ask the running instance to show its widget, then leave.
        _singleInstance = new Mutex(true, @"Local\AmpTray.SingleInstance", out bool isFirst);
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AmpTray.Show");
        if (!isFirst)
        {
            _showSignal.Set();
            Shutdown();
            return;
        }
        new Thread(() =>
        {
            try
            {
                while (_showSignal.WaitOne())
                    Dispatcher.BeginInvoke(() => { SetVisible(true); _window?.BringToFront(); });
            }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true, Name = "Show signal" }.Start();

        // A crash on any thread: log it, record it, and let a fresh copy take over (see CrashRecovery).
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => CrashRecovery.Handle(ex.ExceptionObject as Exception, "background", ReleaseSingleInstance);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, ex) => { ex.SetObserved(); LogError(ex.Exception, "task"); };
        Platform.WindowsPlatform.RegisterRestart(CrashRecovery.RecoveredSwitch);

        bool recovered = e.Args.Contains(CrashRecovery.RecoveredSwitch, StringComparer.OrdinalIgnoreCase);
        AppLog.Info("app", recovered ? "recovered" : "started", recovered ? "AmpTray restarted after a crash" : "AmpTray started",
            ("version", UpdateChecker.Display(UpdateChecker.Current)), ("args", string.Join(" ", e.Args)));
        try
        {
            StartUp(e);
        }
        catch (Exception ex)
        {
            // Startup must either fully succeed or visibly fail; a half-started tray process would be a mystery.
            AppLog.Error("app", "start-failed", "AmpTray could not start", ex);
            MessageBox.Show(Loc.T("AmpTray could not start:") + $"\n\n{ex.Message}\n\n" + Loc.F("Details are in {0}", AppLog.WidgetLogPath),
                "AmpTray", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        if (recovered && _settings.Notify)
            _tray?.ShowBalloonTip(6000, "AmpTray", Loc.T("The widget restarted after a crash. Details are in Settings → Logs."), Forms.ToolTipIcon.Info);
        // A bug in one update must not take the whole widget down: log it and carry on. Should the UI
        // thread keep failing, that is a crash loop in disguise: restart instead of flooding the log.
        DispatcherUnhandledException += (_, ex) =>
        {
            ex.Handled = true;
            _uiFailures.Enqueue(DateTime.UtcNow);
            while (_uiFailures.Count > 0 && DateTime.UtcNow - _uiFailures.Peek() > TimeSpan.FromMinutes(1)) _uiFailures.Dequeue();
            if (_uiFailures.Count < 5)
            {
                LogError(ex.Exception, "ui");
                return;
            }
            if (CrashRecovery.Handle(ex.Exception, "ui-loop", ReleaseSingleInstance)) Environment.Exit(1);
        };
    }

    private readonly System.Collections.Generic.Queue<DateTime> _uiFailures = new();

    /// <summary>Lets a replacement copy start while this one is still going down.</summary>
    public void ReleaseSingleInstance()
    {
        try { _singleInstance?.ReleaseMutex(); } catch (ApplicationException) { }
        try { _singleInstance?.Dispose(); } catch (ObjectDisposedException) { }
        try { _showSignal?.Dispose(); } catch (ObjectDisposedException) { }
        _singleInstance = null;
        _showSignal = null;
    }

    private void StartUp(StartupEventArgs e)
    {
        _settings = Settings.Load();
        // The floating widget always starts compact (expanded is a per-session view); a window or a
        // full-screen panel comes back the way it was left.
        if (_settings.View == Ui.ViewModes.Widget) _settings.Expanded = false;
        ApplyInstallerLanguage(_settings);
        if (!_settings.StartupConfigured)
        {
            // Start with Windows is on by default; Settings → Window turns it off.
            // Never replace an entry that already exists (e.g. the installed copy's, when a portable copy runs).
            try { if (!StartupEnabled) StartupEnabled = true; } catch { }
            _settings.StartupConfigured = true;
            _settings.Save();
        }
        Theme.Apply(Theme.Resolve(_settings));
        Loc.Apply(_settings.Language);
        Loc.Changed += OnLanguageChanged;

        _window = new WidgetWindow();
        _window.MenuRequested += () => _menu?.Show(Forms.Cursor.Position);
        _window.Moved += SavePosition;
        _window.Saved = new WidgetWindow.Placement(_settings.WindowLeft, _settings.WindowTop, _settings.WindowWidth, _settings.WindowHeight, _settings.WindowMaximized);
        _window.WindowMoved += p =>
        {
            _settings.WindowLeft = p.Left;
            _settings.WindowTop = p.Top;
            _settings.WindowWidth = p.Width;
            _settings.WindowHeight = p.Height;
            _settings.WindowMaximized = p.Maximized;
            _settings.Save();
        };
        _window.ViewRequested += SetView;
        _window.HiddenByUser += () => { _settings.Visible = false; _settings.Save(); RefreshMenu(); };
        _window.ExpandToggleRequested += () => { _settings.Expanded = !_settings.Expanded; ApplySettings(); };
        _window.SettingsRequested += OpenSettings;
        _window.AcknowledgeRequested += Acknowledge;
        _window.ClearFaultsRequested += ClearDeviceFaults;
        _window.ShutdownCancelRequested += CancelPendingShutdown;
        _window.UpdateDownloadRequested += OpenUpdatePage;
        _window.UpdateDismissed += () => { _update = null; RefreshMenu(); };
        _window.ResetStatsRequested += () =>
        {
            _stats.Reset();
            _gpuStats.Reset();
            if (_last != null) _window.ShowSample(_last, _port ?? "?", _stats);
            if (_lastGpu != null) _window.ShowGpu(_lastGpu, _gpuStats);
        };
        PlaceWindow();

        _hotkey = new Ui.HotkeyController(new Platform.WindowsHotkey(), windows: true,
            () => _settings.ToggleHotkey, v => { _settings.ToggleHotkey = v; _settings.Save(); }, run => Dispatcher.BeginInvoke(run));
        _hotkey.Pressed += ToggleByHotkey;

        BuildTray();

        _poller = new DevicePoller(_settings.PollMs);
        _poller.ConnectionChanged += port => Dispatcher.BeginInvoke(() => OnConnectionChanged(port));
        _poller.Sample += s => Dispatcher.BeginInvoke(() => OnSample(s));
        _poller.ClearFaultsDone += r => Dispatcher.BeginInvoke(() => OnClearFaultsDone(r));

        _gpu = new GpuPoller(_settings.PollMs, _settings.GpuIndex);
        _gpu.Sample += g => Dispatcher.BeginInvoke(() => OnGpuSample(g));

        // Sleep/resume and clock changes make elapsed wall-clock time meaningless for the shutdown rules.
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.TimeChanged += OnTimeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        ApplySettings();
        if (_settings.Visible) _window.Reveal();
        _ = _hotkey.StartAsync();
        _poller.Start();
        _gpu.Start();
        if (_settings.CheckUpdates) _ = CheckForUpdatesAsync();

        // FPS comes from the background service's fps.json; show the foreground process, else the busiest one.
        _fpsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(250, _settings.PollMs)) };
        _fpsTimer.Tick += (_, _) => UpdateFps();
        _fpsTimer.Start();

        // Startup allocations (XAML parsing, JIT, first samples) are done after a few seconds: hand the pages back.
        var trim = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        trim.Tick += (_, _) => { trim.Stop(); Native.TrimMemory(); };
        trim.Start();

        // Optional switches: /settings[:Page] opens the settings window, /test-alert fires the 5 s test alert.
        var settingsArg = e.Args.FirstOrDefault(a => a.StartsWith("/settings", StringComparison.OrdinalIgnoreCase));
        if (settingsArg != null) OpenSettings(settingsArg.Contains(':') ? settingsArg[(settingsArg.IndexOf(':') + 1)..] : null);
        if (e.Args.Contains("/test-alert", StringComparer.OrdinalIgnoreCase))
            Dispatcher.BeginInvoke(TestAlert, DispatcherPriority.ApplicationIdle);
    }

    private void OnLanguageChanged()
    {
        _window?.ApplyLanguage();
        ApplyMenuTexts();
        UpdateRecording();
        _iconKey = "";
        UpdateTray(force: true);
        if (_alerting) _window?.ShowAlert(_alertMessage, _settings.FlashWidget);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        Dispatcher.BeginInvoke(() =>
        {
            AppLog.Info("power", "resume", "Resumed from sleep: reconnecting to the device and GPU");
            ResetShutdownTimers("resumed from sleep");
            // USB serial ports and the GPU driver come back a little after the OS does: look for them again now.
            _poller?.Reconnect();
            _gpu?.Reconnect();
        });
    }

    private void OnTimeChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() => ResetShutdownTimers("system clock changed"));

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_alerting) StartAlert(_alertMessage, raise: false); // re-cover the monitors
            _window?.ScreensChanged(); // a full-screen view follows its screen
        });

    private void ResetShutdownTimers(string why)
    {
        bool hadSomething = _pending.Count > 0 || _countdown != null;
        _shutdown.Reset();
        _customAlerts.Reset(); // time spent asleep counts for an alert no more than for a shutdown
        _pending = Array.Empty<PendingRule>();
        _window?.ShowShutdownPending(null, 0);
        _countdown?.Abort();
        _countdown = null;
        if (hadSomething)
        {
            PcShutdown.Log(_settings.LogFolder, $"Shutdown timers reset: {why}");
            AppLog.Info("shutdown", "reset", "Shutdown timers reset: " + why);
        }
        RefreshMenu();
    }

    // ===== FPS =====

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out Native.RECT rect);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private FpsSnapshot? _lastFpsSnapshot;
    private DateTime _lastFpsSnapshotAt;
    private int _lastFpsPid;
    private DateTime _lastFpsPickAt;

    private void UpdateFps()
    {
        if (_window == null || !_window.Shown || !_settings.ShowFps) return;

        // Keep the previous snapshot for a moment if this read failed (file being replaced by the service).
        var snap = FpsSnapshot.TryRead();
        if (snap != null) { _lastFpsSnapshot = snap; _lastFpsSnapshotAt = DateTime.UtcNow; }
        else if (_lastFpsSnapshot != null && (DateTime.UtcNow - _lastFpsSnapshotAt).TotalSeconds < 3) snap = _lastFpsSnapshot;

        FpsEntry? pick = null;
        if (snap != null && snap.Processes.Count > 0)
        {
            var screen = string.IsNullOrEmpty(_settings.Monitor) ? null
                : Forms.Screen.AllScreens.FirstOrDefault(sc => sc.DeviceName == _settings.Monitor);
            if (screen != null)
            {
                pick = PresenterOnMonitor(snap, screen);
            }
            else
            {
                // No monitor chosen: the app in the foreground, i.e. the game while it is played.
                GetWindowThreadProcessId(GetForegroundWindow(), out uint fg);
                pick = snap.Processes.FirstOrDefault(p => p.Pid == (int)fg);
            }

            // Focus flickers (overlays, launchers, notifications): stay with the last matched game for a few seconds.
            if (pick == null && _lastFpsPid != 0 && (DateTime.UtcNow - _lastFpsPickAt).TotalSeconds < 5)
                pick = snap.Processes.FirstOrDefault(p => p.Pid == _lastFpsPid);
        }

        // A desktop app repainting a few times a second is not "frames"; below 10 the slot shows n/a.
        if (pick != null && pick.Fps < 10) pick = null;
        if (pick != null) { _lastFpsPid = pick.Pid; _lastFpsPickAt = DateTime.UtcNow; }
        _window.ShowFps(pick?.Fps, pick?.Name, snap != null || ServiceManager.IsRunningCached());
        FpsDebug(snap, pick);
    }

    private DateTime _fpsDebugAt;

    /// <summary>When the counter shows n/a although the service reports presenters, note why (every 10 s) in fps_debug.log.</summary>
    private void FpsDebug(FpsSnapshot? snap, FpsEntry? pick)
    {
        if (pick != null || snap == null || snap.Processes.Count == 0) return;
        if ((DateTime.UtcNow - _fpsDebugAt).TotalSeconds < 10) return;
        _fpsDebugAt = DateTime.UtcNow;
        try
        {
            var fgWindow = GetForegroundWindow();
            GetWindowThreadProcessId(fgWindow, out uint fg);
            string fgName;
            try { using var p = System.Diagnostics.Process.GetProcessById((int)fg); fgName = p.ProcessName; } catch { fgName = "?"; }
            string top = string.Join(", ", snap.Processes.Take(4).Select(e => $"{e.Name}[{e.Pid}]:{e.Fps:0}"));
            File.AppendAllText(Path.Combine(Settings.AppDataFolder, "fps_debug.log"),
                $"{DateTime.Now:HH:mm:ss}  n/a  foreground={fgName}[{fg}] monitor='{_settings.Monitor}' snapshotAge={(DateTime.Now - snap.Timestamp).TotalSeconds:0.0}s top={top}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics only.
        }
    }

    /// <summary>The presenting process with the largest visible window on the given monitor (a game fills it).</summary>
    private FpsEntry? PresenterOnMonitor(FpsSnapshot snap, Forms.Screen screen)
    {
        var byPid = snap.Processes.ToDictionary(p => p.Pid);
        var area = new System.Collections.Generic.Dictionary<int, long>();
        int self = Environment.ProcessId;
        var bounds = screen.Bounds; // physical pixels, same space as GetWindowRect for this DPI-aware process
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == self || !byPid.ContainsKey((int)pid)) return true;
            if (!GetWindowRect(hWnd, out var r)) return true;
            long w = Math.Min(r.R, bounds.Right) - Math.Max(r.L, bounds.Left);
            long h = Math.Min(r.B, bounds.Bottom) - Math.Max(r.T, bounds.Top);
            if (w <= 0 || h <= 0) return true;
            area[(int)pid] = (area.TryGetValue((int)pid, out var sum) ? sum : 0) + w * h;
            return true;
        }, IntPtr.Zero);
        if (area.Count == 0) return null;
        int best = area.OrderByDescending(kv => kv.Value).ThenByDescending(kv => byPid[kv.Key].Fps).First().Key;
        return byPid[best];
    }

    // ===== Updates =====

    private async System.Threading.Tasks.Task CheckForUpdatesAsync()
    {
        var info = await UpdateChecker.CheckAsync();
        if (info == null) return;
        await Dispatcher.InvokeAsync(() =>
        {
            AppLog.Info("update", "available", "A newer release is available: " + info.Tag, ("url", info.Url));
            _update = info;
            _window?.ShowUpdate(info);
            RefreshMenu();
            if (_window?.Shown != true && _settings.Notify)
                _tray?.ShowBalloonTip(8000, "AmpTray", Loc.F("AmpTray {0} is available", info.Tag), Forms.ToolTipIcon.Info);
        });
    }

    /// <summary>A release found by the manual check in Settings: same banner and tray item as the startup check.</summary>
    public void ShowUpdate(UpdateInfo info)
    {
        _update = info;
        _window?.ShowUpdate(info);
        RefreshMenu();
    }

    private void OpenUpdatePage()
    {
        if (_update == null) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_update.Url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LogError(ex);
        }
    }

    /// <summary>The installer stores the language picked on its first page; take it once, then clear it.</summary>
    private static void ApplyInstallerLanguage(Settings s)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\borexola\AmpTray", writable: true);
            if (key?.GetValue("Language") is not string lang || lang.Length == 0) return;
            if (lang == Loc.Auto || Loc.Languages.Any(l => l.Code == lang))
            {
                s.Language = lang;
                s.Save();
            }
            key.DeleteValue("Language", false);
        }
        catch
        {
            // Registry unavailable: keep whatever the settings say.
        }
    }

    private static void LogError(Exception? ex, string where = "app")
    {
        if (ex == null) return;
        AppLog.Error(where == "ui" || where == "task" ? "app" : where, "error", ex.Message, ex, ("where", where));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Info("app", "exit", "AmpTray exiting", ("code", e.ApplicationExitCode));
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.TimeChanged -= OnTimeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _hotkey?.Dispose();
        _poller?.Dispose();
        _gpu?.Dispose();
        _alert.Dispose();
        _logger.Dispose();
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        if (_iconHandle != IntPtr.Zero) Native.DestroyIcon(_iconHandle);
        _showSignal?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    // ===== Settings =====
    /// <summary>Pushes every setting to the widget, poller, logger, theme and tray, then saves.</summary>
    public void ApplySettings()
    {
        if (_window == null) return;
        var s = _settings;

        Theme.Apply(Theme.Resolve(s));
        Loc.Apply(s.Language);
        _window.SetView(s.View, s.FullScreenMonitor);
        // "Always on top" also decides whether the widget, fault flash and countdown are pushed back above games.
        TopmostKeeper.Enabled = s.Topmost;
        _window.SetTopmost(s.Topmost);
        if (_settingsWindow != null)
        {
            KeepInFront(_settingsWindow);
            // The view may have been changed from the panel (its button, F11, Esc) or the tray menu.
            _settingsWindow.SyncFromSettings();
        }
        _window.SetClickThrough(s.ClickThrough);
        ApplyOpacity();
        _window.SetScreenCare(s.PixelShift, s.DimWhenIdle);
        ApplyTextSize();
        // Panel choices apply to the compact view; expanded shows everything, unless the user asked otherwise for a window.
        if (s.PanelChoicesApply()) _window.SetPanels(s.ShowWires, s.ShowTemps, s.ShowGraph, s.ShowFaults, s.ShowGpu);
        else _window.SetPanels(true, true, true, true, true);
        _window.SetTopBar(s.ShowGpuTemp, s.ShowFps);
        _window.SetGraph(_history, s.GraphWindowSeconds, s.PollMs);
        _window.SetGpuGraph(_gpuHistory);
        _window.SetClearFaultsAllowed(s.CanClearFaults);
        _canClear = CanClearNow(_last); // the tray menu is refreshed below
        _window.SetExpanded(s.Expanded);
        _window.RefreshTheme();
        if (_poller != null) _poller.IntervalMs = s.PollMs;
        if (_fpsTimer != null) _fpsTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(250, s.PollMs)); // FPS updates at the same rate
        _shutdown.MaxGap = TimeSpan.FromSeconds(Math.Max(10, s.PollMs * 4 / 1000.0));
        _customAlerts.MaxGap = _shutdown.MaxGap;
        if (_gpu != null)
        {
            _gpu.IntervalMs = s.PollMs;
            _gpu.DeviceIndex = s.GpuIndex;
        }
        if (!s.LogEnabled) _logger.Close();
        UpdateRecording();

        if (_alerting) StartAlert(_alertMessage, raise: false); // re-run with the new alert options

        var rules = ShutdownMonitor.ActiveRuleDescriptions(s.Shutdown).ToList();
        _window.SetShutdownArmed(s.Shutdown.Enabled, rules.Count == 0 ? Loc.T("(no rules enabled)") : string.Join("\n", rules));
        if (!s.Shutdown.Enabled)
        {
            _shutdown.Reset();
            _pending = Array.Empty<PendingRule>();
            _window.ShowShutdownPending(null, 0);
            _countdown?.Abort();
            _countdown = null;
        }

        RefreshMenu();
        _iconKey = "";
        UpdateTray(force: true);
        s.Save();

        // The background service follows the same rules, logging and refresh rate.
        if (ServiceManager.IsInstalled()) ServiceSettings.FromUser(s).TrySave();
    }

    public bool ServiceInstalled => ServiceManager.IsInstalled();
    public bool ServiceRunning => ServiceManager.IsRunning();

    /// <summary>Installs or removes the service through an elevated copy of this exe (UAC prompt).</summary>
    public bool SetServiceInstalled(bool on)
    {
        bool ok = ServiceManager.RunElevated(on ? "/install-service" : "/uninstall-service");
        if (ok && on) ServiceSettings.FromUser(_settings).TrySave();
        return ok;
    }

    /// <summary>Live preview while the opacity slider is being dragged; the value is saved by ApplySettings afterwards.</summary>
    public void PreviewOpacity() => ApplyOpacity();

    /// <summary>Live preview while a text size slider is being dragged.</summary>
    public void PreviewTextSize() => ApplyTextSize();

    public (double Gain, bool FewerPanelsHelp)? WindowTextSize => _window?.WindowTextSize;

    private void ApplyTextSize() =>
        _window?.SetTextScale(Math.Clamp(_settings.TextScale, Settings.MinTextScale, Settings.MaxTextScale),
            Math.Clamp(_settings.WindowTextScale, Settings.MinTextScale, Settings.MaxTextScale));

    private void ApplyOpacity() =>
        _window?.SetOpacity(Math.Clamp(_settings.Opacity, Settings.MinOpacity, 1.0), _settings.OpaqueOnHover);

    public bool StartupEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(RunValueName) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
            if (value) key.SetValue(RunValueName, $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue(RunValueName, false);
        }
    }

    public string LogStatus =>
        !_settings.LogEnabled ? Loc.T("Logging is off.")
        : _logger.LastError != null ? Loc.F("Can't write the log right now: {0}", _logger.LastError)
        : _logger.CurrentFile != null ? Loc.F("Writing to {0}", _logger.CurrentFile)
        : Loc.T("Logging starts with the next sample from the device.");

    private void OpenSettings() => OpenSettings(null);

    private void OpenSettings(string? page)
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(_settings, this, page);
        _settingsWindow.Closed += (_, _) => { _settingsWindow = null; Native.TrimMemory(); };
        _settingsWindow.Show();
        KeepInFront(_settingsWindow);
        _settingsWindow.Activate();
    }

    /// <summary>
    /// Keeps a dialog in front of the window or full-screen panel, which may be always on top and
    /// cover the whole screen: the dialog belongs to it, and is always on top whenever it is. (Being
    /// given an owner does not by itself lift a window that is already open above an always-on-top one.)
    /// Over the floating widget it is an ordinary window again.
    /// </summary>
    private void KeepInFront(Window dialog)
    {
        var owner = _window?.DialogOwner;
        bool top = owner is { Topmost: true };
        if (ReferenceEquals(dialog.Owner, owner) && dialog.Topmost == top) return;
        dialog.Owner = owner;
        dialog.Topmost = top;
        if (owner != null && dialog.IsVisible) dialog.Activate();
    }

    // ===== Device events (UI thread) =====
    private void OnConnectionChanged(string? port)
    {
        _port = port;
        if (port != null) AppLog.Info("device", "connected", "WireView connected on " + port, ("port", port));
        else AppLog.Warn("device", "disconnected", "WireView disconnected");
        if (port != null && !_mutexWarned && _poller?.MutexProblem is string problem)
        {
            _mutexWarned = true;
            AppLog.Warn("device", "mutex", "Shared USB-sensor mutex unavailable; polling without it", ("problem", problem));
        }
        if (port == null)
        {
            _last = null;
            _clearSent = false;
            if (_canClear) { _canClear = false; RefreshMenu(); }
            _window?.ShowDisconnected(null);
            // Device rules lose their data and reset; a GPU rule keeps timing.
            EvaluateShutdown(deviceFresh: false, gpuFresh: false);
            UpdateAlerts(deviceFresh: false, gpuFresh: false);
            UpdateTray(force: true);
        }
    }

    private void OnSample(SensorSnapshot s)
    {
        _last = s;
        _stats.Add(s);
        _history.Add(s.Timestamp, s.TotalPowerW);
        _window?.ShowSample(s, _port ?? "?", _stats);

        if (_settings.LogEnabled)
        {
            bool hadError = _logger.LastError != null;
            _logger.Write(s, _lastGpu, _settings.LogFolder, _settings.LogIntervalSeconds);
            if (hadError != (_logger.LastError != null)) UpdateRecording();
        }

        HandleFaults(s);
        EvaluateShutdown(deviceFresh: true, gpuFresh: false);
        UpdateTray();
        CheckExclusiveFullscreen();
    }

    private bool _fullscreenHinted;
    private DateTime _fullscreenCheckedAt;

    /// <summary>
    /// A game in exclusive fullscreen hides every other window, ours included, and nothing can change
    /// that from outside the game. Say so once per session, so the user knows to pick borderless.
    /// </summary>
    private void CheckExclusiveFullscreen()
    {
        if (_fullscreenHinted || !_settings.Topmost || _window?.Shown != true || _tray == null) return;
        if ((DateTime.UtcNow - _fullscreenCheckedAt).TotalSeconds < 5) return;
        _fullscreenCheckedAt = DateTime.UtcNow;
        if (!TopmostKeeper.IsExclusiveFullscreenActive()) return;
        _fullscreenHinted = true;
        AppLog.Info("window", "exclusive-fullscreen", "A program is running in exclusive fullscreen; the widget can't be shown over it");
        _tray.ShowBalloonTip(10000, Loc.T("Widget hidden by a fullscreen game"),
            Loc.T("Games in exclusive fullscreen cover every other window. Set the game's display mode to borderless (or windowed fullscreen) to keep the widget on top."),
            Forms.ToolTipIcon.Info);
    }

    private void OnGpuSample(GpuSnapshot? g)
    {
        _lastGpu = g;
        if (g != null)
        {
            _gpuStats.Add(g);
            _gpuHistory.Add(g.Timestamp, g.PowerW);
        }
        _window?.ShowGpu(g, _gpuStats);
        EvaluateShutdown(deviceFresh: false, gpuFresh: g != null);
        UpdateAlerts(deviceFresh: false, gpuFresh: g != null);
        UpdateTray();
    }

    // ===== Auto shutdown =====
    private void EvaluateShutdown(bool deviceFresh, bool gpuFresh)
    {
        var cfg = _settings.Shutdown;
        var now = DateTime.Now;
        // A GPU reading older than a few polls is stale (driver hiccup); don't let it keep a rule alive.
        var gpu = _lastGpu != null && (now - _lastGpu.Timestamp).TotalSeconds < 10 ? _lastGpu : null;
        var result = _shutdown.Evaluate(_last, gpu, now, cfg, deviceFresh, gpuFresh);
        _pending = result.Pending;

        var next = _pending.OrderBy(p => p.Remaining).FirstOrDefault();
        _window?.ShowShutdownPending(next, Math.Max(0, _pending.Count - 1));

        // Tell the user once when a rule starts counting down (matters when the widget is hidden).
        foreach (var p in _pending)
        {
            if (!_notifiedPending.Contains(p.Rule))
                AppLog.Warn("shutdown", "pending", "Shutdown rule counting down: " + p.Condition, ("rule", p.Rule), ("remaining", p.Remaining.ToString(@"m\:ss")));
            if (_notifiedPending.Add(p.Rule) && _tray != null)
                _tray.ShowBalloonTip(8000, Loc.T("Auto shutdown pending"),
                    p.Condition + ". " + Loc.F("The PC shuts down in {0} unless it clears.", ShutdownMonitor.Minutes(p.Remaining.TotalMinutes)) + " " +
                    Loc.T("Cancel from the widget or tray menu."), Forms.ToolTipIcon.Warning);
        }
        foreach (var r in _notifiedPending.Where(r => _pending.All(p => p.Rule != r)).ToList())
            AppLog.Info("shutdown", "cleared", "Shutdown rule no longer counting down", ("rule", r));
        _notifiedPending.RemoveWhere(r => _pending.All(p => p.Rule != r));

        // Condition cleared during the on-screen countdown: stand down.
        if (_countdown != null && _countdownRule is ShutdownRule cr && _pending.All(p => p.Rule != cr))
        {
            PcShutdown.Log(_settings.LogFolder, "Countdown aborted: condition cleared");
            AppLog.Info("shutdown", "countdown-aborted", "Countdown aborted: condition cleared");
            _countdown.Abort();
            _countdown = null;
        }

        if (result.Triggered != null && _countdown == null && !_shutdownIssued && now >= _shutdownRetryNotBefore)
        {
            // When the background service is running it issues the shutdown (it also covers the time
            // before sign-in); the widget keeps showing the banner and offers Cancel.
            if (ServiceManager.IsRunningCached())
            {
                if (!_deferredToService)
                {
                    PcShutdown.Log(_settings.LogFolder, "Rule triggered in the widget; the background service issues the shutdown");
                    AppLog.Warn("shutdown", "deferred", "Rule triggered; the background service issues the shutdown", ("condition", result.Triggered.Condition));
                }
                _deferredToService = true;
            }
            else
            {
                TriggerShutdown(result.Triggered);
            }
        }
        else if (result.Triggered == null)
        {
            _deferredToService = false;
        }

        RefreshMenu();
    }

    private void TriggerShutdown(PendingRule p)
    {
        var cfg = _settings.Shutdown;
        string reason = $"{ShutdownMonitor.Describe(p.Rule, cfg)}: {p.Condition}";
        string folder = _settings.LogFolder;

        if (cfg.CountdownSeconds <= 0)
        {
            Execute(reason);
            return;
        }

        PcShutdown.Log(folder, "Countdown started: " + reason);
        AppLog.Warn("shutdown", "countdown", "Shutdown countdown started: " + reason, ("seconds", cfg.CountdownSeconds));
        _countdownRule = p.Rule;
        _countdown = new ShutdownCountdownWindow(reason, cfg.CountdownSeconds, test: false);
        _countdown.Elapsed += () => { _countdown = null; Execute(reason); };
        _countdown.Cancelled += () =>
        {
            _countdown = null;
            _shutdown.Suppress(new[] { p.Rule });
            StandDownService(); // in case the service started meanwhile and is timing the same rule
            PcShutdown.Log(folder, "Cancelled by user: " + reason);
            AppLog.Info("shutdown", "cancelled", "Shutdown cancelled by user: " + reason);
            RefreshMenu();
        };
        _countdown.Owner = _window?.DialogOwner; // in front of a full-screen panel, whatever is clicked
        _countdown.Show();

        void Execute(string why)
        {
            _shutdownIssued = true;
            AppLog.Error("shutdown", "executed", "Shutting down the PC: " + why);
            bool started = PcShutdown.Execute(why, folder, message => Dispatcher.BeginInvoke(() => OnShutdownFailed(message)));
            if (!started) OnShutdownFailed("shutdown.exe could not be started.");
        }
    }

    /// <summary>Windows refused (e.g. a restart is already scheduled): warn, and try again in a minute if the rule still holds.</summary>
    private void OnShutdownFailed(string message)
    {
        AppLog.Error("shutdown", "failed", "Shutdown command failed: " + message);
        _shutdownIssued = false;
        _shutdownRetryNotBefore = DateTime.Now.AddSeconds(60);
        _tray?.ShowBalloonTip(10000, Loc.T("Auto shutdown FAILED"), message + " " + Loc.T("Retrying in 60 s if the condition persists."), Forms.ToolTipIcon.Error);
    }

    private void CancelPendingShutdown()
    {
        bool hadSomething = _pending.Count > 0 || _countdown != null || _deferredToService;
        // Every rule that is timing here, including one in a brief dip that is not shown as pending.
        var rules = _shutdown.SuppressActive().Union(_pending.Select(p => p.Rule)).ToList();
        _shutdown.Suppress(rules);
        if (hadSomething)
        {
            PcShutdown.Log(_settings.LogFolder, "Pending shutdown cancelled by user: " + string.Join("; ", _pending.Select(p => p.Condition)));
            AppLog.Info("shutdown", "cancelled", "Pending shutdown cancelled by user", ("conditions", string.Join("; ", _pending.Select(p => p.Condition))));
        }
        _pending = Array.Empty<PendingRule>();
        _notifiedPending.Clear();
        _deferredToService = false;
        _window?.ShowShutdownPending(null, 0);
        _countdown?.Close(); // raises Cancelled, which suppresses the triggering rule too
        if (hadSomething || ServiceManager.IsInstalled()) StandDownService();
        RefreshMenu();
    }

    /// <summary>
    /// The background service evaluates the same rules on its own and would still shut the PC down:
    /// tell it to pause its active rules, and call off anything already scheduled with shutdown /t N.
    /// </summary>
    private static void StandDownService()
    {
        // Without the service nothing of ours is ever scheduled (the widget uses /t 0), so leave other shutdowns alone.
        if (!ServiceManager.IsInstalled()) return;
        ServiceSettings.RequestCancel();
        System.Threading.Tasks.Task.Run(PcShutdown.Abort);
    }

    public void TestShutdown()
    {
        if (_countdown != null) return;
        var cfg = _settings.Shutdown;
        var rules = ShutdownMonitor.ActiveRuleDescriptions(cfg).ToList();
        string what = cfg.CountdownSeconds <= 0
            ? Loc.T("With your settings Windows would shut down immediately, with no countdown.")
            : Loc.F("With your settings this countdown would run for {0} s.", cfg.CountdownSeconds);
        string reason = (rules.Count == 0 ? Loc.T("No rules are enabled.") : Loc.T("Rules:") + " " + string.Join("; ", rules) + ".") + " " + what;

        var test = new ShutdownCountdownWindow(reason, Math.Max(5, Math.Min(cfg.CountdownSeconds, 10)), test: true);
        test.Elapsed += () => _tray?.ShowBalloonTip(5000, Loc.T("Auto shutdown dry run finished"),
            cfg.Enabled ? Loc.T("This is the point where Windows would be told to shut down (forced).") : Loc.T("Auto shutdown is currently disarmed."),
            Forms.ToolTipIcon.Info);
        test.Owner = _window?.DialogOwner;
        test.Show();
    }

    // ===== Fault alerts =====
    private void HandleFaults(SensorSnapshot s)
    {
        if (_clearSent)
        {
            // First sample after a clear request: the device sends no reply, so this is the answer.
            _clearSent = false;
            if (s.FaultStatus == 0 && s.FaultLog == 0) AppLog.Info("fault", "clear-done", "The device cleared its faults");
            else AppLog.Warn("fault", "clear-unchanged", "The device still reports faults after the clear request",
                ("status", $"0x{s.FaultStatus:X4}"), ("log", $"0x{s.FaultLog:X4}"));
        }
        bool canClear = CanClearNow(s);
        if (canClear != _canClear)
        {
            _canClear = canClear;
            RefreshMenu(); // the tray's "Clear device faults" entry follows the device
        }

        _faultStatus = s.FaultStatus;
        UpdateAlerts(deviceFresh: true, gpuFresh: false);
    }

    /// <summary>
    /// Brings the alert up to date with the device's faults and the user's own rules. Called for every
    /// reading of the device or the GPU, and when the device goes away.
    /// </summary>
    private void UpdateAlerts(bool deviceFresh, bool gpuFresh)
    {
        var now = DateTime.Now;
        // A GPU reading older than a few polls is stale (driver hiccup); don't let it keep an alert alive.
        var gpu = _lastGpu != null && (now - _lastGpu.Timestamp).TotalSeconds < 10 ? _lastGpu : null;
        var before = _raised;
        _raised = _customAlerts.Evaluate(_last, gpu, now, _settings.CustomAlerts, deviceFresh, gpuFresh);
        _window?.SetAlertedTemps(AlertMonitor.AlertedTemps(_raised, _settings.CustomAlerts, _last));

        // A fault stays what it was while the device is away: it has not been seen to clear.
        ushort active = _faultStatus;
        var keys = SensorSnapshot.Decode(active).Select(AlertTracker.FaultKey).Concat(_raised.Select(a => AlertTracker.RuleKey(a.Id))).ToList();
        var change = _alerts.Update(keys);

        ushort fresh = 0;
        foreach (var f in SensorSnapshot.Decode(active))
            if (change.Fresh.Contains(AlertTracker.FaultKey(f))) fresh |= (ushort)(1 << (int)f);
        if (fresh != 0) AppLog.Warn("fault", "raised", "Fault reported: " + Names(fresh), ("status", $"0x{active:X4}"));
        else if (active == 0 && _lastLoggedFaults != 0) AppLog.Info("fault", "cleared", "All faults cleared");
        _lastLoggedFaults = active;
        if (fresh != 0 && _settings.Notify && _tray != null)
            _tray.ShowBalloonTip(5000, Loc.T("WireView fault"), Names(fresh), Forms.ToolTipIcon.Warning);

        foreach (var a in _raised.Where(a => change.Fresh.Contains(AlertTracker.RuleKey(a.Id))))
        {
            AppLog.Warn("alert", "raised", "Custom alert: " + a.Text, ("reading", a.Detail));
            if (_settings.Notify && _tray != null)
                _tray.ShowBalloonTip(5000, Loc.T("AmpTray alert"), $"{a.Text} ({a.Detail})", Forms.ToolTipIcon.Warning);
        }
        foreach (var a in before.Where(b => _raised.All(r => r.Id != b.Id)))
            AppLog.Info("alert", "cleared", "Custom alert over: " + a.Text);

        if (_testing) return;

        if (change.Unacknowledged)
        {
            string message = AlertMessage(active);
            if (!_alerting) StartAlert(message, raise: true);
            else if (message != _alertMessage)
            {
                _alertMessage = message;
                _window?.ShowAlert(message, _settings.FlashWidget);
                _alert.SetMessage(AlertTitle, message);
            }
        }
        else if (_alerting)
        {
            StopAlert();
        }
    }

    /// <summary>Everything that is alerting: the faults, then the user's own alerts.</summary>
    private string AlertMessage(ushort faults) =>
        string.Join(", ", SensorSnapshot.Decode(faults).Select(SensorSnapshot.Describe).Concat(_raised.Select(a => a.Text)));

    /// <summary>What the screen flash is headed: a device fault (or the test of one), or only the user's own alerts.</summary>
    private string AlertTitle => _testing || _faultStatus != 0 || _raised.Count == 0 ? Loc.T("WIREVIEW FAULT") : Loc.T("ALERT");

    private void StartAlert(string message, bool raise)
    {
        _alerting = true;
        _alertMessage = message;
        _window?.HideAlert();
        _window?.ShowAlert(message, _settings.FlashWidget);
        _alert.Start(AlertTitle, message, _settings.FlashScreen, _settings.SoundAlarm, _settings.AlarmVolume);
        // Screen flash, alarm and notification work with the widget hidden (tray only);
        // this option additionally un-hides and raises the widget.
        if (raise && _settings.BringToFront && _window != null)
        {
            if (!_window.Shown) SetVisible(true);
            _window.BringToFront();
        }
        RefreshMenu();
    }

    private void StopAlert()
    {
        _alerting = false;
        _testing = false;
        _testTimer?.Stop();
        _window?.HideAlert();
        _alert.Stop();
        RefreshMenu();
    }

    private ushort _lastLoggedFaults;

    private void Acknowledge()
    {
        _alerts.Acknowledge();
        if (_alerting) AppLog.Info("fault", "acknowledged", "Alert acknowledged");
        StopAlert();
    }

    /// <summary>Clearing is offered only when the user allowed it in Settings and the device reports a fault.</summary>
    private bool CanClearNow(SensorSnapshot? s) =>
        _settings.CanClearFaults && s != null && (s.FaultStatus != 0 || s.FaultLog != 0);

    /// <summary>
    /// Asks the device to clear its faults (widget button and tray menu). The device layer sends nothing
    /// while a fault the device is set to power the PC off for is active, so this never holds off its shutdown.
    /// </summary>
    private void ClearDeviceFaults()
    {
        if (_poller == null || _last is not { } s || !CanClearNow(s)) return;
        AppLog.Info("fault", "clear", "Clear faults requested", ("status", $"0x{s.FaultStatus:X4}"), ("log", $"0x{s.FaultLog:X4}"));
        _poller.ClearFaults();
    }

    private void OnClearFaultsDone(ClearFaultsResult r)
    {
        _clearSent = r.Outcome == ClearFaultsOutcome.Cleared;
        string? note = null;
        switch (r.Outcome)
        {
            case ClearFaultsOutcome.NotSent:
                AppLog.Warn("fault", "clear-failed", "The clear request could not be sent to the device");
                note = Loc.T("The request could not be sent to the device.");
                break;
            case ClearFaultsOutcome.SettingsUnreadable:
                AppLog.Warn("fault", "clear-refused", "The device's settings could not be read, so nothing was cleared");
                note = Loc.T("The device's settings could not be read, so nothing was cleared.");
                break;
            case ClearFaultsOutcome.LeftAlone:
                AppLog.Info("fault", "clear-left-alone", "Nothing cleared: active with a device power-off action: " + Names(r.BlockedBy),
                    ("faults", $"0x{r.BlockedBy:X4}"));
                note = Loc.F("Nothing was cleared: {0} is active and the device is set to power the PC off for it. AmpTray sends no clear while such a fault is active.", Names(r.BlockedBy));
                break;
        }
        // The press must not look like it did nothing.
        if (note != null) _tray?.ShowBalloonTip(10000, Loc.T("Clear device faults"), note, Forms.ToolTipIcon.Info);
    }

    public void TestAlert()
    {
        AppLog.Info("fault", "test", "Test alert started");
        _testing = true;
        StartAlert(Loc.T("TEST") + ": " + SensorSnapshot.Describe(Fault.WireOverCurrent) + " " + Loc.T("(simulated)"), raise: true);
        _testTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _testTimer.Tick -= OnTestTimer;
        _testTimer.Tick += OnTestTimer;
        _testTimer.Stop();
        _testTimer.Start();
    }

    private void OnTestTimer(object? sender, EventArgs e)
    {
        if (_testing) StopAlert();
    }

    private static string Names(ushort bits) => string.Join(", ", SensorSnapshot.Decode(bits).Select(SensorSnapshot.Describe));

    // ===== Window placement =====
    private void PlaceWindow()
    {
        if (_window == null) return;
        var work = SystemParameters.WorkArea;
        // SizeToContent sets the real size once shown; this is the compact widget at its text size, and a margin.
        double approxWidth = Ui.ColumnFlow.WidgetWidth(false, _settings.TextScale) + 20;
        double left = _settings.Left ?? work.Right - approxWidth - 12;
        double top = _settings.Top ?? work.Top + 12;

        // Keep it on screen if monitors changed since last run.
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double vr = vl + SystemParameters.VirtualScreenWidth, vb = vt + SystemParameters.VirtualScreenHeight;
        left = Math.Clamp(left, vl, Math.Max(vl, vr - 120));
        top = Math.Clamp(top, vt, Math.Max(vt, vb - 80));

        _window.WindowStartupLocation = WindowStartupLocation.Manual;
        _window.Left = left;
        _window.Top = top;
    }

    private void SavePosition()
    {
        if (_window == null) return;
        // Without the pixel shift, which must not creep into the saved position.
        _settings.Left = _window.AnchorLeft;
        _settings.Top = _window.AnchorTop;
        _settings.Save();
    }

    /// <summary>Switches between the floating widget, a window and full screen (on <paramref name="screen"/>, "" = where it is).</summary>
    public void SetView(string view, string screen)
    {
        _settings.View = Ui.ViewModes.Normalize(view);
        if (_settings.View == Ui.ViewModes.FullScreen) _settings.FullScreenMonitor = screen ?? "";
        ApplySettings();
        if (_window?.Shown != true) SetVisible(true);
    }

    public Ui.HotkeyController Hotkey => _hotkey!;

    /// <summary>The hotkey: what a click on the tray icon does, but the game or app in front keeps the keyboard.</summary>
    private void ToggleByHotkey()
    {
        if (_window == null) return;
        SetVisible(!_window.Shown, quietly: true);
    }

    private void SetVisible(bool visible, bool quietly = false)
    {
        if (_window == null) return;
        if (!visible) _window.Conceal();
        else if (quietly) _window.RevealQuietly();
        else _window.Reveal();
        _settings.Visible = visible;
        _settings.Save();
        RefreshMenu();
    }

    private void UpdateRecording()
    {
        _window?.SetRecording(_settings.LogEnabled, LogStatus);
    }

    // ===== Tray =====
    private void BuildTray()
    {
        _menu = new Forms.ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true };

        Forms.ToolStripMenuItem Item(string text, Action onClick)
        {
            var item = new Forms.ToolStripMenuItem(text);
            item.Click += (_, _) => onClick();
            return item;
        }

        _ackItem = Item("", Acknowledge);
        _clearFaultsItem = Item("", ClearDeviceFaults);
        _showItem = Item("", () => SetVisible(!(_window?.Shown ?? false)));
        _expandedItem = Item("", () => { _settings.Expanded = !_settings.Expanded; ApplySettings(); });

        _viewMenu = new Forms.ToolStripMenuItem();
        _viewMenu.DropDownItems.Add(new Forms.ToolStripMenuItem()); // so the arrow shows; filled when the submenu opens
        _viewMenu.DropDownOpening += (_, _) => FillViewMenu();

        _panelsMenu = new Forms.ToolStripMenuItem();
        _wiresItem = Item("", () => { _settings.ShowWires = !_settings.ShowWires; ApplySettings(); });
        _tempsItem = Item("", () => { _settings.ShowTemps = !_settings.ShowTemps; ApplySettings(); });
        _graphItem = Item("", () => { _settings.ShowGraph = !_settings.ShowGraph; ApplySettings(); });
        _faultsItem = Item("", () => { _settings.ShowFaults = !_settings.ShowFaults; ApplySettings(); });
        _gpuItem = Item("", () => { _settings.ShowGpu = !_settings.ShowGpu; ApplySettings(); });
        _panelsMenu.DropDownItems.AddRange(new Forms.ToolStripItem[] { _wiresItem, _tempsItem, _gpuItem, _graphItem, _faultsItem });

        _themeMenu = new Forms.ToolStripMenuItem();
        foreach (var name in Theme.Names)
        {
            string n = name;
            _themeMenu.DropDownItems.Add(Item(n, () => { _settings.ThemeName = n; ApplySettings(); }));
        }

        _topmostItem = Item("", () => { _settings.Topmost = !_settings.Topmost; ApplySettings(); });
        _clickThroughItem = Item("", () => { _settings.ClickThrough = !_settings.ClickThrough; ApplySettings(); });
        _logItem = Item("", () => { _settings.LogEnabled = !_settings.LogEnabled; ApplySettings(); });
        _openLogItem = Item("", () => SettingsWindow.OpenLogFolder(_settings.LogFolder));
        _armItem = Item("", () => { _settings.Shutdown.Enabled = !_settings.Shutdown.Enabled; ApplySettings(); });
        _cancelShutdownItem = Item("", CancelPendingShutdown);
        _settingsItem = Item("", OpenSettings);
        _exitItem = Item("", Shutdown);
        _updateItem = Item("", OpenUpdatePage);

        _menu.Items.AddRange(new Forms.ToolStripItem[]
        {
            _updateItem,
            _cancelShutdownItem,
            _ackItem,
            _clearFaultsItem,
            _showItem,
            _expandedItem,
            _viewMenu,
            _panelsMenu,
            _themeMenu,
            new Forms.ToolStripSeparator(),
            _topmostItem,
            _clickThroughItem,
            new Forms.ToolStripSeparator(),
            _logItem,
            _openLogItem,
            new Forms.ToolStripSeparator(),
            _armItem,
            new Forms.ToolStripSeparator(),
            _settingsItem,
            _exitItem,
        });

        _tray = new Forms.NotifyIcon { ContextMenuStrip = _menu, Visible = true };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) SetVisible(!(_window?.Shown ?? false));
        };
        ApplyMenuTexts();
        RefreshMenu();
        UpdateTray();
    }

    /// <summary>Floating widget, window or full screen; with several screens, also which one to fill.</summary>
    private void FillViewMenu()
    {
        if (_viewMenu == null) return;
        var items = _viewMenu.DropDownItems;
        items.Clear();
        void Add(string text, bool check, Action click)
        {
            var item = new Forms.ToolStripMenuItem(text) { Checked = check };
            item.Click += (_, _) => click();
            items.Add(item);
        }
        string view = _settings.View;
        Add(Loc.T("Floating widget"), view == Ui.ViewModes.Widget, () => SetView(Ui.ViewModes.Widget, ""));
        Add(Loc.T("Window"), view == Ui.ViewModes.Window, () => SetView(Ui.ViewModes.Window, ""));
        Add(Loc.T("Full screen"), view == Ui.ViewModes.FullScreen, () => SetView(Ui.ViewModes.FullScreen, _window?.CurrentScreen() ?? ""));
        var screens = Forms.Screen.AllScreens;
        if (screens.Length < 2) return;
        items.Add(new Forms.ToolStripSeparator());
        for (int i = 0; i < screens.Length; i++)
        {
            var sc = screens[i];
            string label = $"{i + 1}: {sc.Bounds.Width}×{sc.Bounds.Height}" + (sc.Primary ? " (" + Loc.T("primary") + ")" : "");
            Add(Loc.F("Full screen on {0}", label), view == Ui.ViewModes.FullScreen && _settings.FullScreenMonitor == sc.DeviceName,
                () => SetView(Ui.ViewModes.FullScreen, sc.DeviceName));
        }
    }

    private void ApplyMenuTexts()
    {
        if (_menu == null) return;
        _cancelShutdownItem!.Text = Loc.T("Cancel pending shutdown");
        _ackItem!.Text = Loc.T("Acknowledge fault alert");
        _clearFaultsItem!.Text = Loc.T("Clear device faults");
        _showItem!.Text = Loc.T("Show widget");
        _expandedItem!.Text = Loc.T("Expanded view");
        _viewMenu!.Text = Loc.T("Show as");
        _panelsMenu!.Text = Loc.T("Panels");
        _wiresItem!.Text = Loc.T("Wires");
        _tempsItem!.Text = Loc.T("Temperatures");
        _gpuItem!.Text = Loc.T("GPU");
        _graphItem!.Text = Loc.T("Power graph");
        _faultsItem!.Text = Loc.T("Faults");
        _themeMenu!.Text = Loc.T("Theme");
        foreach (Forms.ToolStripMenuItem t in _themeMenu.DropDownItems)
            if (t.Tag == null) { t.Tag = t.Text; } // remember the preset key once
        foreach (Forms.ToolStripMenuItem t in _themeMenu.DropDownItems)
            t.Text = (string)t.Tag! == Theme.Custom ? Loc.T("Custom") : (string)t.Tag!;
        _topmostItem!.Text = Loc.T("Always on top");
        _clickThroughItem!.Text = Loc.T("Lock (click-through)");
        _logItem!.Text = Loc.T("Log data to CSV");
        _openLogItem!.Text = Loc.T("Open log folder");
        _armItem!.Text = Loc.T("Auto shutdown armed");
        _settingsItem!.Text = Loc.T("Settings…");
        _exitItem!.Text = Loc.T("Exit");
        _updateItem!.Text = _update == null ? "" : Loc.F("Update available: {0}", _update.Tag);
    }

    private void RefreshMenu()
    {
        if (_menu == null) return;
        var s = _settings;
        _ackItem!.Visible = _alerting;
        _clearFaultsItem!.Visible = _canClear;
        _showItem!.Checked = _window?.Shown ?? s.Visible;
        _expandedItem!.Checked = s.Expanded;
        _wiresItem!.Checked = s.ShowWires;
        _tempsItem!.Checked = s.ShowTemps;
        _graphItem!.Checked = s.ShowGraph;
        _faultsItem!.Checked = s.ShowFaults;
        _gpuItem!.Checked = s.ShowGpu;
        foreach (Forms.ToolStripMenuItem t in _themeMenu!.DropDownItems) t.Checked = (string?)t.Tag == s.ThemeName;
        _topmostItem!.Checked = s.Topmost;
        _clickThroughItem!.Checked = s.ClickThrough;
        _logItem!.Checked = s.LogEnabled;
        _armItem!.Checked = s.Shutdown.Enabled;
        _cancelShutdownItem!.Visible = _pending.Count > 0 || _countdown != null || _deferredToService;
        _updateItem!.Visible = _update != null;
        if (_update != null) _updateItem.Text = Loc.F("Update available: {0}", _update.Tag);
    }

    private DateTime _trayStamp = DateTime.MinValue;
    private string _trayText = "";

    private void UpdateTray(bool force = false)
    {
        if (_tray == null) return;
        // The shell is told about the icon at most every 2 s; status changes still refresh it at once via force.
        if (!force && (DateTime.UtcNow - _trayStamp).TotalSeconds < 2) return;
        _trayStamp = DateTime.UtcNow;

        string text;
        if (_last == null)
        {
            text = "WireView: " + Loc.T("searching for device…");
        }
        else
        {
            var s = _last;
            string temp = double.IsNaN(s.MaxTempC) ? "" : $" · {s.MaxTempC:0.0} °C";
            string faults = s.HasActiveFault ? Loc.T("FAULT:") + " " + Names(s.FaultStatus)
                : s.HasLoggedFault ? Loc.T("Faults logged earlier") : Loc.T("No faults");
            text = "WireView: " + Loc.F("{0} W · peak wire {1} A", s.TotalPowerW.ToString("0"), s.MaxPinCurrentA.ToString("0.00")) + temp + "\n" + faults;
        }
        if (_lastGpu is GpuSnapshot g)
            text += $"\nGPU {g.TempC:0} °C · {g.LoadPct:0} % · {g.PowerW:0} W";
        if (text.Length > 127) text = text[..127];
        if (text != _trayText)
        {
            _trayText = text;
            _tray.Text = text;
        }

        RenderTrayIcon(_last);
    }

    /// <summary>Tiny live bar chart of the six wires, tinted by overall status, in theme colours.</summary>
    private void RenderTrayIcon(SensorSnapshot? s)
    {
        const int size = 32;
        System.Drawing.Color Res(string key)
        {
            var c = ((WpfBrush)Resources[key]).Color;
            return System.Drawing.Color.FromArgb(c.R, c.G, c.B);
        }

        var color = Res(s == null ? "IdleBrush" : _alerting ? "CritBrush" : WidgetWindow.OverallLevel(s));
        var background = Res("PanelSolidBrush");

        // Bars use the same scale as the widget: full height = one wire's share of the cable rating.
        double limit = s == null ? 1 : WidgetWindow.WireLimitA(s);
        // 2 px steps: small current ripples don't redraw the icon.
        var heights = Enumerable.Range(0, SensorSnapshot.PinCount)
            .Select(i => s == null ? 3 : 3 + 2 * (int)Math.Round(9.5 * Math.Clamp(s.PinCurrent[i] / limit, 0, 1)))
            .ToArray();

        string key = $"{color.ToArgb()}:{background.ToArgb()}:{string.Join(",", heights)}";
        if (key == _iconKey) return;
        _iconKey = key;

        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bg = new SolidBrush(background);
            using var path = RoundedRect(new Rectangle(0, 0, size - 1, size - 1), 7);
            g.FillPath(bg, path);

            using var bar = new SolidBrush(color);
            const int barW = 3, gap = 1, left = 4, bottom = 27;
            for (int i = 0; i < heights.Length; i++)
                g.FillRectangle(bar, left + i * (barW + gap), bottom - heights[i], barW, heights[i]);
        }

        var handle = bmp.GetHicon();
        var old = _tray!.Icon;
        _tray.Icon = Icon.FromHandle(handle);
        old?.Dispose();
        if (_iconHandle != IntPtr.Zero) Native.DestroyIcon(_iconHandle);
        _iconHandle = handle;
    }

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
