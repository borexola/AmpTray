using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using AmpTray.Device;
using AmpTray.Gpu;
using AmpTray.Linux;
using AmpTray.Logging;
using AmpTray.Service;

namespace AmpTray.Avalonia;

/// <summary>
/// The controller: owns the settings, the widget window, the pollers, stats, logger, tray, alerts
/// and the shutdown rules. The Linux counterpart of the WPF App.xaml.cs (split into partials).
/// </summary>
public partial class App : Application
{
    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private Settings _settings = new();
    private WidgetWindow? _window;
    private IDisposable? _showWatch;

    private DevicePoller? _poller;
    private GpuPoller? _gpu;
    private readonly DataLogger _logger = new();
    private readonly PowerHistory _history = new();
    private readonly PowerHistory _gpuHistory = new();
    private readonly SessionStats _stats = new();
    private readonly GpuStats _gpuStats = new();
    private UpdateInfo? _update;

    private string? _port;
    private SensorSnapshot? _last;
    private GpuSnapshot? _lastGpu;
    private string? _lastGpuId; // the card the GPU stats and graph are about
    private string? _mainGpuName; // the main card's GPU name, kept while the GPU is briefly away (labels its rules and alerts)
    private bool _mutexWarned;

    /// <summary>A watcher for every other card in the settings (UI thread only).</summary>
    private readonly List<CardWatch> _extras = new();
    /// <summary>Whether another card claims a meter; rebuilt in ApplySettings, read by the main poller's thread.</summary>
    private volatile Func<string, bool> _claims = _ => false;
    private bool _watching; // the pollers are started: settings changes now rebuild the card watchers

    public Settings Settings => _settings;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            StartUp(desktop.Args ?? Array.Empty<string>());
            desktop.Exit += (_, _) => ShutDown();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void StartUp(string[] args)
    {
        bool recovered = args.Contains(CrashRecovery.RecoveredSwitch, StringComparer.OrdinalIgnoreCase);
        AppLog.Info("app", recovered ? "recovered" : "started", recovered ? "AmpTray restarted after a crash" : "AmpTray started",
            ("version", UpdateChecker.Current.ToString(3)), ("os", "linux"));
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => CrashRecovery.Handle(ex.ExceptionObject as Exception, "background", ReleaseSingleInstance);
        TaskScheduler.UnobservedTaskException += (_, ex) => { ex.SetObserved(); AppLog.Error("app", "task", "Unobserved task exception", ex.Exception); };

        _settings = Settings.Load();
        // The floating widget always starts compact (expanded is a per-session view); a window or a
        // full-screen panel comes back the way it was left.
        if (_settings.View == Ui.ViewModes.Widget) _settings.Expanded = false;
        // Every widget starts compact: the other cards' too (theirs is always the floating widget).
        foreach (var card in _settings.ExtraCards) card.Expanded = false;
        AppTheme.Apply(AppTheme.Resolve(_settings));
        Loc.Apply(_settings.Language);
        Loc.Changed += OnLanguageChanged;

        _window = new WidgetWindow();
        _window.Saved = new WidgetWindow.Placement(_settings.Left, _settings.Top, _settings.WindowLeft, _settings.WindowTop,
            _settings.WindowWidth, _settings.WindowHeight, _settings.WindowMaximized);
        _window.MenuRequested += () => _window.Surface.ContextMenu = MenuModel.ToContextMenu(BuildMenuModel(fromWidget: true));
        _window.Moved += (l, t) => { _settings.Left = l; _settings.Top = t; _settings.Save(); };
        _window.WindowMoved += p =>
        {
            _settings.WindowLeft = p.WindowLeft;
            _settings.WindowTop = p.WindowTop;
            _settings.WindowWidth = p.WindowWidth;
            _settings.WindowHeight = p.WindowHeight;
            _settings.WindowMaximized = p.WindowMaximized;
            _settings.Save();
        };
        _window.ViewRequested += SetView;
        _window.ExpandToggleRequested += () => { _settings.Expanded = !_settings.Expanded; ApplySettings(); };
        _window.SettingsRequested += () => OpenSettings(null);
        _window.AcknowledgeRequested += Acknowledge;
        _window.ClearFaultsRequested += ClearDeviceFaults;
        _window.ShutdownCancelRequested += CancelPendingShutdown;
        _window.UpdateDownloadRequested += OpenUpdatePage;
        _window.UpdateDismissed += () => { _update = null; RefreshMenu(); };
        _window.HiddenByUser += () => { _settings.Visible = false; _settings.Save(); SetCardWidgetsVisible(false, quietly: false); RefreshMenu(); };
        _window.ResetStatsRequested += () =>
        {
            _stats.Reset();
            _gpuStats.Reset();
            if (_last != null) _window.ShowSample(_last, _port ?? "?", _stats);
            if (_lastGpu != null) _window.ShowGpu(_lastGpu, _gpuStats);
        };
        // The main window is shown when the app starts: only where the floating widget is what should be on screen.
        if (_settings.MainWidgetOnScreen && _settings.View == Ui.ViewModes.Widget) _desktop!.MainWindow = _window;

        InitShutdown();
        InitFaults();
        InitHotkey();
        BuildTray();

        // Reads the current claims each time, so a settings change that claims or frees a meter is followed.
        _claims = CardSettings.ClaimedBy(_settings.ExtraCards);
        _poller = new DevicePoller(_settings.PollMs, _settings.WireViewSerial, serial => _claims(serial));
        _poller.ConnectionChanged += port => Dispatcher.UIThread.Post(() => OnConnectionChanged(port));
        _poller.Sample += s => Dispatcher.UIThread.Post(() => OnSample(s));
        _poller.ClearFaultsDone += r => Dispatcher.UIThread.Post(() => OnClearFaultsDone(r));

        _gpu = new GpuPoller(_settings.PollMs, _settings.GpuIndex, _settings.GpuId);
        _gpu.Sample += g => Dispatcher.UIThread.Post(() => OnGpuSample(g));

        ApplySettings();
        if (args.Contains("--toggle", StringComparer.OrdinalIgnoreCase)) _settings.Visible = true; // the key was pressed to see it
        if (_settings.Visible) ShowWidget();
        _ = StartHotkeyAsync();
        _poller.Start();
        _gpu.Start();
        _watching = true;
        SyncExtras();
        if (_settings.CheckUpdates) _ = CheckForUpdatesAsync();
        StartWakeDetector();

        if (OperatingSystem.IsLinux())
            _showWatch = SingleInstance.WatchShow(() => Dispatcher.UIThread.Post(() => { WantMainWidget(); SetVisible(true); }), () => Dispatcher.UIThread.Post(ToggleByHotkey));

        // Startup allocations (XAML, JIT, first samples) are done after a few seconds: hand the pages back.
        // Once more after some minutes, when .NET has compiled the code that runs all the time anew: that takes megabytes for a moment.
        var trim = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        trim.Tick += (_, _) =>
        {
            if (trim.Interval.TotalMinutes >= 1) trim.Stop();
            else trim.Interval = TimeSpan.FromMinutes(5);
            Platform.PlatformServices.Current.TrimMemory();
        };
        trim.Start();

        // Optional switches: --settings[:Page] opens the settings window, --test-alert fires the 5 s test alert,
        // --screenshot:<file.png> (developer) saves the widget after a few seconds and exits; with
        // --panel:<width>x<height> it saves the window-mode layout at that size instead, whatever the screen.
        var settingsArg = args.FirstOrDefault(a => a.StartsWith("--settings", StringComparison.OrdinalIgnoreCase));
        if (settingsArg != null) OpenSettings(settingsArg.Contains(':') ? settingsArg[(settingsArg.IndexOf(':') + 1)..] : null);
        if (args.Contains("--test-alert", StringComparer.OrdinalIgnoreCase))
            Dispatcher.UIThread.Post(TestAlert, DispatcherPriority.ApplicationIdle);
        if (args.Contains("--test-shutdown", StringComparer.OrdinalIgnoreCase))
            Dispatcher.UIThread.Post(TestShutdown, DispatcherPriority.ApplicationIdle);
        var shot = args.FirstOrDefault(a => a.StartsWith("--screenshot:", StringComparison.OrdinalIgnoreCase));
        if (shot != null)
        {
            var delayArg = args.FirstOrDefault(a => a.StartsWith("--screenshot-delay:", StringComparison.OrdinalIgnoreCase));
            int delay = delayArg != null && int.TryParse(delayArg["--screenshot-delay:".Length..], out var d) ? d : 4;
            var panelArg = args.FirstOrDefault(a => a.StartsWith("--panel:", StringComparison.OrdinalIgnoreCase));
            Size? panel = null;
            if (panelArg?["--panel:".Length..].Split('x') is [var pw, var ph] && double.TryParse(pw, out double w) && double.TryParse(ph, out double h))
                panel = new Size(w, h);
            ScheduleScreenshot(shot["--screenshot:".Length..], args.Contains("--expanded", StringComparer.OrdinalIgnoreCase), delay, panel);
        }
    }

    private void OnLanguageChanged()
    {
        _window?.ApplyLanguage();
        RefreshMenu();
        if (_last != null) _window?.ShowSample(_last, _port ?? "?", _stats);
        if (_lastGpu != null) _window?.ShowGpu(_lastGpu, _gpuStats);
        foreach (var (w, win) in _cardWidgets)
        {
            win.ApplyLanguage();
            ShowCardData(w, win);
        }
        UpdateRecording();
    }

    private void ShowWidget()
    {
        if (_window == null || MainOff) return; // card 1's widget is switched off: only the other cards' are shown
        if (!_window.Shown)
        {
            _window.Saved = _window.Saved with { Left = _settings.Left, Top = _settings.Top };
            _window.Reveal();
        }
    }

    private Window? _dialogOwner;
    private bool? _mainShows; // Settings.MainWidgetShows as last applied

    /// <summary>
    /// A window or full-screen panel would cover the app's own dialogs (Settings opens in the middle
    /// of the screen): while it is shown the dialog belongs to it, so it stays in front whatever is
    /// clicked, and is always on top whenever the panel is. Over the floating widget it is an ordinary window again.
    /// </summary>
    private void KeepInFront(Window dialog)
    {
        if (!dialog.IsVisible) return;
        var owner = _window?.DialogOwner;
        bool top = owner is { Topmost: true };
        if (ReferenceEquals(_dialogOwner, owner) && dialog.Topmost == top) return;
        _dialogOwner = owner;
        X11Owner.Set(dialog, owner);
        if (dialog.Topmost != top) dialog.Topmost = top;
        if (owner != null) dialog.Activate();
    }

    /// <summary>Switches between the floating widget, a window and full screen (on <paramref name="screen"/>, "" = where it is).</summary>
    public void SetView(string view, string screen)
    {
        _settings.View = Ui.ViewModes.Normalize(view);
        if (_settings.View == Ui.ViewModes.FullScreen) _settings.FullScreenMonitor = screen ?? "";
        _settings.Visible = true;
        _settings.MainWidgetShown = true; // a view is chosen for card 1's widget: it is wanted
        ApplySettings();
        ShowWidget(); // also brings a minimized window back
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

    /// <summary>Shows or hides AmpTray: every card's widget that is switched on, card 1's among them.</summary>
    public void SetVisible(bool on, bool quietly = false)
    {
        if (_window == null) return;
        if (!on || MainOff) _window.Conceal();
        else if (quietly) _window.Quietly(ShowWidget);
        else ShowWidget();
        SetCardWidgetsVisible(on, quietly); // hiding AmpTray hides every card's widget, showing it shows them again
        _settings.Visible = on;
        _settings.Save();
        RefreshMenu();
    }

    // ===== Settings =====
    public void ApplySettings()
    {
        if (_window == null) return;
        var s = _settings;
        s.FillCardLooks(); // a card added just now looks like card 1 until it is given a look of its own

        AppTheme.Apply(AppTheme.Resolve(s));
        Loc.Apply(s.Language);
        ApplyFps();
        _window.SetView(s.View, s.FullScreenMonitor);
        _window.SetTopmost(s.Topmost);
        // Card 1's "Show widget" switched, or the last other card gone: its widget follows, the others stay as they are.
        // At least one widget is always on: no other card shows one (the last was switched off or removed), so card 1's
        // switch goes back on for good, here, before any widget is shown or hidden.
        if (!s.ExtraCards.Any(c => c.Shows)) s.MainWidgetShown = true;
        bool mainShows = s.MainWidgetShows;
        if (_mainShows is { } before && before != mainShows)
        {
            if (!mainShows)
            {
                // Settings, where the switch is, may belong to card 1's window: let go first, so it does not go with it.
                if (_settingsWindow != null && _dialogOwner != null)
                {
                    X11Owner.Set(_settingsWindow, null);
                    _dialogOwner = null;
                    if (_settingsWindow.Topmost) _settingsWindow.Topmost = false;
                }
                _window.Conceal();
            }
            else if (s.Visible) _window.Quietly(ShowWidget);
        }
        _mainShows = mainShows;
        if (_settingsWindow != null)
        {
            KeepInFront(_settingsWindow);
            // The view may have been changed from the panel (its button, F11, Esc) or the tray menu.
            _settingsWindow.SyncFromSettings();
        }
        ApplyOpacity();
        _window.SetScreenCare(s.PixelShift, s.DimWhenIdle);
        ApplyTextSize();
        ApplyMainPanels();
        _window.SetTopBar(s.ShowGpuTemp);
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
        if (_gpu != null)
        {
            _gpu.IntervalMs = s.PollMs;
            _gpu.DeviceIndex = s.GpuIndex;
            _gpu.DeviceId = s.GpuId;
        }
        _pairing.PollInterval = TimeSpan.FromMilliseconds(s.PollMs);
        if (_watching) SyncExtras(); // not before start-up has started the main pollers
        if (!s.LogEnabled)
        {
            _logger.Close();
            foreach (var w in _extras) w.Logger.Close();
        }
        UpdateRecording();

        ApplyAlertSettings();
        ApplyShutdownSettings();

        RefreshMenu();
        UpdateTray(force: true);
        s.Save();

        // The background service follows the same rules, logging and refresh rate.
        if (SystemdService.IsInstalled()) SystemdService.ForService(s).TrySave();
    }

    private void UpdateRecording()
    {
        if (_window == null) return;
        bool on = _settings.LogEnabled;
        string? tip = RecordingTip();
        _window.SetRecording(on, tip);
        foreach (var win in _cardWidgets.Values) win.SetRecording(on, tip);
    }

    /// <summary>The recording badge's tooltip (card 1's log), or null while logging is off.</summary>
    private string? RecordingTip() =>
        !_settings.LogEnabled ? null
        : _logger.LastError != null ? Loc.F("Can't write the log right now: {0}", _logger.LastError)
        : _logger.CurrentFile != null ? Loc.F("Logging to {0}", _logger.CurrentFile)
        : Loc.T("Logging starts with the next sample");

    public IReadOnlyList<GpuInfo> Gpus => _gpu?.Gpus ?? Array.Empty<GpuInfo>();

    public string LogStatus =>
        !_settings.LogEnabled ? Loc.T("Logging is off.")
        : _logger.LastError != null ? Loc.F("Can't write the log right now: {0}", _logger.LastError)
        : _logger.CurrentFile != null ? Loc.F("Writing to {0}", _logger.CurrentFile)
        : Loc.T("Logging starts with the next sample from the device.");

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
            AppLog.Warn("device", "lock", "Shared device lock unavailable; polling without it", ("problem", problem));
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
        if (_poller?.Serial is { Length: > 0 } serial) AddPairingSample(serial, s, MainGpuUuid);

        if (_settings.LogEnabled)
        {
            bool hadError = _logger.LastError != null;
            _logger.Write(s, _lastGpu, _settings.LogFolder, _settings.LogIntervalSeconds);
            if (hadError != (_logger.LastError != null)) UpdateRecording();
        }

        HandleFaults(s);
        EvaluateShutdown(deviceFresh: true, gpuFresh: false);
        UpdateTray();
    }

    private void OnGpuSample(GpuSnapshot? g)
    {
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
        if (g != null)
        {
            if (!string.IsNullOrWhiteSpace(g.Name)) _mainGpuName = g.Name;
            AddOtherGpus(g.Uuid);
            _gpuStats.Add(g);
            _gpuHistory.Add(g.Timestamp, g.PowerW);
        }
        _window?.ShowGpu(g, _gpuStats);
        RecheckMainMeter(now: false);
        EvaluateShutdown(deviceFresh: false, gpuFresh: g != null);
        UpdateAlerts(deviceFresh: false, gpuFresh: g != null);
        UpdateTray();
    }

    // ===== Other cards (UI thread) =====
    /// <summary>
    /// One CardWatch per other card in the settings. A card whose id, GPU and meter are unchanged keeps its watcher (and its
    /// rule and alert timers), renamed in place; the others get a new one. Removed watchers are closed and disposed.
    /// </summary>
    private void SyncExtras()
    {
        var cards = _settings.ExtraCards;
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
            var w = new CardWatch(card, _settings.PollMs, tag);
            w.Changed += (c, df, gf) => Dispatcher.UIThread.Post(() => OnExtra(c, df, gf));
            w.ConnectionChanged += (c, port) => Dispatcher.UIThread.Post(() => OnExtraConnection(c, port));
            w.Start();
            return w;
        });
        foreach (var w in gone) w.Logger.Close(); // before a new watcher opens the same card's CSV
        foreach (var w in _extras) if (before.Contains(w)) w.SetPollMs(_settings.PollMs);
        if (added > 0 || gone.Count > 0)
            AppLog.Info("cards", "watchers", $"Card watchers: {_extras.Count - added} kept, {added} added, {gone.Count} removed");
        // Their queued events are ignored: OnExtra checks _extras.
        foreach (var w in gone) w.Dispose();
        SyncCardWidgets(); // a removed card's widget closes, a kept watcher keeps its widget
    }

    private void OnExtraConnection(CardWatch w, string? port)
    {
        if (!_extras.Contains(w)) return;
        if (port != null) AppLog.Info("device", "connected", "WireView connected on " + port + " (" + w.Label + ")", ("port", port), ("card", w.Card.Id));
        else AppLog.Warn("device", "disconnected", "WireView disconnected (" + w.Label + ")", ("card", w.Card.Id));
        if (port == null && _cardWidgets.TryGetValue(w, out var win)) win.ShowDisconnected(null);
        UpdateTray(force: true);
    }

    private void OnExtra(CardWatch w, bool deviceFresh, bool gpuFresh)
    {
        if (!_extras.Contains(w)) return; // replaced by a settings change meanwhile
        w.Record(deviceFresh, gpuFresh);
        ShowCardReading(w, deviceFresh, gpuFresh);
        if (deviceFresh && w.Last is { } sample) AddPairingSample(w.Card.WireViewSerial, sample, w.Card.GpuId);
        if (_settings.LogEnabled) w.Log(deviceFresh, gpuFresh, _settings.LogFolder, _settings.LogIntervalSeconds);
        EvaluateShutdown(false, false, w, deviceFresh, gpuFresh);
        UpdateAlerts(false, false, w, deviceFresh, gpuFresh);
        UpdateTray();
    }

    /// <summary>The main card's label in rule conditions and alert texts once there are several cards.</summary>
    private string MainLabel =>
        CardWatch.LabelFor(_mainGpuName, _poller?.Serial is { Length: > 0 } serial ? serial : _settings.WireViewSerial, "Main");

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

    // ===== Updates =====
    private async Task CheckForUpdatesAsync()
    {
        try
        {
            var info = await UpdateChecker.CheckAsync();
            if (info == null) return;
            await Dispatcher.UIThread.InvokeAsync(() => ShowUpdate(info));
        }
        catch (Exception ex)
        {
            AppLog.Warn("update", "check-failed", "Update check failed", ("error", ex.Message));
        }
    }

    public void ShowUpdate(UpdateInfo info)
    {
        _update = info;
        _window?.ShowUpdate(info);
        RefreshMenu();
    }

    private void OpenUpdatePage()
    {
        if (_update != null) Shell.Open(_update.Url);
    }

    // ===== Lifetime =====
    public void ExitApp()
    {
        _settings.Save();
        _desktop?.Shutdown();
    }

    private void ShutDown()
    {
        StopFps();
        _showWatch?.Dispose();
        _hotkey?.Dispose();
        _wake?.Dispose();
        _poller?.Dispose();
        _gpu?.Dispose();
        _watching = false;
        CloseCardWidgets();
        foreach (var w in _extras) w.Dispose();
        _extras.Clear();
        _logger.Dispose();
        StopAlert();
        DisposeTray();
        AppLog.Info("app", "exit", "AmpTray exiting");
    }

    private static void ReleaseSingleInstance()
    {
        if (OperatingSystem.IsLinux()) SingleInstance.Release();
    }

    /// <summary>Developer aid: renders the widget to a PNG from inside the app (the compositor hides it from X11 grabs).</summary>
    private void ScheduleScreenshot(string path, bool expanded, int delaySeconds, Size? panel = null)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(delaySeconds) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try
            {
                if (expanded) { _settings.Expanded = true; ApplySettings(); }
                if (panel is Size size && _window != null)
                {
                    if (_settings.View == Ui.ViewModes.Widget) SetView(Ui.ViewModes.Window, "");
                    if (_window.Surface.Content is Control content) { content.Width = size.Width; content.Height = size.Height; }
                }
                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        if (_window?.Content is Visual root && root.Bounds.Width > 0)
                        {
                            double scale = _window.RenderScaling;
                            var size = new PixelSize((int)Math.Ceiling(root.Bounds.Width * scale), (int)Math.Ceiling(root.Bounds.Height * scale));
                            using var rtb = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
                            rtb.Render(root);
                            rtb.Save(path);
                            Console.WriteLine($"screenshot: {path} ({size.Width}x{size.Height})");
                        }
                        int n = 0;
                        foreach (var w in _desktop!.Windows)
                        {
                            if (w == _window || w.Content is not Visual v || v.Bounds.Width <= 0) continue;
                            double sc = w.RenderScaling;
                            var sz = new PixelSize((int)Math.Ceiling(v.Bounds.Width * sc), (int)Math.Ceiling(v.Bounds.Height * sc));
                            using var r2 = new RenderTargetBitmap(sz, new Vector(96 * sc, 96 * sc));
                            r2.Render(v);
                            string p2 = System.IO.Path.ChangeExtension(path, $".{++n}.png");
                            r2.Save(p2);
                            Console.WriteLine($"screenshot: {p2} ({sz.Width}x{sz.Height})");
                        }
                    }
                    catch (Exception ex) { Console.Error.WriteLine("screenshot failed: " + ex); }
                    ExitApp();
                }, DispatcherPriority.Background);
            }
            catch (Exception ex) { Console.Error.WriteLine("screenshot failed: " + ex); ExitApp(); }
        };
        t.Start();
    }
}
