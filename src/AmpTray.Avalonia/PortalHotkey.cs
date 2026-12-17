using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AmpTray.Logging;
using AmpTray.Platform;
using AmpTray.Ui;
using Tmds.DBus.Protocol;

namespace AmpTray.Avalonia;

/// <summary>
/// The hotkey under Wayland, where only the desktop sees the keyboard: it is asked, through
/// xdg-desktop-portal (org.freedesktop.portal.GlobalShortcuts), to say when the combo is pressed. The
/// user confirms a new combo in a window of the desktop, and the desktop remembers it. There is a
/// connection only while there is a hotkey, and nothing runs until the desktop reports the key.
///
/// A combo the user chose gets a new shortcut id: the desktop goes by the id, shows its window for
/// one it does not know and ignores the combo asked for with one it does.
/// </summary>
public sealed class PortalHotkey : IGlobalHotkey
{
    private const string Service = "org.freedesktop.portal.Desktop";
    private const string Bus = "org.freedesktop.DBus";
    private const string Root = "/org/freedesktop/portal/desktop";
    private const string Shortcuts = "org.freedesktop.portal.GlobalShortcuts";
    private const string SessionInterface = "org.freedesktop.portal.Session";
    private const string RequestInterface = "org.freedesktop.portal.Request";

    /// <summary>The portal, and the desktops' parts behind it that offer hotkeys.</summary>
    private static readonly string[] Names =
    {
        Service, "org.freedesktop.impl.portal.desktop.gnome", "org.freedesktop.impl.portal.desktop.kde", "org.freedesktop.impl.portal.desktop.hyprland",
    };

    /// <summary>Name of the installed .desktop file, by which the desktop knows the app.</summary>
    private const string AppId = "amptray";

    private readonly Func<int> _loadRequest;
    private readonly Action<int> _saveRequest;
    private readonly Func<string> _parentWindow;
    private Link? _link;
    private Task _closing = Task.CompletedTask;
    private HotkeyCombo? _combo;
    private long _lastLoss = long.MinValue / 2;
    private bool _asking, _disposed;

    /// <param name="loadRequest">Number of the last combo the desktop took, kept in the settings.</param>
    /// <param name="saveRequest">Keeps it.</param>
    /// <param name="parentWindow">The window the desktop's own one belongs to ("x11:1a0000b"), "" for none.</param>
    public PortalHotkey(Func<int> loadRequest, Action<int> saveRequest, Func<string> parentWindow)
    {
        _loadRequest = loadRequest;
        _saveRequest = saveRequest;
        _parentWindow = parentWindow;
    }

    public event Action? Pressed;
    public event Action<HotkeyResult>? Changed;
    public bool DesktopConfirms => true;

    public async Task<HotkeyResult> SetAsync(HotkeyCombo? combo, bool chosen)
    {
        if (_disposed) return new(HotkeyState.Off);
        var old = _link;
        var mine = _link = combo == null ? null : new Link(this);
        _combo = combo;
        // The old one first: two at a time would leave the desktop with both.
        var closing = _closing = CloseAsync(_closing, old);
        await closing;
        if (mine == null || combo == null) return new(HotkeyState.Off);

        int request = chosen ? _loadRequest() + 1 : _loadRequest();
        HotkeyResult result;
        try
        {
            result = await mine.BindAsync(combo, "toggle-" + request, chosen ? _parentWindow() : "");
        }
        catch (Exception ex)
        {
            result = new(HotkeyState.Unavailable);
            if (!mine.Closed) AppLog.Warn("hotkey", "portal", "The desktop offers no hotkeys to apps", ("error", ex.Message));
        }
        if (mine.Closed) return new(HotkeyState.Off); // given up meanwhile; nobody waits for this any more
        if (chosen && result.State is HotkeyState.Active or HotkeyState.Unassigned or HotkeyState.Cleared) _saveRequest(request);
        if (result.State is not (HotkeyState.Active or HotkeyState.Unassigned))
        {
            _link = null;
            _closing = CloseAsync(_closing, mine);
        }
        return result;
    }

    private static async Task CloseAsync(Task before, Link? link)
    {
        await before;
        if (link != null) await link.CloseAsync();
    }

    /// <summary>The portal was restarted, after an update or a crash: asks again, under the same id, which shows no window.</summary>
    private async void OnLost(Link link)
    {
        if (_disposed || _asking || !ReferenceEquals(link, _link) || _combo is not { } combo) return;
        HotkeyResult result = new(HotkeyState.Unavailable);
        if (Environment.TickCount64 - _lastLoss > 60_000) // and not over and over with one that keeps failing
        {
            _asking = true; // its parts go one after the other
            await Task.Delay(1000);
            _asking = false;
            if (_disposed || !ReferenceEquals(link, _link)) return;
            result = await SetAsync(combo, chosen: false);
            _lastLoss = Environment.TickCount64;
            if (result.State == HotkeyState.Off) return;
        }
        else
        {
            _link = null;
            _closing = CloseAsync(_closing, link);
        }
        AppLog.Info("hotkey", "portal-restarted", "The desktop's hotkey service was restarted", ("state", result.State.ToString()));
        Changed?.Invoke(result);
    }

    public void Dispose()
    {
        _disposed = true;
        _link?.Drop(); // the desktop ends the session of a program that has left
        _link = null;
    }

    /// <summary>One connection with one session and one shortcut.</summary>
    private sealed class Link
    {
        private readonly PortalHotkey _owner;
        private readonly HotkeyGate _gate = new();
        private readonly CancellationTokenSource _cancel = new();
        private Connection? _bus;
        private string? _session, _request, _id;
        private bool _bound;

        public Link(PortalHotkey owner) => _owner = owner;

        public bool Closed { get; private set; }

        public async Task<HotkeyResult> BindAsync(HotkeyCombo combo, string id, string parent)
        {
            _cancel.Token.ThrowIfCancellationRequested();
            _id = id;
            string address = Address.Session ?? throw new InvalidOperationException("no session bus");
            var bus = _bus = new Connection(address);
            await bus.ConnectAsync();

            // Says who is asking, on desktops new enough; older ones go by how the program was started.
            try { await bus.CallMethodAsync(Register(bus)); }
            catch (DBusException ex) { AppLog.Info("hotkey", "portal-register", "The desktop did not take the app's name", ("error", ex.ErrorName)); }

            await Watch(bus, Shortcuts, "Activated", ReadKey, key => { if (IsOurs(key) && _gate.Press(Environment.TickCount64)) _owner.Pressed?.Invoke(); });
            await Watch(bus, Shortcuts, "Deactivated", ReadKey, key => { if (IsOurs(key)) _gate.Release(Environment.TickCount64); });
            await Watch(bus, Shortcuts, "ShortcutsChanged", ReadChange, c => { if (_bound && c.Session == _session) _owner.Changed?.Invoke(Result(c.Keys)); });

            var created = await AskAsync(bus, token => CreateSession(bus, token), TimeSpan.FromSeconds(30));
            if (created.Code != 0 || !created.Values.TryGetValue("session_handle", out var handle)) return new(HotkeyState.Unavailable);
            _session = handle.Type == VariantValueType.ObjectPath ? handle.GetObjectPathAsString() : handle.GetString();
            await Watch(bus, SessionInterface, "Closed", (Message _, object? _) => true, _ => Lost(), path: _session);
            // Neither the portal nor the desktop's part behind it says goodbye when it is restarted: its name on the bus goes.
            foreach (string name in Names)
                await bus.AddMatchAsync(
                    new MatchRule { Type = MessageType.Signal, Sender = Bus, Interface = Bus, Member = "NameOwnerChanged", Arg0 = name },
                    static (Message m, object? _) => { var r = m.GetBodyReader(); r.ReadString(); return r.ReadString(); },
                    (Exception? ex, string before, object? _, object? _) => { if (ex == null && before.Length > 0) Lost(); },
                    ObserverFlags.None);

            // This one waits for the user, for as long as it takes.
            var bound = await AskAsync(bus, token => Bind(bus, token, id, combo.ToPortalTrigger(), parent), Timeout.InfiniteTimeSpan);
            if (bound.Code == 1 || bound.Code == 2) return new(HotkeyState.Declined);
            if (bound.Code != 0) return new(HotkeyState.Unavailable);
            _bound = true;
            return Result(bound.Values.TryGetValue("shortcuts", out var list) ? Keys(list) : new());
        }

        /// <summary>Gives the key back and ends the connection; a window of the desktop that is still open goes away.</summary>
        public async Task CloseAsync()
        {
            if (Closed) return;
            Closed = true;
            _cancel.Cancel();
            var bus = _bus;
            if (bus == null) return;
            try
            {
                if (_request is string request) await bus.CallMethodAsync(Plain(bus, request, RequestInterface, "Close")).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception) { } // answered a moment ago
            try
            {
                if (_session is string session) await bus.CallMethodAsync(Plain(bus, session, SessionInterface, "Close")).WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception) { } // gone already
            bus.Dispose();
        }

        public void Drop()
        {
            Closed = true;
            _cancel.Cancel();
            _bus?.Dispose();
        }

        private void Lost()
        {
            if (Closed) return;
            if (_bound) _owner.OnLost(this);
            else _cancel.Cancel(); // nobody is left to answer
        }

        private bool IsOurs((string Session, string Id) key) => _bound && !Closed && key.Session == _session && key.Id == _id;

        private HotkeyResult Result(Dictionary<string, string?> keys)
        {
            if (!keys.TryGetValue(_id!, out var description)) return new(HotkeyState.Cleared);
            return description == "" ? new(HotkeyState.Unassigned) : new(HotkeyState.Active, description);
        }

        // ===== Messages =====
        /// <summary>A portal call that is answered later, by a signal from an object of its own; its name is known beforehand, so the answer cannot be missed.</summary>
        private async Task<(uint Code, Dictionary<string, VariantValue> Values)> AskAsync(Connection bus, Func<string, MessageBuffer> message, TimeSpan patience)
        {
            string token = "amptray" + Guid.NewGuid().ToString("N");
            string path = $"{Root}/request/{bus.UniqueName!.TrimStart(':').Replace('.', '_')}/{token}";
            var answer = new TaskCompletionSource<(uint, Dictionary<string, VariantValue>)>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watch = await bus.AddMatchAsync(
                new MatchRule { Type = MessageType.Signal, Sender = Service, Interface = RequestInterface, Member = "Response", Path = path },
                static (Message m, object? _) => { var r = m.GetBodyReader(); return (r.ReadUInt32(), r.ReadDictionaryOfStringToVariantValue()); },
                (Exception? ex, (uint, Dictionary<string, VariantValue>) a, object? _, object? _) => { if (ex != null) answer.TrySetException(ex); else answer.TrySetResult(a); },
                ObserverFlags.EmitOnConnectionDispose);
            _request = path;
            try
            {
                await bus.CallMethodAsync(message(token)).WaitAsync(TimeSpan.FromSeconds(30), _cancel.Token);
                return await answer.Task.WaitAsync(patience, _cancel.Token);
            }
            finally
            {
                if (!Closed) _request = null;
            }
        }

        private static async Task Watch<T>(Connection bus, string @interface, string member, MessageValueReader<T> read, Action<T> handle, string path = Root) =>
            await bus.AddMatchAsync(
                new MatchRule { Type = MessageType.Signal, Sender = Service, Interface = @interface, Member = member, Path = path },
                read, (Exception? ex, T value, object? _, object? _) => { if (ex == null) handle(value); }, ObserverFlags.None);

        private static (string Session, string Id) ReadKey(Message m, object? _)
        {
            var r = m.GetBodyReader();
            return (r.ReadObjectPathAsString(), r.ReadString());
        }

        private static (string Session, Dictionary<string, string?> Keys) ReadChange(Message m, object? _)
        {
            var r = m.GetBodyReader();
            string session = r.ReadObjectPathAsString();
            var keys = new Dictionary<string, string?>();
            var end = r.ReadArrayStart(DBusType.Struct);
            while (r.HasNext(end))
            {
                r.AlignStruct();
                string id = r.ReadString();
                keys[id] = Description(r.ReadDictionaryOfStringToVariantValue());
            }
            return (session, keys);
        }

        /// <summary>a(sa{sv}) out of a variant: each shortcut with what the desktop says triggers it.</summary>
        private static Dictionary<string, string?> Keys(VariantValue list)
        {
            var keys = new Dictionary<string, string?>();
            for (int i = 0; i < list.Count; i++)
            {
                var item = list.GetItem(i);
                keys[item.GetItem(0).GetString()] = Description(item.GetItem(1).GetDictionary<string, VariantValue>());
            }
            return keys;
        }

        private static string? Description(Dictionary<string, VariantValue> values) =>
            values.TryGetValue("trigger_description", out var d) && d.Type == VariantValueType.String ? d.GetString().Trim() : null;

        private static MessageBuffer Plain(Connection bus, string path, string @interface, string member)
        {
            using var w = bus.GetMessageWriter();
            w.WriteMethodCallHeader(Service, path, @interface, member, null, MessageFlags.None);
            return w.CreateMessage();
        }

        private static MessageBuffer Register(Connection bus)
        {
            using var w = bus.GetMessageWriter();
            w.WriteMethodCallHeader(Service, Root, "org.freedesktop.host.portal.Registry", "Register", "sa{sv}", MessageFlags.None);
            w.WriteString(AppId);
            w.WriteDictionary(new Dictionary<string, VariantValue>());
            return w.CreateMessage();
        }

        private static MessageBuffer CreateSession(Connection bus, string token)
        {
            using var w = bus.GetMessageWriter();
            w.WriteMethodCallHeader(Service, Root, Shortcuts, "CreateSession", "a{sv}", MessageFlags.None);
            w.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = token, ["session_handle_token"] = token });
            return w.CreateMessage();
        }

        private MessageBuffer Bind(Connection bus, string token, string id, string trigger, string parent)
        {
            using var w = bus.GetMessageWriter();
            w.WriteMethodCallHeader(Service, Root, Shortcuts, "BindShortcuts", "oa(sa{sv})sa{sv}", MessageFlags.None);
            w.WriteObjectPath(_session!);
            var list = w.WriteArrayStart(DBusType.Struct);
            w.WriteStructureStart();
            w.WriteString(id);
            w.WriteDictionary(new Dictionary<string, VariantValue> { ["description"] = Loc.T(HotkeyTexts.Description), ["preferred_trigger"] = trigger });
            w.WriteArrayEnd(list);
            w.WriteString(parent);
            w.WriteDictionary(new Dictionary<string, VariantValue> { ["handle_token"] = token });
            return w.CreateMessage();
        }
    }
}
