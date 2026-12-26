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
    // In-game overlay (RivaTuner Statistics Server): written by a timer while it is on, whether or not the widget is shown.
    private readonly Overlay.RtssOverlay _overlay = new();
    // The same text in AmpTray's own overlay window instead (Settings.OverlayMode "window").
    private readonly Platform.OverlayWindowHost _overlayWindow = new();
    private bool _overlayInWindow; // what draws the overlay while it is on
    private DispatcherTimer? _overlayTimer;
    private bool _overlayOn, _overlayChecked;
    private volatile bool _overlayClosed;
    private bool? _mainShows; // Settings.MainWidgetShows as last applied
    private volatile bool _overlayUsed; // the overlay was on at some point in this run

    private Forms.NotifyIcon? _tray;
    private Forms.ContextMenuStrip? _menu;
    private Forms.ToolStripMenuItem? _showItem, _expandedItem, _topmostItem, _clickThroughItem, _logItem, _ackItem, _clearFaultsItem;
    private Forms.ToolStripMenuItem? _wiresItem, _tempsItem, _graphItem, _faultsItem, _gpuItem, _themeMenu;
    /// <summary>
    /// What the open menu means: the card whose widget it was opened from (null = card 1), and whether it was opened from
    /// a widget at all (else from the tray icon). Kept until the next opening: an item's click comes after the menu closed.
    /// </summary>
    private CardWatch? _menuCard;
    private bool _menuFromWidget;
    /// <summary>True only while <see cref="ShowWidgetMenu"/> is opening the menu, so its Opening leaves the target alone.</summary>
    private bool _openingFromWidget;
    private Forms.ToolStripMenuItem? _panelsMenu, _viewMenu, _openLogItem, _settingsItem, _exitItem, _updateItem;
    private UpdateInfo? _update;

    private string? _port;
    private SensorSnapshot? _last;
    private GpuSnapshot? _lastGpu;
    private string? _lastGpuId; // the card the GPU stats and graph are about
    private readonly AlertTracker _alerts = new();
    private readonly AlertMonitor _customAlerts = new();
    private IReadOnlyList<ActiveAlert> _raised = Array.Empty<ActiveAlert>();
    private ushort _faultStatus;
    private bool _alerting, _testing;
    private bool _canClear, _clearSent;
    private string _alertMessage = "";
    private DispatcherTimer? _testTimer, _fpsTimer;
    private readonly ShutdownMonitor _shutdown = new();
    private readonly System.Collections.Generic.HashSet<(ShutdownRule Rule, string Card)> _notifiedPending = new();
    private System.Collections.Generic.IReadOnlyList<PendingRule> _pending = Array.Empty<PendingRule>();
    private ShutdownCountdownWindow? _countdown;
    private (ShutdownRule Rule, string Card)? _countdownRule;
    /// <summary>A watcher for every other card in the settings (UI thread only).</summary>
    private readonly List<CardWatch> _extras = new();
    /// <summary>The floating widget of every other card that shows one (UI thread only). A kept watcher keeps its widget.</summary>
    private readonly Dictionary<CardWatch, WidgetWindow> _cardWidgets = new();
    /// <summary>The tray's "Show {card}" items, one per other card, after "Show widget".</summary>
    private readonly List<Forms.ToolStripMenuItem> _cardItems = new();
    /// <summary>Which GPU each meter's power follows (UI thread only); it only suggests, it never pairs.</summary>
    private readonly MeterPairing _pairing = new();
    /// <summary>The (meter, GPU) pairings already suggested in this run, so each is notified once.</summary>
    private readonly HashSet<(string Serial, string Gpu)> _pairingSuggested = new();
    /// <summary>Whether another card claims a meter; rebuilt in ApplySettings, read by the main poller's thread.</summary>
    private volatile Func<string, bool> _claims = _ => false;
    /// <summary>The main card's GPU name as last seen, so its label does not change while the GPU is briefly away.</summary>
    private string? _mainGpuName;
    private bool _shutdownIssued, _mutexWarned, _deferredToService;
    private bool _cancellingAll; // CancelPendingShutdown is closing the countdown: the service has been told already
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
                    Dispatcher.BeginInvoke(() => { WantMainWidget(); SetVisible(true); _window?.BringToFront(); });
            }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true, Name = "Show signal" }.Start();
        TopmostKeeper.HoldChanged += OnHoldChanged;

        // A crash on any thread: log it, record it, and let a fresh copy take over (see CrashRecovery).
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            FreezeDiagnostics.Fatal(ex.ExceptionObject as Exception);
            CrashRecovery.Handle(ex.ExceptionObject as Exception, "background", ReleaseSingleInstance);
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, ex) =>
        {
            FreezeDiagnostics.Error(FreezeEvent.TaskException, ex.Exception);
            ex.SetObserved(); LogError(ex.Exception, "task");
        };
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
            FreezeDiagnostics.Fatal(ex);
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
            FreezeDiagnostics.Error(FreezeEvent.UiException, ex.Exception);
            ex.Handled = true;
            _uiFailures.Enqueue(DateTime.UtcNow);
            while (_uiFailures.Count > 0 && DateTime.UtcNow - _uiFailures.Peek() > TimeSpan.FromMinutes(1)) _uiFailures.Dequeue();
            if (_uiFailures.Count < 5)
            {
                LogError(ex.Exception, "ui");
                return;
            }
            if (CrashRecovery.Handle(ex.Exception, "ui-loop", ReleaseSingleInstance))
            {
                FreezeDiagnostics.Fatal(ex.Exception);
                Environment.Exit(1);
            }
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
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.Startup);
        // Trace: which step of starting up has been reached (a = step). A user's widget once did not
        // answer for 26 s somewhere before step 10, with nothing recorded to say where.
        static void Step(int reached) => FreezeDiagnostics.Record(FreezeEvent.Startup, reached);
        _settings = Settings.Load();
        Step(1); // settings read
        // The floating widget always starts compact (expanded is a per-session view); a window or a
        // full-screen panel comes back the way it was left.
        if (_settings.View == Ui.ViewModes.Widget) _settings.Expanded = false;
        // Every widget starts compact: the other cards' too (theirs is always the floating widget).
        foreach (var card in _settings.ExtraCards) card.Expanded = false;
        ApplyInstallerLanguage(_settings);
        if (!_settings.StartupConfigured)
        {
            // Start with Windows is on by default; Settings → Window turns it off.
            // Never replace an entry that already exists (e.g. the installed copy's, when a portable copy runs).
            try { if (!StartupEnabled) StartupEnabled = true; } catch { }
            _settings.StartupConfigured = true;
            _settings.Save();
        }
        Step(2); // installer language and start-with-Windows settled
        Theme.Apply(Theme.Resolve(_settings));
        Loc.Apply(_settings.Language);
        Loc.Changed += OnLanguageChanged;
        Step(3); // theme and language applied

        _window = new WidgetWindow();
        Step(4); // main window created
        _window.MenuRequested += () => ShowWidgetMenu(null);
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
        _window.HiddenByUser += () => { _settings.Visible = false; _settings.Save(); ShowCardWidgets(); ShowMsiPsu(); RefreshMenu(); };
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
        Step(5); // main window placed

        _hotkey = new Ui.HotkeyController(new Platform.WindowsHotkey(), windows: true,
            () => _settings.ToggleHotkey, v => { _settings.ToggleHotkey = v; _settings.Save(); }, run => Dispatcher.BeginInvoke(run));
        _hotkey.Pressed += ToggleByHotkey;
        Step(6); // hotkey controller created

        BuildTray();
        Step(7); // tray icon and menu built

        // Reads the current claims each time (never the live settings list), so a settings change that claims or frees a meter is followed.
        _claims = CardSettings.ClaimedBy(_settings.ExtraCards);
        _poller = new DevicePoller(_settings.PollMs, _settings.WireViewSerial, serial => _claims(serial));
        _poller.ConnectionChanged += port => Dispatcher.BeginInvoke(() => OnConnectionChanged(port));
        _poller.Sample += s => Dispatcher.BeginInvoke(() => OnSample(s));
        _poller.ClearFaultsDone += r => Dispatcher.BeginInvoke(() => OnClearFaultsDone(r));

        _gpu = new GpuPoller(_settings.PollMs, _settings.GpuIndex, _settings.GpuId);
        _gpu.Sample += g => Dispatcher.BeginInvoke(() => OnGpuSample(g));
        Step(8); // device and GPU pollers created

        // Sleep/resume and clock changes make elapsed wall-clock time meaningless for the shutdown rules.
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.TimeChanged += OnTimeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        // Our text must not stay in games after AmpTray has gone, however it goes.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CloseOverlay();
        Step(9); // system events hooked

        // Should the service's shared readings be there but refuse to open, Settings → Logs says so
        // (a service that publishes there writes no files, so nothing else would tell). Set before
        // the first read is asked for, and written from another thread: the reader does not wait for a log.
        SharedPublication.OpenRefused = (which, error) => System.Threading.Tasks.Task.Run(() => AppLog.Warn("service", "shared-readings",
            "The background service's readings are in shared memory but could not be opened; they may be missing",
            ("readings", which == 1 ? "fps" : "psu"), ("error", error)));
        ApplySettings();
        Step(10); // settings applied (recorded as SettingsApply too)
        if (_settings.MainWidgetOnScreen) _window.Reveal();
        Step(11); // main window shown
        _ = _hotkey.StartAsync();
        _poller.Start();
        _gpu.Start();
        Step(12); // pollers started
        SyncExtras();
        Step(13); // other cards' widgets
        if (_settings.CheckUpdates) _ = CheckForUpdatesAsync();

        // FPS comes from the background service's fps.json; show the foreground process, else the busiest one.
        // The file is read on a thread of its own: this timer asks for a read and the result is shown
        // when it arrives. Reading it here froze the whole widget for as long as the file system took.
        var showFps = new UiPost(Dispatcher, UpdateFps);
        _fpsReader.Updated += showFps.Post;
        _fpsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(250, _settings.PollMs)) };
        _fpsTimer.Tick += (_, _) => OnFpsTick();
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
        foreach (var win in _cardWidgets.Values) win.ApplyLanguage();
        _msiPsuWindow?.ApplyLanguage();
        ApplyMenuTexts();
        UpdateRecording();
        _iconKey = "";
        UpdateTray(force: true);
        if (_alerting)
        {
            _window?.ShowAlert(_alertMessage, _settings.FlashWidget);
            foreach (var win in _cardWidgets.Values) win.ShowAlert(_alertMessage, _settings.FlashWidget);
            _msiPsuWindow?.ShowAlert(_alertMessage, _settings.FlashWidget);
        }
        RefreshMenu(); // the "Show {card}" items
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume) return;
        FreezeDiagnostics.Record(FreezeEvent.PowerResume);
        Dispatcher.BeginInvoke(() =>
        {
            AppLog.Info("power", "resume", "Resumed from sleep: reconnecting to the device and GPU");
            ResetShutdownTimers("resumed from sleep");
            // USB serial ports and the GPU driver come back a little after the OS does: look for them again now.
            _poller?.Reconnect();
            _gpu?.Reconnect();
            foreach (var w in _extras) w.Reconnect();
        });
    }

    private void OnTimeChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() => ResetShutdownTimers("system clock changed"));

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.DisplayChanged);
            if (_alerting) StartAlert(_alertMessage, raise: false); // re-cover the monitors
            _window?.ScreensChanged(); // a full-screen view follows its screen
            _msiPsuWindow?.QueueFit();
        });

    private void ResetShutdownTimers(string why)
    {
        bool hadSomething = _pending.Count > 0 || _countdown != null;
        _shutdown.Reset();
        _customAlerts.Reset(); // time spent asleep counts for an alert no more than for a shutdown
        _psuProtection.Reset();
        foreach (var w in _extras) { w.Rules.Reset(); w.Alerts.Reset(); }
        _pending = Array.Empty<PendingRule>();
        _window?.ShowShutdownPending(null, 0);
        foreach (var win in _cardWidgets.Values) win.ShowShutdownPending(null, 0);
        _msiPsuWindow?.ShowShutdownPending(null, 0);
        _countdown?.Abort();
        _countdown = null;
        if (hadSomething)
        {
            PcShutdown.Log(_settings.LogFolder, $"Shutdown timers reset: {why}");
            PcShutdown.LogEventLater(() => AppLog.Info("shutdown", "reset", "Shutdown timers reset: " + why));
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

    private readonly LatestValue<FpsSnapshot?> _fpsReader = new(FpsSnapshot.TryRead, "FPS snapshot");
    private FpsSnapshot? _lastFpsSnapshot;
    private DateTime _lastFpsSnapshotAt;
    private int _lastFpsPid;
    private DateTime _lastFpsPickAt;

    private bool FpsWanted => _window != null && (_window.Shown || _msiPsuWindow?.Shown == true) && _settings.ShowFps;

    private void OnFpsTick()
    {
        // Keeps the answer to "is the service running" fresh for whoever needs it next (the shutdown
        // rules, the PSU card), so that an old answer can only mean the question itself is stuck.
        ServiceManager.RunningLastKnown();
        if (!FpsWanted) return;
        // A read still running from an earlier tick (a slow or blocked file): show what there is,
        // so that it goes to n/a as it ages instead of standing still.
        if (!_fpsReader.Request()) UpdateFps();
    }

    private void UpdateFps()
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.UiFps);
        if (!FpsWanted || _window == null) return;

        // The latest snapshot the background reader got, judged for age here, when it is shown.
        // Keep the previous one for a moment if a read failed (file being replaced by the service).
        FpsSnapshot? snap = _fpsReader.TryGet(out var read, out _) ? read : null;
        if (snap is { IsStale: true }) snap = null;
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
        foreach (var win in _cardWidgets.Values) win.ShowFps(pick?.Fps, pick?.Name, snap != null || ServiceManager.IsRunningCached());
        _msiPsuWindow?.ShowFps(pick?.Fps, pick?.Name, snap != null || ServiceManager.IsRunningCached());
        FpsDebug(snap, pick);
    }

    private DateTime _fpsDebugAt;
    private int _fpsDebugWriting;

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
            string top = string.Join(", ", snap.Processes.Take(4).Select(e => $"{e.Name}[{e.Pid}]:{e.Fps:0}"));
            string monitor = _settings.Monitor;
            string when = DateTime.Now.ToString("HH:mm:ss");
            string age = (DateTime.Now - snap.Timestamp).TotalSeconds.ToString("0.0");
            // Looking up a process and appending to a file can both wait on the system: not on this thread.
            // One note at a time; while one is stuck, later ones are dropped.
            if (Interlocked.Exchange(ref _fpsDebugWriting, 1) != 0) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    string fgName;
                    try { using var p = System.Diagnostics.Process.GetProcessById((int)fg); fgName = p.ProcessName; } catch { fgName = "?"; }
                    File.AppendAllText(Path.Combine(Settings.AppDataFolder, "fps_debug.log"),
                        $"{when}  n/a  foreground={fgName}[{fg}] monitor='{monitor}' snapshotAge={age}s top={top}{Environment.NewLine}");
                }
                catch
                {
                    // Diagnostics only.
                }
                finally { Volatile.Write(ref _fpsDebugWriting, 0); }
            });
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
        // A Cancel clicked just before Exit still has to reach the service; briefly, and never for long.
        ServiceStandDown.Finish(TimeSpan.FromSeconds(1));
        // Behind the shutdown entries still queued, and through their writer: written directly, this
        // line would wait without a bound for an entry of theirs that is stuck in the event log.
        int exitCode = e.ApplicationExitCode;
        PcShutdown.LogEventLater(() => AppLog.Info("app", "exit", "AmpTray exiting", ("code", exitCode)));
        PcShutdown.FlushEvents(TimeSpan.FromMilliseconds(500));
        TopmostKeeper.StopUrgentRecovery();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.TimeChanged -= OnTimeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _hotkey?.Dispose();
        CloseMsiPsu();
        _fpsReader.Dispose();
        CloseOverlay();
        _poller?.Dispose();
        _gpu?.Dispose();
        CloseCardWidgets();
        StopExtras();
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
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.SettingsApply, _settings.PollMs);
        if (_window == null) return;
        var s = _settings;
        s.FillCardLooks(); // a card added just now looks like card 1 until it is given a look of its own

        Theme.Apply(Theme.Resolve(s));
        Loc.Apply(s.Language);
        _window.SetView(s.View, s.FullScreenMonitor);
        // "Always on top" (card 1's) also decides whether the widget, fault flash and countdown are pushed back above games.
        // Another card's widget that is on top is kept there on its own account (TopmostKeeper.Register, always).
        TopmostKeeper.Enabled = s.Topmost;
        // Over a fullscreen game the widgets are held back (issue #12): always in exclusive fullscreen, and with this
        // setting for any fullscreen program in front. An alert that brings the widget to the front is never held.
        TopmostKeeper.HideInFullscreen = s.HideInFullscreen;
        TopmostKeeper.AlertInFront = _alerting && s.BringToFront;
        _window.SetTopmost(s.Topmost);
        // Card 1's "Show widget" switched, or the last other card gone: its widget follows, the others stay as they are.
        // At least one widget is always on: no other card shows one (the last was switched off or removed), so card 1's
        // switch goes back on for good, here, before any widget is shown or hidden.
        ApplyMsiPsu(); // presence must be confirmed before a PSU-only choice can hide card 1
        if (!s.ExtraCards.Any(c => c.Shows) && !s.PsuWidgetAvailable) s.MainWidgetShown = true;
        bool mainShows = s.MainWidgetShows;
        if (_mainShows is { } before && before != mainShows)
        {
            if (!mainShows)
            {
                // Settings, where the switch is, may belong to card 1's window: let go first, or it is hidden with it.
                if (_settingsWindow is { Owner: not null } dialog) { dialog.Owner = null; dialog.Topmost = false; }
                _window.Conceal();
            }
            else if (s.Visible) _window.RevealQuietly();
        }
        _mainShows = mainShows;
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
        ApplyMainPanels();
        _window.SetTopBar(s.ShowGpuTemp, s.ShowFps);
        _window.SetGraph(_history, s.GraphWindowSeconds, s.PollMs);
        _window.SetGpuGraph(_gpuHistory);
        _window.SetClearFaultsAllowed(s.CanClearFaults);
        _canClear = CanClearNow(_last); // the tray menu is refreshed below
        _window.SetExpanded(s.Expanded);
        _window.RefreshTheme();
        _claims = CardSettings.ClaimedBy(s.ExtraCards);
        if (_poller != null)
        {
            _poller.IntervalMs = s.PollMs;
            _poller.WantedSerial = s.WireViewSerial;
        }
        if (_fpsTimer != null) _fpsTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(250, s.PollMs)); // FPS updates at the same rate
        _shutdown.MaxGap = TimeSpan.FromSeconds(Math.Max(10, s.PollMs * 4 / 1000.0));
        _customAlerts.MaxGap = _shutdown.MaxGap;
        if (_gpu != null)
        {
            _gpu.IntervalMs = s.PollMs;
            _gpu.DeviceIndex = s.GpuIndex;
            _gpu.DeviceId = s.GpuId;
        }
        _pairing.PollInterval = TimeSpan.FromMilliseconds(s.PollMs);
        if (_poller != null) SyncExtras(); // _poller is null until start-up has wired everything; start-up then calls it
        if (!s.LogEnabled)
        {
            _logger.Close();
            foreach (var w in _extras) w.Logger.Close();
        }
        UpdateRecording();

        if (_alerting) StartAlert(_alertMessage, raise: false); // re-run with the new alert options

        _window.SetShutdownArmed(s.Shutdown.Enabled, ArmedRules());
        foreach (var win in _cardWidgets.Values) win.SetShutdownArmed(s.Shutdown.Enabled, ArmedRules());
        if (!s.Shutdown.Enabled)
        {
            _psuProtection.ResetShutdown();
            _shutdown.Reset();
            foreach (var w in _extras) w.Rules.Reset();
            _pending = Array.Empty<PendingRule>();
            _window.ShowShutdownPending(null, 0);
            foreach (var win in _cardWidgets.Values) win.ShowShutdownPending(null, 0);
            _msiPsuWindow?.ShowShutdownPending(null, 0);
            _countdown?.Abort();
            _countdown = null;
        }

        ApplyOverlay();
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
    public void PreviewOpacity()
    {
        ApplyOpacity();
        if (_msiPsuWindow != null) _msiPsuWindow.SetOpacity(_settings.MsiPsu.Look.Opacity, _settings.MsiPsu.Look.OpaqueOnHover);
    }

    /// <summary>Live preview while a text size slider is being dragged.</summary>
    public void PreviewTextSize()
    {
        ApplyTextSize();
        _msiPsuWindow?.SetTextScale(_settings.MsiPsu.Look.TextScale, 1);
    }

    public (double Gain, bool FewerPanelsHelp)? WindowTextSize => _window?.WindowTextSize;

    private void ApplyTextSize()
    {
        _window?.SetTextScale(Math.Clamp(_settings.TextScale, Settings.MinTextScale, Settings.MaxTextScale),
            Math.Clamp(_settings.WindowTextScale, Settings.MinTextScale, Settings.MaxTextScale));
        foreach (var (w, win) in _cardWidgets) ApplyCardTextSize(w, win);
    }

    private void ApplyOpacity()
    {
        _window?.SetOpacity(Math.Clamp(_settings.Opacity, Settings.MinOpacity, 1.0), _settings.OpaqueOnHover);
        foreach (var (w, win) in _cardWidgets) ApplyCardOpacity(w, win);
    }

    /// <summary>The text size of a card's widget (its own).</summary>
    private double CardScale(CardWatch w) => Math.Clamp(LookOf(w).TextScale, Settings.MinTextScale, Settings.MaxTextScale);

    private void ApplyCardTextSize(CardWatch w, WidgetWindow win) =>
        win.SetTextScale(CardScale(w), Math.Clamp(_settings.WindowTextScale, Settings.MinTextScale, Settings.MaxTextScale));

    private void ApplyCardOpacity(CardWatch w, WidgetWindow win)
    {
        var look = LookOf(w);
        win.SetOpacity(Math.Clamp(look.Opacity, Settings.MinOpacity, 1.0), look.OpaqueOnHover);
    }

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

    public IReadOnlyList<GpuInfo> Gpus => _gpu?.Gpus ?? Array.Empty<GpuInfo>();

    public string LogStatus =>
        !_settings.LogEnabled ? Loc.T("Logging is off.")
        : _logger.LastError != null ? Loc.F("Can't write the log right now: {0}", _logger.LastError)
        : _logger.CurrentFile != null ? Loc.F("Writing to {0}", _logger.CurrentFile)
        : Loc.T("Logging starts with the next sample from the device.");

    private void OpenSettings() => OpenSettings(null);

    /// <summary>A hold over a fullscreen game began or ended: Settings belongs to the panel window again once that is back.</summary>
    private void OnHoldChanged()
    {
        if (_settingsWindow != null) KeepInFront(_settingsWindow, activate: false); // the game keeps the keyboard
        // A countdown opened while the panel was held belongs to nothing; with the panel back it must stay in front of
        // it, whatever is clicked.
        if (_window?.DialogOwner is { } owner)
            foreach (var countdown in Windows.OfType<ShutdownCountdownWindow>().ToArray())
                if (countdown.Owner == null && countdown.IsVisible) countdown.Owner = owner;
    }

    private void OpenSettings(string? page)
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.SettingsOpen);
        if (_settingsWindow != null)
        {
            _settingsWindow.GoTo(page);
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(_settings, this, page);
        _settingsWindow.Closed += (_, _) =>
        {
            FreezeDiagnostics.Record(FreezeEvent.SettingsClose);
            _settingsWindow = null; Native.TrimMemory();
        };
        _settingsWindow.Show();
        KeepInFront(_settingsWindow);
        _settingsWindow.Activate();
    }

    /// <summary>
    /// Keeps a dialog in front of the window or full-screen panel, which may be always on top and
    /// cover the whole screen: the dialog belongs to it, and is always on top whenever it is. (Being
    /// given an owner does not by itself lift a window that is already open above an always-on-top one.)
    /// Floating cards also require the topmost band while any of them is always on top.
    /// <paramref name="activate"/>: also make it the window in front, as when the user opened it or changed the view;
    /// not when it only follows a hold over a game that began or ended.
    /// </summary>
    private void KeepInFront(Window dialog, bool activate = true)
    {
        // The panel is held back over a fullscreen game: the dialog was let go of (TopmostKeeper) and stays as it is,
        // on top or not; it belongs to the panel again when the hold ends (OnHoldChanged).
        if (_window?.DialogOwnerHeld == true) return;
        var owner = _window?.DialogOwner ?? _msiPsuWindow?.DialogOwner;
        bool top = owner is { Topmost: true } || Windows.OfType<Window>()
            .Any(w => w is WidgetWindow or PanelWindow && w.IsVisible && w.WindowState != WindowState.Minimized
                && w.Topmost && !TopmostKeeper.IsHeld(w));
        if (!ReferenceEquals(dialog.Owner, owner)) dialog.Owner = owner;
        if (dialog.Topmost != top) dialog.Topmost = top;
        if (activate && (owner != null || top) && dialog.IsVisible)
        {
            // Another card can just have been shown above this one without changing its owner or band.
            Native.SetWindowPos(new System.Windows.Interop.WindowInteropHelper(dialog).Handle,
                top ? Native.HWND_TOPMOST : IntPtr.Zero, 0, 0, 0, 0, 0x1 | 0x2 | 0x10);
            dialog.Activate();
        }
    }

    // ===== Device events (UI thread) =====
    private void OnConnectionChanged(string? port)
    {
        _port = port;
        if (port != null) AppLog.Info("device", "connected", "WireView connected on " + port, ("port", port));
        else AppLog.Warn("device", "disconnected", "WireView disconnected");
        if (port != null) RecheckMainMeter(now: true); // a meter for card 1 after all: its panels are back before the first reading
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
            RecheckMainMeter(now: true);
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
        if (_poller?.Serial is { Length: > 0 } serial) FeedPairing(serial, s, MainGpuUuid);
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
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.UiGpu, g == null ? 0 : 1);
        // A reading without a UUID is not another card, and is not remembered as one.
        if (GpuInfo.IsAnother(ref _lastGpuId, g?.Uuid))
        {
            // Another card: its peaks, energy and graph are not the last one's.
            _gpuStats.Reset();
            _gpuHistory.Clear();
            // Nor are its GPU rule's and GPU alerts' timers.
            _shutdown.Reset(ShutdownRule.GpuTemperature);
            _customAlerts.ResetGpu();
        }
        _lastGpu = g;
        if (!string.IsNullOrWhiteSpace(g?.Name)) _mainGpuName = g.Name;
        if (g != null)
        {
            AddOtherGpus(g.Uuid);
            _gpuStats.Add(g);
            _gpuHistory.Add(g.Timestamp, g.PowerW);
        }
        _window?.ShowGpu(g, _gpuStats);
        _msiPsuWindow?.ShowGpu(g, _gpuStats);
        RecheckMainMeter(now: false);
        EvaluateShutdown(deviceFresh: false, gpuFresh: g != null);
        UpdateAlerts(deviceFresh: false, gpuFresh: g != null);
        UpdateTray();
    }

    // ===== Other cards =====

    /// <summary>
    /// One CardWatch per other card in the settings. A card whose id, GPU and meter are unchanged keeps its watcher (and its
    /// rule timers); the others get a new one, the removed ones are disposed. Their late events are ignored by <see cref="OnExtra"/>.
    /// </summary>
    private void SyncExtras()
    {
        var cards = _settings.ExtraCards;
        int pollMs = _settings.PollMs;
        var tags = CardSettings.FileTags(cards);
        var before = new List<CardWatch>(_extras);
        // A kept watcher keeps its CSV name through a rename; a new card must not take that name.
        var keptTags = new HashSet<string>(before.Where(w => cards.Any(w.Matches)).Select(w => w.FileTag), StringComparer.OrdinalIgnoreCase);
        int added = 0;
        var gone = CardWatch.Reconcile(_extras, cards, card =>
        {
            added++;
            string tag = tags.TryGetValue(card.Id, out var t) ? t : card.FileTag();
            if (keptTags.Contains(tag)) tag = card.Id;
            var w = new CardWatch(card, pollMs, tag);
            w.Changed += (c, df, gf) => Dispatcher.BeginInvoke(() => OnExtra(c, df, gf));
            w.ConnectionChanged += (c, port) => Dispatcher.BeginInvoke(() =>
            {
                if (!_extras.Contains(c)) return;
                if (port != null) AppLog.Info("device", "connected", $"WireView connected on {port} ({c.Label})", ("port", port), ("card", c.Card.Id));
                else AppLog.Warn("device", "disconnected", $"WireView disconnected ({c.Label})", ("card", c.Card.Id));
                if (port == null && _cardWidgets.TryGetValue(c, out var win)) win.ShowDisconnected(null);
                UpdateTray(force: true);
            });
            w.Start();
            return w;
        });
        foreach (var w in _extras) if (before.Contains(w)) w.SetPollMs(pollMs);
        if (added > 0 || gone.Count > 0)
            AppLog.Info("cards", "watchers", $"Card watchers: {_extras.Count - added} kept, {added} added, {gone.Count} removed");
        SyncCardWidgets(); // closes the widgets of the watchers that went
        foreach (var w in gone) w.Dispose();
    }

    private void StopExtras()
    {
        var gone = new List<CardWatch>(_extras);
        _extras.Clear();
        foreach (var w in gone) w.Dispose();
    }

    private void OnExtra(CardWatch w, bool deviceFresh, bool gpuFresh)
    {
        if (!_extras.Contains(w)) return; // removed or replaced by a settings change meanwhile
        w.Record(deviceFresh, gpuFresh);
        if (_cardWidgets.TryGetValue(w, out var win))
        {
            if (deviceFresh && w.Last is { } last) win.ShowSample(last, w.Port ?? "?", w.Stats);
            if (!deviceFresh)
            {
                // A GPU reading, or the GPU went away (its last reading is then gone): as on Linux.
                win.ShowGpu(w.LastGpu, w.GpuStats);
                // A connection change, or the GPU went away: no meter reading means the meter part shows it is searching.
                if (!gpuFresh && w.Last == null) win.ShowDisconnected(null);
            }
        }
        if (_settings.LogEnabled) w.Log(deviceFresh, gpuFresh, _settings.LogFolder, _settings.LogIntervalSeconds);
        EvaluateShutdown(false, false, w, deviceFresh, gpuFresh);
        UpdateAlerts(false, false, w, deviceFresh, gpuFresh);
        UpdateTray();
        if (deviceFresh && w.Last is { } s && w.Card.WireViewSerial.Length > 0) FeedPairing(w.Card.WireViewSerial, s, w.Card.GpuId);
    }

    // ===== Other cards' widgets =====

    /// <summary>The card in the settings that <paramref name="w"/> watches (the watcher holds a copy).</summary>
    private CardSettings? StoredCard(CardWatch w) => _settings.ExtraCards.FirstOrDefault(c => c.Id == w.Card.Id);

    /// <summary>How a card's widget looks: the card's own look in the settings (the watcher holds a copy of the card).</summary>
    private IWidgetLook LookOf(CardWatch w) => StoredCard(w) is { } card ? _settings.LookOf(card) : w.Card.Look ?? (IWidgetLook)_settings;

    /// <summary>
    /// One floating widget per other card that shows one: made for a card switched on, closed for one switched off or
    /// removed, and every one given its card's look. Runs after every reconcile (so with every ApplySettings).
    /// </summary>
    private void SyncCardWidgets()
    {
        if (_window == null) return;
        foreach (var (w, win) in _cardWidgets.Where(kv => !_extras.Contains(kv.Key) || !kv.Key.Card.Shows).ToList())
        {
            _cardWidgets.Remove(w);
            CloseQuietly(win);
        }
        foreach (var w in _extras)
        {
            if (!w.Card.Shows) continue;
            bool made = !_cardWidgets.TryGetValue(w, out var win);
            if (win == null)
            {
                win = MakeCardWidget(w);
                _cardWidgets[w] = win;
            }
            ApplyCardLook(w, win);
            if (made) ShowCardState(w, win);
        }
        ShowCardWidgets();
        RefreshMenu();
    }

    private WidgetWindow MakeCardWidget(CardWatch w)
    {
        var win = new WidgetWindow();
        win.UseOwnColours(); // its own opacity, whatever card 1's is
        win.MenuRequested += () => ShowWidgetMenu(w);
        win.Moved += () =>
        {
            // Without the pixel shift, as for card 1.
            double left = win.AnchorLeft, top = win.AnchorTop;
            if (!double.IsFinite(left) || !double.IsFinite(top)) return;
            w.Card.Left = left;
            w.Card.Top = top;
            if (StoredCard(w) is { } c)
            {
                c.Left = left;
                c.Top = top;
            }
            _settings.Save();
        };
        win.ExpandToggleRequested += () => ToggleCardExpanded(w);
        win.SettingsRequested += () => OpenSettings(SettingsWindow.CardPrefix + w.Card.Id); // its own page
        win.HiddenByUser += () => SetCardShown(w, false);
        win.ResetStatsRequested += () =>
        {
            w.ResetStats();
            if (w.Last is { } s) win.ShowSample(s, w.Port ?? "?", w.Stats);
            if (w.LastGpu != null) win.ShowGpu(w.LastGpu, w.GpuStats);
        };
        win.AcknowledgeRequested += Acknowledge;
        win.ShutdownCancelRequested += CancelPendingShutdown;
        // Clearing faults, the update banner and the window views are card 1's only.
        win.Closed += (_, _) =>
        {
            // Closed by something other than this app (we take a widget out of the list before closing it): as hidden by the user.
            if (!_cardWidgets.TryGetValue(w, out var current) || !ReferenceEquals(current, win)) return;
            _cardWidgets.Remove(w);
            Dispatcher.BeginInvoke(() => { if (_extras.Contains(w)) SetCardShown(w, false); });
        };
        PlaceCardWidget(win, w);
        return win;
    }

    /// <summary>
    /// Its saved place, kept on the screens; not placed yet: beside card 1's widget, to its left, in the first place (one
    /// widget width and a margin apart) where it covers no other widget.
    /// </summary>
    private void PlaceCardWidget(WidgetWindow win, CardWatch w)
    {
        var work = SystemParameters.WorkArea;
        // Card 1's width (where this one starts from) and this card's own.
        double mainWidth = Ui.ColumnFlow.WidgetWidth(false, Math.Clamp(_settings.TextScale, Settings.MinTextScale, Settings.MaxTextScale));
        double width = Ui.ColumnFlow.WidgetWidth(false, CardScale(w));
        double left, top;
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double vr = vl + SystemParameters.VirtualScreenWidth, vb = vt + SystemParameters.VirtualScreenHeight;
        if (w.Card.Left is double l && w.Card.Top is double t)
        {
            // Kept on the screens if monitors changed since, as card 1's.
            left = Math.Clamp(l, vl, Math.Max(vl, vr - 120));
            top = Math.Clamp(t, vt, Math.Max(vt, vb - 80));
        }
        else
        {
            double mainLeft, mainTop;
            if (_window != null && _settings.View == Ui.ViewModes.Widget && _window.IsVisible && double.IsFinite(_window.AnchorLeft) && double.IsFinite(_window.AnchorTop))
            {
                mainLeft = _window.AnchorLeft;
                mainTop = _window.AnchorTop;
            }
            else
            {
                mainLeft = _settings.Left ?? work.Right - (mainWidth + 20) - 12;
                mainTop = _settings.Top ?? work.Top + 12;
            }
            // The working area of the screen card 1's widget is on (the primary one when that is not known).
            if (_window is { IsVisible: true } && PresentationSource.FromVisual(_window)?.CompositionTarget is { } target)
            {
                var toDevice = target.TransformToDevice;
                var area = Forms.Screen.FromPoint(new System.Drawing.Point((int)((mainLeft + 20) * toDevice.M11), (int)((mainTop + 20) * toDevice.M22))).WorkingArea;
                work = new Rect(area.Left / toDevice.M11, area.Top / toDevice.M22, area.Width / toDevice.M11, area.Height / toDevice.M22);
            }
            // What it must not cover: card 1's widget (or where it would be) and the other cards' widgets, placed or saved.
            var taken = new List<Spot>();
            if (_window != null && _settings.View == Ui.ViewModes.Widget && _window.IsVisible && double.IsFinite(_window.AnchorLeft) && double.IsFinite(_window.AnchorTop))
                taken.Add(SpotOf(_window, mainWidth));
            else taken.Add(new Spot(mainLeft, mainTop, mainWidth, UnknownHeight));
            foreach (var other in _extras)
            {
                if (ReferenceEquals(other, w) || !other.Card.Shows) continue;
                double otherWidth = Ui.ColumnFlow.WidgetWidth(false, CardScale(other));
                if (_cardWidgets.TryGetValue(other, out var ow))
                {
                    if (!ReferenceEquals(ow, win)) taken.Add(SpotOf(ow, otherWidth));
                }
                else if (other.Card.Left is double ol && other.Card.Top is double ot) taken.Add(new Spot(ol, ot, otherWidth, UnknownHeight));
            }
            // Not saved until the user moves it.
            (left, top) = FreeSpot(mainLeft, mainTop, width, UnknownHeight, 12, 80, work.Left, work.Top, work.Right, work.Bottom, taken);
        }
        win.WindowStartupLocation = WindowStartupLocation.Manual;
        win.Left = left;
        win.Top = top;
    }

    /// <summary>The height taken for a widget that has not been laid out yet.</summary>
    private const double UnknownHeight = 200;

    /// <summary>A widget's place on the desktop.</summary>
    private readonly record struct Spot(double X, double Y, double W, double H)
    {
        public bool Overlaps(Spot o) => X < o.X + o.W && o.X < X + W && Y < o.Y + o.H && o.Y < Y + H;
    }

    /// <summary>Where a widget is (or is placed to appear): its place without the pixel shift, its size once laid out (else <paramref name="width"/> wide).</summary>
    private static Spot SpotOf(WidgetWindow win, double width)
    {
        bool shown = win.IsVisible && double.IsFinite(win.AnchorLeft) && double.IsFinite(win.AnchorTop);
        double x = shown ? win.AnchorLeft : win.Left, y = shown ? win.AnchorTop : win.Top;
        bool laidOut = win.IsVisible && win.ActualWidth > 0 && win.ActualHeight > 0;
        return new Spot(double.IsFinite(x) ? x : 0, double.IsFinite(y) ? y : 0,
            laidOut ? win.ActualWidth : width, laidOut ? win.ActualHeight : UnknownHeight);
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

    /// <summary>Compact or expanded, for one other card's widget: from its own button and from its right-click menu.</summary>
    private void ToggleCardExpanded(CardWatch w)
    {
        if (!_cardWidgets.TryGetValue(w, out var win)) return;
        bool expanded = !w.Card.Expanded;
        w.Card.Expanded = expanded;
        if (StoredCard(w) is { } c) c.Expanded = expanded;
        ApplyCardPanels(w, win, expanded);
        win.SetExpanded(expanded);
        _settings.Save();
    }

    /// <summary>
    /// The card's own look on its widget (panels, top bar, text size, opacity, on top, screen care, graph): always the
    /// floating widget, with its own expanded state. Lock (click-through) and the FPS counter are the same for every widget.
    /// </summary>
    private void ApplyCardLook(CardWatch w, WidgetWindow win)
    {
        var s = LookOf(w);
        win.SetTopmost(s.Topmost);
        win.SetClickThrough(_settings.ClickThrough);
        ApplyCardOpacity(w, win);
        win.SetScreenCare(s.PixelShift, s.DimWhenIdle);
        ApplyCardTextSize(w, win);
        ApplyCardPanels(w, win, w.Card.Expanded);
        win.SetTopBar(s.ShowGpuTemp, _settings.ShowFps);
        win.SetGraph(w.History, s.GraphWindowSeconds, _settings.PollMs);
        win.SetGpuGraph(w.GpuHistory);
        win.SetClearFaultsAllowed(false);
        win.SetExpanded(w.Card.Expanded);
        win.RefreshTheme();
    }

    /// <summary>
    /// As for card 1's floating widget, with the card's own choices: they apply to the compact view; expanded shows
    /// everything. A card without a WireView shows only what it has: no wires, temperatures, faults or meter header.
    /// </summary>
    private void ApplyCardPanels(CardWatch w, WidgetWindow win, bool expanded)
    {
        var s = LookOf(w);
        bool meter = w.Card.WireViewSerial.Length > 0;
        if (!expanded) win.SetPanels(meter && s.ShowWires, meter && s.ShowTemps, s.ShowGraph, meter && s.ShowFaults, s.ShowGpu);
        else win.SetPanels(meter, meter, true, meter, true);
        win.SetMeterless(!meter);
    }

    /// <summary>A new widget catches up: the card's readings, the alert and shutdown banners, the badges.</summary>
    private void ShowCardState(CardWatch w, WidgetWindow win)
    {
        if (w.Last is { } s) win.ShowSample(s, w.Port ?? "?", w.Stats);
        else win.ShowDisconnected(null);
        win.ShowGpu(w.LastGpu, w.GpuStats);
        win.SetRecording(_settings.LogEnabled, LogStatus);
        win.SetShutdownArmed(_settings.Shutdown.Enabled, ArmedRules());
        var next = _pending.OrderBy(p => p.Remaining).FirstOrDefault();
        win.ShowShutdownPending(next, Math.Max(0, _pending.Count - 1));
        if (_alerting) win.ShowAlert(_alertMessage, _settings.FlashWidget);
    }

    private string ArmedRules()
    {
        var rules = ShutdownMonitor.ActiveRuleDescriptions(_settings.Shutdown).ToList();
        if (_settings.MsiPsu.CanMonitor)
            rules.AddRange(_settings.MsiPsu.ShutdownRules.Where(r => r.Enabled).Select(r => r.Describe()));
        return rules.Count == 0 ? Loc.T("(no rules enabled)") : string.Join("\n", rules);
    }

    /// <summary>Shown while AmpTray is (Settings.Visible), hidden with it. Never takes the keyboard from what is in front.</summary>
    private void ShowCardWidgets()
    {
        foreach (var (w, win) in _cardWidgets.ToList())
        {
            if (_settings.Visible && w.Card.Shows)
            {
                if (!win.IsVisible) win.RevealQuietly();
            }
            else if (win.IsVisible) win.Conceal();
        }
    }

    /// <summary>The tray item or the widget's own close: switches the card's widget on or off, and saves.</summary>
    private void SetCardShown(CardWatch w, bool show)
    {
        w.Card.Show = show;
        if (StoredCard(w) is { } c) c.Show = show;
        _settings.Save();
        ApplySettings();
    }

    private static void CloseQuietly(WidgetWindow win)
    {
        try { win.Close(); }
        catch (InvalidOperationException) { /* already closing */ }
    }

    /// <summary>Exit: every other card's widget goes.</summary>
    private void CloseCardWidgets()
    {
        var all = _cardWidgets.Values.ToList();
        _cardWidgets.Clear(); // first, so their Closed handlers do not take it for the user hiding them
        foreach (var win in all) CloseQuietly(win);
    }

    /// <summary>The tray's "Show {card}" items, one per other card, right after "Show widget"; none with one card.</summary>
    private void RefreshCardItems()
    {
        if (_menu == null || _showItem == null) return;
        if (_cardItems.Count != _extras.Count)
        {
            foreach (var item in _cardItems)
            {
                _menu.Items.Remove(item);
                item.Dispose();
            }
            _cardItems.Clear();
            int at = _menu.Items.IndexOf(_showItem) + 1;
            for (int i = 0; i < _extras.Count; i++)
            {
                var item = new Forms.ToolStripMenuItem();
                item.Click += (_, _) =>
                {
                    if (item.Tag is string id && _extras.FirstOrDefault(x => x.Card.Id == id) is { } card) SetCardShown(card, !card.Card.Shows);
                };
                _menu.Items.Insert(at + i, item);
                _cardItems.Add(item);
            }
        }
        for (int i = 0; i < _extras.Count; i++)
        {
            var w = _extras[i];
            var item = _cardItems[i];
            item.Tag = w.Card.Id;
            string text = string.Format(Loc.T("Show {0}"), w.Label);
            if (item.Text != text) item.Text = text;
            item.Checked = w.Card.Shows;
        }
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

    // ===== Meter pairing suggestion =====

    /// <summary>The GPU card 1 is paired with: the chosen one, else the one it reads.</summary>
    private string MainGpuUuid => _settings.GpuId.Length > 0 ? _settings.GpuId : _lastGpuId ?? "";

    /// <summary>Board power of every GPU read in the last few polls (uuid → W): card 1's and every other card's.</summary>
    private Dictionary<string, double> FreshGpuPower(DateTime now)
    {
        var power = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (_lastGpu is { } g && (now - g.Timestamp).TotalSeconds < 10 && g.Uuid.Length > 0) power[g.Uuid] = g.PowerW;
        foreach (var w in _extras)
            if (w.FreshGpu(now) is { } x && x.Uuid.Length > 0) power[x.Uuid] = x.PowerW;
        return power;
    }

    /// <summary>
    /// One fresh meter sample for the pairing check. Once the meter clearly follows a GPU other than its card's,
    /// says so once per (meter, GPU) in this run: a log line and a notification. Never changes the pairing.
    /// </summary>
    private void FeedPairing(string serial, SensorSnapshot s, string cardGpu)
    {
        if (Gpus.Count(g => g.Uuid.Length > 0) < MeterPairing.MinGpus) return; // one GPU: nothing to tell apart
        _pairing.Add(serial, s.Timestamp, s.TotalPowerW, FreshGpuPower(DateTime.Now), Gpus.Count(g => g.Uuid.Length > 0));
        if (_pairing.Follows(serial) is not { } uuid || string.Equals(uuid, cardGpu, StringComparison.OrdinalIgnoreCase)) return;
        if (!_pairingSuggested.Add((serial.ToUpperInvariant(), uuid.ToUpperInvariant()))) return;
        string label = Gpus.FirstOrDefault(g => string.Equals(g.Uuid, uuid, StringComparison.OrdinalIgnoreCase))?.Label ?? uuid;
        AppLog.Info("cards", "pairing-suggested", $"The WireView {serial} follows {label}, not its card's GPU", ("serial", serial), ("gpu", uuid), ("card-gpu", cardGpu));
        if (_settings.Notify) _tray?.ShowBalloonTip(10000, Loc.T("WireView pairing"),
            string.Format(Loc.T("The WireView's power follows {0}. Open Settings to pair them."), label), Forms.ToolTipIcon.Info);
    }

    /// <summary>For Settings: the meter card 1 is connected to now, "" when none.</summary>
    public string MainMeterInUse => _poller?.Serial is { Length: > 0 } serial && _port != null ? serial : "";

    /// <summary>For Settings: whether a card is reading this meter now (card 1's poller or another card's has its port open). Nothing is sent to a meter for it.</summary>
    public bool MeterConnected(string serial) =>
        serial.Length > 0
        && ((_port != null && string.Equals(_poller?.Serial, serial, StringComparison.OrdinalIgnoreCase))
            || _extras.Any(w => w.Port != null && string.Equals(w.Card.WireViewSerial, serial, StringComparison.OrdinalIgnoreCase)));

    /// <summary>For Settings → Cards: a connected meter whose power follows a GPU other than its card's, or null.</summary>
    public (string Serial, string GpuUuid)? PairingSuggestion
    {
        get
        {
            if (_poller?.Serial is { Length: > 0 } main && _port != null && Suggest(main, MainGpuUuid) is { } a) return a;
            foreach (var w in _extras)
                if (w.Last != null && w.Card.WireViewSerial.Length > 0 && Suggest(w.Card.WireViewSerial, w.Card.GpuId) is { } b) return b;
            return null;

            (string, string)? Suggest(string serial, string cardGpu) =>
                _pairing.Follows(serial) is { } uuid && !string.Equals(uuid, cardGpu, StringComparison.OrdinalIgnoreCase) ? (serial, uuid) : null;
        }
    }

    /// <summary>
    /// Every GPU in the PC that no card has becomes a card of its own (widget off), so the rules watch it too: the first
    /// time the GPUs are known, and whenever one turns up later. Run with each GPU reading; the list it looks at is the
    /// one the GPU reader made when it last opened the driver (start-up, and again after a driver error or another GPU chosen).
    /// </summary>
    private void AddOtherGpus(string mainUuid)
    {
        // Not on a reading without a UUID: card 1's own GPU could not be told from the others.
        if (_gpu == null || mainUuid.Length == 0) return;
        var gpus = _gpu.Gpus;
        var without = CardSettings.GpusWithoutCard(gpus, _settings.GpuId, _settings.GpuIndex, _settings.ExtraCards);
        if (without.Count == 0)
        {
            // CardsConfigured no longer stops anything; it is still written as before (the first time two GPUs are seen).
            if (_settings.CardsConfigured || gpus.Count(g => g.Uuid.Length > 0) < 2) return; // nothing new: nothing is saved
            _settings.CardsConfigured = true;
            _settings.Save();
            return;
        }
        foreach (var other in without)
        {
            _settings.ExtraCards.Add(new CardSettings { GpuId = other.Uuid, Look = WidgetLook.From(_settings) });
            AppLog.Info("gpu", "card-added", "Another GPU is watched as a card of its own: " + other.Name);
        }
        _settings.CardsConfigured = true;
        // With other GPUs on cards of their own, the main card must keep its GPU by UUID: should NVML's order change,
        // the index could land on a GPU another card has.
        if (_settings.GpuId.Length == 0) _settings.GpuId = mainUuid;
        ApplySettings(); // saves, and starts the new watchers
    }

    /// <summary>The main card's label once there are several cards.</summary>
    private string MainLabel =>
        CardWatch.LabelFor(_mainGpuName, _poller?.Serial is { Length: > 0 } serial ? serial : _settings.WireViewSerial, "Main");

    // ===== Auto shutdown =====
    private void EvaluateShutdown(bool deviceFresh, bool gpuFresh, CardWatch? extra = null, bool extraDeviceFresh = false, bool extraGpuFresh = false)
    {
        var cfg = _settings.Shutdown;
        var now = DateTime.Now;
        // A GPU reading older than a few polls is stale (driver hiccup); don't let it keep a rule alive.
        var gpu = _lastGpu != null && (now - _lastGpu.Timestamp).TotalSeconds < 10 ? _lastGpu : null;
        var result = _shutdown.Evaluate(_last, gpu, now, cfg, deviceFresh, gpuFresh);
        if (_extras.Count > 0)
        {
            result = CardWatch.Tag(result, MainLabel, "");
            var all = new List<PendingRule>(result.Pending);
            var triggered = result.Triggered;
            foreach (var w in _extras)
            {
                // Every card's timers run on each call so their gap and grace checks happen; only the card that read counts it as fresh.
                var r = w.EvaluateRules(now, cfg, w == extra && extraDeviceFresh, w == extra && extraGpuFresh);
                all.AddRange(r.Pending);
                triggered ??= r.Triggered;
            }
            result = new ShutdownEvaluation(all, triggered);
        }
        var psuState = MsiPsuState;
        var psuResult = _psuProtection.EvaluateShutdown(psuState.Sample, now, _settings.MsiPsu, cfg.Enabled, psuState.Interruptions);
        result = new ShutdownEvaluation(result.Pending.Concat(psuResult.Pending).ToList(), psuResult.Triggered ?? result.Triggered);
        _pending = result.Pending;

        var next = _pending.OrderBy(p => p.Remaining).FirstOrDefault();
        _window?.ShowShutdownPending(next, Math.Max(0, _pending.Count - 1));
        foreach (var win in _cardWidgets.Values) win.ShowShutdownPending(next, Math.Max(0, _pending.Count - 1));
        _msiPsuWindow?.ShowShutdownPending(next, Math.Max(0, _pending.Count - 1));

        // Tell the user once when a rule starts counting down (matters when the widget is hidden).
        foreach (var p in _pending)
        {
            if (!_notifiedPending.Contains((p.Rule, p.Card)))
            {
                string remaining = p.Remaining.ToString(@"m\:ss");
                PcShutdown.LogEventLater(() => AppLog.Warn("shutdown", "pending", "Shutdown rule counting down: " + p.Condition, ("rule", p.Rule), ("remaining", remaining)));
            }
            if (_notifiedPending.Add((p.Rule, p.Card)) && _tray != null)
                _tray.ShowBalloonTip(8000, Loc.T("Auto shutdown pending"),
                    p.Condition + ". " + Loc.F("The PC shuts down in {0} unless it clears.", ShutdownMonitor.Minutes(p.Remaining.TotalMinutes)) + " " +
                    Loc.T("Cancel from the widget or tray menu."), Forms.ToolTipIcon.Warning);
        }
        foreach (var r in _notifiedPending.Where(r => _pending.All(p => (p.Rule, p.Card) != r)).ToList())
            PcShutdown.LogEventLater(() => AppLog.Info("shutdown", "cleared", "Shutdown rule no longer counting down", ("rule", r.Rule)));
        _notifiedPending.RemoveWhere(r => _pending.All(p => (p.Rule, p.Card) != r));

        // Condition cleared during the on-screen countdown: stand down.
        if (_countdown != null && _countdownRule is { } cr && _pending.All(p => (p.Rule, p.Card) != cr))
        {
            _countdown.Abort();
            _countdown = null;
            PcShutdown.Log(_settings.LogFolder, "Countdown aborted: condition cleared");
            PcShutdown.LogEventLater(() => AppLog.Info("shutdown", "countdown-aborted", "Countdown aborted: condition cleared"));
        }

        if (result.Triggered != null && _countdown == null && !_shutdownIssued && now >= _shutdownRetryNotBefore)
        {
            // When the background service is running it issues the shutdown (it also covers the time
            // before sign-in); the widget keeps showing the banner and offers Cancel.
            // Only an answer that says "running" and is recent hands it over. Before the first answer, or
            // with the question itself stuck for half a minute, the widget acts: a second shutdown
            // request is harmless, a missed one is not.
            if (result.Triggered.Rule == ShutdownRule.Psu ? _psuFromService
                : ServiceManager.RunningLastKnown(TimeSpan.FromSeconds(30)) == true)
            {
                if (!_deferredToService)
                {
                    PcShutdown.Log(_settings.LogFolder, "Rule triggered in the widget; the background service issues the shutdown");
                    string condition = result.Triggered.Condition;
                    PcShutdown.LogEventLater(() => AppLog.Warn("shutdown", "deferred", "Rule triggered; the background service issues the shutdown", ("condition", condition)));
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
        string reason = p.Rule == ShutdownRule.Psu ? p.Condition : $"{ShutdownMonitor.Describe(p.Rule, cfg)}: {p.Condition}";
        string folder = _settings.LogFolder;

        if (cfg.CountdownSeconds <= 0)
        {
            Execute(reason);
            return;
        }

        int seconds = cfg.CountdownSeconds;
        _countdownRule = (p.Rule, p.Card);
        _countdown = new ShutdownCountdownWindow(reason, seconds, test: false);
        _countdown.Elapsed += () => { _countdown = null; Execute(reason); };
        _countdown.Cancelled += () =>
        {
            // What stops the shutdown first; then what is shown; logging last (it may wait for a file).
            _countdown = null;
            SuppressRule(p);
            if (!_cancellingAll) StandDownService(); // in case the service started meanwhile and is timing the same rule
            RefreshMenu();
            PcShutdown.Log(folder, "Cancelled by user: " + reason);
            PcShutdown.LogEventLater(() => AppLog.Info("shutdown", "cancelled", "Shutdown cancelled by user: " + reason));
        };
        _countdown.Owner = _window?.DialogOwner; // in front of a full-screen panel, whatever is clicked
        _countdown.Show();
        // The countdown is on screen and running before anything is written about it.
        PcShutdown.Log(folder, "Countdown started: " + reason);
        PcShutdown.LogEventLater(() => AppLog.Warn("shutdown", "countdown", "Shutdown countdown started: " + reason, ("seconds", seconds)));

        void Execute(string why)
        {
            _shutdownIssued = true;
            PcShutdown.LogEventLater(() => AppLog.Error("shutdown", "executed", "Shutting down the PC: " + why));
            bool started = PcShutdown.Execute(why, folder, message => Dispatcher.BeginInvoke(() => OnShutdownFailed(message)));
            if (!started) OnShutdownFailed("shutdown.exe could not be started.");
        }
    }

    /// <summary>Stops one rule on the card it is on until its condition clears.</summary>
    private void SuppressRule(PendingRule p)
    {
        if (p.Rule == ShutdownRule.Psu) _psuProtection.Suppress(p.Card);
        else if (p.Card.Length == 0) _shutdown.Suppress(new[] { p.Rule });
        else _extras.FirstOrDefault(w => w.Card.Id == p.Card)?.Rules.Suppress(new[] { p.Rule });
    }

    /// <summary>Windows refused (e.g. a restart is already scheduled): warn, and try again in a minute if the rule still holds.</summary>
    private void OnShutdownFailed(string message)
    {
        PcShutdown.LogEventLater(() => AppLog.Error("shutdown", "failed", "Shutdown command failed: " + message));
        _shutdownIssued = false;
        _shutdownRetryNotBefore = DateTime.Now.AddSeconds(60);
        _tray?.ShowBalloonTip(10000, Loc.T("Auto shutdown FAILED"), message + " " + Loc.T("Retrying in 60 s if the condition persists."), Forms.ToolTipIcon.Error);
    }

    private void CancelPendingShutdown()
    {
        bool hadSomething = _pending.Count > 0 || _countdown != null || _deferredToService;
        // Every rule that is timing here, including one in a brief dip that is not shown as pending.
        var rules = _shutdown.SuppressActive().Union(_pending.Where(p => p.Card.Length == 0).Select(p => p.Rule)).ToList();
        _psuProtection.Suppress(now: DateTime.Now);
        _shutdown.Suppress(rules);
        foreach (var w in _extras)
            w.Rules.Suppress(w.Rules.SuppressActive().Union(_pending.Where(p => p.Card == w.Card.Id).Select(p => p.Rule)).ToList());
        // The service first, before anything here that could wait: it may be seconds from shutting down.
        StandDownService();
        string conditions = string.Join("; ", _pending.Select(p => p.Condition));
        _pending = Array.Empty<PendingRule>();
        _notifiedPending.Clear();
        _deferredToService = false;
        _window?.ShowShutdownPending(null, 0);
        foreach (var win in _cardWidgets.Values) win.ShowShutdownPending(null, 0);
        _msiPsuWindow?.ShowShutdownPending(null, 0);
        _cancellingAll = true; // the service was told above; Cancelled need not tell it again
        try { _countdown?.Close(); } // raises Cancelled, which suppresses the triggering rule too
        finally { _cancellingAll = false; }
        RefreshMenu();
        // Logging last: what was cancelled is cancelled and shown as such before a file is waited for.
        if (hadSomething)
        {
            PcShutdown.Log(_settings.LogFolder, "Pending shutdown cancelled by user: " + conditions);
            PcShutdown.LogEventLater(() => AppLog.Info("shutdown", "cancelled", "Pending shutdown cancelled by user", ("conditions", conditions)));
        }
    }

    /// <summary>
    /// The background service evaluates the same rules on its own and would still shut the PC down:
    /// tell it to pause its active rules, and call off anything already scheduled with shutdown /t N.
    /// </summary>
    /// <remarks>
    /// Never waits: the cancel flag, the question "is the service installed" and the abort run on
    /// background threads (<see cref="ServiceStandDown"/>). Asked on this thread, a service controller
    /// or a file that did not answer left the Cancel click unprocessed while the shutdown went ahead.
    /// </remarks>
    private static void StandDownService() =>
        // Without the service nothing of ours is ever scheduled (the widget uses /t 0), so other shutdowns
        // are left alone: whether it is installed is asked every time, in the background.
        ServiceStandDown.Begin(ServiceManager.IsInstalled);

    public void TestShutdown()
    {
        if (_countdown != null) return;
        var cfg = _settings.Shutdown;
        var rules = ShutdownMonitor.ActiveRuleDescriptions(cfg).ToList();
        if (_settings.MsiPsu.CanMonitor)
            rules.AddRange(_settings.MsiPsu.ShutdownRules.Where(r => r.Enabled).Select(r => r.Describe()));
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
    private void UpdateAlerts(bool deviceFresh, bool gpuFresh, CardWatch? extra = null, bool extraDeviceFresh = false, bool extraGpuFresh = false)
    {
        var now = DateTime.Now;
        // A GPU reading older than a few polls is stale (driver hiccup); don't let it keep an alert alive.
        var gpu = _lastGpu != null && (now - _lastGpu.Timestamp).TotalSeconds < 10 ? _lastGpu : null;
        var before = _raised;
        var mine = _customAlerts.Evaluate(_last, gpu, now, _settings.CustomAlerts, deviceFresh, gpuFresh);
        _window?.SetAlertedTemps(AlertMonitor.AlertedTemps(mine, _settings.CustomAlerts, _last)); // the cells shown are the main card's
        if (_extras.Count > 0)
        {
            string label = MainLabel;
            mine = mine.Select(a => a with { Text = label + ": " + a.Text }).ToList();
        }
        var perCard = _extras.Select(w => (Card: w, Raised: w.EvaluateAlerts(now, _settings.CustomAlerts, w == extra && extraDeviceFresh, w == extra && extraGpuFresh))).ToList();
        foreach (var (w, raised) in perCard)
        {
            if (!_cardWidgets.TryGetValue(w, out var win)) continue;
            // The card's alert ids are "card/rule": the rule's own id finds the rule.
            string prefix = w.Card.Id + "/";
            var own = raised.Select(a => a.Id.StartsWith(prefix, StringComparison.Ordinal) ? a with { Id = a.Id[prefix.Length..] } : a).ToList();
            win.SetAlertedTemps(AlertMonitor.AlertedTemps(own, _settings.CustomAlerts, w.Last));
        }
        _raised = _extras.Count == 0 ? mine : mine.Concat(perCard.SelectMany(p => p.Raised)).ToList();
        var psuState = MsiPsuState;
        _raised = _raised.Concat(_psuProtection.EvaluateAlerts(psuState.Sample, now, _settings.MsiPsu, psuState.Interruptions)).ToList();

        // A fault stays what it was while the device is away: it has not been seen to clear.
        ushort active = _faultStatus;
        // The other meters' faults are read once: their pollers may change them while this runs.
        var others = _extras.Select(w => (Card: w, Faults: w.FaultStatus)).ToList();
        var keys = SensorSnapshot.Decode(active).Select(AlertTracker.FaultKey).Concat(_raised.Select(a => AlertTracker.RuleKey(a.Id)))
            .Concat(others.SelectMany(o => SensorSnapshot.Decode(o.Faults).Select(f => o.Card.Card.Id + "/" + AlertTracker.FaultKey(f)))).ToList();
        var change = _alerts.Update(keys);

        ushort fresh = 0;
        foreach (var f in SensorSnapshot.Decode(active))
            if (change.Fresh.Contains(AlertTracker.FaultKey(f))) fresh |= (ushort)(1 << (int)f);
        if (fresh != 0) AppLog.Warn("fault", "raised", "Fault reported: " + Names(fresh), ("status", $"0x{active:X4}"));
        else if (active == 0 && _lastLoggedFaults != 0) AppLog.Info("fault", "cleared", "All faults cleared");
        _lastLoggedFaults = active;
        if (fresh != 0 && _settings.Notify && _tray != null)
            _tray.ShowBalloonTip(5000, Loc.T("WireView fault"), Names(fresh), Forms.ToolTipIcon.Warning);
        foreach (var (w, faults) in others)
        {
            ushort wf = 0;
            foreach (var f in SensorSnapshot.Decode(faults))
                if (change.Fresh.Contains(w.Card.Id + "/" + AlertTracker.FaultKey(f))) wf |= (ushort)(1 << (int)f);
            if (wf == 0) continue;
            AppLog.Warn("fault", "raised", $"Fault reported ({w.Label}): " + Names(wf), ("status", $"0x{faults:X4}"), ("card", w.Card.Id));
            if (_settings.Notify && _tray != null)
                _tray.ShowBalloonTip(5000, Loc.T("WireView fault"), w.Label + ": " + Names(wf), Forms.ToolTipIcon.Warning);
        }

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
            string message = AlertMessage(active, others);
            if (!_alerting) StartAlert(message, raise: true);
            else if (message != _alertMessage)
            {
                _alertMessage = message;
                _window?.ShowAlert(message, _settings.FlashWidget);
                foreach (var win in _cardWidgets.Values) win.ShowAlert(message, _settings.FlashWidget);
                _msiPsuWindow?.ShowAlert(message, _settings.FlashWidget);
                _alert.SetMessage(AlertTitle, message);
            }
        }
        else if (_alerting)
        {
            StopAlert();
        }
    }

    /// <summary>Everything that is alerting: the faults, then the user's own alerts.</summary>
    private string AlertMessage(ushort faults, IReadOnlyList<(CardWatch Card, ushort Faults)> others) =>
        string.Join(", ", SensorSnapshot.Decode(faults).Select(SensorSnapshot.Describe)
            .Concat(others.SelectMany(o => SensorSnapshot.Decode(o.Faults).Select(f => o.Card.Label + ": " + SensorSnapshot.Describe(f))))
            .Concat(_raised.Select(a => a.Text)));

    /// <summary>What the screen flash is headed: a device fault (or the test of one), or only the user's own alerts.</summary>
    private string AlertTitle => _testing || (_faultStatus != 0 || _extras.Any(w => w.FaultStatus != 0)) || _raised.Count == 0 ? Loc.T("WIREVIEW FAULT") : Loc.T("ALERT");

    private void StartAlert(string message, bool raise)
    {
        _alerting = true;
        _alertMessage = message;
        TopmostKeeper.AlertInFront = _settings.BringToFront; // before anything is shown: a held widget comes back for the alert
        _window?.HideAlert();
        _window?.ShowAlert(message, _settings.FlashWidget);
        _msiPsuWindow?.HideAlert();
        _msiPsuWindow?.ShowAlert(message, _settings.FlashWidget);
        foreach (var win in _cardWidgets.Values)
        {
            win.HideAlert();
            win.ShowAlert(message, _settings.FlashWidget);
        }
        _alert.Start(AlertTitle, message, _settings.FlashScreen, _settings.SoundAlarm, _settings.AlarmVolume);
        // Screen flash, alarm and notification work with the widget hidden (tray only);
        // this option additionally un-hides and raises the widget.
        if (raise && _settings.BringToFront && _window != null)
        {
            WantMainWidget(); // as with AmpTray hidden: the alert brings card 1's widget back, and it stays
            if (!_window.Shown) SetVisible(true);
            _window.BringToFront();
        }
        RefreshMenu();
    }

    private void StopAlert()
    {
        _alerting = false;
        _testing = false;
        TopmostKeeper.AlertInFront = false;
        _testTimer?.Stop();
        _window?.HideAlert();
        foreach (var win in _cardWidgets.Values) win.HideAlert();
        _msiPsuWindow?.HideAlert();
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

    // ===== In-game overlay (RivaTuner Statistics Server, or AmpTray's own overlay window) =====

    /// <summary>At most this often is the overlay text written: twice a second, whatever the number of cards and their refresh rate.</summary>
    private static readonly TimeSpan OverlayInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Starts or stops the overlay with its setting. On: a timer writes the text (only when it changed), also while the
    /// widget is hidden, and takes the slot again when RivaTuner is started later. Off: our text is taken away, once.
    /// With AmpTray's own overlay window chosen, the text goes to the overlay program instead and RivaTuner gets none.
    /// </summary>
    private void ApplyOverlay()
    {
        bool on = _settings.OverlayEnabled && !_overlayClosed;
        bool window = on && _settings.OverlayMode == Settings.OverlayModeWindow;
        if (window)
        {
            EnsureOverlayTimer();
            if (!_overlayOn) AppLog.Info("overlay", "on", "In-game overlay on");
            // RivaTuner shows nothing of ours meanwhile: a slot we wrote is cleared, one a crashed run left as well.
            if (!_overlayInWindow && (_overlayOn || !_overlayChecked)) _overlay.Release(quiet: !_overlayOn);
            _overlayInWindow = true;
            _overlayOn = true;
            _overlayChecked = true;
            _overlayTimer!.Start();
            return;
        }
        if (_overlayInWindow)
        {
            // Switched off, or back to RivaTuner: the overlay program is told to leave.
            _overlayInWindow = false;
            _overlayWindow.Stop();
            if (!on)
            {
                _overlayTimer?.Stop();
                AppLog.Info("overlay", "off", "In-game overlay off");
                _overlayOn = false;
                return;
            }
        }
        if (on)
        {
            EnsureOverlayTimer();
            if (!_overlayOn) AppLog.Info("overlay", "on", "In-game overlay on");
            _overlayUsed = true;
            _overlayTimer!.Start(); // the first text goes out with the first tick
        }
        else if (_overlayOn || !_overlayChecked)
        {
            _overlayTimer?.Stop();
            if (_overlayOn) AppLog.Info("overlay", "off", "In-game overlay off");
            // Also once at start-up while it is off: a slot left by a run that crashed is cleared. That look only reads
            // RivaTuner's memory unless such a slot is there, and logs nothing.
            _overlay.Release(quiet: !_overlayOn);
        }
        _overlayOn = on;
        _overlayChecked = true;
    }

    private void EnsureOverlayTimer()
    {
        if (_overlayTimer != null) return;
        _overlayTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = OverlayInterval };
        _overlayTimer.Tick += (_, _) => UpdateOverlay();
    }

    /// <summary>Takes our text out of the games for good (exit).</summary>
    private void CloseOverlay()
    {
        _overlayClosed = true;
        try { _overlayTimer?.Stop(); } catch { /* from the exit thread: the timer belongs to the UI thread, which is gone */ }
        // Only a run that had the overlay on can have a slot: the start-up look cleared any older one.
        if (_overlayUsed) _overlay.Release();
        // The overlay program leaves when told to; it would also notice by itself that AmpTray is gone.
        _overlayWindow.Close();
    }

    private void UpdateOverlay()
    {
        if (!_overlayOn || _overlayClosed) return;
        if (_overlayInWindow)
        {
            _overlayWindow.Update(OverlayLines());
            return;
        }
        _overlay.TryWrite(Overlay.OverlayText.Rtss(OverlayLines()));
        if (_overlayClosed) _overlay.Release(); // the process began to exit meanwhile
    }

    /// <summary>What the overlay shows now: the same readings, alert and countdown as the widgets.</summary>
    private List<Overlay.OverlayLine> OverlayLines()
    {
        var s = _settings;
        var now = DateTime.Now;
        // As for the rules and alerts: a GPU reading older than a few polls is stale.
        GpuSnapshot? Fresh(GpuSnapshot? g) => g != null && (now - g.Timestamp).TotalSeconds < 10 ? g : null;

        // Card 1, then the other cards that have a widget. With one line there is no label.
        var shown = _extras.Where(w => w.Card.Shows).ToList();
        var cards = new List<Overlay.OverlayCard>
        {
            Overlay.OverlayCard.From(shown.Count > 0 ? MainLabel : "", _mainMeterless ? null : _last, Fresh(_lastGpu), hasMeter: !_mainMeterless),
        };
        cards.AddRange(shown.Select(w => Overlay.OverlayCard.From(w.Label, w.Last, Fresh(w.LastGpu), w.HasDevice)));

        var theme = Theme.Resolve(s);
        var defaults = new Overlay.OverlayColors();
        var colors = defaults with
        {
            Warning = Overlay.OverlayColors.Hex(theme.Warning, defaults.Warning),
            Critical = Overlay.OverlayColors.Hex(theme.Critical, defaults.Critical),
        };
        var options = new Overlay.OverlayOptions(s.OverlayWires == Settings.OverlayWiresAll, s.OverlayTemp, s.OverlayGpuTemp);
        var next = _pending.OrderBy(p => p.Remaining).FirstOrDefault();
        return Overlay.OverlayText.Lines(cards, options, OverlayAlerts(), _countdown?.SecondsLeft, colors,
            next == null ? null : (next.Remaining, next.Condition));
    }

    /// <summary>One title per thing that is alerting, while the alert runs (until it is acknowledged or over), as on the widget's banner.</summary>
    private List<string> OverlayAlerts()
    {
        if (!_alerting) return new List<string>();
        if (_testing) return new List<string> { _alertMessage };
        return SensorSnapshot.Decode(_faultStatus).Select(SensorSnapshot.Describe)
            .Concat(_extras.SelectMany(w => SensorSnapshot.Decode(w.FaultStatus).Select(f => w.Label + ": " + SensorSnapshot.Describe(f))))
            .Concat(_raised.Select(a => a.Text)).ToList();
    }

    public Overlay.RtssState OverlayState => _overlay.Probe();

    public (Platform.OverlayWindowState State, string Error) OverlayWindowState => (_overlayWindow.State, _overlayWindow.Error);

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
        _settings.MainWidgetShown = true; // a view is chosen for card 1's widget: it is wanted
        ApplySettings();
        if (_window?.Shown != true) SetVisible(true);
    }

    /// <summary>Card 1's widget is switched off (its page in Settings; only with other cards).</summary>
    private bool MainOff => !_settings.MainWidgetShows;

    /// <summary>Whether AmpTray is on screen as the show/hide toggles mean it: card 1's widget, or with that switched off, the other cards' widgets.</summary>
    private bool AppShown => MainOff ? _settings.Visible : _window?.Shown ?? false;

    /// <summary>Card 1's widget is asked for (a view chosen, AmpTray started again, an alert that raises it): its switch goes back on.</summary>
    private void WantMainWidget()
    {
        if (_settings.MainWidgetShown) return;
        _settings.MainWidgetShown = true;
        ApplySettings(); // saves, shows it when AmpTray is shown, and the switch in Settings follows
    }

    public Ui.HotkeyController Hotkey => _hotkey!;

    /// <summary>The hotkey: what a click on the tray icon does, but the game or app in front keeps the keyboard.</summary>
    private void ToggleByHotkey()
    {
        if (_window == null) return;
        SetVisible(!AppShown, quietly: true);
    }

    /// <summary>Shows or hides AmpTray: every card's widget that is switched on, card 1's among them.</summary>
    private void SetVisible(bool visible, bool quietly = false)
    {
        if (_window == null) return;
        if (!visible || MainOff) _window.Conceal();
        else if (quietly) _window.RevealQuietly();
        else _window.Reveal();
        _settings.Visible = visible;
        _settings.Save();
        ShowCardWidgets();
        ShowMsiPsu(restore: visible);
        RefreshMenu();
    }

    private void UpdateRecording()
    {
        _window?.SetRecording(_settings.LogEnabled, LogStatus);
        foreach (var win in _cardWidgets.Values) win.SetRecording(_settings.LogEnabled, LogStatus);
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
        _showItem = Item("", () => SetVisible(!AppShown));
        _expandedItem = Item("", () =>
        {
            if (_menuCard is { } card) { ToggleCardExpanded(card); RefreshMenu(); } // as the widget's own button
            else { _settings.Expanded = !_settings.Expanded; ApplySettings(); }
        });

        _viewMenu = new Forms.ToolStripMenuItem();
        _viewMenu.DropDownItems.Add(new Forms.ToolStripMenuItem()); // so the arrow shows; filled when the submenu opens
        _viewMenu.DropDownOpening += (_, _) => FillViewMenu();

        _panelsMenu = new Forms.ToolStripMenuItem();
        // On the look the menu means: card 1's, or the card's own whose widget the menu was opened from.
        Forms.ToolStripMenuItem LookItem(Action<IWidgetLook> flip) => Item("", () =>
        {
            if (MenuLook() is not { } look) return; // that card has been removed since
            flip(look);
            ApplySettings();
        });
        _wiresItem = LookItem(l => l.ShowWires = !l.ShowWires);
        _tempsItem = LookItem(l => l.ShowTemps = !l.ShowTemps);
        _graphItem = LookItem(l => l.ShowGraph = !l.ShowGraph);
        _faultsItem = LookItem(l => l.ShowFaults = !l.ShowFaults);
        _gpuItem = LookItem(l => l.ShowGpu = !l.ShowGpu);
        _panelsMenu.DropDownItems.AddRange(new Forms.ToolStripItem[] { _wiresItem, _tempsItem, _gpuItem, _graphItem, _faultsItem });

        _themeMenu = new Forms.ToolStripMenuItem();
        foreach (var name in Theme.Names)
        {
            string n = name;
            _themeMenu.DropDownItems.Add(Item(n, () => { _settings.ThemeName = n; ApplySettings(); }));
        }

        _topmostItem = LookItem(l => l.Topmost = !l.Topmost);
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

        // Opened from the tray icon it means card 1, by the tray's rules; from a widget, what ShowWidgetMenu just set.
        _menu.Opening += (_, _) =>
        {
            if (!_openingFromWidget) { _menuCard = null; _menuFromWidget = false; }
            _openingFromWidget = false;
            RefreshMenu();
        };

        _tray = new Forms.NotifyIcon { ContextMenuStrip = _menu, Visible = true };
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) SetVisible(!AppShown);
        };
        ApplyMenuTexts();
        RefreshMenu();
        UpdateTray();
    }

    /// <summary>A widget's right-click menu: the shared menu, meaning that widget's card (null = card 1).</summary>
    private void ShowWidgetMenu(CardWatch? card)
    {
        if (_menu == null) return;
        _menuCard = card;
        _menuFromWidget = true;
        _openingFromWidget = true;
        RefreshMenu();
        _menu.Show(Forms.Cursor.Position);
        _openingFromWidget = false; // Opening has run by now; if it did not, the next opening is not taken for this one
    }

    /// <summary>
    /// The look the menu's panel and on-top items change: card 1's, or the stored look of the card whose widget the menu
    /// was opened from. Null when that card is no longer in the settings, so that nothing of card 1's is changed for it.
    /// </summary>
    private IWidgetLook? MenuLook() => _menuCard == null ? _settings : StoredCard(_menuCard) is { } c ? _settings.LookOf(c) : null;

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
        // With card 1's widget switched off the item shows and hides the other cards' widgets, and says so.
        _showItem!.Text = MainOff ? Loc.T("Show widgets") : Loc.T("Show widget");
        _showItem.Checked = MainOff ? s.Visible : _window?.Shown ?? s.Visible;
        // What acts on one widget's look only (layout, panels, on top) is offered where there is one widget to mean: opened
        // from a widget always (and it means that widget's card), from the tray while there is one card (with other cards,
        // each card's page in Settings has them too).
        bool perWidget = (s.ExtraCards.Count == 0 && _msiPsuWindow == null) || _menuFromWidget;
        IWidgetLook look = _menuCard == null ? s : LookOf(_menuCard);
        _expandedItem!.Visible = perWidget;
        _panelsMenu!.Visible = perWidget;
        _topmostItem!.Visible = perWidget;
        _expandedItem.Checked = _menuCard == null ? s.Expanded : StoredCard(_menuCard)?.Expanded ?? _menuCard.Card.Expanded;
        _wiresItem!.Checked = look.ShowWires;
        _tempsItem!.Checked = look.ShowTemps;
        _graphItem!.Checked = look.ShowGraph;
        _faultsItem!.Checked = look.ShowFaults;
        _gpuItem!.Checked = look.ShowGpu;
        foreach (Forms.ToolStripMenuItem t in _themeMenu!.DropDownItems) t.Checked = (string?)t.Tag == s.ThemeName;
        _topmostItem!.Checked = look.Topmost;
        _clickThroughItem!.Checked = s.ClickThrough;
        _logItem!.Checked = s.LogEnabled;
        _armItem!.Checked = s.Shutdown.Enabled;
        _cancelShutdownItem!.Visible = _pending.Count > 0 || _countdown != null || _deferredToService;
        _updateItem!.Visible = _update != null;
        if (_update != null) _updateItem.Text = Loc.F("Update available: {0}", _update.Tag);
        RefreshCardItems();
        RefreshPsuItems();
    }

    private DateTime _trayStamp = DateTime.MinValue;
    private string _trayText = "";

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
            _tray.Text = text;
        }

        RenderTrayIcon(meter);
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
