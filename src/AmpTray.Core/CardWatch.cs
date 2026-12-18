using System;
using System.Collections.Generic;
using System.Linq;
using AmpTray.Device;
using AmpTray.Gpu;

namespace AmpTray;

/// <summary>
/// One card besides the main one: polls its GPU and its WireView (whichever it has) and keeps its own rule and
/// alert timers, so a reading on one card never keeps another card's rule alive. Events come on the pollers'
/// threads; the owner serialises the calls (the service's lock, the app's UI thread).
/// </summary>
public sealed class CardWatch : IDisposable
{
    private readonly DevicePoller? _device;
    private readonly GpuPoller? _gpu;
    private volatile SensorSnapshot? _last;
    private volatile GpuSnapshot? _lastGpu;
    private volatile string? _port;
    private volatile string? _gpuName;
    private volatile ushort _faultStatus;

    public CardSettings Card { get; }
    public ShutdownMonitor Rules { get; } = new();
    public AlertMonitor Alerts { get; } = new();
    public DataLogger Logger { get; }
    /// <summary>The tag in its CSV files' names, fixed for the watcher's life.</summary>
    public string FileTag { get; }

    /// <summary>The meter's latest reading; null while it is not connected.</summary>
    public SensorSnapshot? Last => _last;
    public GpuSnapshot? LastGpu => _lastGpu;
    public string? Port => _port;
    /// <summary>The meter's active faults; kept while it is away, as for the main card.</summary>
    public ushort FaultStatus => _faultStatus;
    public bool HasDevice => _device != null;
    public bool HasGpu => _gpu != null;

    // Widget data (the apps' floating widget for this card; the service never records, so these stay empty there).
    private string? _statsGpuId; // the GPU the GPU stats and graph are about
    /// <summary>The meter's peaks, average and energy since the widget started or was reset.</summary>
    public SessionStats Stats { get; } = new();
    /// <summary>The GPU's peaks and energy since the widget started or was reset (or the GPU changed).</summary>
    public GpuStats GpuStats { get; } = new();
    /// <summary>The meter's power graph.</summary>
    public PowerHistory History { get; } = new();
    /// <summary>The GPU's power graph.</summary>
    public PowerHistory GpuHistory { get; } = new();

    /// <summary>(card, deviceFresh, gpuFresh) after every reading or connection change.</summary>
    public event Action<CardWatch, bool, bool>? Changed;
    /// <summary>The meter's port, or null when it went away.</summary>
    public event Action<CardWatch, string?>? ConnectionChanged;

    /// <param name="fileTag">Names its CSV files; null = <see cref="CardSettings.FileTag"/>. Pass <see cref="CardSettings.FileTags"/>' value so two cards never share a file.</param>
    public CardWatch(CardSettings card, int pollMs, string? fileTag = null)
    {
        Card = card.Clone();
        FileTag = fileTag ?? Card.FileTag();
        Logger = new DataLogger(FileTag);
        if (Card.WireViewSerial.Length > 0)
        {
            _device = new DevicePoller(pollMs, Card.WireViewSerial);
            _device.ConnectionChanged += port =>
            {
                _port = port;
                if (port == null) _last = null;
                Raise(() => ConnectionChanged?.Invoke(this, port));
                Raise(() => Changed?.Invoke(this, false, false));
            };
            _device.Sample += s =>
            {
                _last = s;
                _faultStatus = s.FaultStatus;
                Raise(() => Changed?.Invoke(this, true, false));
            };
        }
        if (Card.GpuId.Length > 0)
        {
            _gpu = new GpuPoller(pollMs, 0, Card.GpuId);
            _gpu.Sample += g =>
            {
                _lastGpu = g;
                if (!string.IsNullOrWhiteSpace(g?.Name)) _gpuName = g.Name;
                Raise(() => Changed?.Invoke(this, false, g != null));
            };
        }
        SetPollMs(pollMs);
    }

    /// <summary>
    /// "5080" when named, else the model of the GPU it last saw, without the maker ("RTX 5080"), else "WireView" and the serial's end.
    /// The GPU's name is remembered, so the label does not change while the GPU is briefly away.
    /// </summary>
    public string Label => Card.Name.Length > 0 ? Card.Name : LabelFor(_gpuName, Card.WireViewSerial);

    public static string LabelFor(string? gpuName, string serial, string fallback = "GPU")
    {
        if (!string.IsNullOrWhiteSpace(gpuName))
            return gpuName.Replace("NVIDIA ", "", StringComparison.OrdinalIgnoreCase).Replace("GeForce ", "", StringComparison.OrdinalIgnoreCase).Trim();
        return serial.Length > 0 ? "WireView " + (serial.Length > 4 ? serial[^4..] : serial) : fallback;
    }

    /// <summary>
    /// The user renamed the card: the label follows at once. The CSV file name (the tag given at construction) is kept
    /// until the watcher is rebuilt, so a rename never splits a day's log.
    /// </summary>
    public void Rename(string name) => Card.Name = name ?? "";

    /// <summary>
    /// Adds the latest readings to the widget's stats and graphs (the apps call it on the UI thread after <see cref="Changed"/>):
    /// the meter's when <paramref name="deviceFresh"/>, the GPU's when <paramref name="gpuFresh"/>. Another GPU than the one
    /// recorded before starts its stats and graph afresh, as the main card's do.
    /// </summary>
    public void Record(bool deviceFresh, bool gpuFresh)
    {
        if (deviceFresh && _last is { } s)
        {
            Stats.Add(s);
            History.Add(s.Timestamp, s.TotalPowerW);
        }
        if (gpuFresh && _lastGpu is { } g)
        {
            if (GpuInfo.IsAnother(ref _statsGpuId, g.Uuid))
            {
                GpuStats.Reset();
                GpuHistory.Clear();
            }
            GpuStats.Add(g);
            GpuHistory.Add(g.Timestamp, g.PowerW);
        }
    }

    /// <summary>Starts the widget's meter and GPU stats afresh (the graphs are kept, as for the main card).</summary>
    public void ResetStats()
    {
        Stats.Reset();
        GpuStats.Reset();
    }

    /// <summary>Test seam: sets the latest readings as the pollers would, without raising events.</summary>
    internal void Feed(SensorSnapshot? s, GpuSnapshot? g)
    {
        _last = s;
        if (s != null) _faultStatus = s.FaultStatus;
        _lastGpu = g;
        if (!string.IsNullOrWhiteSpace(g?.Name)) _gpuName = g.Name;
    }

    /// <summary>
    /// Whether this watcher can serve <paramref name="card"/>: same id, GPU and meter (the name and the widget's
    /// show, position and expanded state may differ).
    /// </summary>
    public bool Matches(CardSettings card) =>
        Card.Id == card.Id && Card.GpuId == card.GpuId && Card.WireViewSerial == card.WireViewSerial;

    /// <summary>
    /// Brings <paramref name="watchers"/> in line with <paramref name="cards"/>: a card with the same id, GPU and meter keeps its watcher
    /// (and so its rule timers, confirmations, cancel and widget stats and graphs), renamed and given the card's widget choices in place; other cards get a new watcher from <paramref name="make"/>.
    /// Returns the watchers no longer wanted; the caller disposes them (outside any lock their events take).
    /// </summary>
    public static List<CardWatch> Reconcile(List<CardWatch> watchers, IReadOnlyList<CardSettings> cards, Func<CardSettings, CardWatch> make)
    {
        var pool = new List<CardWatch>(watchers);
        var next = new List<CardWatch>(cards.Count);
        foreach (var card in cards)
        {
            var keep = pool.FirstOrDefault(w => w.Matches(card));
            if (keep != null)
            {
                pool.Remove(keep);
                if (keep.Card.Name != card.Name) keep.Rename(card.Name);
                keep.Card.Show = card.Show;
                keep.Card.Left = card.Left;
                keep.Card.Top = card.Top;
                keep.Card.Expanded = card.Expanded;
                keep.Card.Look = card.Look?.Clone();
                next.Add(keep);
            }
            else next.Add(make(card));
        }
        watchers.Clear();
        watchers.AddRange(next);
        return pool;
    }

    public void Start()
    {
        _device?.Start();
        _gpu?.Start();
    }

    public void SetPollMs(int pollMs)
    {
        if (_device != null) _device.IntervalMs = pollMs;
        if (_gpu != null) _gpu.IntervalMs = pollMs;
        var gap = TimeSpan.FromSeconds(Math.Max(10, pollMs * 4 / 1000.0));
        Rules.MaxGap = gap;
        Alerts.MaxGap = gap;
    }

    /// <summary>Resume from sleep: look for the meter and the GPU again, forget the timers.</summary>
    public void Reconnect()
    {
        Rules.Reset();
        Alerts.Reset();
        _device?.Reconnect();
        _gpu?.Reconnect();
    }

    /// <summary>A GPU reading older than a few polls means nothing for the rules (the same 10 s as the main card).</summary>
    public GpuSnapshot? FreshGpu(DateTime now) => _lastGpu is { } g && (now - g.Timestamp).TotalSeconds < 10 ? g : null;

    /// <summary>The shutdown rules on this card. Conditions start with the card's label; pending rules carry the card's id.</summary>
    public ShutdownEvaluation EvaluateRules(DateTime now, ShutdownSettings cfg, bool deviceFresh, bool gpuFresh)
    {
        var r = Rules.Evaluate(_last, FreshGpu(now), now, cfg, deviceFresh, gpuFresh);
        return Tag(r, Label, Card.Id);
    }

    /// <summary>Gives a card's result its label and id (also used for the main card, with id "", once there are several cards).</summary>
    public static ShutdownEvaluation Tag(ShutdownEvaluation r, string label, string cardId)
    {
        PendingRule T(PendingRule p) => p with { Condition = label + ": " + p.Condition, Card = cardId };
        return new ShutdownEvaluation(r.Pending.Select(T).ToList(), r.Triggered is { } t ? T(t) : null);
    }

    /// <summary>The custom alerts on this card. Ids become "card/rule" so they never collide with the main card's.</summary>
    public IReadOnlyList<ActiveAlert> EvaluateAlerts(DateTime now, IReadOnlyList<AlertRule> rules, bool deviceFresh, bool gpuFresh)
    {
        var raised = Alerts.Evaluate(_last, FreshGpu(now), now, rules, deviceFresh, gpuFresh);
        return raised.Select(a => a with { Id = Card.Id + "/" + a.Id, Text = Label + ": " + a.Text }).ToList();
    }

    /// <summary>One CSV row: from the meter's reading, or for a card without a meter from the GPU's.</summary>
    public void Log(bool deviceFresh, bool gpuFresh, string folder, int intervalSeconds)
    {
        if (deviceFresh && _last is { } s) Logger.Write(s, _lastGpu, folder, intervalSeconds);
        else if (gpuFresh && _device == null && _lastGpu is { } g) Logger.WriteGpuOnly(g, folder, intervalSeconds);
    }

    private static void Raise(Action a)
    {
        try { a(); } catch { /* a subscriber fault must not kill the polling thread */ }
    }

    public void Dispose()
    {
        _device?.Dispose();
        _gpu?.Dispose();
        Logger.Dispose();
    }
}
