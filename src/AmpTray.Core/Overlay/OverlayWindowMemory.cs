using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using System.Text;

namespace AmpTray.Overlay;

/// <summary>What the overlay program says about itself (the status field of <see cref="OverlayWindowMemory"/>).</summary>
[Flags]
public enum OverlayWindowStatus : uint
{
    None = 0,
    /// <summary>The overlay program runs and reads this memory.</summary>
    Started = 1,
    /// <summary>Windows gave it uiAccess, so its window goes above other topmost windows.</summary>
    UiAccess = 2,
    /// <summary>Its window is on screen now (a full-screen program is in front).</summary>
    Shown = 4,
}

/// <summary>
/// The shared memory between AmpTray and its overlay program (AmpTray.Overlay.exe), which draws AmpTray's text in a
/// window above games. AmpTray creates it and writes what to show; the overlay program only reads that and writes its
/// own status. Nothing else goes between the two. All values are little endian.
///
/// <code>
///  0  uint  magic "AMPO" (0x4F504D41)
///  4  uint  version (1): the overlay program leaves when it is not the one it was built for
///  8  uint  sequence: odd while AmpTray writes the lines, 2 more after every change
/// 12  uint  stop: 1 tells the overlay program to exit
/// 16  uint  AmpTray's process id
/// 20  uint  length of the lines in bytes
/// 24  uint  status, written by the overlay program only (<see cref="OverlayWindowStatus"/>)
/// 28  uint  the overlay program's process id, written by it only
/// 32        unused, zero
/// 64        the lines (up to 4032 bytes): byte count of lines, then for each line: ushort size in percent, byte count
///           of runs, then for each run: uint colour 0x00RRGGBB (0xFFFFFFFF = the overlay's own), ushort length, UTF-8 text
/// </code>
/// </summary>
public sealed class OverlayWindowMemory : IDisposable
{
    /// <summary>The mapping's name: one per Windows session, so each signed-in user has their own.</summary>
    public const string MapName = @"Local\AmpTray.OverlayWindow";
    public const uint Magic = 0x4F504D41;
    public const uint Version = 1;
    public const int Size = 4096;
    public const int LinesOffset = 64;
    public const int MaxLinesBytes = Size - LinesOffset;

    private const int MagicAt = 0, VersionAt = 4, SequenceAt = 8, StopAt = 12, OwnerAt = 16, LengthAt = 20, StatusAt = 24, OverlayPidAt = 28;
    private const uint NoColour = 0xFFFFFFFF;

    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private byte[]? _written;

    /// <summary>Over a mapping of at least <see cref="Size"/> bytes; both are closed with this object.</summary>
    public OverlayWindowMemory(MemoryMappedFile file)
    {
        _file = file;
        _view = file.CreateViewAccessor(0, Size, MemoryMappedFileAccess.ReadWrite);
    }

    /// <summary>AmpTray's side: creates the memory (or takes over one left by an earlier run) and writes an empty header.</summary>
    [SupportedOSPlatform("windows")]
    public static OverlayWindowMemory Create(uint ownerPid)
    {
        var memory = new OverlayWindowMemory(MemoryMappedFile.CreateOrOpen(MapName, Size, MemoryMappedFileAccess.ReadWrite));
        memory.Initialize(ownerPid);
        return memory;
    }

    /// <summary>The overlay program's side: the memory AmpTray made, or null when there is none.</summary>
    [SupportedOSPlatform("windows")]
    public static OverlayWindowMemory? TryOpen()
    {
        try { return new OverlayWindowMemory(MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.ReadWrite)); }
        catch { return null; }
    }

    // ===== AmpTray's side =====

    /// <summary>A fresh header: no lines, no stop, no overlay program yet.</summary>
    public void Initialize(uint ownerPid)
    {
        _view.Write(SequenceAt, _view.ReadUInt32(SequenceAt) | 1u);
        _view.Write(MagicAt, Magic);
        _view.Write(VersionAt, Version);
        _view.Write(StopAt, 0u);
        _view.Write(OwnerAt, ownerPid);
        _view.Write(LengthAt, 0u);
        _view.Write(StatusAt, 0u);
        _view.Write(OverlayPidAt, 0u);
        _view.Write(SequenceAt, (_view.ReadUInt32(SequenceAt) | 1u) + 1);
        _written = null;
    }

    /// <summary>Writes the lines when they differ from the last ones written. Returns whether anything was written.</summary>
    public bool WriteLines(IReadOnlyList<OverlayLine> lines)
    {
        byte[] bytes = Encode(lines);
        if (_written != null && bytes.AsSpan().SequenceEqual(_written)) return false;
        uint sequence = _view.ReadUInt32(SequenceAt) | 1u;
        _view.Write(SequenceAt, sequence); // odd: a reader waits
        _view.Write(LengthAt, (uint)bytes.Length);
        _view.WriteArray(LinesOffset, bytes, 0, bytes.Length);
        _view.Write(SequenceAt, sequence + 1);
        _written = bytes;
        return true;
    }

    /// <summary>Tells the overlay program to exit (or, with false, that the next one may stay).</summary>
    public void SetStop(bool stop) => _view.Write(StopAt, stop ? 1u : 0u);

    /// <summary>Forgets the status of an overlay program that is gone, before the next one starts.</summary>
    public void ClearStatus()
    {
        _view.Write(StatusAt, 0u);
        _view.Write(OverlayPidAt, 0u);
    }

    public OverlayWindowStatus Status => (OverlayWindowStatus)_view.ReadUInt32(StatusAt);
    public uint OverlayPid => _view.ReadUInt32(OverlayPidAt);

    // ===== The overlay program's side =====

    /// <summary>The memory is AmpTray's and of the version this build reads.</summary>
    public bool Valid => _view.ReadUInt32(MagicAt) == Magic && _view.ReadUInt32(VersionAt) == Version;
    public bool Stop => _view.ReadUInt32(StopAt) != 0;
    public uint OwnerPid => _view.ReadUInt32(OwnerAt);
    public uint Sequence => _view.ReadUInt32(SequenceAt);

    public void WriteStatus(OverlayWindowStatus status, uint overlayPid)
    {
        _view.Write(OverlayPidAt, overlayPid);
        _view.Write(StatusAt, (uint)status);
    }

    /// <summary>
    /// The lines as last written, with their sequence number. False while AmpTray is writing them, when they changed
    /// during the read, or when they cannot be read: the caller keeps what it has and asks again later.
    /// </summary>
    public bool TryReadLines(out List<OverlayLine> lines, out uint sequence)
    {
        lines = new List<OverlayLine>();
        sequence = _view.ReadUInt32(SequenceAt);
        if ((sequence & 1) != 0) return false;
        uint length = _view.ReadUInt32(LengthAt);
        if (length > MaxLinesBytes) return false;
        byte[] bytes = new byte[length];
        _view.ReadArray(LinesOffset, bytes, 0, bytes.Length);
        if (_view.ReadUInt32(SequenceAt) != sequence) return false;
        return TryDecode(bytes, out lines);
    }

    // ===== The lines as bytes =====

    /// <summary>The lines as bytes. What does not fit in <see cref="MaxLinesBytes"/> is left out, whole lines from the end.</summary>
    public static byte[] Encode(IReadOnlyList<OverlayLine> lines)
    {
        var all = new List<byte> { 0 };
        int count = 0;
        foreach (var line in lines)
        {
            if (count == byte.MaxValue) break;
            var one = new List<byte>();
            int runs = Math.Min(line.Segments.Count, byte.MaxValue);
            AddUInt16(one, (ushort)Math.Clamp(line.SizePercent, 1, ushort.MaxValue));
            one.Add((byte)runs);
            for (int i = 0; i < runs; i++)
            {
                var run = line.Segments[i];
                byte[] text = Encoding.UTF8.GetBytes(run.Text);
                if (text.Length > ushort.MaxValue) text = Array.Empty<byte>();
                AddUInt32(one, Colour(run.Colour));
                AddUInt16(one, (ushort)text.Length);
                one.AddRange(text);
            }
            if (all.Count + one.Count > MaxLinesBytes) break;
            all.AddRange(one);
            count++;
        }
        all[0] = (byte)count;
        return all.ToArray();
    }

    /// <summary>False when the bytes are not lines as <see cref="Encode"/> writes them.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> bytes, out List<OverlayLine> lines)
    {
        lines = new List<OverlayLine>();
        if (bytes.Length == 0) return true; // nothing written yet
        int at = 1;
        for (int n = bytes[0]; n > 0; n--)
        {
            if (at + 3 > bytes.Length) return false;
            var line = new OverlayLine { SizePercent = bytes[at] | bytes[at + 1] << 8 };
            int runs = bytes[at + 2];
            at += 3;
            for (; runs > 0; runs--)
            {
                if (at + 6 > bytes.Length) return false;
                uint colour = (uint)(bytes[at] | bytes[at + 1] << 8 | bytes[at + 2] << 16 | bytes[at + 3] << 24);
                int length = bytes[at + 4] | bytes[at + 5] << 8;
                at += 6;
                if (at + length > bytes.Length) return false;
                line.Add(Encoding.UTF8.GetString(bytes.Slice(at, length)), colour == NoColour ? "" : (colour & 0xFFFFFF).ToString("X6"));
                at += length;
            }
            lines.Add(line);
        }
        return true;
    }

    private static uint Colour(string rrggbb) =>
        rrggbb.Length == 6 && uint.TryParse(rrggbb, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint c) ? c : NoColour;

    private static void AddUInt16(List<byte> to, ushort v) { to.Add((byte)v); to.Add((byte)(v >> 8)); }
    private static void AddUInt32(List<byte> to, uint v) { to.Add((byte)v); to.Add((byte)(v >> 8)); to.Add((byte)(v >> 16)); to.Add((byte)(v >> 24)); }

    public void Dispose()
    {
        _view.Dispose();
        _file.Dispose();
    }
}
