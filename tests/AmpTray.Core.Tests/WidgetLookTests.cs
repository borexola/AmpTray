using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

public class WidgetLookTests
{
    private static Settings Load(string json) => Settings.Normalize(JsonSerializer.Deserialize<Settings>(json)!);

    [Fact]
    public void A_look_starts_with_the_settings_defaults()
    {
        Assert.True(WidgetLook.Same(new Settings(), new WidgetLook()));
    }

    [Fact]
    public void A_card_saved_without_a_look_takes_card_ones()
    {
        // What a build before looks wrote: card 1 with only Wires, smaller, half see-through; one other card.
        var s = Load("""
            { "ShowTemps": false, "ShowGraph": false, "ShowFaults": false, "ShowGpu": false, "ShowGpuTemp": false,
              "TextScale": 0.8, "Opacity": 0.5, "OpaqueOnHover": false, "Topmost": false, "PixelShift": false,
              "DimWhenIdle": true, "GraphWindowSeconds": 900,
              "ExtraCards": [ { "Id": "c2", "GpuId": "GPU-2", "WireViewSerial": "ABC", "Left": 10, "Top": 20, "Expanded": true } ] }
            """);
        var card = Assert.Single(s.ExtraCards);
        Assert.NotNull(card.Look);
        Assert.True(WidgetLook.Same(s, card.Look!));
        Assert.True(card.Look!.ShowWires);
        Assert.False(card.Look.ShowTemps);
        Assert.Equal(0.8, card.Look.TextScale);
        Assert.Equal(0.5, card.Look.Opacity);
        Assert.False(card.Look.Topmost);
        Assert.True(card.Look.DimWhenIdle);
        Assert.Equal(900, card.Look.GraphWindowSeconds);
        // What was per card already stays.
        Assert.True(card.Expanded);
        Assert.Equal(10, card.Left);
    }

    [Fact]
    public void A_stored_look_is_kept_and_brought_into_range()
    {
        var s = Load("""
            { "Opacity": 0.5, "TextScale": 1.2,
              "ExtraCards": [
                { "Id": "a", "GpuId": "GPU-2", "Look": { "ShowWires": false, "Opacity": 7, "TextScale": 0.1, "GraphWindowSeconds": 1 } },
                { "Id": "b", "GpuId": "GPU-3", "Look": { "ShowGpu": false, "Opacity": 0.3, "TextScale": 1.5, "GraphWindowSeconds": 999999 } } ] }
            """);
        var a = s.ExtraCards[0].Look!;
        Assert.False(a.ShowWires);
        Assert.True(a.ShowGpu); // not in the file: the default, not card 1's
        Assert.Equal(1.0, a.Opacity);
        Assert.Equal(Settings.MinTextScale, a.TextScale);
        Assert.Equal(30, a.GraphWindowSeconds);
        var b = s.ExtraCards[1].Look!;
        Assert.False(b.ShowGpu);
        Assert.Equal(0.3, b.Opacity);
        Assert.Equal(Settings.MaxTextScale, b.TextScale);
        Assert.Equal((int)PowerHistory.MaxAge.TotalSeconds, b.GraphWindowSeconds);
        // Card 1's own values are untouched by the cards'.
        Assert.Equal(0.5, s.Opacity);
        Assert.Equal(1.2, s.TextScale);
    }

    [Fact]
    public void A_look_survives_saving_and_loading_and_a_card_without_one_writes_none()
    {
        var s = new Settings();
        s.ExtraCards.Add(new CardSettings { Id = "c2", GpuId = "GPU-2", Look = new WidgetLook { ShowTemps = false, Opacity = 0.4, TextScale = 1.3 } });
        var back = Load(JsonSerializer.Serialize(s));
        var look = back.ExtraCards[0].Look!;
        Assert.False(look.ShowTemps);
        Assert.Equal(0.4, look.Opacity);
        Assert.Equal(1.3, look.TextScale);

        Assert.DoesNotContain("\"Look\"", JsonSerializer.Serialize(new CardSettings { GpuId = "GPU-2" }));
    }

    [Fact]
    public void Main_card_keeps_its_flat_look_settings()
    {
        string json = JsonSerializer.Serialize(Settings.Normalize(new Settings()));
        using var document = JsonDocument.Parse(json);
        Assert.False(document.RootElement.TryGetProperty("Look", out _));
        Assert.Contains("\"ExtraCards\":[]", json);
    }

    [Fact]
    public void Copy_gives_every_choice_and_leaves_the_source_alone()
    {
        var from = new WidgetLook
        {
            ShowWires = false, ShowTemps = false, ShowGraph = false, ShowFaults = false, ShowGpu = false, ShowGpuTemp = false,
            TextScale = 1.4, Opacity = 0.2, OpaqueOnHover = false, Topmost = false, PixelShift = false, DimWhenIdle = true, GraphWindowSeconds = 60,
        };
        var to = new WidgetLook();
        Assert.False(WidgetLook.Same(from, to));
        WidgetLook.Copy(from, to);
        Assert.True(WidgetLook.Same(from, to));

        // A clone is its own object.
        var clone = from.Clone();
        clone.Opacity = 1;
        Assert.Equal(0.2, from.Opacity);
    }

    [Fact]
    public void Copy_works_between_card_one_and_another_card_both_ways()
    {
        var s = new Settings { ShowTemps = false, Opacity = 0.6, View = "Window", Expanded = true };
        var card = new CardSettings { GpuId = "GPU-2", Expanded = false, Left = 5 };
        s.ExtraCards.Add(card);
        s.FillCardLooks();
        Assert.Same(s, s.LookOf(null));
        Assert.Same(card.Look, s.LookOf(card));

        // The card changes, then card 1 takes the card's look: only the look's fields move.
        card.Look!.ShowTemps = true;
        card.Look.ShowWires = false;
        card.Look.TextScale = 0.9;
        WidgetLook.Copy(s.LookOf(card), s.LookOf(null));
        Assert.True(s.ShowTemps);
        Assert.False(s.ShowWires);
        Assert.Equal(0.9, s.TextScale);
        Assert.Equal("Window", s.View);
        Assert.True(s.Expanded);

        // And back: the card keeps its layout and position.
        s.Opacity = 0.25;
        WidgetLook.Copy(s.LookOf(null), s.LookOf(card));
        Assert.Equal(0.25, card.Look.Opacity);
        Assert.False(card.Expanded);
        Assert.Equal(5, card.Left);
    }

    [Fact]
    public void A_new_card_takes_card_ones_look_once_and_is_independent_afterwards()
    {
        var s = new Settings { ShowGraph = false, TextScale = 1.25 };
        s.ExtraCards.Add(new CardSettings { GpuId = "GPU-2" });
        s.FillCardLooks();
        var look = s.ExtraCards[0].Look!;
        Assert.False(look.ShowGraph);
        Assert.Equal(1.25, look.TextScale);

        s.ShowGraph = true;
        s.TextScale = 1.0;
        s.FillCardLooks(); // every ApplySettings
        Assert.Same(look, s.ExtraCards[0].Look);
        Assert.False(look.ShowGraph);
        Assert.Equal(1.25, look.TextScale);
    }

    [Fact]
    public void The_service_gets_the_cards_without_their_looks()
    {
        var s = new Settings();
        s.ExtraCards.Add(new CardSettings { Id = "c2", GpuId = "GPU-2", WireViewSerial = "ABC", Look = new WidgetLook { Opacity = 0.4 } });
        var cfg = ServiceSettings.FromUser(s);
        var card = Assert.Single(cfg.ExtraCards);
        Assert.Null(card.Look);
        Assert.Equal("GPU-2", card.GpuId);
        Assert.DoesNotContain("Look", JsonSerializer.Serialize(cfg));
        // The user's own card keeps it.
        Assert.NotNull(s.ExtraCards[0].Look);
    }

    [Fact]
    public void A_look_change_keeps_the_card_watcher_and_reaches_its_copy()
    {
        var card = new CardSettings { Id = "c2", GpuId = "GPU-2", Look = new WidgetLook() };
        var watchers = new List<CardWatch>();
        CardWatch.Reconcile(watchers, new[] { card }, c => new CardWatch(c, 1000));
        var first = Assert.Single(watchers);
        try
        {
            card.Look.Opacity = 0.3;
            card.Look.ShowGpu = false;
            Assert.True(first.Matches(card));
            var gone = CardWatch.Reconcile(watchers, new[] { card }, c => new CardWatch(c, 1000));
            Assert.Empty(gone);
            Assert.Same(first, watchers.Single());
            Assert.Equal(0.3, first.Card.Look!.Opacity);
            Assert.False(first.Card.Look.ShowGpu);
            Assert.NotSame(card.Look, first.Card.Look);
        }
        finally
        {
            foreach (var w in watchers) w.Dispose();
        }
    }

    [Fact]
    public void Card_one_is_meterless_only_with_other_cards_on_any_with_every_meter_claimed()
    {
        var extras = new List<CardSettings> { new() { GpuId = "GPU-2", WireViewSerial = "ABC" } };
        // The owner's case: card 1 on "Any", the only meter is card 2's.
        Assert.True(CardSettings.MainMeterless(extras, "", connected: false, hasGpu: true, new[] { "ABC" }));
        Assert.True(CardSettings.MainMeterless(extras, "", false, true, new[] { "abc" })); // serials without regard to case
        Assert.True(CardSettings.MainMeterless(extras, "", false, true, new string[0]));   // card 2's meter is unplugged: still card 2's
        // A free meter is plugged in (it may yet connect), one is connected, or one is chosen by serial: it has a meter.
        Assert.False(CardSettings.MainMeterless(extras, "", false, true, new[] { "ABC", "XYZ" }));
        Assert.False(CardSettings.MainMeterless(extras, "", false, true, new[] { "ABC", "" }));
        Assert.False(CardSettings.MainMeterless(extras, "", connected: true, true, new[] { "ABC" }));
        Assert.False(CardSettings.MainMeterless(extras, "XYZ", false, true, new[] { "ABC" }));
        // Nothing else to show: it keeps searching.
        Assert.False(CardSettings.MainMeterless(extras, "", false, hasGpu: false, new[] { "ABC" }));
        // No other card has a meter: a missing meter is card 1's own, and it keeps searching.
        var gpuOnly = new List<CardSettings> { new() { GpuId = "GPU-2" } };
        Assert.False(CardSettings.MainMeterless(gpuOnly, "", false, true, new string[0]));
        Assert.False(CardSettings.MainMeterless(gpuOnly, "", false, true, new[] { "ABC" }));
        // One card: never, whatever is plugged in.
        Assert.False(CardSettings.MainMeterless(new List<CardSettings>(), "", false, true, new string[0]));
    }
}
