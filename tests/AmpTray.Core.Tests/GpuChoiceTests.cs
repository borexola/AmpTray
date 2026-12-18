using System;
using AmpTray.Gpu;
using Xunit;

namespace AmpTray.Tests;

public class GpuChoiceTests
{
    private static readonly GpuInfo[] TwoCards =
    {
        new(0, "GPU-d975", "NVIDIA GeForce RTX 5080"),
        new(1, "GPU-9cf6", "NVIDIA GeForce RTX 5090"),
    };

    [Fact]
    public void Without_a_choice_the_index_decides_as_before()
    {
        Assert.Equal("GPU-d975", GpuInfo.Choose(TwoCards, "", 0)!.Uuid);
        Assert.Equal("GPU-9cf6", GpuInfo.Choose(TwoCards, null, 1)!.Uuid);
        Assert.Equal("GPU-9cf6", GpuInfo.Choose(TwoCards, "", 7)!.Uuid);  // past the end: the last one
        Assert.Equal("GPU-d975", GpuInfo.Choose(TwoCards, "", -3)!.Uuid);
    }

    [Fact]
    public void The_index_is_NVMLs_not_the_place_in_the_list()
    {
        // GPU 1 could not be opened, so the list skips it.
        var gap = new GpuInfo[] { new(0, "GPU-a", "NVIDIA GeForce RTX 5080"), new(2, "GPU-c", "NVIDIA GeForce RTX 5090") };
        Assert.Null(GpuInfo.Choose(gap, "", 1));                    // not GPU 2 in its place
        Assert.Equal("GPU-c", GpuInfo.Choose(gap, "", 2)!.Uuid);
        Assert.Equal("GPU-c", GpuInfo.Choose(gap, null, 5)!.Uuid);  // past the last: the last one
        Assert.Equal("GPU-a", GpuInfo.Choose(gap, "", 0)!.Uuid);
        Assert.Equal("GPU-a", GpuInfo.Choose(gap, "", -1)!.Uuid);
        // GPU 0 could not be opened: someone who never picked a GPU (index 0, or below) still gets the first there is.
        var noFirst = new GpuInfo[] { new(1, "GPU-b", "NVIDIA GeForce RTX 5080"), new(2, "GPU-c", "NVIDIA GeForce RTX 5090") };
        Assert.Equal("GPU-b", GpuInfo.Choose(noFirst, "", 0)!.Uuid);
        Assert.Equal("GPU-b", GpuInfo.Choose(noFirst, "", -3)!.Uuid);
        Assert.Equal("GPU-b", GpuInfo.Choose(noFirst, "", 1)!.Uuid);
    }

    [Fact]
    public void A_chosen_card_wins_over_the_index_wherever_it_sits()
    {
        Assert.Equal(1, GpuInfo.Choose(TwoCards, "GPU-9cf6", 0)!.Index);
        Assert.Equal(1, GpuInfo.Choose(TwoCards, "gpu-9CF6", 0)!.Index);
        // The cards swapped slots: the choice follows the card, not the slot.
        var swapped = new GpuInfo[] { new(0, "GPU-9cf6", "NVIDIA GeForce RTX 5090"), new(1, "GPU-d975", "NVIDIA GeForce RTX 5080") };
        Assert.Equal(0, GpuInfo.Choose(swapped, "GPU-9cf6", 1)!.Index);
    }

    [Fact]
    public void A_chosen_card_that_is_gone_is_not_replaced_by_another()
    {
        Assert.Null(GpuInfo.Choose(TwoCards, "GPU-gone", 0));
        Assert.Null(GpuInfo.Choose(Array.Empty<GpuInfo>(), "", 0));
    }

    [Fact]
    public void The_label_numbers_from_one()
    {
        Assert.Equal("2: NVIDIA GeForce RTX 5090", TwoCards[1].Label);
    }
}
