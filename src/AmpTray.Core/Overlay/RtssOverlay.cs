using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using AmpTray.Logging;

namespace AmpTray.Overlay;

public enum RtssState
{
    /// <summary>No shared memory (RTSS is not running), or it is being freed or not set up yet.</summary>
    NotRunning,
    /// <summary>Shared memory of a version that takes text from other programs.</summary>
    Running,
    /// <summary>Shared memory older than 2.0.</summary>
    TooOld,
    /// <summary>Another program kept the memory marked as being written; the update was skipped.</summary>
    Busy,
    /// <summary>Every overlay slot belongs to another program.</summary>
    NoSlot,
    /// <summary>The header does not describe memory we can safely write to, or reading it failed.</summary>
    Error,
}

/// <summary>
/// Shows text inside games through RivaTuner Statistics Server (RTSS): it takes one of RTSS's overlay
/// slots (never slot 0, which is RTSS's and MSI Afterburner's own) and writes the text there. RTSS
/// draws it. Nothing here throws; without RTSS every call is a cheap no-op.
/// </summary>
public sealed class RtssOverlay
{
    public const string Owner = "AmpTray";

    // Header (RTSS_SHARED_MEMORY, v2): all DWORD, little endian.
    public const uint Signature = 0x52545353; // 'RTSS'
    public const int SignatureOffset = 0, VersionOffset = 4;
    public const int OsdEntrySizeOffset = 20, OsdArrOffsetOffset = 24, OsdArrSizeOffset = 28, OsdFrameOffset = 32;
    public const int BusyOffset = 36;
    public const int HeaderSize = 36, HeaderSizeWithBusy = 40;
    public const uint MinVersion = 0x00020000;     // 2.0: the layout with slots
    public const uint TextExVersion = 0x00020007;  // 2.7: szOSDEx
    public const uint BusyVersion = 0x0002000E;    // 2.14: dwBusy

    // OSD entry (RTSS_SHARED_MEMORY_OSD_ENTRY).
    public const int TextOffset = 0, TextSize = 256;
    public const int OwnerOffset = 256, OwnerSize = 256;
    public const int TextExOffset = 512, TextExSize = 4096;

    private const int RetryMs = 5000;
    private const int BusyTries = 10;

    private readonly object _gate = new();
    private readonly Func<IRtssMemory?> _open;
    private readonly Func<long> _nowMs;
    private readonly Action<int> _sleep;
    private readonly HashSet<string> _logged = new();
    private IRtssMemory? _mem;
    private long _retryAt = long.MinValue;
    private string? _written; // what our slot shows, null when it has to be written again
    private long _slotAt = -1; // offset of our slot once it is ours
    private bool _quiet;       // a release for a user who has the overlay off: nothing is logged

    /// <param name="open">Opens the shared memory; null when it does not exist. Default: the real one on Windows, nothing elsewhere.</param>
    /// <param name="nowMs">A steady clock in milliseconds.</param>
    /// <param name="sleep">Waits that many milliseconds.</param>
    public RtssOverlay(Func<IRtssMemory?>? open = null, Func<long>? nowMs = null, Action<int>? sleep = null)
    {
        _open = open ?? OpenReal;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _sleep = sleep ?? Thread.Sleep;
    }

    private static IRtssMemory? OpenReal() => OperatingSystem.IsWindows() ? WindowsRtssMemory.TryOpen() : null;

    /// <summary>What the last call found.</summary>
    public RtssState State { get; private set; } = RtssState.NotRunning;

    /// <summary>How many problems were reported so far (each kind is written to the log once).</summary>
    internal int Warnings { get; private set; }

    /// <summary>The shared memory version as "2.14", "" when unknown.</summary>
    public string Version { get; private set; } = "";

    private readonly record struct Layout(uint Version, long EntrySize, long ArrOffset, long ArrSize)
    {
        public bool HasBusy => Version >= BusyVersion;
        public bool HasTextEx => Version >= TextExVersion;
        public long Entry(long index) => ArrOffset + index * EntrySize;
        /// <summary>Whether a slot other than slot 0 starts at this offset.</summary>
        public bool IsSlot(long at) => at >= Entry(1) && at < Entry(ArrSize) && (at - ArrOffset) % EntrySize == 0;
    }

    /// <summary>
    /// Puts <paramref name="text"/> in our slot. True when the slot shows it now (written, or already there).
    /// Writes only when the text changed or the slot has to be taken again.
    /// </summary>
    public bool TryWrite(string text)
    {
        lock (_gate)
        {
            try
            {
                return Write(text ?? "");
            }
            catch (Exception ex)
            {
                Problem(RtssState.Error, "error", "The RivaTuner overlay could not be written: " + ex.Message);
                Drop();
                return false;
            }
        }
    }

    private bool Write(string text)
    {
        if (!Ensure(limited: true) || !ReadLayout(_mem!, out var layout)) return false;
        var mem = _mem!;
        var owner = new byte[OwnerSize];

        // Nothing new, and the slot is still ours: leave the memory alone.
        if (_written == text && layout.IsSlot(_slotAt) && OwnedByUs(mem, _slotAt, owner))
        {
            State = RtssState.Running;
            return true;
        }

        bool busy = false;
        try
        {
            if (layout.HasBusy)
            {
                for (int i = 0; i < BusyTries && !(busy = mem.TrySetBusy()); i++) _sleep(1);
                if (!busy)
                {
                    Problem(RtssState.Busy, "busy", "RivaTuner's shared memory stayed marked as being written by another program; overlay update skipped");
                    return false;
                }
            }

            long at = FindSlot(mem, layout, owner, claim: true);
            if (at < 0)
            {
                _slotAt = -1;
                _written = null;
                Problem(RtssState.NoSlot, "no-slot", "Every RivaTuner overlay slot is used by another program");
                return false;
            }

            var bytes = layout.HasTextEx ? Encode(text, TextExSize) : Encode(text, TextSize);
            mem.WriteBytes(at + (layout.HasTextEx ? TextExOffset : TextOffset), bytes, 0, bytes.Length);
            mem.WriteUInt32(OsdFrameOffset, unchecked(mem.ReadUInt32(OsdFrameOffset) + 1));

            if (_slotAt != at && _logged.Add("slot"))
                AppLog.Info("overlay", "slot", "In-game overlay: writing to RivaTuner", ("version", Version), ("slot", (at - layout.ArrOffset) / layout.EntrySize));
            _slotAt = at;
            _written = text;
            State = RtssState.Running;
            return true;
        }
        finally
        {
            if (busy) mem.ClearBusy();
        }
    }

    /// <summary>
    /// Takes our text off the screen: zeroes every slot of ours and lets go of the shared memory.
    /// Call when the overlay is switched off and when the app exits. Without a slot of ours the memory is only read.
    /// </summary>
    /// <param name="quiet">The overlay is off and this only looks for a slot left by a run that crashed: nothing is logged,
    /// whatever RivaTuner's memory is like.</param>
    public void Release(bool quiet = false)
    {
        lock (_gate)
        {
            _quiet = quiet;
            try
            {
                // Also without having written in this run: a slot left by a run that crashed is ours too.
                if (Ensure(limited: false) && ReadLayout(_mem!, out var layout)) Clear(_mem!, layout);
            }
            catch (Exception ex)
            {
                Problem(RtssState.Error, "error", "The RivaTuner overlay could not be released: " + ex.Message);
            }
            finally
            {
                _quiet = false;
            }
            Drop();
            _retryAt = long.MinValue; // switched on again: look right away
        }
    }

    private void Clear(IRtssMemory mem, Layout layout)
    {
        // Read only, first: without a slot of ours there is nothing to take away, and RivaTuner's memory is not
        // touched (not marked as being written, no new frame), whoever else is writing to it.
        if (FindSlot(mem, layout, new byte[OwnerSize], claim: false) < 0) return;

        bool busy = false;
        try
        {
            if (layout.HasBusy)
            {
                for (int i = 0; i < BusyTries && !(busy = mem.TrySetBusy()); i++) _sleep(1);
                if (!busy)
                {
                    Problem(RtssState.Busy, "busy", "RivaTuner's shared memory stayed marked as being written by another program; overlay update skipped");
                    return;
                }
            }
            var owner = new byte[OwnerSize];
            byte[]? zeros = null;
            for (long i = 1; i < layout.ArrSize; i++)
            {
                long at = layout.Entry(i);
                if (!OwnedByUs(mem, at, owner)) continue;
                zeros ??= new byte[(int)Math.Min(layout.EntrySize, 65536)];
                for (long done = 0; done < layout.EntrySize; done += zeros.Length)
                    mem.WriteBytes(at + done, zeros, 0, (int)Math.Min(zeros.Length, layout.EntrySize - done));
                mem.WriteUInt32(OsdFrameOffset, unchecked(mem.ReadUInt32(OsdFrameOffset) + 1));
            }
        }
        finally
        {
            if (busy) mem.ClearBusy();
        }
    }

    /// <summary>
    /// Whether RTSS is there, without taking a slot or writing anything (for the Settings page).
    /// The shared memory is not kept open for this.
    /// </summary>
    public RtssState Probe()
    {
        lock (_gate)
        {
            try
            {
                if (_mem != null)
                {
                    ReadLayout(_mem, out _);
                    return State;
                }
                using var mem = _open();
                State = RtssState.NotRunning;
                if (mem != null) ReadLayout(mem, out _, keep: false);
                return State;
            }
            catch
            {
                Drop();
                return State = RtssState.Error;
            }
        }
    }

    /// <summary>Opens the memory when it is not open. After a failure the next try is 5 s later (<paramref name="limited"/>).</summary>
    private bool Ensure(bool limited)
    {
        if (_mem != null) return true;
        long now = _nowMs();
        if (limited && now < _retryAt) return false;
        _retryAt = now + RetryMs;
        _mem = _open();
        _written = null;
        _slotAt = -1;
        if (_mem != null) return true;
        State = RtssState.NotRunning;
        return false;
    }

    private void Drop()
    {
        try { _mem?.Dispose(); } catch { }
        _mem = null;
        _written = null;
        _slotAt = -1;
    }

    /// <summary>
    /// Reads and checks the header. False (with <see cref="State"/> set, and the memory let go) when it is not
    /// RTSS's, too old, or describes slots that do not fit in the memory: nothing is ever written then.
    /// </summary>
    private bool ReadLayout(IRtssMemory mem, out Layout layout, bool keep = true)
    {
        layout = default;
        long length = mem.Length;
        if (length < HeaderSize) return Fail(RtssState.Error, "header", "RivaTuner's shared memory is too short to hold its header");
        // Anything but 'RTSS' (0xDEAD = being freed, 0 = not set up yet): RTSS is not there. Let go, look again later.
        if (mem.ReadUInt32(SignatureOffset) != Signature) return Fail(RtssState.NotRunning, null, null);
        uint version = mem.ReadUInt32(VersionOffset);
        Version = (version >> 16).ToString(CultureInfo.InvariantCulture) + "." + (version & 0xFFFF).ToString(CultureInfo.InvariantCulture);
        if (version < MinVersion) return Fail(RtssState.TooOld, "too-old", "RivaTuner's shared memory is version " + Version + "; 2.0 or newer is needed");

        long entrySize = mem.ReadUInt32(OsdEntrySizeOffset), arrOffset = mem.ReadUInt32(OsdArrOffsetOffset), arrSize = mem.ReadUInt32(OsdArrSizeOffset);
        bool busy = version >= BusyVersion, textEx = version >= TextExVersion;
        long header = busy ? HeaderSizeWithBusy : HeaderSize;
        long needed = textEx ? TextExOffset + TextExSize : OwnerOffset + OwnerSize;
        // Divided, not multiplied: two 32-bit values multiplied do not fit in 64 bits with a sign.
        if (length < header || entrySize < needed || arrOffset < header || arrOffset > length || arrSize < 1 || arrSize > (length - arrOffset) / entrySize)
            return Fail(RtssState.Error, "layout", "RivaTuner's shared memory describes overlay slots that do not fit in it; nothing was written");

        layout = new Layout(version, entrySize, arrOffset, arrSize);
        if (State is RtssState.NotRunning or RtssState.TooOld or RtssState.Error) State = RtssState.Running;
        return true;

        bool Fail(RtssState state, string? kind, string? message)
        {
            if (kind != null) Problem(state, kind, message!);
            else State = state;
            if (keep)
            {
                Drop();
                _retryAt = _nowMs() + RetryMs; // the memory is there but not usable: no need to look twice a second
            }
            return false;
        }
    }

    /// <summary>
    /// Our slot: the one whose owner is "AmpTray", else (with <paramref name="claim"/>) the first without an owner, which
    /// becomes ours. Slot 0 is never looked at. -1 when there is none.
    /// </summary>
    private static long FindSlot(IRtssMemory mem, Layout layout, byte[] owner, bool claim)
    {
        for (long i = 1; i < layout.ArrSize; i++)
            if (OwnedByUs(mem, layout.Entry(i), owner)) return layout.Entry(i);
        if (!claim) return -1;
        for (long i = 1; i < layout.ArrSize; i++)
        {
            long at = layout.Entry(i);
            mem.ReadBytes(at + OwnerOffset, owner, 0, 1);
            if (owner[0] != 0) continue;
            var name = Encode(Owner, OwnerSize);
            mem.WriteBytes(at + OwnerOffset, name, 0, name.Length);
            return at;
        }
        return -1;
    }

    private static bool OwnedByUs(IRtssMemory mem, long entry, byte[] buffer)
    {
        mem.ReadBytes(entry + OwnerOffset, buffer, 0, Owner.Length + 1);
        for (int i = 0; i < Owner.Length; i++)
            if (buffer[i] != Owner[i]) return false;
        return buffer[Owner.Length] == 0;
    }

    private void Problem(RtssState state, string kind, string message)
    {
        State = state;
        if (_quiet) return;
        if (_logged.Add(kind)) AppLog.Warn("overlay", kind, message);
        Warnings++;
    }

    /// <summary>
    /// The text as RTSS takes it: one byte per character and a closing NUL, at most <paramref name="fieldSize"/> bytes
    /// with it. Latin-1 characters are kept; a letter outside it loses its accent when that leaves a plain letter
    /// (ę → e), and anything else becomes '?'. Line feeds and tabs are kept. A tag cut in half by the length limit is dropped.
    /// </summary>
    public static byte[] Encode(string text, int fieldSize)
    {
        int max = Math.Max(0, fieldSize - 1);
        var bytes = new List<byte>(Math.Min(text.Length, max) + 1);
        for (int i = 0; i < text.Length && bytes.Count < max; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { i++; bytes.Add((byte)'?'); }
            else if (c == '\n' || c == '\t') bytes.Add((byte)c);
            else if (c < 0x20) bytes.Add((byte)' ');
            else if (c < 0x7F || (c >= 0xA0 && c <= 0xFF)) bytes.Add((byte)c);
            else if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark) continue; // a loose accent
            else bytes.Add(Plain(c));
        }
        if (bytes.Count == max && max < text.Length)
        {
            // Cut by the limit: half a tag would be drawn as text (or swallow what follows).
            int open = bytes.LastIndexOf((byte)'<');
            if (open >= 0 && bytes.IndexOf((byte)'>', open) < 0) bytes.RemoveRange(open, bytes.Count - open);
        }
        bytes.Add(0);
        return bytes.ToArray();
    }

    /// <summary>The unaccented letter of a character outside Latin-1, '?' when there is none.</summary>
    private static byte Plain(char c)
    {
        try
        {
            string parts = c.ToString().Normalize(NormalizationForm.FormD);
            if (parts.Length > 1 && parts[0] is >= ' ' and < (char)0x7F) return (byte)parts[0];
        }
        catch (ArgumentException)
        {
            // A lone surrogate.
        }
        return (byte)'?';
    }
}
