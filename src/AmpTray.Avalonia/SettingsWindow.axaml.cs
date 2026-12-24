using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AmpTray.Logging;
using AmpTray.Ui;

namespace AmpTray.Avalonia;

/// <summary>The settings window: eight pages built in code, every change applied live. Port of the WPF SettingsWindow.</summary>
public partial class SettingsWindow : Window
{
    // Page keys are English; the navigation shows them translated.
    private static readonly string[] PageKeys = { "Panels", "Theme", "Alerts", "Logging", "Auto shutdown", "Window", "Logs", "About" };

    private readonly Settings _s;
    private readonly ISettingsHost _host;
    private readonly Dictionary<string, Action> _pages;
    private readonly Dictionary<string, RadioButton> _nav = new();
    private readonly List<Action> _pendingCommits = new();
    // One per switch and selector on the page that is open: sets it to what the settings say now.
    private readonly List<Action> _syncs = new();
    // What the open page has to let go of when it goes away.
    private readonly List<Action> _leave = new();
    private string _current = "Panels";
    private bool _serviceChangeFailed;

    public SettingsWindow(Settings settings, ISettingsHost host, string? page = null)
    {
        InitializeComponent();
        _s = settings;
        _host = host;

        _pages = new()
        {
            ["Panels"] = BuildPanelsPage,
            ["Theme"] = BuildThemePage,
            ["Alerts"] = BuildAlertsPage,
            ["Logging"] = BuildLoggingPage,
            ["Auto shutdown"] = BuildShutdownPage,
            ["Window"] = BuildWindowPage,
            ["Logs"] = BuildLogsPage,
            ["About"] = BuildAboutPage,
        };
        _current = KeyFor(page) ?? _current; // the navigation is built with the first page (SyncNav)

        InitResizing();
        TitleBar.PointerPressed += OnTitleBarPressed;
        CloseButton.Click += (_, _) => Close();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        KeyboardHome.Attach(this); // Esc closes this window, not the full screen behind it
        // A number typed but not yet confirmed with Enter/Tab must not be lost on Close or Escape.
        Closing += (_, _) => CommitPending();

        Loc.Changed += OnLanguageChanged;
        Closed += (_, _) => { Loc.Changed -= OnLanguageChanged; LeavePage(); };

        ApplyLanguage();
        ShowPage(_current);
    }

    // ===== Size: resizable from its edges, maximized by a double-click on the title bar, remembered =====
    private const double ResizeBand = 6; // how far inside the window's edge the mouse resizes it
    private static readonly Dictionary<WindowEdge, Cursor> ResizeCursors = new();
    private WindowEdge? _resizeEdge;      // the edge the mouse is over; null = none, the ordinary cursor
    private Size _openedSize;             // what the window opened with: closing at this size saves nothing
    private Size _normalSize;             // the size it has when not maximized
    private DispatcherTimer? _sizeSettled;

    private void InitResizing()
    {
        // Until the user resizes it this is the 640 x 640 window it always was. The screen is the one CenterScreen
        // picks for a window without an owner; Opened corrects the limits should it land on another.
        var area = WorkArea(Screens.ScreenFromPoint(Position) ?? Screens.Primary);
        Width = Settings.SettingsSideToOpen(_s.SettingsWidth, Settings.MinSettingsWidth, area?.Width ?? double.NaN);
        Height = Settings.SettingsSideToOpen(_s.SettingsHeight, Settings.MinSettingsHeight, area?.Height ?? double.NaN);
        _openedSize = _normalSize = new Size(Width, Height);

        // Tunnel: the band wins over whatever lies under it (only the title bar does), and nothing outside it is touched.
        AddHandler(PointerMovedEvent, OnResizeBandMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnResizeBandPressed, RoutingStrategies.Tunnel);
        PointerExited += (_, _) => SetResizeEdge(null);
        Opened += (_, _) => { ApplySizeLimits(); StartSizeTracking(); };
        PositionChanged += (_, _) => ApplySizeLimits(); // moved to another screen: its work area is the limit now
        Closing += (_, _) => SaveSize();
    }

    /// <summary>The work area of a screen in the window's units.</summary>
    private static Size? WorkArea(global::Avalonia.Platform.Screen? screen) =>
        screen == null || screen.Scaling <= 0 ? null
        : new Size(Math.Floor(screen.WorkingArea.Width / screen.Scaling), Math.Floor(screen.WorkingArea.Height / screen.Scaling));

    /// <summary>
    /// Never larger than the work area of the screen it is on (but never forced below what it opened with). Maximized
    /// it has no limit of its own: the desktop gives it the work area, and a limit a pixel short of that would leave a gap.
    /// </summary>
    private void ApplySizeLimits()
    {
        var area = WindowState == WindowState.Normal && IsVisible ? WorkArea(Screens.ScreenFromWindow(this)) : null;
        double w = area is Size a ? Math.Max(a.Width, _openedSize.Width) : double.PositiveInfinity;
        double h = area is Size b ? Math.Max(b.Height, _openedSize.Height) : double.PositiveInfinity;
        if (MaxWidth != w) MaxWidth = w;
        if (MaxHeight != h) MaxHeight = h;
    }

    private WindowEdge? EdgeAt(Point p)
    {
        if (WindowState != WindowState.Normal) return null;
        double w = Bounds.Width, h = Bounds.Height;
        if (p.X < 0 || p.Y < 0 || p.X > w || p.Y > h) return null;
        bool left = p.X < ResizeBand, right = p.X >= w - ResizeBand, top = p.Y < ResizeBand, bottom = p.Y >= h - ResizeBand;
        // Near a corner the band along the other side counts as the corner too, so the rounded corner is easy to catch.
        const double corner = 14;
        bool nearLeft = p.X < corner, nearRight = p.X >= w - corner, nearTop = p.Y < corner, nearBottom = p.Y >= h - corner;
        if ((top && nearLeft) || (left && nearTop)) return WindowEdge.NorthWest;
        if ((top && nearRight) || (right && nearTop)) return WindowEdge.NorthEast;
        if ((bottom && nearLeft) || (left && nearBottom)) return WindowEdge.SouthWest;
        if ((bottom && nearRight) || (right && nearBottom)) return WindowEdge.SouthEast;
        if (left) return WindowEdge.West;
        if (right) return WindowEdge.East;
        if (top) return WindowEdge.North;
        if (bottom) return WindowEdge.South;
        return null;
    }

    private void SetResizeEdge(WindowEdge? edge)
    {
        if (_resizeEdge == edge) return;
        _resizeEdge = edge;
        if (edge is not WindowEdge e)
        {
            Cursor = null;
            return;
        }
        if (!ResizeCursors.TryGetValue(e, out var cursor))
            ResizeCursors[e] = cursor = new Cursor(e switch
            {
                WindowEdge.NorthWest => StandardCursorType.TopLeftCorner,
                WindowEdge.NorthEast => StandardCursorType.TopRightCorner,
                WindowEdge.SouthWest => StandardCursorType.BottomLeftCorner,
                WindowEdge.SouthEast => StandardCursorType.BottomRightCorner,
                WindowEdge.West => StandardCursorType.LeftSide,
                WindowEdge.East => StandardCursorType.RightSide,
                WindowEdge.North => StandardCursorType.TopSide,
                _ => StandardCursorType.BottomSide,
            });
        Cursor = cursor;
    }

    private void OnResizeBandMoved(object? sender, PointerEventArgs e)
    {
        // A button held down belongs to whatever it was pressed on (a slider, a scrollbar): no resize cursor then.
        var point = e.GetCurrentPoint(this);
        bool held = point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed || point.Properties.IsMiddleButtonPressed;
        SetResizeEdge(held ? null : EdgeAt(point.Position));
    }

    private void OnResizeBandPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (EdgeAt(e.GetPosition(this)) is not WindowEdge edge) return;
        e.Handled = true; // the title bar under the band does not start a move as well
        BeginResizeDrag(edge, e);
    }

    /// <summary>Drags the window; a double-click maximizes it to the work area and back. While maximized a drag does nothing.</summary>
    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2)
        {
            bool maximize = WindowState != WindowState.Maximized;
            if (maximize) MaxWidth = MaxHeight = double.PositiveInfinity; // before the request, so the desktop is free to grant it
            WindowState = maximize ? WindowState.Maximized : WindowState.Normal;
            e.Handled = true;
        }
        else if (WindowState == WindowState.Normal) BeginMoveDrag(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            bool normal = WindowState == WindowState.Normal;
            if (WindowFrame != null) WindowFrame.CornerRadius = new CornerRadius(normal ? 12 : 0);
            if (!normal) SetResizeEdge(null);
            ApplySizeLimits();
        }
        else if (change.Property == ClientSizeProperty && _sizeSettled != null)
        {
            // The new size and the new state arrive separately, in either order: look once both are in.
            _sizeSettled.Stop();
            _sizeSettled.Start();
        }
    }

    private void StartSizeTracking()
    {
        _sizeSettled = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _sizeSettled.Tick += (_, _) =>
        {
            _sizeSettled?.Stop();
            if (WindowState == WindowState.Normal && IsVisible) _normalSize = ClientSize;
        };
    }

    /// <summary>Remembers the size the user gave the window (not that it was maximized); an untouched window writes nothing.</summary>
    private void SaveSize()
    {
        _sizeSettled?.Stop();
        _sizeSettled = null;
        if (!IsVisible) return;
        var size = WindowState == WindowState.Normal ? ClientSize : _normalSize;
        if (_s.KeepSettingsSize(_openedSize.Width, _openedSize.Height, size.Width, size.Height)) _s.Save();
    }

    private void OnLanguageChanged()
    {
        ApplyLanguage();
        ShowPage(_current);
    }

    private void ApplyLanguage()
    {
        TitleText.Text = Loc.T("Settings");
        ToolTip.SetTip(CloseButton, Loc.T("Close"));
        foreach (var (key, item) in _nav)
            if (!IsCardKey(key)) item.Content = Loc.T(key);
    }

    private void ShowPage(string name)
    {
        CommitPending();
        LeavePage();
        ReadCards(meters: true);
        _current = name = ResolvePage(name);
        SyncNav();
        Page.Children.Clear();
        _syncs.Clear();
        if (IsCardKey(name)) BuildCardPage(CardOf(name));
        else _pages[name]();
    }

    private void LeavePage()
    {
        LeaveLogsPage();
        foreach (var leave in _leave.ToList()) leave();
        _leave.Clear();
    }

    /// <summary>
    /// Something outside this window changed a setting (the button on the panel, F11, the tray
    /// menu): the switches and selectors on the open page show the new value.
    /// </summary>
    public void SyncFromSettings()
    {
        // Cards may have come or gone (another GPU found, a card added or removed): the pages follow.
        bool mode = _cardsMode;
        ReadCards(meters: false);
        if (mode != _cardsMode || ResolvePage(_current) != _current)
        {
            ShowPage(_current);
            return;
        }
        SyncNav();
        foreach (var sync in _syncs.ToList()) sync();
    }

    private void CommitPending()
    {
        foreach (var commit in _pendingCommits.ToList()) commit();
        _pendingCommits.Clear();
    }

    private void Changed() => _host.ApplySettings();

    // ===== Pages =====
    private void BuildPanelsPage()
    {
        Header(Loc.T("Panels"), Loc.T("Choose what the compact view shows. The expanded view shows every panel unless you choose otherwise below, and the header with total power is always visible."));
        Toggle(Loc.T("Wires"), Loc.T("Current and voltage on each of the six wires"), () => _s.ShowWires, v => _s.ShowWires = v);
        Toggle(Loc.T("Temperatures"), Loc.T("Onboard in/out and the two external probes"), () => _s.ShowTemps, v => _s.ShowTemps = v);
        Toggle(Loc.T("GPU"), Loc.T("NVIDIA GPU load, power and VRAM. GPU temperatures always show at the top when an NVIDIA GPU is present."),
            () => _s.ShowGpu, v => _s.ShowGpu = v);
        Toggle(Loc.T("Power graph"), Loc.T("Realtime line graph of total power draw"), () => _s.ShowGraph, v => _s.ShowGraph = v);
        Toggle(Loc.T("Faults"), Loc.T("Active and logged device faults"), () => _s.ShowFaults, v => _s.ShowFaults = v);
        Toggle(Loc.T("Use these choices in the expanded view too"), Loc.T("In a window or on a full screen. Fewer panels leave more room, so the rest is drawn larger."),
            () => _s.ExpandedUsesPanelChoices, v => _s.ExpandedUsesPanelChoices = v);
        AddCardOffer();

        Header(Loc.T("Top bar"), Loc.T("Shown in both views when an NVIDIA GPU is present."));
        Toggle(Loc.T("GPU temperature at the top"), Loc.T("Gauge with the GPU (and memory) temperature next to the GPU name"), () => _s.ShowGpuTemp, v => _s.ShowGpuTemp = v);
        LinuxFpsRow();

        Header(Loc.T("View"), null);
        Segmented(Loc.T("Layout"), new[] { (Loc.T("Compact"), false), (Loc.T("Expanded"), true) }, () => _s.Expanded, v => _s.Expanded = v);
        Note(Loc.T("Expanded adds per-wire watts and peaks, temperature maxima, GPU details, a taller graph with session stats, and a full fault table with recent events. Double-click the widget to switch.") + " " + Loc.T("The widget always starts compact.") + " " + Loc.T("A window or a full screen starts the way it was left."));

        Header(Loc.T("Power graph"), null);
        Segmented(Loc.T("Time window"), new[] { (Loc.F("{0} min", 1), 60), (Loc.F("{0} min", 5), 300), (Loc.F("{0} min", 15), 900), (Loc.F("{0} h", 1), 3600) },
            () => _s.GraphWindowSeconds, v => _s.GraphWindowSeconds = v);
    }

    // ===== Cards mode: a page per card =====
    // With more than one GPU, or any card besides card 1, the navigation lists one page per card in place of
    // "Panels": what the card is (GPU, WireView) and how its widget looks. With one card the pages are as they always were.
    // Card 1 is the settings' own GPU and meter (what the tray icon, the window and full screen follow); GPUs are kept by
    // UUID, meters by USB serial. A card always has a GPU or a meter, and no two cards have the same GPU or meter.

    /// <summary>Page keys of the cards: this prefix alone is card 1, with a card's id after it another card.</summary>
    public const string CardPrefix = "Card:";
    private const string AddCardKey = "+Card";

    private List<Gpu.GpuInfo> _gpus = new();
    private List<Platform.UsbSerialPort> _meters = new();
    private bool _cardsMode;
    private string _navShape = "\n";
    private RadioButton? _addCard;

    /// <summary>The GPUs and meters there are now (USB listing only; nothing is sent to a meter), and whether that makes several cards.</summary>
    private void ReadCards(bool meters)
    {
        _gpus = _host.Gpus.Where(g => g.Uuid.Length > 0).ToList();
        if (meters) _meters = Device.WireViewReader.Present().Where(m => m.Serial.Length > 0).ToList();
        // Not by the meters alone: they are listed by a USB ID other boards share, and Windows can remember one that is
        // gone. Two WireViews on one GPU get "Add card" on the Panels page instead (AddCardOffer).
        _cardsMode = _gpus.Count >= 2 || _s.ExtraCards.Count > 0;
    }

    private List<string> NavKeys()
    {
        if (!_cardsMode) return PageKeys.ToList();
        var keys = new List<string> { CardPrefix };
        keys.AddRange(_s.ExtraCards.Select(c => CardPrefix + c.Id));
        keys.Add(AddCardKey);
        keys.AddRange(PageKeys.Skip(1));
        return keys;
    }

    private static bool IsCardKey(string key) => key.StartsWith(CardPrefix, StringComparison.Ordinal);

    /// <summary>The card a page key names: null for card 1.</summary>
    private CardSettings? CardOf(string key) => _s.ExtraCards.FirstOrDefault(c => CardPrefix + c.Id == key);

    /// <summary>The page to show for a key: "Panels" is card 1's page in cards mode, a card that is gone is card 1, and a card's page is "Panels" with one card.</summary>
    private string ResolvePage(string name)
    {
        if (IsCardKey(name)) return !_cardsMode ? PageKeys[0] : name == CardPrefix || CardOf(name) != null ? name : CardPrefix;
        if (!_pages.ContainsKey(name)) name = PageKeys[0];
        return _cardsMode && name == PageKeys[0] ? CardPrefix : name;
    }

    /// <summary>Opens a page from outside (a card widget's settings button): a page key, or a card's key.</summary>
    public void GoTo(string? page)
    {
        if (page != null) ShowPage(KeyFor(page) ?? _current);
    }

    private static string? KeyFor(string? page) =>
        page != null && IsCardKey(page) ? page
        : PageKeys.FirstOrDefault(k => k.Replace(" ", "").Equals(page?.Replace(" ", ""), StringComparison.OrdinalIgnoreCase));

    private string NavTitle(string key) =>
        key == CardPrefix ? CardTitle(1, "", MainGpuOf(_gpus), _s.WireViewSerial, _gpus)
        : CardOf(key) is { } card ? CardTitle(card, _gpus) : "";

    /// <summary>The navigation for the pages there are now: built again when cards came or went, its texts and selection always.</summary>
    private void SyncNav()
    {
        var keys = NavKeys();
        string shape = string.Join("|", keys);
        if (shape != _navShape)
        {
            _navShape = shape;
            Nav.Children.Clear();
            _nav.Clear();
            _addCard = null;
            foreach (var key in keys)
            {
                string k = key;
                if (k == AddCardKey)
                {
                    var add = new RadioButton { GroupName = "nav-add" };
                    add.Classes.Add("NavItem");
                    add.Click += (_, _) => { add.IsChecked = false; AddCard(); };
                    Nav.Children.Add(add);
                    _addCard = add;
                    continue;
                }
                var item = new RadioButton { GroupName = "nav", IsChecked = k == _current };
                item.Classes.Add("NavItem");
                item.IsCheckedChanged += (_, _) => { if (item.IsChecked == true && _current != k) ShowPage(k); };
                Nav.Children.Add(item);
                _nav[k] = item;
            }
        }
        foreach (var (key, item) in _nav)
        {
            if (!IsCardKey(key)) { item.Content = Loc.T(key); continue; }
            string title = NavTitle(key);
            if (item.Content is TextBlock t) { if (t.Text != title) t.Text = title; }
            else item.Content = new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTip.SetTip(item, title);
        }
        if (_nav.TryGetValue(_current, out var nav) && nav.IsChecked != true) nav.IsChecked = true;
        if (_addCard != null)
        {
            _addCard.Content = "+ " + Loc.T("Add card");
            _addCard.IsEnabled = _s.ExtraCards.Count < CardSettings.MaxExtra && NextCard() != null;
            _addCard.Opacity = _addCard.IsEnabled ? 1 : 0.45;
        }
    }

    /// <summary>A new card gets a GPU no card has, else a meter no card has; null when there is neither.</summary>
    private CardSettings? NextCard()
    {
        string main = MainGpuOf(_gpus);
        string? gpu = _gpus.Select(g => g.Uuid).FirstOrDefault(u => !SameId(u, main) && _s.ExtraCards.All(c => !SameId(c.GpuId, u)));
        if (gpu != null) return new CardSettings { GpuId = gpu, WireViewSerial = "" };
        // Card 1 on "Any": the meter it is reading is its own, as a chosen one would be. While it reads none, one free
        // meter stays for it.
        bool any = _s.WireViewSerial.Length == 0;
        string inUse = any ? _host.MainMeterInUse : "";
        var free = _meters.Select(m => m.Serial).Where(s => !SameId(s, _s.WireViewSerial) && !SameId(s, inUse) && !MeterTaken(s, null)).ToList();
        string? meter = free.Count > (any && inUse.Length == 0 ? 1 : 0) ? free[0] : null;
        return meter == null ? null : new CardSettings { GpuId = "", WireViewSerial = meter };
    }

    /// <summary>
    /// One GPU and two or more WireViews, no other card yet: "Add card" on the Panels page, the way in to a card for the
    /// second meter (the navigation then lists the cards). With fewer meters nothing is added to the page.
    /// </summary>
    private void AddCardOffer()
    {
        if (_cardsMode || _meters.Count < 2 || NextCard() == null) return;
        var add = Pill("+ " + Loc.T("Add card"), AddCard);
        add.Margin = new Thickness(0, 12, 0, 0);
        Page.Children.Add(add);
        Note(Loc.T("A card is a GPU and the WireView on its power cable. Card 1 is the one the tray icon, the window and full screen follow; every card gets the same alerts, shutdown rules and logging."));
    }

    /// <summary>"Add card" in the navigation: the new card looks like card 1 does now, and its page opens.</summary>
    private void AddCard()
    {
        if (_s.ExtraCards.Count >= CardSettings.MaxExtra || NextCard() is not { } card) return;
        // With another card, card 1 keeps its GPU by UUID: should the driver's order change, the index could land on this card's GPU.
        string main = MainGpuOf(_gpus);
        if (_s.GpuId.Length == 0 && main.Length > 0) _s.GpuId = main;
        card.Look = WidgetLook.From(_s);
        _s.ExtraCards.Add(card);
        ShowPage(CardPrefix + card.Id);
        Changed();
    }

    /// <summary>A card's page: what it is, then how its widget looks. <paramref name="card"/> is null for card 1.</summary>
    private void BuildCardPage(CardSettings? card)
    {
        var gpus = _gpus;
        var meters = _meters;
        bool first = card == null;
        Header(NavTitle(_current), Loc.T("A card is a GPU and the WireView on its power cable. Card 1 is the one the tray icon, the window and full screen follow; every card gets the same alerts, shutdown rules and logging.")
            + " " + Loc.T("A card without a WireView is watched for its GPU readings; one without a GPU for its WireView's."));
        var heading = (TextBlock)Page.Children[0];

        // The pairing note: AmpTray thinks the meter is on another card's GPU. Its pill pairs them through the swaps below.
        var pairText = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Ref(pairText, TextBlock.ForegroundProperty, "TextSecondary");
        var pair = Pill(Loc.T("Pair them"), null);
        pair.VerticalAlignment = VerticalAlignment.Center;
        pair.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(pair, Dock.Right);
        var pairRow = new DockPanel { Margin = new Thickness(0, 2, 0, 6) };
        pairRow.Children.Add(pair);
        pairRow.Children.Add(pairText);
        Page.Children.Add(pairRow);

        // After a choice made here: the page again, since another card's rows, the titles, the navigation and the panels offered may all follow.
        void Rebuild() => ShowPage(_current);
        // After a change from outside (the tray menu's "Show" items, a new pairing suggestion): the rows in place.
        var updates = new List<Action>();
        void Refresh()
        {
            foreach (var update in updates.ToList()) update();
            string title = NavTitle(_current);
            if (heading.Text != title) heading.Text = title;
            string? pairGpu = PairingGpu(gpus);
            pairRow.IsVisible = pairGpu != null;
            if (pairGpu == null) return;
            pairText.Text = string.Format(CultureInfo.CurrentCulture, Loc.T("The WireView seems to be on {0}."), pairGpu);
            pair.IsEnabled = Pair(gpus, apply: false);
        }
        pair.Click += (_, _) =>
        {
            if (Pair(gpus, apply: true)) Changed();
            Rebuild();
        };
        _syncs.Add(Refresh);

        Page.Children.Add(card == null ? FirstCardEditor(Rebuild, updates, gpus, meters) : CardEditor(card, Rebuild, updates, gpus, meters));
        Refresh();
        // A meter plugged in, pulled out or taken up by a card shows without a change of settings: the rows are brought up
        // to date every 2 s (the dot, "not plugged in" and the chips' labels). Which rows and chips there are stays as built.
        var follow = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        follow.Tick += (_, _) =>
        {
            // The USB listing again (nothing is sent to a meter): the rows say "not plugged in" from it.
            try { _meters = Device.WireViewReader.Present().Where(m => m.Serial.Length > 0).ToList(); }
            catch { /* the listing failed this time: the rows keep what they show */ }
            Refresh();
        };
        follow.Start();
        _leave.Add(follow.Stop);

        // ----- Its widget -----
        IWidgetLook look = _s.LookOf(card);
        bool meter = card == null || card.WireViewSerial.Length > 0;
        Header(Loc.T("Panels"), first
            ? Loc.T("Choose what the compact view shows. The expanded view shows every panel unless you choose otherwise below, and the header with total power is always visible.")
            : Loc.T("Choose what the compact view shows. The expanded view shows every panel."));
        if (meter) Toggle(Loc.T("Wires"), Loc.T("Current and voltage on each of the six wires"), () => look.ShowWires, v => look.ShowWires = v);
        if (meter) Toggle(Loc.T("Temperatures"), Loc.T("Onboard in/out and the two external probes"), () => look.ShowTemps, v => look.ShowTemps = v);
        Toggle(Loc.T("GPU"), Loc.T("NVIDIA GPU load, power and VRAM. GPU temperatures always show at the top when an NVIDIA GPU is present."),
            () => look.ShowGpu, v => look.ShowGpu = v);
        Toggle(Loc.T("Power graph"), Loc.T("Realtime line graph of total power draw"), () => look.ShowGraph, v => look.ShowGraph = v);
        if (meter) Toggle(Loc.T("Faults"), Loc.T("Active and logged device faults"), () => look.ShowFaults, v => look.ShowFaults = v);
        if (first)
            Toggle(Loc.T("Use these choices in the expanded view too"), Loc.T("In a window or on a full screen. Fewer panels leave more room, so the rest is drawn larger."),
                () => _s.ExpandedUsesPanelChoices, v => _s.ExpandedUsesPanelChoices = v);
        if (!meter) Note(Loc.T("No WireView on this card: its widget shows the GPU only."));

        Header(Loc.T("Top bar"), Loc.T("Shown in both views when an NVIDIA GPU is present."));
        Toggle(Loc.T("GPU temperature at the top"), Loc.T("Gauge with the GPU (and memory) temperature next to the GPU name"), () => look.ShowGpuTemp, v => look.ShowGpuTemp = v);
        if (first) LinuxFpsRow();

        Header(Loc.T("View"), null);
        Segmented(Loc.T("Layout"), new[] { (Loc.T("Compact"), false), (Loc.T("Expanded"), true) },
            () => card == null ? _s.Expanded : card.Expanded, v => { if (card == null) _s.Expanded = v; else card.Expanded = v; });
        string expandedNote = Loc.T("Expanded adds per-wire watts and peaks, temperature maxima, GPU details, a taller graph with session stats, and a full fault table with recent events. Double-click the widget to switch.");
        expandedNote += " " + Loc.T("The widget always starts compact."); // every card's
        Note(first ? expandedNote + " " + Loc.T("A window or a full screen starts the way it was left.") : expandedNote);

        Header(Loc.T("Power graph"), null);
        Segmented(Loc.T("Time window"), new[] { (Loc.F("{0} min", 1), 60), (Loc.F("{0} min", 5), 300), (Loc.F("{0} min", 15), 900), (Loc.F("{0} h", 1), 3600) },
            () => look.GraphWindowSeconds, v => look.GraphWindowSeconds = v);

        Header(Loc.T("Floating widget"), null);
        WidgetRows(look, first);
    }

    /// <summary>
    /// The choices about one floating widget as a window: on top, opacity, text size, hover, pixel shift, dimming. With one
    /// card they are on the Window page (around the hotkey, as always); with several, on each card's page.
    /// </summary>
    private void WidgetRows(IWidgetLook look, bool first, Action? afterTopmost = null)
    {
        Toggle(Loc.T("Always on top"), Loc.T("Off: behaves like a normal window and goes behind others when you click elsewhere"),
            () => look.Topmost, v => look.Topmost = v);
        afterTopmost?.Invoke();
        string lose = Loc.T("At very low values the widget is easy to lose; it still responds to the mouse.");
        OpacityRow(Loc.T("Opacity"), () => look.Opacity, v => look.Opacity = v,
            first ? Loc.T("Applies to the floating widget and to full screen, where the desktop shows through behind the panels. A window with a title bar is always solid.") + " " + lose : lose);
        TextSizeRow(Loc.T("Text size"), () => look.TextScale, v => look.TextScale = v,
            Loc.T("Makes the floating widget larger or smaller, with everything on it."));
        Toggle(Loc.T("Opaque on hover"), Loc.T("Fade back to full opacity while the mouse is over the widget"),
            () => look.OpaqueOnHover, v => look.OpaqueOnHover = v);
        Toggle(Loc.T("Pixel shift"), Loc.T("Moves the widget by one pixel a minute, within a few pixels, so static text wears an OLED screen evenly"),
            () => look.PixelShift, v => look.PixelShift = v);
        Toggle(Loc.T("Dim when idle"), Loc.F("After {0} minutes with everything OK and the mouse elsewhere, the widget dims to spare OLED screens. Hovering or any warning brings it back. Works with dark themes.", IdleDimmer.Delay.TotalMinutes.ToString("0")),
            () => look.DimWhenIdle, v => look.DimWhenIdle = v);
    }

    /// <summary>
    /// "Copy look from" and a pill per other card: this card's widget takes that card's panels, top bar, text size, opacity
    /// and so on. One pill sits at the right of the row; several go under it, where they have the room to wrap.
    /// </summary>
    private void CopyLookRow(Panel body, CardSettings? card, IReadOnlyList<Gpu.GpuInfo> gpus)
    {
        var others = new List<(string Title, CardSettings? Card)>();
        if (card != null) others.Add((CardTitle(1, "", MainGpuOf(gpus), _s.WireViewSerial, gpus), null));
        others.AddRange(_s.ExtraCards.Where(c => c != card).Select(c => (CardTitle(c, gpus), (CardSettings?)c)));
        if (others.Count == 0) return;
        bool beside = others.Count == 1;
        var pills = new WrapPanel { Margin = new Thickness(0, beside ? 0 : 2, 0, 0) };
        foreach (var (title, other) in others)
        {
            var pill = Pill(title, () =>
            {
                WidgetLook.Copy(_s.LookOf(other), _s.LookOf(card));
                Changed();
                ShowPage(_current);
            });
            pill.Margin = beside ? new Thickness(0) : new Thickness(0, 4, 6, 0);
            pills.Children.Add(pill);
        }
        CardRow(body, Loc.T("Copy look from"),
            Loc.T("This card's widget takes the other one's panels, top bar, text size, opacity and the other choices below. The layout and the position stay."),
            beside ? pills : null);
        if (!beside) body.Children.Add(pills);
    }

    private static bool SameId(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether another card has this meter: any of the other cards, and the main card too when <paramref name="card"/>
    /// is one of the other cards (null for the main card).
    /// </summary>
    private bool MeterTaken(string serial, CardSettings? card) =>
        serial.Length > 0
        && ((card != null && SameId(serial, _s.WireViewSerial)) || _s.ExtraCards.Any(c => c != card && SameId(c.WireViewSerial, serial)));

    /// <summary>The main card's GPU: the chosen one, else the one at the chosen index.</summary>
    private string MainGpuOf(IReadOnlyList<Gpu.GpuInfo> gpus) =>
        _s.GpuId.Length > 0 ? _s.GpuId : Gpu.GpuInfo.Choose(gpus, "", _s.GpuIndex)?.Uuid ?? "";

    // Each Try* says whether the choice can be made (apply: false enables the option) and, with apply: true, makes it. The
    // card pages offer a meter or GPU only where there is no swapping to do: a GPU is offered when no card has it, and a
    // meter another card has goes through the page's warning row, whose pill calls the Try* with the same choice. The
    // choices that would move a GPU between cards are refused here, so the pairing pill takes one only when it is free.
    // A meter is still refused where the swap would leave the other card without a GPU and without a meter.

    /// <summary>Card 1's GPU, kept by UUID. The pages offer only a GPU no card has: one another card has is refused.</summary>
    private bool TryMainGpu(string v, IReadOnlyList<Gpu.GpuInfo> gpus, bool apply)
    {
        if (SameId(v, MainGpuOf(gpus))) return true;
        if (gpus.All(g => !SameId(g.Uuid, v))) return false; // only a GPU that is there
        if (_s.ExtraCards.Any(c => SameId(c.GpuId, v))) return false; // another card has it
        if (apply) _s.GpuId = v;
        return true;
    }

    /// <summary>
    /// The main card's meter ("" = Any). One another card has: that card gets the main card's meter, or none when the main
    /// card is on "Any" (refused when that card has no GPU either).
    /// </summary>
    private bool TryMainMeter(string v, bool apply)
    {
        if (SameId(v, _s.WireViewSerial)) return true;
        var holder = v.Length > 0 ? _s.ExtraCards.FirstOrDefault(c => SameId(c.WireViewSerial, v)) : null;
        if (holder != null && _s.WireViewSerial.Length == 0 && holder.GpuId.Length == 0) return false;
        if (apply)
        {
            if (holder != null) holder.WireViewSerial = _s.WireViewSerial;
            _s.WireViewSerial = v;
        }
        return true;
    }

    /// <summary>
    /// Another card's GPU ("" = none, only with a meter). The pages offer only "None" and a GPU no card has: one card 1 or
    /// another card has is refused, so these pages never swap GPUs between cards.
    /// </summary>
    private bool TryCardGpu(CardSettings card, string v, IReadOnlyList<Gpu.GpuInfo> gpus, bool apply)
    {
        if (SameId(v, card.GpuId)) return true;
        if (v.Length == 0)
        {
            if (card.WireViewSerial.Length == 0) return false;
            if (apply) card.GpuId = "";
            return true;
        }
        if (gpus.All(g => !SameId(g.Uuid, v))) return false; // only a GPU that is there
        if (SameId(v, MainGpuOf(gpus))) return false; // card 1 has it
        if (_s.ExtraCards.Any(c => c != card && SameId(c.GpuId, v))) return false; // another card has it
        if (apply) card.GpuId = v;
        return true;
    }

    /// <summary>
    /// Another card's meter ("" = none, only with a GPU). The pages offer a meter another card has only after asking,
    /// through the warning row's pill, which calls this: the main card then gets this card's meter, or "Any" when it has
    /// none; another card gets it when this card has none (refused when that leaves that card with neither a GPU nor a meter).
    /// </summary>
    private bool TryCardMeter(CardSettings card, string v, bool apply)
    {
        if (SameId(v, card.WireViewSerial)) return true;
        if (v.Length == 0)
        {
            if (card.GpuId.Length == 0) return false;
            if (apply) card.WireViewSerial = "";
            return true;
        }
        if (SameId(v, _s.WireViewSerial))
        {
            if (apply)
            {
                _s.WireViewSerial = card.WireViewSerial;
                card.WireViewSerial = v;
            }
            return true;
        }
        var other = _s.ExtraCards.FirstOrDefault(c => c != card && SameId(c.WireViewSerial, v));
        if (other != null && card.WireViewSerial.Length == 0 && other.GpuId.Length == 0) return false;
        if (apply)
        {
            if (other != null) other.WireViewSerial = card.WireViewSerial;
            card.WireViewSerial = v;
        }
        return true;
    }

    /// <summary>
    /// A row of choices. A click that <paramref name="set"/> refuses changes nothing: the previous choice stays checked.
    /// The returned action checks the chosen one again and enables only the choices <paramref name="enabled"/> allows.
    /// </summary>
    private (WrapPanel Row, Action Update) Choices((string Text, string Value)[] options, Func<string> get, Func<string, bool> set,
        Func<string, bool> enabled, Action refresh)
    {
        var row = new WrapPanel();
        string group = Guid.NewGuid().ToString();
        var buttons = new List<(RadioButton Button, string Value)>();
        foreach (var (text, value) in options)
        {
            var rb = Segment(text, group, SameId(get(), value));
            rb.Click += (_, _) =>
            {
                if (!SameId(get(), value) && set(value)) Changed();
                refresh();
            };
            buttons.Add((rb, value));
            row.Children.Add(rb);
        }
        void Update()
        {
            foreach (var (rb, value) in buttons)
            {
                rb.IsEnabled = enabled(value);
                bool on = SameId(get(), value);
                if (rb.IsChecked != on) rb.IsChecked = on;
            }
        }
        Update();
        return (row, Update);
    }

    /// <summary>The meter card 1 has: its saved one, else, on "Any", the one it is using now ("" when none).</summary>
    private string MainMeter() => _s.WireViewSerial.Length > 0 ? _s.WireViewSerial : _host.MainMeterInUse;

    /// <summary>
    /// The number of the other card that has this meter, 0 when none has: another extra card by its saved serial, card 1
    /// by its saved serial or, on "Any", by the meter it is using now. <paramref name="card"/> is the card asking (null for card 1).
    /// </summary>
    private int MeterHolder(string serial, CardSettings? card)
    {
        if (serial.Length == 0 || (card != null && SameId(card.WireViewSerial, serial))) return 0;
        for (int i = 0; i < _s.ExtraCards.Count; i++)
            if (_s.ExtraCards[i] != card && SameId(_s.ExtraCards[i].WireViewSerial, serial)) return i + 2;
        return card != null && SameId(MainMeter(), serial) ? 1 : 0;
    }

    private string HolderTitle(int number, IReadOnlyList<Gpu.GpuInfo> gpus) =>
        number == 1 ? CardTitle(1, "", MainGpuOf(gpus), _s.WireViewSerial, gpus) : CardTitle(_s.ExtraCards[number - 2], gpus);

    private static string MeterLabel(string serial) => "WireView …" + (serial.Length > 4 ? serial[^4..] : serial);

    /// <summary>
    /// The GPU label for the pairing note: the suggested meter seems to be on a present GPU other than the one of the card
    /// holding it (another card that has it, else card 1 when it has it or is on "Any"). Null when there is nothing to suggest.
    /// </summary>
    private string? PairingGpu(IReadOnlyList<Gpu.GpuInfo> gpus)
    {
        if (_host.PairingSuggestion is not { } p || p.Serial.Length == 0 || p.GpuUuid.Length == 0) return null;
        var gpu = gpus.FirstOrDefault(g => SameId(g.Uuid, p.GpuUuid));
        if (gpu == null) return null;
        var holder = _s.ExtraCards.FirstOrDefault(c => SameId(c.WireViewSerial, p.Serial));
        string holderGpu = holder != null ? holder.GpuId
            : _s.WireViewSerial.Length == 0 || SameId(_s.WireViewSerial, p.Serial) ? MainGpuOf(gpus) : "";
        return SameId(holderGpu, p.GpuUuid) ? null : gpu.Label;
    }

    /// <summary>
    /// Pairs the suggested meter with its GPU through the swaps: the card with that GPU takes the meter; when no card has the
    /// GPU, the card holding the meter takes the GPU. apply: false only says whether it can be done.
    /// </summary>
    private bool Pair(IReadOnlyList<Gpu.GpuInfo> gpus, bool apply)
    {
        if (_host.PairingSuggestion is not { } p || p.Serial.Length == 0 || p.GpuUuid.Length == 0) return false;
        if (SameId(MainGpuOf(gpus), p.GpuUuid)) return TryMainMeter(p.Serial, apply);
        var target = _s.ExtraCards.FirstOrDefault(c => SameId(c.GpuId, p.GpuUuid));
        if (target != null) return TryCardMeter(target, p.Serial, apply);
        var holder = _s.ExtraCards.FirstOrDefault(c => SameId(c.WireViewSerial, p.Serial));
        if (holder != null) return TryCardGpu(holder, p.GpuUuid, gpus, apply);
        if (_s.WireViewSerial.Length == 0 || SameId(_s.WireViewSerial, p.Serial)) return TryMainGpu(p.GpuUuid, gpus, apply);
        return false;
    }

    /// <summary>"Card 2 · 5080": the number, then the name, else the GPU's name, else the meter.</summary>
    private static string CardTitle(int number, string name, string gpuId, string serial, IReadOnlyList<Gpu.GpuInfo> gpus)
    {
        string label = name.Length > 0 ? name : DefaultLabel(gpuId, serial, gpus);
        string title = Loc.F("Card {0}", number);
        return label.Length > 0 ? title + " · " + label : title;
    }

    /// <summary>What a card without a name is called: its GPU when that is present, else its meter, else nothing.</summary>
    private static string DefaultLabel(string gpuId, string serial, IReadOnlyList<Gpu.GpuInfo> gpus)
    {
        var gpu = gpuId.Length > 0 ? gpus.FirstOrDefault(g => SameId(g.Uuid, gpuId)) : null;
        return gpu != null ? ShortName(gpu) : serial.Length > 0 ? MeterLabel(serial) : "";
    }

    /// <summary>"RTX 5090": a GPU as the cards' titles name it.</summary>
    private static string ShortName(Gpu.GpuInfo gpu) => gpu.Name.Replace("NVIDIA ", "").Replace("GeForce ", "");

    private string CardTitle(CardSettings card, IReadOnlyList<Gpu.GpuInfo> gpus) =>
        CardTitle(_s.ExtraCards.IndexOf(card) + 2, card.Name, card.GpuId, card.WireViewSerial, gpus);

    /// <summary>A card's box: the body, and the head the title goes in (last, so it fills what the head leaves).</summary>
    private static (Border Border, StackPanel Body, DockPanel Head, TextBlock Title) CardBox()
    {
        var title = new TextBlock { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var body = new StackPanel();
        var border = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 10, 0, 0), Child = body };
        Ref(border, Border.BackgroundProperty, "HoverBrush");
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        body.Children.Add(head);
        return (border, body, head, title);
    }

    private static void CardNote(Panel body, string text)
    {
        var t = new TextBlock { Text = text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        Ref(t, TextBlock.ForegroundProperty, "TextSecondary");
        body.Children.Add(t);
    }

    /// <summary>A row's words, as on the other pages: the title, and under it what it means.</summary>
    private static (StackPanel Text, TextBlock Description) CardText(string title, string? description)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        var d = new TextBlock { Text = description ?? "", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0), IsVisible = description != null };
        Ref(d, TextBlock.ForegroundProperty, "TextSecondary");
        text.Children.Add(d);
        return (text, d);
    }

    /// <summary>A row of a card's box: its words at the left, a value or a control at the right, 10 px under the row before it.</summary>
    private static DockPanel CardRow(Panel body, string title, string? description, Control? right)
    {
        var row = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        if (right != null)
        {
            right.VerticalAlignment = VerticalAlignment.Center;
            right.Margin = new Thickness(12, 0, 0, 0);
            DockPanel.SetDock(right, Dock.Right);
            row.Children.Add(right);
        }
        row.Children.Add(CardText(title, description).Text);
        body.Children.Add(row);
        return row;
    }

    /// <summary>
    /// The value at the right of a hardware row: text, with a small dot before it when there is a state to show. The
    /// returned action sets the text, the dot's brush (null = no dot) and the text's brush.
    /// </summary>
    private static (StackPanel Panel, Action<string, string?, string> Set) CardValue()
    {
        var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
        var text = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(dot);
        panel.Children.Add(text);
        string? dotNow = "", textNow = null;
        void Set(string value, string? dotBrush, string textBrush)
        {
            if (text.Text != value) text.Text = value;
            if (textNow != textBrush) Ref(text, TextBlock.ForegroundProperty, textNow = textBrush);
            if (dotNow == dotBrush) return;
            dotNow = dotBrush;
            dot.IsVisible = dotBrush != null;
            if (dotBrush != null) Ref(dot, Shape.FillProperty, dotBrush);
        }
        return (panel, Set);
    }

    /// <summary>A thin line between the hardware rows and the rows about the card and its widget.</summary>
    private static void CardDivider(Panel body)
    {
        // 8 px above; the next row brings 10 px of its own, so 8 px below as well.
        var line = new Border { Height = 1, Margin = new Thickness(0, 8, 0, -2) };
        Ref(line, Border.BackgroundProperty, "PanelBorderBrush");
        body.Children.Add(line);
    }

    /// <summary>
    /// The GPU row of a card's box (<paramref name="card"/> null = card 1): "GPU" and, at the right, which one it is, "Not
    /// present" (its saved GPU is not there) or "None". Where there is a choice to make (no GPU, or one that is not present,
    /// and two or more of: "None" for a card with a meter, the present GPUs no card has, the saved one that is not
    /// present) the choices go under the row in place of a value.
    /// </summary>
    private Action GpuRow(Panel body, CardSettings? card, Action rebuild, IReadOnlyList<Gpu.GpuInfo> gpus)
    {
        string mine = card == null ? MainGpuOf(gpus) : card.GpuId;
        var (value, setValue) = CardValue();
        if (mine.Length > 0 && gpus.FirstOrDefault(g => SameId(g.Uuid, mine)) is { } present)
        {
            setValue(ShortName(present), null, "TextPrimary");
            CardRow(body, Loc.T("GPU"), null, value);
            return () => { };
        }
        string main = MainGpuOf(gpus);
        var options = new List<(string Text, string Value)>();
        if (card != null && card.WireViewSerial.Length > 0) options.Add((Loc.T("None"), ""));
        options.AddRange(gpus.Where(g => !SameId(g.Uuid, main) && _s.ExtraCards.All(c => !SameId(c.GpuId, g.Uuid))).Select(g => (g.Label, g.Uuid)));
        if (mine.Length > 0) options.Add((Loc.T("Chosen GPU, not present"), mine));
        if (options.Count < 2)
        {
            if (mine.Length > 0) setValue(Loc.T("Not present"), null, "WarnBrush");
            else setValue(Loc.T("None"), null, "TextPrimary");
            CardRow(body, Loc.T("GPU"), null, value);
            return () => { };
        }
        CardRow(body, Loc.T("GPU"), null, null);
        var (row, update) = card == null
            ? Choices(options.ToArray(), () => MainGpuOf(gpus), v => TryMainGpu(v, gpus, apply: true), v => TryMainGpu(v, gpus, apply: false), rebuild)
            : Choices(options.ToArray(), () => card.GpuId, v => TryCardGpu(card, v, gpus, apply: true), v => TryCardGpu(card, v, gpus, apply: false), rebuild);
        row.Margin = new Thickness(0, 6, 0, 0);
        body.Children.Add(row);
        return update;
    }

    /// <summary>
    /// The WireView part of a card's box (<paramref name="card"/> null = card 1): "WireView" and, at the right, the meter
    /// the card has, with a dot (green while a card is reading it, grey otherwise; "· not plugged in" when it is not
    /// there), or "None". The one meter there is, on another card: "On {card}" and "Move it here" (or why it cannot move).
    /// The chips go under the row only where there is a choice: two or more meters (the plugged-in ones and the saved
    /// one that is not), or a saved one that is not plugged in. A meter another card has is never taken at once: its
    /// chip opens the warning row, and "Move it here" there makes the swap.
    /// </summary>
    private Action MeterRows(Panel body, CardSettings? card, Action rebuild, IReadOnlyList<Gpu.GpuInfo> gpus, IReadOnlyList<Platform.UsbSerialPort> meters)
    {
        string Mine() => card == null ? _s.WireViewSerial : card.WireViewSerial;
        bool Set(string v, bool apply) => card == null ? TryMainMeter(v, apply) : TryCardMeter(card, v, apply);
        // The listing as it is now (the card page reads it again every 2 s), not the one the rows were built from.
        bool Present(string v) => _meters.Any(m => SameId(m.Serial, v));
        // What moving the meter here does to the card that has it; null when that card would be left with nothing to watch.
        string? Effect(string v, int holder)
        {
            if (!Set(v, apply: false)) return null;
            string who = HolderTitle(holder, gpus), had = Mine();
            // Card 1 takes this card's meter only when the one asked for is its saved one; on "Any" it just looks again.
            if (had.Length > 0 && (holder != 1 || SameId(_s.WireViewSerial, v))) return Loc.F("{0} gets {1}.", who, MeterLabel(had));
            return holder == 1 ? Loc.F("{0} looks for another WireView.", who) : Loc.F("{0} keeps only its GPU.", who);
        }
        string Refused(string v, int holder) =>
            Loc.F("{0} is all that {1} watches: remove that card first, or give it a GPU.", MeterLabel(v), HolderTitle(holder, gpus));

        // The fact at the right: the meter this card has (card 1 on "Any": the one it is reading), and whether it is being read.
        var (value, setValue) = CardValue();
        void ShowValue()
        {
            string has = card == null ? MainMeter() : Mine();
            if (has.Length == 0) setValue(Loc.T("None"), null, "TextPrimary");
            else if (_host.MeterConnected(has)) setValue(MeterLabel(has), "OkBrush", "TextPrimary");
            else if (Present(has)) setValue(MeterLabel(has), "IdleBrush", "TextPrimary");
            else setValue(Loc.F("{0} · not plugged in", MeterLabel(has)), "IdleBrush", "TextPrimary");
        }

        string mine = Mine();
        bool absent = mine.Length > 0 && !Present(mine);
        string only = meters.Count == 1 ? meters[0].Serial : "";
        bool own = only.Length > 0 && SameId(card == null ? MainMeter() : mine, only);
        // One meter that no card has is still offered to a card other than card 1, which could not get it otherwise.
        bool free = card != null && only.Length > 0 && !own && MeterHolder(only, card) == 0;
        if (meters.Count + (absent ? 1 : 0) < 2 && !absent && !free)
        {
            int holder = only.Length > 0 && !own ? MeterHolder(only, card) : 0;
            if (holder == 0)
            {
                // No meter at all, this card's own, or (card 1 on "Any") one it is not reading yet.
                ShowValue();
                CardRow(body, Loc.T("WireView"), null, value);
                return ShowValue;
            }
            // The one meter is on another card: where it is, and what moving it here does (or why it cannot move).
            string? effect = Effect(only, holder);
            setValue(Loc.F("On {0}", HolderTitle(holder, gpus)), null, "TextPrimary");
            value.HorizontalAlignment = HorizontalAlignment.Right;
            var right = new StackPanel();
            right.Children.Add(value);
            if (effect != null)
            {
                var here = Pill(Loc.T("Move it here"), () =>
                {
                    if (Set(only, apply: true)) Changed();
                    rebuild();
                });
                here.HorizontalAlignment = HorizontalAlignment.Right;
                here.Margin = new Thickness(0, 6, 0, 0);
                right.Children.Add(here);
            }
            CardRow(body, Loc.T("WireView"), effect == null ? Refused(only, holder) : MeterLabel(only) + ". " + effect, right);
            return () => { };
        }

        ShowValue();
        CardRow(body, Loc.T("WireView"), null, value);
        var values = new List<string> { "" };
        values.AddRange(meters.Select(m => m.Serial));
        if (absent) values.Add(mine);
        string Text(string v)
        {
            if (v.Length == 0) return card == null ? Loc.T("Any") : Loc.T("None");
            if (!Present(v)) return MeterLabel(v) + " " + Loc.T("(not present)");
            int holder = MeterHolder(v, card);
            return holder > 0 ? MeterLabel(v) + " · " + Loc.F("Card {0}", holder) : MeterLabel(v);
        }

        // The warning: hidden until a meter another card has is clicked.
        var warnText = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        Ref(warnText, TextBlock.ForegroundProperty, "TextSecondary");
        var move = Pill(Loc.T("Move it here"), null);
        move.Margin = new Thickness(0, 0, 6, 0);
        var cancel = Pill(Loc.T("Cancel"), null);
        var pills = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        pills.Children.Add(move);
        pills.Children.Add(cancel);
        DockPanel.SetDock(pills, Dock.Bottom);
        var warn = new DockPanel { Margin = new Thickness(0, 6, 0, 2), IsVisible = false };
        warn.Children.Add(pills);
        warn.Children.Add(warnText);
        string pending = "";

        var chips = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        string group = Guid.NewGuid().ToString();
        var buttons = new List<(RadioButton Button, string Value)>();
        void Update()
        {
            string now = Mine();
            foreach (var (rb, v) in buttons)
            {
                string text = Text(v);
                if (!Equals(rb.Content, text)) rb.Content = text;
                // A meter another card has is never greyed out: its click asks first, and says why when it cannot move.
                rb.IsEnabled = SameId(now, v) || MeterHolder(v, card) > 0 || Set(v, apply: false);
                bool on = SameId(now, v);
                if (rb.IsChecked != on) rb.IsChecked = on;
            }
            if (warn.IsVisible && MeterHolder(pending, card) == 0) warn.IsVisible = false; // no longer another card's
            ShowValue();
        }
        foreach (string each in values)
        {
            string v = each;
            var rb = Segment(Text(v), group, SameId(Mine(), v));
            rb.Click += (_, _) =>
            {
                warn.IsVisible = false;
                int holder = MeterHolder(v, card);
                if (holder > 0 && !SameId(Mine(), v))
                {
                    // Nothing changes yet: the choice so far stays checked, and the warning asks.
                    pending = v;
                    string? effect = Effect(v, holder);
                    warnText.Text = effect == null ? Refused(v, holder)
                        : Loc.F("{0} is on {1}. Move it here?", MeterLabel(v), HolderTitle(holder, gpus)) + " " + effect;
                    move.IsVisible = effect != null;
                    warn.IsVisible = true;
                    Update();
                    return;
                }
                if (!SameId(Mine(), v) && Set(v, apply: true)) Changed();
                rebuild();
            };
            buttons.Add((rb, v));
            chips.Children.Add(rb);
        }
        move.Click += (_, _) =>
        {
            if (Set(pending, apply: true)) Changed();
            rebuild();
        };
        cancel.Click += (_, _) => warn.IsVisible = false;
        body.Children.Add(chips);
        body.Children.Add(warn);
        if (card == null) CardNote(body, Loc.T("Listed by USB ID: another board that shares it can appear here."));
        Update();
        return Update;
    }

    /// <summary>
    /// Card 1: the settings' own GPU and meter ("Any" = whichever meter no other card has). No name, no Remove, and no
    /// "Show widget": its widget is shown and hidden as always. Rows: GPU, WireView, then (with other cards) "Copy look from".
    /// </summary>
    private Control FirstCardEditor(Action rebuild, List<Action> updates, IReadOnlyList<Gpu.GpuInfo> gpus, IReadOnlyList<Platform.UsbSerialPort> meters)
    {
        var (border, body, head, title) = CardBox();
        string Title() => CardTitle(1, "", MainGpuOf(gpus), _s.WireViewSerial, gpus);
        title.Text = Title();
        head.Children.Add(title);

        Action gpuUpdate = GpuRow(body, null, rebuild, gpus);
        Action meterUpdate = MeterRows(body, null, rebuild, gpus, meters);
        Action showUpdate = () => { };
        if (_s.ExtraCards.Count > 0)
        {
            CardDivider(body);
            // Card 1's widget alone: the other cards' widgets stay. A view chosen under "Show as" switches it back on.
            // At least one widget is always on: while no other card shows one, this is on and cannot be switched off.
            var (showText, showNote) = CardText(Loc.T("Show widget"), "");
            var show = Switch(_s.MainWidgetShows, showText);
            show.Margin = new Thickness(0, 10, 0, 0);
            show.Click += (_, _) => { _s.MainWidgetShown = show.IsChecked == true; Changed(); };
            body.Children.Add(show);
            showUpdate = () =>
            {
                bool only = !_s.ExtraCards.Any(c => c.Shows);
                bool on = _s.MainWidgetShows;
                if (show.IsChecked != on) show.IsChecked = on;
                if (show.IsEnabled == only) show.IsEnabled = !only;
                string note = only
                    ? Loc.T("Turn on another card's widget first.")
                    : Loc.T("Card 1's floating widget, window or full screen. Choosing a view under \"Show as\" in the menu turns it back on.");
                if (showNote.Text != note) showNote.Text = note;
            };
            showUpdate();
            CopyLookRow(body, null, gpus);
        }

        updates.Add(() => { gpuUpdate(); meterUpdate(); title.Text = Title(); showUpdate(); });
        return border;
    }

    /// <summary>Another card. Rows: GPU, WireView, a line, then Name, Show widget and "Copy look from".</summary>
    private Control CardEditor(CardSettings card, Action rebuild, List<Action> updates, IReadOnlyList<Gpu.GpuInfo> gpus,
        IReadOnlyList<Platform.UsbSerialPort> meters)
    {
        var (border, body, head, title) = CardBox();
        title.Text = CardTitle(card, gpus);
        Action? commit = null;

        var remove = Pill(Loc.T("Remove"), () =>
        {
            if (commit != null) _pendingCommits.Remove(commit);
            _s.ExtraCards.Remove(card);
            Changed();
            ShowPage(_current); // the card is gone: card 1's page, or "Panels" when it was the last one
        });
        remove.VerticalAlignment = VerticalAlignment.Center;
        remove.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(remove, Dock.Right);
        // Only a card whose GPU is not in this PC (it has none, or its saved one is not listed) can be removed: one
        // whose GPU is there stays, and "Show widget" below is how its widget is hidden.
        if (card.GpuId.Length == 0 || gpus.All(g => !SameId(g.Uuid, card.GpuId))) head.Children.Add(remove);
        head.Children.Add(title);

        // What the card is, first.
        Action gpuUpdate = GpuRow(body, card, rebuild, gpus);
        Action meterUpdate = MeterRows(body, card, rebuild, gpus, meters);
        CardDivider(body);

        // Its name: empty, the box shows what the card is called without one (its GPU, else its meter).
        var name = Field(card.Name);
        name.Width = 160;
        name.MaxLength = CardSettings.MaxNameLength;
        name.Watermark = DefaultLabel(card.GpuId, card.WireViewSerial, gpus);
        void CommitName()
        {
            string text = (name.Text ?? "").Trim();
            if (text == card.Name) return;
            card.Name = text;
            title.Text = CardTitle(card, gpus);
            Changed(); // the page's title and the navigation follow (SyncFromSettings)
        }
        name.LostFocus += (_, _) => CommitName();
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) CommitName(); };
        commit = CommitName;
        _pendingCommits.Add(commit);
        CardRow(body, Loc.T("Name"), Loc.T("Shown in Settings, alerts and the tray menu"), name);

        // Its own widget: on by default with a meter (Shows); a click sets the choice for good.
        var show = Switch(card.Shows, CardText(Loc.T("Show widget"), Loc.T("Its own floating widget, placed and expanded on its own.")).Text);
        show.Margin = new Thickness(0, 10, 0, 0);
        show.Click += (_, _) => { card.Show = show.IsChecked == true; Changed(); };
        body.Children.Add(show);
        CopyLookRow(body, card, gpus);

        updates.Add(() =>
        {
            gpuUpdate();
            meterUpdate();
            title.Text = CardTitle(card, gpus);
            name.Watermark = DefaultLabel(card.GpuId, card.WireViewSerial, gpus);
            if (show.IsChecked != card.Shows) show.IsChecked = card.Shows;
        });
        return border;
    }

    private void BuildThemePage()
    {
        Header(Loc.T("Theme"), Loc.T("Pick a preset, or change any colour to make it your own."));

        var cards = new WrapPanel();
        foreach (var (name, colors) in AppTheme.Presets)
            cards.Children.Add(ThemeCard(name, colors));
        cards.Children.Add(ThemeCard(AppTheme.Custom, _s.CustomColors));
        Page.Children.Add(cards);

        Header(Loc.T("Colours"), _s.ThemeName == AppTheme.Custom ? null : Loc.F("Editing a colour switches from “{0}” to Custom.", _s.ThemeName));
        var current = AppTheme.Resolve(_s);
        foreach (var (label, get, set) in ThemeColors.Fields)
            ColorRow(Loc.T(label), get(current), hex =>
            {
                if (_s.ThemeName != AppTheme.Custom)
                {
                    _s.CustomColors = AppTheme.Resolve(_s);
                    _s.ThemeName = AppTheme.Custom;
                }
                set(_s.CustomColors, hex);
                Changed();
                ShowPage("Theme");
            });
    }

    private void BuildAlertsPage()
    {
        Header(Loc.T("When the device reports a fault"),
            Loc.T("Alerts run until you press Acknowledge on the widget (or in the tray menu), or the fault clears. A different new fault alerts again."));
        Toggle(Loc.T("Flash the widget"), Loc.T("Widget pulses red and shows the fault banner"), () => _s.FlashWidget, v => _s.FlashWidget = v);
        if (_host.AlarmAvailable)
        {
            Toggle(Loc.T("Sound alarm"), Loc.T("Looping two-tone alarm"), () => _s.SoundAlarm, v => _s.SoundAlarm = v);
            Segmented(Loc.T("Alarm volume"), new[] { (Loc.T("Low"), 30), (Loc.T("Medium"), 60), (Loc.T("High"), 100) }, () => _s.AlarmVolume, v => _s.AlarmVolume = v);
        }
        else
        {
            Note(Loc.T("No sound alarm: none of pw-play, paplay or aplay was found on this system."));
        }
        if (_host.NotificationsAvailable)
            Toggle(Loc.T("Desktop notification"), Loc.T("Notification naming the fault (notify-send)"), () => _s.Notify, v => _s.Notify = v);
        else
            Note(Loc.T("No desktop notifications: notify-send was not found on this system."));
        Toggle(Loc.T("Bring widget to front"), Loc.T("Show the widget if hidden and raise it above other windows"), () => _s.BringToFront, v => _s.BringToFront = v);

        var test = Pill(Loc.T("Test alert (5 s)"), () => _host.TestAlert());
        test.Margin = new Thickness(0, 12, 0, 0);
        Page.Children.Add(test);
        Note(Loc.T("Uses your current settings. Nothing is sent to the device."));

        BuildCustomAlerts();
    }

    /// <summary>The user's own alerts: a card for each, added at the bottom and removed in place so the page stays where it is.</summary>
    private void BuildCustomAlerts()
    {
        Header(Loc.T("Custom alerts"),
            Loc.T("Your own limits. An alert starts when a reading stays at or beyond its limit, and flashes, sounds and notifies like a fault."));
        var list = new StackPanel();
        Page.Children.Add(list);
        var add = Pill(Loc.T("Add alert"), null);
        void Refresh() => add.IsEnabled = _s.CustomAlerts.Count < AlertRule.MaxRules;
        foreach (var rule in _s.CustomAlerts) list.Children.Add(AlertCard(rule, list, Refresh));
        add.Click += (_, _) =>
        {
            if (_s.CustomAlerts.Count >= AlertRule.MaxRules) return;
            var rule = new AlertRule();
            _s.CustomAlerts.Add(rule);
            list.Children.Add(AlertCard(rule, list, Refresh));
            Refresh();
            Changed();
        };
        add.Margin = new Thickness(0, 12, 0, 0);
        Page.Children.Add(add);
        Refresh();
        Note(Loc.T("Checked while the widget is running. A probe that is not plugged in never raises an alert."));
    }

    private Control AlertCard(AlertRule rule, Panel list, Action refresh)
    {
        var title = new TextBlock { Text = rule.Describe(), FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var details = new StackPanel { Opacity = rule.Enabled ? 1 : 0.45 };
        var body = new StackPanel();
        var card = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 10, 0, 0), Child = body };
        Ref(card, Border.BackgroundProperty, "HoverBrush");
        void Update()
        {
            title.Text = rule.Describe();
            Changed();
        }

        var enabled = Switch(rule.Enabled, title);
        enabled.Click += (_, _) =>
        {
            rule.Enabled = enabled.IsChecked == true;
            details.Opacity = rule.Enabled ? 1 : 0.45;
            Changed();
        };
        var remove = Pill(Loc.T("Remove"), () =>
        {
            _s.CustomAlerts.Remove(rule);
            list.Children.Remove(card);
            refresh();
            Changed();
        });
        remove.VerticalAlignment = VerticalAlignment.Center;
        remove.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(remove, Dock.Right);
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        head.Children.Add(remove);
        head.Children.Add(enabled);
        body.Children.Add(head);
        body.Children.Add(details);

        var name = Field(rule.Name);
        name.Width = 230;
        name.MaxLength = AlertRule.MaxNameLength;
        void CommitName()
        {
            string text = (name.Text ?? "").Trim();
            if (text == rule.Name) return;
            rule.Name = text;
            Update();
        }
        name.LostFocus += (_, _) => CommitName();
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) CommitName(); };
        _pendingCommits.Add(CommitName);
        details.Children.Add(Sentence(Loc.T("Name (optional)"), name));

        // The limit's row is built again for another reading: its unit and range change.
        var limit = new StackPanel();
        void BuildLimit()
        {
            limit.Children.Clear();
            if (AlertReading.Find(rule.Reading) is not { } reading) return;
            string direction = Guid.NewGuid().ToString();
            var above = Segment(Loc.T("at or above"), direction, !rule.Below);
            var below = Segment(Loc.T("at or below"), direction, rule.Below);
            above.Click += (_, _) => { rule.Below = false; Update(); };
            below.Click += (_, _) => { rule.Below = true; Update(); };
            limit.Children.Add(Sentence(above, below,
                Number(rule.Value, reading.Min, reading.Max, v => { rule.Value = v; title.Text = rule.Describe(); }, reading.Format),
                reading.Unit, Loc.T("for"),
                Number(rule.Seconds, 0, AlertRule.MaxSeconds, v => rule.Seconds = v, "0.#"), "s"));
            if (reading.Gpu) RuleNote(limit, Loc.T("NVIDIA only."));
        }

        var readings = new WrapPanel { Margin = new Thickness(0, 6, 0, 4) };
        string group = Guid.NewGuid().ToString();
        foreach (var reading in AlertReading.All)
        {
            var rb = Segment(reading.Label, group, rule.Reading == reading.Key);
            rb.Click += (_, _) =>
            {
                if (rule.Reading == reading.Key) return;
                rule.SetReading(reading.Key);
                BuildLimit();
                Update();
            };
            readings.Children.Add(rb);
        }
        details.Children.Add(readings);
        details.Children.Add(limit);
        BuildLimit();
        return card;
    }

    private void BuildLoggingPage()
    {
        Header(Loc.T("CSV logging"),
            Loc.T("Writes one file per day (wireview_yyyy-MM-dd.csv) with every wire's volts, amps and watts, all temperatures, the fault registers and GPU stats."));
        Toggle(Loc.T("Log data"), null, () => _s.LogEnabled, v => _s.LogEnabled = v);
        Segmented(Loc.T("Interval"), new[] { (Loc.T("Every sample"), 0), (Loc.F("{0} s", 5), 5), (Loc.F("{0} s", 10), 10), (Loc.F("{0} min", 1), 60) },
            () => _s.LogIntervalSeconds, v => _s.LogIntervalSeconds = v);

        Label(Loc.T("Folder"));
        var row = new Grid { Margin = new Thickness(0, 0, 0, 6), ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        var box = Field(_s.LogFolder);
        box.LostFocus += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(box.Text) && box.Text != _s.LogFolder) { _s.LogFolder = box.Text.Trim(); Changed(); }
        };
        var browse = Pill(Loc.T("Browse…"), null);
        browse.Margin = new Thickness(6, 0, 0, 0);
        browse.Click += async (_, _) =>
        {
            try
            {
                var start = await StorageProvider.TryGetFolderFromPathAsync(_s.LogFolder);
                var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Loc.T("Log folder"), AllowMultiple = false, SuggestedStartLocation = start });
                if (picked.Count > 0 && picked[0].TryGetLocalPath() is string path)
                {
                    _s.LogFolder = path;
                    box.Text = path;
                    Changed();
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("settings", "folder-picker", "Folder picker failed", ("error", ex.Message));
            }
        };
        var open = Pill(Loc.T("Open"), () => OpenFolder(_s.LogFolder));
        open.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(browse, 1);
        Grid.SetColumn(open, 2);
        row.Children.Add(box);
        row.Children.Add(browse);
        row.Children.Add(open);
        Page.Children.Add(row);
        Note(_host.LogStatus);
    }

    private void BuildShutdownPage()
    {
        var c = _s.Shutdown;
        Header(Loc.T("Automatic PC shutdown"),
            Loc.T("Powers the PC off (open apps are closed without saving) when a rule below holds for its duration.") + " " +
            Loc.F("Every rule also needs at least {0} s and {1} readings in a row, so one bad reading can't trigger it, and time the PC spends asleep never counts.",
                ShutdownMonitor.MinGrace.TotalSeconds.ToString("0"), ShutdownMonitor.MinConsecutive));
        Toggle(Loc.T("Armed"), Loc.T("Master switch, also in the tray menu. The widget shows ARMED while it's on."), () => c.Enabled, v => c.Enabled = v);
        Segmented(Loc.T("Before shutting down"),
            new[] { (Loc.T("Immediately"), 0), (Loc.F("{0} s countdown", 10), 10), (Loc.F("{0} s countdown", 30), 30), (Loc.F("{0} s countdown", 60), 60) },
            () => c.CountdownSeconds, v => c.CountdownSeconds = v);
        Note(Loc.T("A countdown shows a full-size Cancel button. While a rule is still timing, the widget shows an amber “PC shuts down in…” banner with Cancel, and you get a desktop notification."));

        // Temperature
        var temp = RuleCard(Loc.T("Temperature"), () => c.TempRule, v => c.TempRule = v);
        var sensors = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        string group = Guid.NewGuid().ToString();
        for (int i = 0; i < ShutdownSettings.SensorKeys.Length; i++)
        {
            int idx = i;
            var rb = Segment(ShutdownSettings.SensorName(i), group, c.TempSensor == i);
            rb.Click += (_, _) => { c.TempSensor = idx; Changed(); };
            sensors.Children.Add(rb);
        }
        temp.Children.Add(sensors);
        temp.Children.Add(Sentence(Loc.T("at or above"), Number(c.TempAboveC, -20, 150, v => c.TempAboveC = v), Loc.T("°C for"), Minutes(() => c.TempMinutes, v => c.TempMinutes = v), Loc.T("min")));

        // Wires
        var wires = RuleCard(Loc.T("Wire current"), () => c.WireRule, v => c.WireRule = v);
        wires.Children.Add(Sentence(Number(c.WireCount, 1, 6, v => c.WireCount = (int)Math.Round(v), "0", 34), Loc.T("or more wires ≥"),
            Number(c.WireAboveA, 0.5, 30, v => c.WireAboveA = v), Loc.T("A for"), Minutes(() => c.WireMinutes, v => c.WireMinutes = v), Loc.T("min")));
        RuleNote(wires, Loc.T("Each 12V-2x6 pin is rated 9.2 A."));

        // Device faults
        var faults = RuleCard(Loc.T("Device fault"), () => c.FaultRule, v => c.FaultRule = v);
        var chips = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        foreach (var f in Enum.GetValues<Device.Fault>())
        {
            ushort bit = (ushort)(1 << (int)f);
            var chip = new ToggleButton { Content = Device.SensorSnapshot.Describe(f), IsChecked = (c.FaultMask & bit) != 0 };
            chip.Classes.Add("Segment");
            chip.Click += (_, _) =>
            {
                c.FaultMask = chip.IsChecked == true ? (ushort)(c.FaultMask | bit) : (ushort)(c.FaultMask & ~bit);
                Changed();
            };
            chips.Children.Add(chip);
        }
        faults.Children.Add(chips);
        faults.Children.Add(Sentence(Loc.T("Any selected fault active for"), Minutes(() => c.FaultMinutes, v => c.FaultMinutes = v), Loc.T("min")));
        RuleNote(faults, Loc.T("Only active faults count, not ones latched in the device log."));

        // Total power
        var power = RuleCard(Loc.T("Total power"), () => c.PowerRule, v => c.PowerRule = v);
        power.Children.Add(Sentence(Loc.T("at or above"), Number(c.PowerAboveW, 10, 2000, v => c.PowerAboveW = v, "0"), Loc.T("W for"),
            Minutes(() => c.PowerMinutes, v => c.PowerMinutes = v), Loc.T("min")));

        // GPU temperature (NVIDIA)
        var gpu = RuleCard(Loc.T("GPU temperature"), () => c.GpuTempRule, v => c.GpuTempRule = v);
        gpu.Children.Add(Sentence(Loc.T("at or above"), Number(c.GpuTempAboveC, 40, 120, v => c.GpuTempAboveC = v, "0"), Loc.T("°C for"),
            Minutes(() => c.GpuTempMinutes, v => c.GpuTempMinutes = v), Loc.T("min")));
        RuleNote(gpu, Loc.T("NVIDIA only. The driver throttles the GPU itself near 90 °C; this is a last resort above that."));

        var test = Pill(Loc.T("Dry run test"), () => _host.TestShutdown());
        test.Margin = new Thickness(0, 14, 0, 0);
        Page.Children.Add(test);
        Note(Loc.T("Shows what would happen without shutting down.") + " " +
             Loc.F("Durations accept decimals (0.5 = 30 s); anything under {0} s is raised to {0} s. A dip below the threshold shorter than {1} s doesn't reset a timer; a device that stops reporting does.",
                 ShutdownMonitor.MinGrace.TotalSeconds.ToString("0"), ShutdownMonitor.ClearGrace.TotalSeconds.ToString("0")) + " " +
             Loc.F("Every countdown, cancel and shutdown is written to {0}.", PcShutdown.LogFile(_s.LogFolder)));
    }

    private void BuildWindowPage()
    {
        Header(Loc.T("Show as"), null);
        Segmented(Loc.T("View"), new[] { (Loc.T("Floating widget"), ViewModes.Widget), (Loc.T("Window"), ViewModes.Window), (Loc.T("Full screen"), ViewModes.FullScreen) },
            () => _s.View, v => _host.SetView(v, _s.FullScreenMonitor));
        if (Screens.All.Count > 1)
        {
            var screens = new List<(string, string)> { (Loc.T("Where it is"), "") };
            for (int i = 0; i < Screens.All.Count; i++) screens.Add((ScreenNames.Label(Screens.All[i], i), ScreenNames.Key(Screens.All[i])));
            // A screen that was chosen and is unplugged right now stays in the list, so opening this page doesn't lose it.
            if (_s.FullScreenMonitor.Length > 0 && screens.All(o => o.Item2 != _s.FullScreenMonitor)) screens.Add((_s.FullScreenMonitor, _s.FullScreenMonitor));
            Segmented(Loc.T("Full screen on"), screens.ToArray(), () => _s.FullScreenMonitor, v => _s.FullScreenMonitor = v);
        }
        TextSizeRow(Loc.T("Text size in a window or full screen"), () => _s.WindowTextScale, v => _s.WindowTextScale = v,
            Loc.T("There the panels are scaled to fill the space, and 100 % is the largest at which they fit as designed. Smaller draws everything smaller. Larger takes room from the bars and the gaps where the width of the screen is the limit; where the height is, show fewer panels instead."), WindowTextStatus);
        Note(Loc.T("Window is an ordinary window: resize it, maximize it or snap it to a side of the screen, and the panels rearrange and scale to fit. Full screen fills one screen, for a sensor panel or a spare monitor. F11 switches full screen on and off and Esc leaves it. Panels and Layout choose what is shown."));

        Header(Loc.T("Window"), null);
        // With several cards, each card's page has its widget's choices (on top, opacity, text size, ...).
        if (_cardsMode) HotkeyRow();
        else WidgetRows(_s, first: true, afterTopmost: HotkeyRow);
        Segmented(Loc.T("Refresh rate"), new[] { (Loc.F("{0} s", 0.5.ToString(CultureInfo.CurrentCulture)), 500), (Loc.F("{0} s", 1), 1000), (Loc.F("{0} s", 2), 2000) },
            () => _s.PollMs, v => _s.PollMs = v);

        var startup = Switch(_host.StartupEnabled, Labelled(Loc.T("Start at login"), Loc.T("Adds an entry to the desktop's autostart folder (~/.config/autostart).")));
        startup.Click += (_, _) => { _host.StartupEnabled = startup.IsChecked == true; startup.IsChecked = _host.StartupEnabled; };
        Page.Children.Add(startup);
        if (!_host.TrayAvailable)
            Note(Loc.T("No tray icon: this desktop has no status-notifier host (on GNOME, enable the AppIndicator extension). Everything is in the widget's right-click menu; a hidden widget comes back by starting AmpTray again."));

        Header(Loc.T("Background monitoring"), null);
        bool installed = _host.ServiceInstalled;
        var svc = Switch(installed, Labelled(Loc.T("Run from boot as a systemd service (amptray-monitor)"),
            Loc.T("Keeps CSV logging and the auto-shutdown rules running from boot, with nobody signed in. Turning this on or off asks for your password.")));
        svc.Click += (_, _) =>
        {
            bool want = svc.IsChecked == true;
            _serviceChangeFailed = !_host.SetServiceInstalled(want);
            ShowPage("Window");
        };
        Page.Children.Add(svc);
        Note(installed
            ? (_host.ServiceRunning ? Loc.T("Service installed and running.") : Loc.T("Service installed but not running."))
            : Loc.T("Service not installed."));
        if (_serviceChangeFailed)
        {
            _serviceChangeFailed = false;
            Note(Loc.T("The change was not applied: the password prompt was declined or the command failed."));
        }
        if (installed && !_host.ServiceSettingsWritable)
            Note(Loc.T("This user cannot write the service's settings yet: log out and back in so the amptray group membership from the installation takes effect."));
        Note(Loc.T("The service follows the settings above (rules, logging, refresh rate) and picks up changes within a few seconds. While it runs, it is the one that shuts the PC down; the widget shows the countdown and can still cancel."));

        Toggle(Loc.T("Check for updates at startup"), Loc.T("Asks api.github.com for the latest release once per launch; nothing about this PC is sent."),
            () => _s.CheckUpdates, v => _s.CheckUpdates = v);

        Header(Loc.T("Language"), null);
        var languages = new List<(string, string)> { (Loc.T("System"), Loc.Auto) };
        languages.AddRange(Loc.Languages.Select(l => (l.Name, l.Code)));
        Segmented(Loc.T("Language"), languages.ToArray(), () => _s.Language, v => _s.Language = v);

        Header(Loc.T("Device access"), null);
        Note(Loc.T("The widget only identifies the device and reads its sensors; it never changes device settings or touches firmware. The one exception is clearing faults, which stays off unless you allow it below.") + " " +
             Loc.T("The udev rule from install.sh lets members of the dialout group and the signed-in user open /dev/ttyACM*; the widget and the service share the port through a lock file."));

        // Clearing faults is the only request that changes anything on the device: it needs the risk accepted first.
        Note(Loc.T("Clearing sends the device a command that erases its active and logged faults and redraws its screen. A fault is the device telling you something was wrong with the cable or connector, and that record is gone once it is cleared, so check the cause first. AmpTray is unofficial software that Thermal Grizzly has not tested or endorsed: you send this command at your own risk."), bottom: 8);
        Note(Loc.T("While a fault that the device itself is set to power the PC off for is active, Clear sends nothing, so it cannot hold off the device's own shutdown. To know which faults those are, it reads the device's settings each time you press it."), bottom: 8);
        var accept = Switch(_s.ClearFaultsRiskAccepted, Labelled(Loc.T("I understand and accept this risk"), null));
        var allow = Switch(_s.CanClearFaults, Labelled(Loc.T("Allow clearing device faults"),
            Loc.T("Shows Clear in the Faults panel and in the tray menu while the device reports a fault.")));
        allow.IsEnabled = _s.ClearFaultsRiskAccepted;
        accept.Click += (_, _) =>
        {
            _s.ClearFaultsRiskAccepted = accept.IsChecked == true;
            // Taking the acceptance back also switches clearing off.
            if (!_s.ClearFaultsRiskAccepted) { _s.AllowClearFaults = false; allow.IsChecked = false; }
            allow.IsEnabled = _s.ClearFaultsRiskAccepted;
            Changed();
        };
        allow.Click += (_, _) => { _s.AllowClearFaults = allow.IsChecked == true; Changed(); };
        Page.Children.Add(accept);
        Page.Children.Add(allow);
    }

    // ===== Building blocks =====
    private void Header(string title, string? description)
    {
        Page.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, Page.Children.Count == 0 ? 6 : 18, 0, description == null ? 6 : 2),
        });
        if (description != null) Note(description, bottom: 8);
    }

    private void LinuxFpsRow()
    {
        Header(Loc.T("Automatic FPS"), null);
        Toggle(Loc.T("Vulkan FPS"), Loc.T("Load AmpTray's counter automatically in compatible games. No launch options or in-game overlay."),
            () => _s.LinuxVulkanFps, v => _s.LinuxVulkanFps = v);
        var status = new TextBlock { Text = _host.LinuxFpsStatus, FontSize = 11, TextWrapping = TextWrapping.Wrap };
        Ref(status, TextBlock.ForegroundProperty, "TextSecondary");
        Page.Children.Add(status);
        _syncs.Add(() => status.Text = _host.LinuxFpsStatus);
    }

    private void Note(string text, double bottom = 4)
    {
        var t = new TextBlock { Text = text, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, bottom) };
        Ref(t, TextBlock.ForegroundProperty, "TextSecondary");
        Page.Children.Add(t);
    }

    private void Label(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 12, Margin = new Thickness(0, 8, 0, 5) };
        Ref(t, TextBlock.ForegroundProperty, "TextSecondary");
        Page.Children.Add(t);
    }

    private static StackPanel Labelled(string label, string? description)
    {
        var sp = new StackPanel();
        sp.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        if (description != null)
        {
            var d = new TextBlock { Text = description, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) };
            Ref(d, TextBlock.ForegroundProperty, "TextMuted");
            sp.Children.Add(d);
        }
        return sp;
    }

    private static CheckBox Switch(bool isChecked, object content)
    {
        var cb = new CheckBox { IsChecked = isChecked, Content = content };
        cb.Classes.Add("Switch");
        return cb;
    }

    private void Toggle(string label, string? description, Func<bool> get, Action<bool> set)
    {
        var cb = Switch(get(), Labelled(label, description));
        cb.Click += (_, _) => { set(cb.IsChecked == true); Changed(); };
        _syncs.Add(() => { if (cb.IsChecked != get()) cb.IsChecked = get(); });
        Page.Children.Add(cb);
    }

    private static RadioButton Segment(string text, string group, bool isChecked)
    {
        var rb = new RadioButton { Content = text, GroupName = group, IsChecked = isChecked };
        rb.Classes.Add("Segment");
        return rb;
    }

    private void Segmented<T>(string label, (string Text, T Value)[] options, Func<T> get, Action<T> set)
    {
        Label(label);
        var panel = new WrapPanel();
        string group = Guid.NewGuid().ToString();
        foreach (var (text, value) in options)
        {
            var rb = Segment(text, group, EqualityComparer<T>.Default.Equals(get(), value));
            rb.Click += (_, _) => { set(value); Changed(); };
            _syncs.Add(() => { bool on = EqualityComparer<T>.Default.Equals(get(), value); if (rb.IsChecked != on) rb.IsChecked = on; });
            panel.Children.Add(rb);
        }
        Page.Children.Add(panel);
    }

    private static Button Pill(string text, Action? click)
    {
        var b = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(14, 6, 14, 7) };
        b.Classes.Add("PillButton");
        if (click != null) b.Click += (_, _) => click();
        return b;
    }

    private static TextBox Field(string text)
    {
        var box = new TextBox { Text = text };
        box.Classes.Add("Field");
        return box;
    }

    /// <summary>The hotkey: a button that takes the next combo pressed, one to remove it, and a line that says what is wrong.</summary>
    private void HotkeyRow()
    {
        var hotkey = _host.Hotkey;
        Label(Loc.T(HotkeyTexts.Label));
        var pick = Pill("", null);
        pick.MinWidth = 170; // fits "Press the keys…" in every language
        pick.Focusable = true; // unlike the other buttons: it is the one that takes the keys
        pick.FocusAdorner = null;
        var listening = new Border { BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(6), IsHitTestVisible = false };
        Ref(listening, Border.BorderBrushProperty, "OkBrush");
        var remove = Pill(Loc.T(HotkeyTexts.Clear), null);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        row.Children.Add(new Panel { Margin = new Thickness(0, 0, 6, 0), Children = { pick, listening } });
        row.Children.Add(remove);
        Page.Children.Add(row);
        // The colour is in a bar beside the text: as small text it could not be read in a light theme.
        var state = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
        Ref(state, TextBlock.ForegroundProperty, "TextPrimary");
        var note = new Border { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(8, 0, 0, 0), Margin = new Thickness(0, 3, 0, 7), Child = state };
        Page.Children.Add(note);
        Note(Loc.T(HotkeyTexts.Help) + (hotkey.DesktopConfirms ? " " + Loc.T(HotkeyTexts.DesktopHelp) : ""));

        bool picking = false, arrived = false;
        string? refused = null; // what was wrong with the keys pressed just now
        var down = new HashSet<Key>();
        void Show()
        {
            pick.Content = picking ? Loc.T(HotkeyTexts.PressNow) : hotkey.Waiting ? hotkey.Asked : hotkey.Combo == "" ? Loc.T(HotkeyTexts.None) : hotkey.Combo;
            listening.IsVisible = picking;
            remove.IsVisible = hotkey.Combo != "" && !picking;
            string? text = picking && refused != null ? Loc.T(refused) : null;
            if (!picking)
            {
                if (hotkey.Waiting) text = Loc.T(HotkeyTexts.Waiting);
                else if (hotkey.Problem is { } problem) text = Loc.T(problem) + (problem == HotkeyTexts.Unavailable ? " " + Loc.F(HotkeyTexts.CommandHint, "amptray --toggle") : "");
                else if (hotkey.Reported is { } reported) text = Loc.F(HotkeyTexts.Reported, reported);
            }
            Ref(note, Border.BorderBrushProperty, picking || (!hotkey.Waiting && hotkey.Problem != null) ? "WarnBrush" : "OkBrush");
            state.Text = text ?? "";
            note.IsVisible = text != null;
        }
        async void Stop()
        {
            if (!picking) return;
            picking = false;
            await hotkey.ResumeAsync();
            Show();
        }
        pick.Click += async (_, _) =>
        {
            if (picking) return;
            picking = true;
            refused = null;
            down.Clear();
            pick.Focus();
            await hotkey.PauseAsync();
            Show();
        };
        pick.LostFocus += (_, _) => Stop();
        Deactivated += OnDeactivated;
        void OnDeactivated(object? sender, EventArgs e) => Stop();
        pick.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (!picking) return;
            e.Handled = true; // Esc must not close the window, nor Space press the button
            if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) { arrived = false; return; }
            arrived = true;
            var held = e.KeyModifiers;
            if (held == KeyModifiers.None && e.Key == Key.Escape) { Stop(); return; }
            if (held == KeyModifiers.None && e.Key == Key.Back) { picking = false; await hotkey.ChooseAsync(null); Show(); return; }
            var mods = HotkeyModifiers.None;
            if (held.HasFlag(KeyModifiers.Control)) mods |= HotkeyModifiers.Ctrl;
            if (held.HasFlag(KeyModifiers.Alt)) mods |= HotkeyModifiers.Alt;
            if (held.HasFlag(KeyModifiers.Shift)) mods |= HotkeyModifiers.Shift;
            if (held.HasFlag(KeyModifiers.Meta)) mods |= HotkeyModifiers.Super;
            // By the layout where it gives a key the hotkey can use, else (a Greek or Cyrillic one) by its place.
            var combo = (Usable(e.Key) ?? Usable(e.PhysicalKey.ToQwertyKey())) is { } found ? new HotkeyCombo(mods, found) : null;
            refused = combo == null ? HotkeyTexts.UnknownKey : HotkeyController.Text(combo.Check(windows: false));
            if (refused == null)
            {
                picking = false;
                await hotkey.ChooseAsync(combo);
            }
            Show(); // after a refusal the next keys pressed are another try
        }, RoutingStrategies.Tunnel);
        // Ctrl and Alt came and went, and nothing in between: somebody else got the combo, or there was none.
        pick.AddHandler(KeyDownEvent, (_, e) => down.Add(e.Key), RoutingStrategies.Tunnel, handledEventsToo: true);
        pick.AddHandler(KeyUpEvent, (_, e) =>
        {
            down.Remove(e.Key);
            if (!picking || arrived || down.Count > 0 || e.Key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)) return;
            refused = HotkeyTexts.Silent;
            Show();
        }, RoutingStrategies.Tunnel);
        remove.Click += async (_, _) => { await hotkey.ChooseAsync(null); Show(); };
        hotkey.Changed += Show;
        _leave.Add(() => { hotkey.Changed -= Show; Deactivated -= OnDeactivated; Stop(); });
        Show();
    }

    private static HotkeyKey? Usable(Key key) => key switch
    {
        >= Key.A and <= Key.Z or >= Key.F1 and <= Key.F24 => HotkeyKey.Find(key.ToString()),
        >= Key.D0 and <= Key.D9 => HotkeyKey.Find(((int)(key - Key.D0)).ToString(CultureInfo.InvariantCulture)),
        Key.PageUp => HotkeyKey.Find("PageUp"), // these two have a second name
        Key.PageDown => HotkeyKey.Find("PageDown"),
        Key.Scroll => HotkeyKey.Find("ScrollLock"),
        Key.Insert or Key.Delete or Key.Home or Key.End or Key.Left or Key.Up or Key.Right or Key.Down or Key.Space or Key.Pause => HotkeyKey.Find(key.ToString()),
        _ => null,
    };

    /// <summary>Opacity slider from almost invisible to solid; previews live, saves shortly after the last change.</summary>
    private void OpacityRow(string label, Func<double> get, Action<double> set, string note) =>
        PercentRow(label, Settings.MinOpacity * 100, 100, 1, get, set, _host.PreviewOpacity, note);

    /// <summary>Text size slider in steps of 5 %; previews live, saves shortly after the last change.</summary>
    private void TextSizeRow(string label, Func<double> get, Action<double> set, string note, Func<string?>? status = null) =>
        PercentRow(label, Settings.MinTextScale * 100, Settings.MaxTextScale * 100, 5, get, set, _host.PreviewTextSize, note, status);

    /// <summary>Says so when the window or full screen could not make the text as large as asked: there it is scaled to fit.</summary>
    private string? WindowTextStatus()
    {
        if (_host.WindowTextSize is not { } got || Ui.ColumnFlow.Shortfall(_s.WindowTextScale, got.Gain) is not int percent) return null;
        return got.FewerPanelsHelp
            ? _cardsMode // with a page per card, the panels of a window or full screen are on card 1's
                ? Loc.F("As large as fits here with the panels shown: {0} %. For larger text, show fewer panels (Card 1 page).", percent)
                : Loc.F("As large as fits here with the panels shown: {0} %. For larger text, show fewer panels (Panels page).", percent)
            : Loc.F("As large as the panels allow here: {0} %.", percent);
    }

    private void PercentRow(string label, double min, double max, double step, Func<double> get, Action<double> set, Action preview, string note, Func<string?>? status = null)
    {
        Label(label);
        var row = new Grid { Margin = new Thickness(0, 0, 0, 4), ColumnDefinitions = new ColumnDefinitions("*,52") };

        double Snap(double v) => Math.Clamp(Math.Round(v / step) * step, min, max);
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = Snap(get() * 100),
            SmallChange = step,
            LargeChange = 10,
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var value = new TextBlock { Text = $"{slider.Value:0} %", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right };
        Ref(value, TextBlock.ForegroundProperty, "TextSecondary");
        Grid.SetColumn(value, 1);

        var save = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        save.Tick += (_, _) => { save.Stop(); Changed(); };

        // What came of it is known once the panels have been laid out again.
        TextBlock? state = null;
        DispatcherTimer? look = null;
        if (status != null)
        {
            state = new TextBlock { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4), IsVisible = false };
            Ref(state, TextBlock.ForegroundProperty, "WarnBrush");
            look = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            look.Tick += (_, _) =>
            {
                look.Stop();
                string? text = status();
                state.Text = text ?? "";
                state.IsVisible = text != null;
            };
        }
        slider.ValueChanged += (_, e) =>
        {
            double percent = Snap(e.NewValue);
            if (Math.Abs(percent / 100 - get()) < 1e-9) return; // between two steps: nothing new
            set(percent / 100);
            value.Text = $"{percent:0} %";
            preview();
            save.Stop();
            save.Start();
            look?.Stop();
            look?.Start();
        };

        row.Children.Add(slider);
        row.Children.Add(value);
        Page.Children.Add(row);
        Note(note);
        if (state != null) Page.Children.Add(state);
        look?.Start();
    }

    private StackPanel RuleCard(string title, Func<bool> get, Action<bool> set)
    {
        var body = new StackPanel();
        var cb = Switch(get(), new TextBlock { Text = title, FontWeight = FontWeight.SemiBold });
        cb.Margin = new Thickness(0, 0, 0, 4);
        body.Children.Add(cb);
        var details = new StackPanel { Opacity = get() ? 1 : 0.45 };
        cb.Click += (_, _) => { set(cb.IsChecked == true); details.Opacity = cb.IsChecked == true ? 1 : 0.45; Changed(); };
        body.Children.Add(details);

        var card = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 10), Margin = new Thickness(0, 10, 0, 0), Child = body };
        Ref(card, Border.BackgroundProperty, "HoverBrush");
        Page.Children.Add(card);
        return details;
    }

    private static void RuleNote(Panel parent, string text)
    {
        var t = new TextBlock { Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        Ref(t, TextBlock.ForegroundProperty, "TextMuted");
        parent.Children.Add(t);
    }

    /// <summary>Inline row mixing words (strings) and input boxes.</summary>
    private static WrapPanel Sentence(params object[] parts)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        foreach (var part in parts)
        {
            if (part is string s)
                row.Children.Add(new TextBlock { Text = s, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            else if (part is Control c)
            {
                c.Margin = new Thickness(0, 0, 6, 0);
                c.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(c);
            }
        }
        return row;
    }

    private TextBox Minutes(Func<double> get, Action<double> set) => Number(get(), 0, 600, set, "0.##");

    /// <summary>Numeric box: commits on Enter or focus loss (or when the page/window closes), reverts invalid input.</summary>
    private TextBox Number(double value, double min, double max, Action<double> set, string format = "0.0#", double width = 52)
    {
        var box = Field(value.ToString(format, CultureInfo.CurrentCulture));
        box.Width = width;
        box.TextAlignment = TextAlignment.Right;
        ToolTip.SetTip(box, $"{min.ToString(CultureInfo.CurrentCulture)} to {max.ToString(CultureInfo.CurrentCulture)}");
        double current = value;
        void Commit()
        {
            if (double.TryParse(box.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var v) && v >= min && v <= max)
            {
                if (v != current) { current = v; set(v); Changed(); }
                box.Text = v.ToString(format, CultureInfo.CurrentCulture);
            }
            else
            {
                box.Text = current.ToString(format, CultureInfo.CurrentCulture);
            }
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
        _pendingCommits.Add(Commit);
        return box;
    }

    private RadioButton ThemeCard(string name, ThemeColors c)
    {
        IBrush B(string hex) => new ImmutableSolidColorBrush(AppTheme.Parse(hex, Colors.Gray));
        var dots = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var hex in new[] { c.Accent, c.Warning, c.Critical, c.Graph })
            dots.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = B(hex), Margin = new Thickness(0, 0, 5, 0) });

        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = name == AppTheme.Custom ? Loc.T("Custom") : name, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = B(c.Text) });
        body.Children.Add(dots);

        var card = new RadioButton
        {
            GroupName = "theme",
            IsChecked = _s.ThemeName == name,
            Content = new Border
            {
                Width = 120,
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(8),
                Background = B(c.Background),
                BorderBrush = new ImmutableSolidColorBrush(AppTheme.WithAlpha(AppTheme.Parse(c.Text, Colors.White), 0x30)),
                BorderThickness = new Thickness(1),
                Child = body,
            },
        };
        card.Classes.Add("ThemeCard");
        card.Click += (_, _) => { _s.ThemeName = name; Changed(); ShowPage("Theme"); };
        return card;
    }

    private void ColorRow(string label, string hex, Action<string> set)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3), ColumnDefinitions = new ColumnDefinitions("*,96,Auto") };

        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        var box = Field(hex.ToUpperInvariant());
        box.FontFamily = new FontFamily("monospace");
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Commit(); };
        void Commit()
        {
            if ((box.Text ?? "").Equals(hex, StringComparison.OrdinalIgnoreCase)) return;
            var candidate = (box.Text ?? "").Trim();
            if (!candidate.StartsWith('#')) candidate = "#" + candidate;
            if (AppTheme.TryParse(candidate, out var c)) set(AppTheme.ToHex(c));
            else box.Text = hex;
        }

        var current = AppTheme.Parse(hex, Colors.Gray);
        var swatch = new Button
        {
            Width = 30,
            Height = 26,
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand),
            Focusable = false,
            Background = new ImmutableSolidColorBrush(current),
            BorderBrush = new ImmutableSolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
        };
        ToolTip.SetTip(swatch, Loc.T("Pick colour"));
        var picker = new ColorView { Color = current, ColorModel = ColorModel.Rgba, IsAlphaEnabled = false, IsAlphaVisible = false, Width = 300 };
        var flyout = new Flyout { Content = picker, Placement = PlacementMode.Bottom };
        flyout.Closed += (_, _) =>
        {
            string picked = AppTheme.ToHex(picker.Color);
            if (!picked.Equals(hex, StringComparison.OrdinalIgnoreCase)) set(picked);
        };
        swatch.Flyout = flyout;

        Grid.SetColumn(box, 1);
        Grid.SetColumn(swatch, 2);
        row.Children.Add(text);
        row.Children.Add(box);
        row.Children.Add(swatch);
        Page.Children.Add(row);
    }

    private static void Ref(AvaloniaObject e, AvaloniaProperty p, string key) => e[!p] = new DynamicResourceExtension(key);

    private static void OpenFolder(string folder)
    {
        try { System.IO.Directory.CreateDirectory(folder); } catch { }
        Shell.Open(folder);
    }
}
