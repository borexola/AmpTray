using System;
using System.Collections.Generic;

namespace AmpTray.Gpu;

/// <summary>One NVIDIA GPU as NVML lists it. The UUID stays the same when cards are added or moved; the index may not.</summary>
public sealed record GpuInfo(int Index, string Uuid, string Name)
{
    /// <summary>"1: NVIDIA GeForce RTX 5090", as the GPU picker shows it.</summary>
    public string Label => $"{Index + 1}: {Name}";

    /// <summary>
    /// The GPU to read: the one with <paramref name="uuid"/> when one is chosen (null when that card is not
    /// there: another card is not what the user asked for), else the one whose NVML index is
    /// <paramref name="index"/>, or the last one when the index is past the last GPU's. Index 0 or below is "never
    /// picked one": GPU 0, or the first in the list when GPU 0 is not in it. Null when the GPU with an index above 0
    /// is not in the list (it could not be opened): its place in the list is another GPU's.
    /// </summary>
    public static GpuInfo? Choose(IReadOnlyList<GpuInfo> gpus, string? uuid, int index)
    {
        if (gpus.Count == 0) return null;
        if (!string.IsNullOrEmpty(uuid))
        {
            foreach (var g in gpus)
                if (string.Equals(g.Uuid, uuid, StringComparison.OrdinalIgnoreCase)) return g;
            return null;
        }
        var last = gpus[0];
        foreach (var g in gpus)
            if (g.Index > last.Index) last = g;
        if (index > last.Index) return last;
        index = Math.Max(index, 0);
        foreach (var g in gpus)
            if (g.Index == index) return g;
        return index == 0 ? gpus[0] : null;
    }

    /// <summary>
    /// Whether a reading is of another GPU than the one remembered, and remembers it. A reading without a UUID (the
    /// driver could not give one this time) is nobody's: it neither counts as a change nor replaces what is remembered,
    /// so "", "GPU-x", "", "GPU-x" is one GPU throughout.
    /// </summary>
    public static bool IsAnother(ref string? remembered, string? uuid)
    {
        if (string.IsNullOrEmpty(uuid)) return false;
        bool another = !string.IsNullOrEmpty(remembered) && uuid != remembered;
        remembered = uuid;
        return another;
    }
}
