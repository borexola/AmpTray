using System;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using System.Threading;

namespace AmpTray.Overlay;

/// <summary>RivaTuner Statistics Server's shared memory, opened by name. It exists only while RTSS runs.</summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class WindowsRtssMemory : IRtssMemory
{
    public const string MapName = "RTSSSharedMemoryV2";

    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _base;
    private bool _disposed;

    private WindowsRtssMemory(MemoryMappedFile file, MemoryMappedViewAccessor view)
    {
        _file = file;
        _view = view;
        byte* p = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        _base = p + view.PointerOffset;
    }

    /// <summary>The mapping, or null when RTSS is not running (or the mapping cannot be opened for writing).</summary>
    public static WindowsRtssMemory? TryOpen()
    {
        MemoryMappedFile? file = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            file = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.ReadWrite);
            view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite); // 0 = the whole mapping
            return new WindowsRtssMemory(file, view);
        }
        catch
        {
            view?.Dispose();
            file?.Dispose();
            return null;
        }
    }

    public long Length => _view.Capacity;

    public uint ReadUInt32(long offset) => _view.ReadUInt32(offset);
    public void WriteUInt32(long offset, uint value) => _view.Write(offset, value);
    public void ReadBytes(long offset, byte[] buffer, int index, int count) => _view.ReadArray(offset, buffer, index, count);
    public void WriteBytes(long offset, byte[] buffer, int index, int count) => _view.WriteArray(offset, buffer, index, count);

    public bool TrySetBusy()
    {
        if (_disposed || Length < RtssOverlay.BusyOffset + 4) return false;
        return (Interlocked.Or(ref *(int*)(_base + RtssOverlay.BusyOffset), 1) & 1) == 0;
    }

    public void ClearBusy()
    {
        if (_disposed || Length < RtssOverlay.BusyOffset + 4) return;
        Interlocked.And(ref *(int*)(_base + RtssOverlay.BusyOffset), ~1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _base = null;
        try { _view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
        _view.Dispose();
        _file.Dispose();
    }
}
