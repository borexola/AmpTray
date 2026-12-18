using System;

namespace AmpTray.Overlay;

/// <summary>
/// The few things <see cref="RtssOverlay"/> does with RivaTuner Statistics Server's shared memory
/// ("RTSSSharedMemoryV2"). Offsets are from the start of the mapping; values are little endian.
/// The caller checks every offset against <see cref="Length"/> first.
/// </summary>
public interface IRtssMemory : IDisposable
{
    /// <summary>Bytes that may be read and written.</summary>
    long Length { get; }

    uint ReadUInt32(long offset);
    void WriteUInt32(long offset, uint value);
    void ReadBytes(long offset, byte[] buffer, int index, int count);
    void WriteBytes(long offset, byte[] buffer, int index, int count);

    /// <summary>Sets bit 0 of dwBusy (offset 36) in one atomic step. False when another writer already had it set.</summary>
    bool TrySetBusy();

    /// <summary>Clears bit 0 of dwBusy in one atomic step. Only after <see cref="TrySetBusy"/> returned true.</summary>
    void ClearBusy();
}
