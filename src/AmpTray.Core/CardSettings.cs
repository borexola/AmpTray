using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;

namespace AmpTray;

/// <summary>A card besides the main one: a GPU, the WireView on its cable, or both. Its readings get the same rules.</summary>
public sealed class CardSettings
{
    public const int MaxExtra = 7, MaxNameLength = 24;

    public string Id { get; set; } = NewId();
    /// <summary>What the user calls it ("5080"); empty = the GPU's name.</summary>
    public string Name { get; set; } = "";
    /// <summary>NVML UUID of its GPU; "" = no GPU.</summary>
    public string GpuId { get; set; } = "";
    /// <summary>USB serial of its WireView; "" = no meter.</summary>
    public string WireViewSerial { get; set; } = "";
    /// <summary>Whether its floating widget is shown; null = the default (<see cref="Shows"/>).</summary>
    public bool? Show { get; set; }
    /// <summary>Shown when switched on, or by default when the card has a WireView (a GPU-only card is off until switched on).</summary>
    [JsonIgnore]
    public bool Shows => Show ?? WireViewSerial.Length > 0;
    /// <summary>Its widget's saved position; null = not placed yet.</summary>
    public double? Left { get; set; }
    public double? Top { get; set; }
    /// <summary>Its widget's expanded state.</summary>
    public bool Expanded { get; set; }
    /// <summary>
    /// How its widget looks (panels, top bar, text size, opacity, ...). Null only in a file saved before looks existed and
    /// in the service's settings, which have no use for it; the apps fill it (<see cref="Settings.FillCardLooks"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WidgetLook? Look { get; set; }

    public static string NewId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// The GPUs in the PC that no card has yet, each of which gets a card of its own. Card 1 has the GPU chosen for it
    /// (<paramref name="mainGpuId"/>), or with none chosen the one it reads (<see cref="Gpu.GpuInfo.Choose"/> by
    /// <paramref name="mainGpuIndex"/>); the other cards have theirs by UUID. A GPU without a UUID never gets a card, and
    /// while card 1's own GPU cannot be told (none chosen, and the one it reads is unknown or has no UUID) none does.
    /// At most as many as fit under <see cref="MaxExtra"/>.
    /// </summary>
    public static IReadOnlyList<Gpu.GpuInfo> GpusWithoutCard(IReadOnlyList<Gpu.GpuInfo> gpus, string? mainGpuId, int mainGpuIndex,
        IReadOnlyList<CardSettings> extras)
    {
        if (gpus.Count < 2 || extras.Count >= MaxExtra) return Array.Empty<Gpu.GpuInfo>(); // one GPU is card 1's
        string main = !string.IsNullOrEmpty(mainGpuId) ? mainGpuId : Gpu.GpuInfo.Choose(gpus, "", mainGpuIndex)?.Uuid ?? "";
        if (main.Length == 0) return Array.Empty<Gpu.GpuInfo>();
        List<Gpu.GpuInfo>? found = null;
        foreach (var g in gpus)
        {
            if (g.Uuid.Length == 0 || string.Equals(g.Uuid, main, StringComparison.OrdinalIgnoreCase)) continue;
            bool held = false;
            foreach (var c in extras)
                if (string.Equals(c.GpuId, g.Uuid, StringComparison.OrdinalIgnoreCase)) { held = true; break; }
            if (!held && found != null)
                foreach (var f in found)
                    if (string.Equals(f.Uuid, g.Uuid, StringComparison.OrdinalIgnoreCase)) { held = true; break; }
            if (held) continue;
            if (extras.Count + (found?.Count ?? 0) >= MaxExtra) break;
            (found ??= new()).Add(g);
        }
        return found ?? (IReadOnlyList<Gpu.GpuInfo>)Array.Empty<Gpu.GpuInfo>();
    }

    /// <summary>
    /// Brings a loaded list into shape: no nulls, unique and file-safe ids, names trimmed and capped, at most <see cref="MaxExtra"/>,
    /// each meter on one card only (not the main card's <paramref name="mainSerial"/>, not an earlier card's), no card with neither a GPU nor a meter.
    /// </summary>
    public static List<CardSettings> Normalize(List<CardSettings>? cards, string mainSerial = "")
    {
        var result = new List<CardSettings>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var serials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        mainSerial = (mainSerial ?? "").Trim();
        if (mainSerial.Length > 0) serials.Add(mainSerial);
        foreach (var c in cards ?? new())
        {
            if (c == null || result.Count >= MaxExtra) continue;
            c.Name = (c.Name ?? "").Trim();
            if (c.Name.Length > MaxNameLength) c.Name = c.Name[..MaxNameLength];
            c.GpuId = (c.GpuId ?? "").Trim();
            c.WireViewSerial = (c.WireViewSerial ?? "").Trim();
            if (c.Left is double l && !double.IsFinite(l)) c.Left = null;
            if (c.Top is double t && !double.IsFinite(t)) c.Top = null;
            if (c.WireViewSerial.Length > 0 && serials.Contains(c.WireViewSerial)) c.WireViewSerial = "";
            if (c.GpuId.Length == 0 && c.WireViewSerial.Length == 0) continue;
            if (c.WireViewSerial.Length > 0) serials.Add(c.WireViewSerial);
            if (!IsSafeId(c.Id) || !ids.Add(c.Id))
            {
                c.Id = NewId();
                while (!ids.Add(c.Id)) c.Id = NewId();
            }
            result.Add(c);
        }
        return result;
    }

    /// <summary>An id goes into file names and alert keys: 1..32 ASCII letters, digits, '-' or '_'.</summary>
    private static bool IsSafeId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 32 && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_');

    /// <summary>Whether another card claims this meter, so the main card's "any meter" must leave it alone.</summary>
    public static Func<string, bool> ClaimedBy(IEnumerable<CardSettings> extras)
    {
        var claimed = new HashSet<string>(extras.Select(c => c.WireViewSerial).Where(s => s.Length > 0), StringComparer.OrdinalIgnoreCase);
        return serial => claimed.Contains(serial);
    }

    /// <summary>
    /// Whether card 1 has no meter to show: another card has a meter of its own, card 1's is "Any" (<paramref name="mainSerial"/> empty),
    /// it has a GPU, none is connected to it, and every plugged-in meter (<paramref name="present"/>, by USB serial) belongs
    /// to another card. Its widget is then drawn like a GPU-only card's instead of searching for a device for ever. With one
    /// card, or a meter chosen by serial, this is never the case.
    /// </summary>
    public static bool MainMeterless(IReadOnlyList<CardSettings> extras, string mainSerial, bool connected, bool hasGpu, IEnumerable<string> present)
    {
        if (extras.Count == 0 || mainSerial.Length > 0 || connected || !hasGpu) return false;
        // Only when another card really has a meter: otherwise the missing one is card 1's own, and it must say it is searching.
        if (!extras.Any(c => c.WireViewSerial.Length > 0)) return false;
        var claimed = ClaimedBy(extras);
        return !present.Any(serial => !claimed(serial ?? ""));
    }

    /// <summary>For file names: the name's letters, digits, '-' and '_' (other characters become '-'), else the id.</summary>
    public string FileTag()
    {
        var sb = new StringBuilder();
        foreach (char ch in Name) sb.Append(char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '-');
        string tag = sb.ToString().Trim('-');
        return tag.Length > 0 ? tag : Id;
    }

    /// <summary>
    /// File tags for a list of cards (card id → tag), unique without regard to case: a tag already taken by an earlier card
    /// becomes "tag_id", so two loggers never write one file.
    /// </summary>
    public static Dictionary<string, string> FileTags(IEnumerable<CardSettings> cards)
    {
        var result = new Dictionary<string, string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in cards)
        {
            if (result.ContainsKey(c.Id)) continue;
            string tag = c.FileTag();
            if (!used.Add(tag))
            {
                tag = tag + "_" + c.Id;
                used.Add(tag);
            }
            result[c.Id] = tag;
        }
        return result;
    }

    /// <summary>A copy, so the service's settings never share objects with the widget's.</summary>
    public CardSettings Clone() => new()
    {
        Id = Id, Name = Name, GpuId = GpuId, WireViewSerial = WireViewSerial,
        Show = Show, Left = Left, Top = Top, Expanded = Expanded, Look = Look?.Clone(),
    };

    /// <summary>A copy without the widget's look, for the background service: it draws nothing.</summary>
    public CardSettings CloneForService()
    {
        var c = Clone();
        c.Look = null;
        return c;
    }

    /// <summary>
    /// Same card with the same choices, widget ones included except its look, which the service (the only caller) never
    /// has (used to tell whether a reload changed anything).
    /// <see cref="CardWatch.Matches"/> ignores the widget ones, so a toggle or a move keeps the watcher.
    /// </summary>
    public static bool SameList(IReadOnlyList<CardSettings> a, IReadOnlyList<CardSettings> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Id == p.Second.Id && p.First.Name == p.Second.Name
            && p.First.GpuId == p.Second.GpuId && p.First.WireViewSerial == p.Second.WireViewSerial
            && p.First.Show == p.Second.Show && p.First.Left == p.Second.Left && p.First.Top == p.Second.Top
            && p.First.Expanded == p.Second.Expanded);
}
