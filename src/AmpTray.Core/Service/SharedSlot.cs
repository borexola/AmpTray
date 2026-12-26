using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AmpTray.Logging;

namespace AmpTray.Service;

/// <summary>
/// One value in a block of memory that two processes have mapped: the service writes it, the widget
/// reads it. Nothing here opens a file or waits for the other side, so reading the latest value
/// cannot be held up the way a file open can (a user's widget waited up to 48 s for one).
/// </summary>
/// <remarks>
/// Layout, little-endian: magic (4), layout version (4), sequence (8), payload length (4), unused
/// (12), payload. The sequence is odd while the writer is at work and goes up by two for every value;
/// a reader takes a copy and keeps it only if the sequence was even and the same before and after.
/// That holds for ONE writing process: a writer that finds the sequence odd takes the previous
/// writer for dead and goes on, which is wrong while that writer is alive. Only the installed
/// service publishes (<see cref="SharedPublication.PublishFromThisProcess"/>).
/// </remarks>
internal sealed unsafe class SharedSlot
{
    internal const int Size = 64 * 1024;
    private const int HeaderBytes = 32;
    internal const int MaxPayload = Size - HeaderBytes;
    private const uint Magic = 0x54504D41; // "AMPT"
    private const int Layout = 1;
    private const int MagicAt = 0, LayoutAt = 4, SequenceAt = 8, LengthAt = 16;
    private const int ReadAttempts = 8;

    private readonly byte* _memory;
    private readonly object _gate = new(); // writers in this process, one at a time
#pragma warning disable IDE0052 // kept so the mapping lives as long as this slot
    private readonly object? _owner;
#pragma warning restore IDE0052

    /// <param name="memory"><see cref="Size"/> bytes, zero when new.</param>
    /// <param name="owner">Whatever keeps <paramref name="memory"/> valid.</param>
    internal SharedSlot(byte* memory, object? owner = null)
    {
        _memory = memory;
        _owner = owner;
    }

    private ref long Sequence => ref Unsafe.AsRef<long>(_memory + SequenceAt);

    /// <summary>Puts a value in. False when it does not fit; then what was there stays.</summary>
    public bool Write(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0 || payload.Length > MaxPayload) return false;
        lock (_gate)
        {
            long sequence = Begin();
            *(uint*)(_memory + MagicAt) = Magic;
            *(int*)(_memory + LayoutAt) = Layout;
            *(int*)(_memory + LengthAt) = payload.Length;
            payload.CopyTo(new Span<byte>(_memory + HeaderBytes, MaxPayload));
            Volatile.Write(ref Sequence, sequence + 2);
        }
        return true;
    }

    /// <summary>Takes the value out again: readers find nothing until the next <see cref="Write"/>.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            long sequence = Begin();
            *(int*)(_memory + LengthAt) = 0;
            Volatile.Write(ref Sequence, sequence + 2);
        }
    }

    /// <summary>Marks the slot as being written (odd) and returns the even number it had.</summary>
    private long Begin()
    {
        long sequence = Volatile.Read(ref Sequence);
        if ((sequence & 1) != 0) sequence++; // a writer that ended half-way: go on from the next even number
        Interlocked.Exchange(ref Sequence, sequence + 1);
        return sequence;
    }

    public byte[]? Read() => Read(out _);

    /// <summary>
    /// A copy of the value, or null: nothing was ever written, it was cleared, the memory is not a
    /// slot, or (<paramref name="busy"/>) the writer was at work every time we looked, in which case
    /// a value is on its way and the next look will most likely find it. Never waits for the writer.
    /// </summary>
    public byte[]? Read(out bool busy)
    {
        busy = false;
        for (int attempt = 0; attempt < ReadAttempts; attempt++)
        {
            long before = Volatile.Read(ref Sequence);
            if (before == 0) return null;
            if ((before & 1) == 0)
            {
                uint magic = *(uint*)(_memory + MagicAt);
                int layout = *(int*)(_memory + LayoutAt);
                int length = *(int*)(_memory + LengthAt);
                byte[]? copy = null;
                if (magic == Magic && layout == Layout && length > 0 && length <= MaxPayload)
                {
                    copy = new byte[length];
                    new ReadOnlySpan<byte>(_memory + HeaderBytes, length).CopyTo(copy);
                }
                Thread.MemoryBarrier();
                if (Volatile.Read(ref Sequence) == before) return copy; // null: cleared, or not a slot
            }
            Thread.Yield();
        }
        busy = true;
        return null;
    }
}

/// <summary>A named block of shared memory on Windows, holding one <see cref="SharedSlot"/>.</summary>
internal sealed unsafe class SharedSection : IDisposable
{
    private IntPtr _handle, _view;

    public SharedSlot Slot { get; }

    private SharedSection(IntPtr handle, IntPtr view)
    {
        _handle = handle;
        _view = view;
        Slot = new SharedSlot((byte*)view, this);
    }

    /// <summary>System and administrators: everything. Any signed-in user: read. Nobody else writes.</summary>
    internal const string Access = "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;AU)";

    private const uint PageReadWrite = 0x04, MapWrite = 0x0002, MapRead = 0x0004;
    internal const int NotFound = 2, AlreadyExists = 183;

    /// <summary>
    /// The writer's side: creates the block, or takes the one already there (a widget that has it
    /// open keeps it alive across a restart of the service). Null when that is not possible;
    /// <paramref name="error"/> is then the Windows error code, and otherwise 0 (new) or 183 (already there).
    /// A block that is already there keeps the access rules it was made with: ours apply only to
    /// one we create. Creating a block under a global name takes a right that ordinary signed-in
    /// users do not have, so the one found there was made by the service or by an administrator.
    /// </summary>
    public static SharedSection? Create(string name, out int error)
    {
        error = 0;
        if (!OperatingSystem.IsWindows()) { error = -1; return null; }
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(Access, 1, out IntPtr descriptor, IntPtr.Zero))
        {
            error = Marshal.GetLastPInvokeError();
            return null;
        }
        try
        {
            var attributes = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = descriptor, Inherit = 0 };
            IntPtr handle = CreateFileMappingW(new IntPtr(-1), &attributes, PageReadWrite, 0, SharedSlot.Size, name);
            int created = Marshal.GetLastPInvokeError();
            if (handle == IntPtr.Zero)
            {
                error = created;
                return null;
            }
            var section = Map(handle, MapRead | MapWrite, out error);
            if (section != null && created == AlreadyExists) error = AlreadyExists;
            return section;
        }
        finally { LocalFree(descriptor); }
    }

    /// <summary>
    /// The reader's side: opens the block for reading. Null when it is not there
    /// (<paramref name="error"/> 2) or may not be opened (any other code).
    /// </summary>
    public static SharedSection? Open(string name, out int error)
    {
        error = 0;
        if (!OperatingSystem.IsWindows()) { error = -1; return null; }
        IntPtr handle = OpenFileMappingW(MapRead, 0, name);
        if (handle == IntPtr.Zero)
        {
            error = Marshal.GetLastPInvokeError();
            return null;
        }
        return Map(handle, MapRead, out error);
    }

    private static SharedSection? Map(IntPtr handle, uint access, out int error)
    {
        error = 0;
        // The whole slot or nothing: a smaller block cannot be mapped at this size, and is not ours.
        IntPtr view = MapViewOfFile(handle, access, 0, 0, SharedSlot.Size);
        if (view == IntPtr.Zero)
        {
            error = Marshal.GetLastPInvokeError();
            CloseHandle(handle);
            return null;
        }
        return new SharedSection(handle, view);
    }

    public void Dispose()
    {
        IntPtr view = Interlocked.Exchange(ref _view, IntPtr.Zero);
        if (view != IntPtr.Zero) UnmapViewOfFile(view);
        IntPtr handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero) CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int Inherit;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CreateFileMappingW(IntPtr file, SecurityAttributes* attributes, uint protect, uint sizeHigh, uint sizeLow, string name);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenFileMappingW(uint access, int inherit, string name);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern int UnmapViewOfFile(IntPtr view);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern int CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out IntPtr descriptor, IntPtr size);
}

/// <summary>What a look into shared memory found.</summary>
internal enum SharedRead
{
    /// <summary>There is no block (no service, an older service, or not Windows): the file is the way.</summary>
    NoBlock,
    /// <summary>The block holds nothing: never written, cleared, or not ours.</summary>
    Empty,
    /// <summary>The service is writing this very moment: keep what there was and look again next time.</summary>
    Busy,
    /// <summary>A value.</summary>
    Value,
}

/// <summary>
/// What the service hands to the widget (FPS, PSU readings), through shared memory where there is
/// any. On Windows the installed service creates the block and the widget opens it; where it does
/// not exist (Linux, a service that may not create it, an older service) both sides use the file in
/// the service folder as before.
/// </summary>
internal sealed class SharedPublication
{
    public static readonly SharedPublication Fps = new("fps", 1), Psu = new("psu", 2);

    /// <summary>
    /// Set by the installed service's entry point, and by nothing else. Only that process publishes
    /// through shared memory: a second writing process (the <c>/monitor</c> test run beside the
    /// service) would break the slot's one-writer rule, and take the service's values away on exit.
    /// Every other publisher writes the file, as it always did.
    /// </summary>
    internal static bool PublishFromThisProcess;

    /// <summary>Tests: their own object names (for example <c>Local\Test-1234.</c>), or "" for none.</summary>
    internal static string? PrefixOverride;

    /// <summary>The widget is told when the block is there but cannot be opened (a = which value, b = Windows error), once per error.</summary>
    internal static Action<int, int>? OpenRefused;

    /// <summary>
    /// The object-name prefix for a reader or a writer, or null for "no shared memory". None outside
    /// Windows; none while the service folder is redirected (tests and rigs: a redirected folder must
    /// not meet the installed service's block); and for writing, none outside the installed service.
    /// </summary>
    internal static string? PrefixFor(bool writer, bool windows, bool redirected, bool service, string? overridden) =>
        overridden is { } set ? (set.Length == 0 ? null : set)
        : windows && !redirected && (service || !writer) ? @"Global\AmpTray."
        : null;

    private static readonly TimeSpan CreateRetry = TimeSpan.FromSeconds(5);
    /// <summary>This many "busy" looks in a row are no writer at work but one that stopped half-way.</summary>
    internal const int BusyLimit = 8;

    private readonly string _name;
    private readonly int _id;
    private readonly object _gate = new();
    private SharedSection? _writer, _reader;
    private string? _writerName, _readerName;
    private long _createFailed; // when creating was last refused; 0: not refused
    private int _lastRead = -1, _lastOpen = -1, _lastCreate = -1, _busyRun;

    private SharedPublication(string name, int id)
    {
        _name = name;
        _id = id;
    }

    private string? FullName(bool writer) =>
        PrefixFor(writer, OperatingSystem.IsWindows(), ServiceSettings.FolderOverride != null, PublishFromThisProcess, PrefixOverride) is { } prefix
            ? prefix + _name + ".v1" : null;

    /// <summary>The service: true when the value is in shared memory (then no file is written).</summary>
    public bool TryPublish(ReadOnlySpan<byte> payload)
    {
        try
        {
            // The lock is held to the end: the block is not let go of under a write (Close, a changed name).
            lock (_gate) return Writer() is { } slot && slot.Write(payload);
        }
        catch (Exception ex)
        {
            FreezeDiagnostics.Error(FreezeEvent.SharedCreate, ex);
            return false;
        }
    }

    /// <summary>The service: there is no value any more.</summary>
    public void Clear()
    {
        try
        {
            lock (_gate) Writer()?.Clear();
        }
        catch (Exception ex) { FreezeDiagnostics.Error(FreezeEvent.SharedCreate, ex); }
    }

    /// <summary>Caller holds the lock.</summary>
    private SharedSlot? Writer()
    {
        string? name = FullName(writer: true);
        if (_writer != null && _writerName == name) return _writer.Slot;
        _writer?.Dispose();
        _writer = null;
        _writerName = null;
        if (name == null) return null;
        // A refusal (no right to create global objects, say) is not asked about on every value.
        if (_createFailed != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_createFailed) < CreateRetry) return null;
        _writer = SharedSection.Create(name, out int error);
        // Trace, on change only: a = which value (1 FPS, 2 PSU), b = 0 new, 183 taken over, else the Windows error.
        if (error != _lastCreate) FreezeDiagnostics.Record(FreezeEvent.SharedCreate, _id, error);
        _lastCreate = error;
        if (_writer == null)
        {
            _createFailed = System.Diagnostics.Stopwatch.GetTimestamp();
            return null;
        }
        _createFailed = 0;
        _writerName = name;
        return _writer.Slot;
    }

    /// <summary>
    /// The widget: looks for the latest value. Never waits, and opens no file. The caller says what
    /// became of a value with <see cref="Note"/> (0 used, 3 no use).
    /// </summary>
    public SharedRead TryRead(out byte[]? value)
    {
        value = null;
        try
        {
            string? name = FullName(writer: false);
            int refused = 0;
            SharedRead result;
            // The lock is held to the end: the block is not let go of under a read.
            lock (_gate)
            {
                if (_reader == null || _readerName != name)
                {
                    _reader?.Dispose();
                    _reader = null;
                    _readerName = name;
                    _busyRun = 0;
                    if (name != null)
                    {
                        _reader = SharedSection.Open(name, out int error);
                        // Trace, on change only: a = which value, b = 0 opened, 2 not there, else the Windows error.
                        if (error != _lastOpen)
                        {
                            FreezeDiagnostics.Record(FreezeEvent.SharedOpen, _id, error);
                            if (error != 0 && error != SharedSection.NotFound) refused = error;
                        }
                        _lastOpen = error;
                    }
                }
                if (_reader == null) result = SharedRead.NoBlock;
                else
                {
                    value = _reader.Slot.Read(out bool busy);
                    _busyRun = busy ? _busyRun + 1 : 0;
                    result = value != null ? SharedRead.Value
                        : busy && _busyRun < BusyLimit ? SharedRead.Busy
                        : SharedRead.Empty;
                }
            }
            if (refused != 0) OpenRefused?.Invoke(_id, refused);
            if (result != SharedRead.Value) Note(result == SharedRead.NoBlock ? 1 : result == SharedRead.Busy ? 4 : 2);
            return result;
        }
        catch (Exception ex)
        {
            FreezeDiagnostics.Error(FreezeEvent.SharedRead, ex);
            value = null;
            return SharedRead.NoBlock;
        }
    }

    /// <summary>
    /// Trace, on change only: a = which value, b = 0 a value was read and used, 1 no block, 2 nothing
    /// in it, 3 what was in it is no use (not a publication, or too old) and the file is read instead,
    /// 4 the service was writing at that moment (what there was is kept; no file is read).
    /// </summary>
    public void Note(int outcome)
    {
        if (Interlocked.Exchange(ref _lastRead, outcome) != outcome) FreezeDiagnostics.Record(FreezeEvent.SharedRead, _id, outcome);
    }

    /// <summary>Tests: lets go of the blocks, as the end of the process does.</summary>
    internal void Close(bool writer = true, bool reader = true)
    {
        lock (_gate)
        {
            if (writer)
            {
                _writer?.Dispose();
                _writer = null;
                _writerName = null;
                _createFailed = 0;
            }
            if (reader)
            {
                _reader?.Dispose();
                _reader = null;
                _readerName = null;
                _busyRun = 0;
            }
            _lastRead = _lastOpen = _lastCreate = -1;
        }
    }
}
