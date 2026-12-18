using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace AmpTray.Tests;

public class CardSettingsTests
{
    [Fact]
    public void Normalize_drops_empty_cards_fixes_ids_and_caps_the_list()
    {
        var cards = new List<CardSettings>
        {
            null!,
            new() { Id = "e", Name = "empty" },
            new() { Id = "same", GpuId = "GPU-1" },
            new() { Id = "same", WireViewSerial = "W2", Name = new string('x', 40) },
            new() { Id = "t", GpuId = "  GPU-3 " },
        };
        var result = CardSettings.Normalize(cards);
        Assert.Equal(3, result.Count);
        Assert.Equal("same", result[0].Id);
        Assert.NotEqual("same", result[1].Id);
        Assert.False(string.IsNullOrWhiteSpace(result[1].Id));
        Assert.Equal(24, result[1].Name.Length);
        Assert.Equal("GPU-3", result[2].GpuId);

        var many = Enumerable.Range(0, 10).Select(i => new CardSettings { GpuId = $"GPU-{i}" }).ToList();
        Assert.Equal(CardSettings.MaxExtra, CardSettings.Normalize(many).Count);
        Assert.Equal(7, CardSettings.Normalize(many).Count);
        Assert.Empty(CardSettings.Normalize(null));
    }

    [Fact]
    public void ClaimedBy_knows_the_serials_of_other_cards()
    {
        var claimed = CardSettings.ClaimedBy(new[]
        {
            new CardSettings { GpuId = "GPU-1", WireViewSerial = "A" },
            new CardSettings { GpuId = "GPU-2", WireViewSerial = "" },
        });
        Assert.True(claimed("a"));
        Assert.False(claimed("B"));
        Assert.False(claimed(""));
    }

    [Fact]
    public void FileTag_is_safe_for_file_names()
    {
        Assert.Equal("RTX-5080-oc", new CardSettings { Name = "RTX 5080/oc" }.FileTag());
        Assert.Equal("ab12cd34", new CardSettings { Name = "", Id = "ab12cd34" }.FileTag());
        var stars = new CardSettings { Name = "***" };
        Assert.Equal(stars.Id, stars.FileTag());
    }

    [Fact]
    public void FileTags_are_unique_without_regard_to_case()
    {
        var cards = new[]
        {
            new CardSettings { Id = "id1", Name = "5080" },
            new CardSettings { Id = "id2", Name = "5080" },
            new CardSettings { Id = "id3", Name = "a b" },
            new CardSettings { Id = "id4", Name = "a-b" },
            new CardSettings { Id = "id5", Name = "Left" },
            new CardSettings { Id = "id6", Name = "LEFT" },
            new CardSettings { Id = "id7", Name = "Right" },
        };
        var tags = CardSettings.FileTags(cards);
        Assert.Equal(7, tags.Count);
        Assert.Equal(7, tags.Values.Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("5080", tags["id1"]);
        Assert.Equal("5080_id2", tags["id2"]);
        Assert.Equal("a-b", tags["id3"]);
        Assert.Equal("a-b_id4", tags["id4"]);
        Assert.Equal("LEFT_id6", tags["id6"]);
        Assert.Equal("Right", tags["id7"]);
    }

    [Fact]
    public void Normalize_replaces_unsafe_ids()
    {
        var cards = CardSettings.Normalize(new List<CardSettings>
        {
            new() { Id = "../x", GpuId = "GPU-1" },
            new() { Id = new string('a', 33), GpuId = "GPU-2" },
            new() { Id = "ok_id-1", GpuId = "GPU-3" },
        });
        Assert.Equal(3, cards.Count);
        Assert.NotEqual("../x", cards[0].Id);
        Assert.Matches("^[A-Za-z0-9_-]{1,32}$", cards[0].Id);
        Assert.NotEqual(new string('a', 33), cards[1].Id);
        Assert.Equal("ok_id-1", cards[2].Id);
    }

    [Fact]
    public void Show_defaults_to_on_for_a_meter_and_off_for_a_gpu_only_card()
    {
        Assert.True(new CardSettings { WireViewSerial = "S1" }.Shows);
        Assert.True(new CardSettings { GpuId = "GPU-1", WireViewSerial = "S1" }.Shows);
        Assert.False(new CardSettings { GpuId = "GPU-1" }.Shows);
        Assert.True(new CardSettings { GpuId = "GPU-1", Show = true }.Shows);
        Assert.False(new CardSettings { WireViewSerial = "S1", Show = false }.Shows);
    }

    [Fact]
    public void Clone_and_SameList_cover_the_widget_choices()
    {
        var a = new CardSettings { Id = "a", GpuId = "GPU-1", WireViewSerial = "S1", Show = false, Left = 10.5, Top = -20, Expanded = true };
        var c = a.Clone();
        Assert.Equal((false, 10.5, -20.0, true), (c.Show!.Value, c.Left!.Value, c.Top!.Value, c.Expanded));
        Assert.True(CardSettings.SameList(new[] { a }, new[] { c }));

        foreach (var change in new System.Action<CardSettings>[]
                 { x => x.Show = null, x => x.Show = true, x => x.Left = 11, x => x.Top = null, x => x.Expanded = false })
        {
            var d = a.Clone();
            change(d);
            Assert.False(CardSettings.SameList(new[] { a }, new[] { d }));
        }
    }

    [Fact]
    public void Normalize_drops_a_position_that_is_not_a_number()
    {
        var cards = CardSettings.Normalize(new List<CardSettings>
        {
            new() { GpuId = "GPU-1", Left = double.NaN, Top = double.PositiveInfinity },
            new() { GpuId = "GPU-2", Left = -1500, Top = 300 },
        });
        Assert.Null(cards[0].Left);
        Assert.Null(cards[0].Top);
        Assert.Equal(-1500, cards[1].Left);
        Assert.Equal(300, cards[1].Top);
    }

    [Fact]
    public void Widget_choices_survive_a_save_and_load_but_Shows_is_not_written()
    {
        var card = new CardSettings { GpuId = "GPU-1", Show = true, Left = 12, Top = 34, Expanded = true };
        string json = System.Text.Json.JsonSerializer.Serialize(card);
        Assert.DoesNotContain("\"Shows\"", json);
        var back = System.Text.Json.JsonSerializer.Deserialize<CardSettings>(json)!;
        Assert.True(CardSettings.SameList(new[] { card }, new[] { back }));

        var old = System.Text.Json.JsonSerializer.Deserialize<CardSettings>("{\"Id\":\"x\",\"GpuId\":\"GPU-1\"}")!;
        Assert.Null(old.Show);
        Assert.Null(old.Left);
        Assert.False(old.Expanded);
    }

    [Fact]
    public void Normalize_gives_each_meter_to_one_card()
    {
        var cards = CardSettings.Normalize(new List<CardSettings>
        {
            new() { Id = "a", GpuId = "GPU-1", WireViewSerial = "S1" },
            new() { Id = "b", GpuId = "GPU-2", WireViewSerial = "s1" },
            new() { Id = "c", GpuId = "GPU-3", WireViewSerial = "MAIN" },
            new() { Id = "d", WireViewSerial = "main" },
            new() { Id = "e", WireViewSerial = "S1" },
        }, " MAIN ");
        Assert.Equal(new[] { "a", "b", "c" }, cards.Select(c => c.Id));
        Assert.Equal("S1", cards[0].WireViewSerial);
        Assert.Equal("", cards[1].WireViewSerial);
        Assert.Equal("", cards[2].WireViewSerial);
    }

    private static readonly Gpu.GpuInfo A = new(0, "GPU-a", "NVIDIA GeForce RTX 5080"), B = new(1, "GPU-b", "NVIDIA GeForce RTX 5090"),
        C = new(2, "GPU-c", "NVIDIA GeForce RTX 5070");
    private static readonly List<CardSettings> NoCards = new();

    [Fact]
    public void One_GPU_needs_no_card()
    {
        Assert.Empty(CardSettings.GpusWithoutCard(new[] { A }, "", 0, NoCards));
        Assert.Empty(CardSettings.GpusWithoutCard(new[] { A }, "GPU-a", 0, NoCards));
        Assert.Empty(CardSettings.GpusWithoutCard(new Gpu.GpuInfo[0], "", 0, NoCards));
    }

    [Fact]
    public void The_second_GPU_gets_a_card_the_first_time_and_card_1s_is_the_one_it_reads()
    {
        // Card 1 never chose: it reads the GPU at its index, and that one is held.
        Assert.Equal(new[] { B }, CardSettings.GpusWithoutCard(new[] { A, B }, "", 0, NoCards));
        Assert.Equal(new[] { A }, CardSettings.GpusWithoutCard(new[] { A, B }, "", 1, NoCards));
        Assert.Equal(new[] { A }, CardSettings.GpusWithoutCard(new[] { A, B }, "gpu-B", 0, NoCards)); // a chosen one wins over the index
    }

    [Fact]
    public void A_GPU_fitted_later_gets_a_card_and_one_that_has_a_card_does_not()
    {
        // Whatever CardsConfigured says: it is not asked.
        var cards = new List<CardSettings> { new() { GpuId = "GPU-B" } };
        Assert.Empty(CardSettings.GpusWithoutCard(new[] { A, B }, "GPU-a", 0, cards));
        Assert.Equal(new[] { C }, CardSettings.GpusWithoutCard(new[] { A, B, C }, "GPU-a", 0, cards));
        // A card whose GPU is gone stays, and is nobody's reason to skip a present GPU.
        var gone = new List<CardSettings> { new() { GpuId = "GPU-gone" }, new() { WireViewSerial = "S1" } };
        Assert.Equal(new[] { B }, CardSettings.GpusWithoutCard(new[] { A, B }, "GPU-a", 0, gone));
        Assert.Equal(2, gone.Count);
    }

    [Fact]
    public void A_GPU_without_a_UUID_never_gets_a_card()
    {
        var nameless = new Gpu.GpuInfo(1, "", "NVIDIA GPU");
        Assert.Empty(CardSettings.GpusWithoutCard(new[] { A, nameless }, "", 0, NoCards));
        Assert.Equal(new[] { C }, CardSettings.GpusWithoutCard(new[] { A, nameless, C }, "", 0, NoCards));
        // Card 1 reads the one without a UUID: its own GPU cannot be told from the others, so nothing is added.
        Assert.Empty(CardSettings.GpusWithoutCard(new[] { nameless, B, C }, "", 0, NoCards));
        // The same UUID twice is one card.
        Assert.Equal(new[] { B }, CardSettings.GpusWithoutCard(new[] { A, B, new Gpu.GpuInfo(2, "gpu-b", "x") }, "", 0, NoCards));
    }

    [Fact]
    public void No_more_cards_than_the_most_there_can_be()
    {
        var gpus = Enumerable.Range(0, 12).Select(i => new Gpu.GpuInfo(i, "GPU-" + i, "GPU " + i)).ToArray();
        Assert.Equal(CardSettings.MaxExtra, CardSettings.GpusWithoutCard(gpus, "", 0, NoCards).Count);
        var full = Enumerable.Range(0, CardSettings.MaxExtra).Select(i => new CardSettings { WireViewSerial = "S" + i }).ToList();
        Assert.Empty(CardSettings.GpusWithoutCard(gpus, "", 0, full));
        var almost = full.Take(CardSettings.MaxExtra - 1).ToList();
        Assert.Equal(new[] { gpus[1] }, CardSettings.GpusWithoutCard(gpus, "", 0, almost));
    }
}
