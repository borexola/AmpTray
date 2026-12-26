using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AmpTray.Psu;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

/// <summary>
/// The service's values handed to the widget through shared memory: the slot's rules (any system),
/// the named block (Windows), and the two publications that use it, with the file as the way back.
/// </summary>
public sealed unsafe class SharedMemoryTests : IDisposable
{
    private readonly byte* _block = (byte*)NativeMemory.AllocZeroed(SharedSlot.Size);
    private readonly TempDir _dir = new();
    /// <summary>Names of this test's own: never the installed service's.</summary>
    private readonly string _prefix = @"Local\AmpTrayTest-" + Guid.NewGuid().ToString("N") + ".";
    private readonly List<IDisposable> _open = new();
    private readonly Action<int, int>? _refused = SharedPublication.OpenRefused;

    public SharedMemoryTests() => ServiceSettings.FolderOverride = _dir.Path;

    public void Dispose()
    {
        SharedPublication.Fps.Close();
        SharedPublication.Psu.Close();
        SharedPublication.PrefixOverride = null;
        SharedPublication.OpenRefused = _refused;
        ServiceSettings.FolderOverride = null;
        foreach (var o in _open) o.Dispose();
        NativeMemory.Free(_block);
        _dir.Dispose();
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    private static string? Text(byte[]? bytes) => bytes == null ? null : Encoding.UTF8.GetString(bytes);

    /// <summary>Two slots over the same memory, as the two processes have.</summary>
    private (SharedSlot Writer, SharedSlot Reader) Pair() => (new SharedSlot(_block), new SharedSlot(_block));

    // ---- the slot

    [Fact]
    public void Nothing_is_read_before_anything_is_written()
    {
        Assert.Null(Pair().Reader.Read(out bool busy));
        Assert.False(busy);
    }

    [Fact]
    public void A_value_is_read_back_exactly_and_the_latest_one_wins()
    {
        var (writer, reader) = Pair();
        Assert.True(writer.Write(Bytes("first value, the longer one")));
        Assert.Equal("first value, the longer one", Text(reader.Read()));
        Assert.True(writer.Write(Bytes("second")));
        Assert.Equal("second", Text(reader.Read())); // nothing of the longer one left behind it
        Assert.Equal("second", Text(reader.Read())); // reading takes nothing away

        var largest = new byte[SharedSlot.MaxPayload];
        new Random(1).NextBytes(largest);
        Assert.True(writer.Write(largest));
        Assert.Equal(largest, reader.Read());
    }

    [Fact]
    public void A_value_that_does_not_fit_is_refused_and_the_one_before_stays()
    {
        var (writer, reader) = Pair();
        Assert.True(writer.Write(Bytes("kept")));
        Assert.False(writer.Write(new byte[SharedSlot.MaxPayload + 1]));
        Assert.False(writer.Write(ReadOnlySpan<byte>.Empty));
        Assert.Equal("kept", Text(reader.Read()));
    }

    [Fact]
    public void A_cleared_slot_reads_as_nothing_until_the_next_value()
    {
        var (writer, reader) = Pair();
        writer.Write(Bytes("old"));
        writer.Clear();
        Assert.Null(reader.Read());
        writer.Write(Bytes("new"));
        Assert.Equal("new", Text(reader.Read()));
    }

    [Fact]
    public void A_writer_that_stopped_half_way_reads_as_nothing_and_the_next_writer_recovers()
    {
        var (writer, reader) = Pair();
        writer.Write(Bytes("whole"));
        // The service ended between starting a value and finishing it: the sequence is left odd.
        *(long*)(_block + 8) += 1;
        Assert.Null(reader.Read(out bool busy)); // promptly: it does not wait for a writer that is gone
        Assert.True(busy);                       // and says that this is not "nothing there"
        Assert.Null(new SharedSlot(_block).Read(out busy));
        Assert.True(busy);
        Assert.True(new SharedSlot(_block).Write(Bytes("after the restart")));
        Assert.Equal("after the restart", Text(reader.Read()));
        Assert.Equal(0, *(long*)(_block + 8) & 1);
    }

    [Fact]
    public void Memory_that_is_not_a_slot_reads_as_nothing()
    {
        var reader = new SharedSlot(_block);
        new Span<byte>(_block, SharedSlot.Size).Fill(0xEE); // somebody else's block: an even "sequence", no magic
        Assert.Null(reader.Read());

        new Span<byte>(_block, SharedSlot.Size).Clear();
        new SharedSlot(_block).Write(Bytes("fine"));
        Assert.Equal("fine", Text(reader.Read()));
        foreach (int length in new[] { -1, 0, SharedSlot.MaxPayload + 1, int.MaxValue })
        {
            *(int*)(_block + 16) = length; // a length that cannot be
            Assert.Null(reader.Read());
        }
        *(int*)(_block + 16) = 4;
        *(int*)(_block + 4) = 99; // a layout from another version
        Assert.Null(reader.Read());
    }

    [Fact]
    public void A_reader_never_gets_a_value_that_is_half_one_and_half_the_next()
    {
        var (writer, reader) = Pair();
        using var stop = new ManualResetEventSlim(false);
        long written = 0;
        var writing = new Thread(() =>
        {
            var random = new Random(7);
            var buffer = new byte[SharedSlot.MaxPayload];
            for (int i = 1; !stop.IsSet; i++)
            {
                // Every value says how long it is and which one it is, and is that one's byte from
                // there on: a mix of two, or one value cut to another's length, would show.
                int length = random.Next(8, SharedSlot.MaxPayload + 1);
                BitConverter.TryWriteBytes(buffer.AsSpan(0, 4), length);
                BitConverter.TryWriteBytes(buffer.AsSpan(4, 4), i);
                buffer.AsSpan(8, length - 8).Fill((byte)i);
                writer.Write(buffer.AsSpan(0, length));
                Interlocked.Increment(ref written);
                Thread.Yield(); // a writer has pauses; one that never stops leaves no reader a chance
            }
        });
        writing.Start();
        int read = 0, busy = 0, last = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Until enough values were seen whole; the time limit only ends a run that sees none.
            while (read < 300 && clock.Elapsed < TimeSpan.FromSeconds(20))
            {
                long writtenBefore = Interlocked.Read(ref written); // before the look: the first value may land during it
                byte[]? value = reader.Read(out bool atWork);
                if (value == null)
                {
                    Assert.True(atWork || writtenBefore == 0, "nothing was read although a value was there");
                    busy++;
                    continue; // the writer was at work each time: allowed; a torn value is not
                }
                read++;
                Assert.Equal(value.Length, BitConverter.ToInt32(value, 0));
                int generation = BitConverter.ToInt32(value, 4);
                Assert.True(generation >= last, "an older value came after a newer one");
                last = generation;
                Assert.False(value.AsSpan(8).ContainsAnyExcept((byte)generation), "a value torn between two writes was handed out");
            }
        }
        finally
        {
            stop.Set();
            writing.Join();
        }
        Assert.True(read >= 300, $"read {read}, busy {busy}, written {Interlocked.Read(ref written)}");
    }

    [Theory]
    //          writer windows redirected service override              expected
    [InlineData(false, true,  false, false, null,             @"Global\AmpTray.")] // the widget reads the service's block
    [InlineData(true,  true,  false, true,  null,             @"Global\AmpTray.")] // the installed service writes it
    [InlineData(true,  true,  false, false, null,             null)]               // /monitor and everything else: the file
    [InlineData(true,  true,  true,  true,  null,             null)]               // a redirected folder: the file
    [InlineData(false, true,  true,  false, null,             null)]
    [InlineData(true,  false, false, true,  null,             null)]               // not Windows: the file
    [InlineData(false, false, false, false, null,             null)]
    [InlineData(true,  true,  true,  false, @"Local\Test.",   @"Local\Test.")]     // a test's own names
    [InlineData(false, false, false, false, "",               null)]               // a test switching it off
    public void Only_the_installed_service_writes_shared_memory_and_nothing_redirected_meets_it(
        bool writer, bool windows, bool redirected, bool service, string? overridden, string? expected)
    {
        Assert.Equal(expected, SharedPublication.PrefixFor(writer, windows, redirected, service, overridden));
    }

    // ---- the named block (Windows)

    private SharedSection Created(string name, out int error)
    {
        var section = SharedSection.Create(name, out error);
        Assert.True(section != null, "could not create the block: error " + error);
        _open.Add(section!);
        return section!;
    }

    [Fact]
    public void The_reader_opens_the_block_the_writer_made_and_reads_its_value()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Null(SharedSection.Create(_prefix + "a", out _)); // elsewhere there is none, and the file is used
            Assert.Null(SharedSection.Open(_prefix + "a", out _));
            return;
        }
        Assert.Null(SharedSection.Open(_prefix + "a", out int absent));
        Assert.Equal(SharedSection.NotFound, absent);

        var writer = Created(_prefix + "a", out int created);
        Assert.Equal(0, created);
        using var reader = SharedSection.Open(_prefix + "a", out int opened);
        Assert.NotNull(reader);
        Assert.Equal(0, opened);
        Assert.Null(reader!.Slot.Read());
        writer.Slot.Write(Bytes("across the mapping"));
        Assert.Equal("across the mapping", Text(reader.Slot.Read()));
    }

    [Fact]
    public void A_restarted_writer_takes_over_the_block_a_reader_kept_open()
    {
        if (!OperatingSystem.IsWindows()) return;
        var first = SharedSection.Create(_prefix + "b", out _)!;
        first.Slot.Write(Bytes("before"));
        using var reader = SharedSection.Open(_prefix + "b", out _)!;
        first.Dispose(); // the service stops; the widget still has the block

        Assert.Equal("before", Text(reader.Slot.Read()));
        var second = Created(_prefix + "b", out int error);
        Assert.Equal(SharedSection.AlreadyExists, error);
        Assert.Equal("before", Text(reader.Slot.Read())); // taking it over changes nothing by itself
        second.Slot.Write(Bytes("after"));
        Assert.Equal("after", Text(reader.Slot.Read())); // and the widget need not open anything again
    }

    [Fact]
    public void The_block_is_gone_when_nobody_has_it_open()
    {
        if (!OperatingSystem.IsWindows()) return;
        var writer = SharedSection.Create(_prefix + "c", out _)!;
        writer.Slot.Write(Bytes("x"));
        writer.Dispose();
        Assert.Null(SharedSection.Open(_prefix + "c", out int error));
        Assert.Equal(SharedSection.NotFound, error);
    }

    // What the widget is: signed in, not an administrator. The block must open for reading and must not for writing.

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes { public IntPtr Sid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)] private static extern int OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)] private static extern int CreateWellKnownSid(int type, IntPtr domain, IntPtr sid, ref uint size);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int CreateRestrictedToken(IntPtr token, uint flags, uint disableCount, SidAndAttributes* disable,
        uint deleteCount, IntPtr delete, uint restrictCount, IntPtr restrict, out IntPtr restricted);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern int ImpersonateLoggedOnUser(IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern int RevertToSelf();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenFileMappingW(uint access, int inherit, string name);

    [Fact]
    public void A_signed_in_user_who_is_no_administrator_may_read_the_block_and_may_not_write_it()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        bool system = identity.IsSystem;
        Created(_prefix + "d", out _).Slot.Write(Bytes("for everyone to read"));

        // This process's token with the Administrators group switched to "deny only" and every
        // privilege dropped: what an ordinary signed-in user's widget has.
        const uint Duplicate = 0x0002, Query = 0x0008, AssignPrimary = 0x0001, DisableMaxPrivilege = 0x1;
        const int BuiltinAdministrators = 26;
        Assert.NotEqual(0, OpenProcessToken(GetCurrentProcess(), Duplicate | Query | AssignPrimary, out IntPtr token));
        uint size = 68;
        IntPtr sid = Marshal.AllocHGlobal((int)size);
        IntPtr restricted = IntPtr.Zero;
        try
        {
            Assert.NotEqual(0, CreateWellKnownSid(BuiltinAdministrators, IntPtr.Zero, sid, ref size));
            var disable = new SidAndAttributes { Sid = sid, Attributes = 0 };
            Assert.NotEqual(0, CreateRestrictedToken(token, DisableMaxPrivilege, 1, &disable, 0, IntPtr.Zero, 0, IntPtr.Zero, out restricted));

            IntPtr forReading = IntPtr.Zero, forWriting = IntPtr.Zero;
            int readError = 0, writeError = 0;
            string? read = null;
            // On a thread of its own, so that no other test ever runs as this user.
            var asUser = new Thread(() =>
            {
                if (ImpersonateLoggedOnUser(restricted) == 0) { readError = -Marshal.GetLastPInvokeError(); return; }
                try
                {
                    forReading = OpenFileMappingW(0x0004, 0, _prefix + "d");
                    readError = Marshal.GetLastPInvokeError();
                    forWriting = OpenFileMappingW(0x0002, 0, _prefix + "d");
                    writeError = Marshal.GetLastPInvokeError();
                    using var mine = SharedSection.Open(_prefix + "d", out _);
                    read = Text(mine?.Slot.Read());
                }
                finally { RevertToSelf(); }
            });
            asUser.Start();
            asUser.Join();
            if (forReading != IntPtr.Zero) CloseHandle(forReading);
            if (forWriting != IntPtr.Zero) CloseHandle(forWriting);

            Assert.True(forReading != IntPtr.Zero, "an ordinary user could not open the block for reading: error " + readError);
            Assert.Equal("for everyone to read", read);
            // The system account itself is allowed everything, whatever groups are switched off.
            if (!system)
            {
                Assert.True(forWriting == IntPtr.Zero, "an ordinary user could open the block for writing");
                Assert.Equal(5, writeError); // access denied
            }
        }
        finally
        {
            if (restricted != IntPtr.Zero) CloseHandle(restricted);
            CloseHandle(token);
            Marshal.FreeHGlobal(sid);
        }
    }

    // ---- the two publications

    private static FpsSnapshot Snapshot(string name, double ageSeconds = 0) =>
        new() { Timestamp = DateTime.Now.AddSeconds(-ageSeconds), Processes = new List<FpsEntry> { new(1, name, 60) } };

    private static string? Shown(FpsSnapshot? snapshot) => snapshot?.Processes.Single().Name;

    [Fact]
    public void Fps_goes_through_memory_where_there_is_any_and_then_no_file_is_written()
    {
        SharedPublication.PrefixOverride = _prefix;
        Assert.Null(FpsSnapshot.TryRead()); // nothing published yet: no block, no file

        Snapshot("game").TrySave();
        Assert.Equal("game", Shown(FpsSnapshot.TryRead()));
        // On Windows the value never touched the folder; elsewhere the file is the only way.
        Assert.Equal(!OperatingSystem.IsWindows(), File.Exists(FpsSnapshot.FilePath));
        Assert.False(File.Exists(FpsSnapshot.FilePath + ".tmp"));

        Snapshot("next").TrySave();
        Assert.Equal("next", Shown(FpsSnapshot.TryRead()));
    }

    [Fact]
    public void A_widget_started_before_the_service_finds_the_block_once_it_is_there()
    {
        SharedPublication.PrefixOverride = _prefix;
        for (int i = 0; i < 3; i++) Assert.Null(FpsSnapshot.TryRead());
        Snapshot("late").TrySave();
        Assert.Equal("late", Shown(FpsSnapshot.TryRead()));
    }

    [Fact]
    public void A_redirected_service_folder_keeps_to_its_files()
    {
        // Tests and rigs point the service folder elsewhere: they must never meet the installed
        // service's block, whatever the system.
        Assert.Null(SharedPublication.PrefixOverride);
        Snapshot("in the file").TrySave();
        Assert.True(File.Exists(FpsSnapshot.FilePath));
        Assert.Equal("in the file", Shown(FpsSnapshot.TryRead()));
    }

    [Fact]
    public void When_memory_holds_nothing_current_the_file_is_read_as_before()
    {
        // An older service, or one that may not create the block, writes the file.
        SharedPublication.PrefixOverride = "";
        Snapshot("from the file").TrySave();
        Assert.True(File.Exists(FpsSnapshot.FilePath));

        SharedPublication.PrefixOverride = _prefix;
        Assert.Equal("from the file", Shown(FpsSnapshot.TryRead())); // no block at all
        if (!OperatingSystem.IsWindows()) return;

        Assert.True(SharedPublication.Fps.TryPublish(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Snapshot("stale", ageSeconds: 30))));
        Assert.Equal("from the file", Shown(FpsSnapshot.TryRead())); // a block whose value is too old
        string now = DateTime.Now.ToString("O"), later = DateTime.Now.AddMinutes(5).ToString("O");
        foreach (string unusable in new[]
        {
            "{ not json",
            "null",
            $"{{\"Timestamp\":\"{now}\",\"Processes\":null}}",
            $"{{\"Timestamp\":\"{now}\",\"Processes\":[null]}}",
            $"{{\"Timestamp\":\"{now}\",\"Processes\":[{{\"Pid\":1,\"Name\":null,\"Fps\":60}}]}}",
            $"{{\"Timestamp\":\"{now}\",\"Processes\":[{{\"Pid\":1,\"Name\":\"a\",\"Fps\":60}},{{\"Pid\":1,\"Name\":\"b\",\"Fps\":30}}]}}",
            $"{{\"Timestamp\":\"{later}\",\"Processes\":[{{\"Pid\":1,\"Name\":\"from the future\",\"Fps\":60}}]}}",
        })
        {
            Assert.True(SharedPublication.Fps.TryPublish(Bytes(unusable)));
            Assert.Equal("from the file", Shown(FpsSnapshot.TryRead())); // a block with something else in it
        }
        Snapshot("current").TrySave();
        Assert.Equal("current", Shown(FpsSnapshot.TryRead()));       // and memory again as soon as it is current
    }

    private static MsiPsuSettings Options() => new() { Enabled = true, AcceptedNotice = MsiPsuSettings.CurrentConsent, DeviceId = "fixture" };

    [Fact]
    public void The_psu_readings_go_through_memory_where_there_is_any_and_are_judged_as_before()
    {
        SharedPublication.PrefixOverride = _prefix;
        var settings = Options();
        var cfg = new ServiceSettings { MsiPsu = settings.ForService() };
        Assert.Null(MsiPsuServiceFeed.Load());

        var now = DateTime.Now;
        MsiPsuServiceFeed.Publish(new(true, MsiPsuProtectionTests.Sample(now), ""), cfg);
        Assert.Equal(!OperatingSystem.IsWindows(), File.Exists(MsiPsuServiceFeed.FilePath));
        var loaded = MsiPsuServiceFeed.Load();
        Assert.NotNull(loaded);
        Assert.Equal(5, MsiPsuServiceFeed.Evaluate(loaded, settings, cfg.Shutdown, cfg.PollMs, DateTime.Now).Sample!.Connector1DeltaA);
        // Age is still judged each time it is shown: a publication that stops being renewed runs out.
        Assert.Null(MsiPsuServiceFeed.Evaluate(loaded, settings, cfg.Shutdown, cfg.PollMs, now.AddSeconds(6)).Sample);

        MsiPsuServiceFeed.Publish(new(true, null, "Unavailable"), cfg);
        Assert.Equal("Unavailable", MsiPsuServiceFeed.Read(settings, cfg.Shutdown, cfg.PollMs, DateTime.Now).Status);

        MsiPsuServiceFeed.Clear(); // the service stops monitoring
        Assert.Null(MsiPsuServiceFeed.Load());
        Assert.False(File.Exists(MsiPsuServiceFeed.FilePath));
    }

    /// <summary>The block as a third party sees it, for a test to put it in a state the product never leaves it in.</summary>
    private static System.IO.MemoryMappedFiles.MemoryMappedViewAccessor Raw(string name, out IDisposable map)
    {
        Assert.True(OperatingSystem.IsWindows());
#pragma warning disable CA1416 // Windows only, checked above
        var mapped = System.IO.MemoryMappedFiles.MemoryMappedFile.OpenExisting(name, System.IO.MemoryMappedFiles.MemoryMappedFileRights.ReadWrite);
#pragma warning restore CA1416
        map = mapped;
        return mapped.CreateViewAccessor(0, SharedSlot.Size);
    }

    [Fact]
    public void While_the_service_is_writing_the_value_from_a_moment_ago_stays_and_no_file_is_read()
    {
        if (!OperatingSystem.IsWindows()) return;
        // A file that must not be looked at: opening it is what took a user's widget up to 48 s.
        SharedPublication.PrefixOverride = "";
        Snapshot("from the file").TrySave();
        SharedPublication.PrefixOverride = _prefix;
        Snapshot("from memory").TrySave();
        Assert.Equal("from memory", Shown(FpsSnapshot.TryRead()));

        using var view = Raw(_prefix + "fps.v1", out IDisposable map);
        using (map)
        {
            view.Write(8, view.ReadInt64(8) + 1); // the sequence is odd: a value is being written
            for (int i = 1; i < SharedPublication.BusyLimit; i++)
                Assert.Equal("from memory", Shown(FpsSnapshot.TryRead())); // not "from the file"
            // A writer that stays "at work" this long is not writing, it is gone: then the file after all.
            Assert.Equal("from the file", Shown(FpsSnapshot.TryRead()));
            view.Write(8, view.ReadInt64(8) + 1);
            Assert.Equal("from memory", Shown(FpsSnapshot.TryRead())); // whole again

            // A value the service took away does not come back when the service is next caught writing.
            SharedPublication.Fps.Clear();
            Assert.Equal("from the file", Shown(FpsSnapshot.TryRead()));
            view.Write(8, view.ReadInt64(8) + 1);
            Assert.Null(FpsSnapshot.TryRead()); // neither the cleared value nor a file opened for it
            view.Write(8, view.ReadInt64(8) + 1);
        }
    }

    [Fact]
    public void A_block_that_is_there_but_cannot_be_used_is_reported_once_and_the_file_is_read()
    {
        if (!OperatingSystem.IsWindows()) return;
        var refusals = new List<(int Which, int Error)>();
        SharedPublication.OpenRefused = (which, error) => refusals.Add((which, error));
        SharedPublication.PrefixOverride = _prefix;
        // Somebody else's block under our name, too small to be ours.
#pragma warning disable CA1416 // Windows only, checked above
        using var foreign = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(_prefix + "fps.v1", 4096);
#pragma warning restore CA1416

        Snapshot("through the file").TrySave(); // the publisher cannot use it either, and writes the file
        Assert.True(File.Exists(FpsSnapshot.FilePath));
        for (int i = 0; i < 3; i++) Assert.Equal("through the file", Shown(FpsSnapshot.TryRead()));
        var refusal = Assert.Single(refusals); // said once, not on every read
        Assert.Equal(1, refusal.Which);
        Assert.NotEqual(0, refusal.Error);
        Assert.NotEqual(SharedSection.NotFound, refusal.Error);
    }

    [Fact]
    public void Letting_go_of_the_block_while_it_is_read_and_written_harms_nobody()
    {
        if (!OperatingSystem.IsWindows()) return;
        SharedPublication.PrefixOverride = _prefix;
        using var stop = new ManualResetEventSlim(false);
        int read = 0, failed = 0;
        var readers = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
        {
            while (!stop.IsSet)
            {
                try { if (FpsSnapshot.TryRead() != null) Interlocked.Increment(ref read); }
                catch { Interlocked.Increment(ref failed); }
            }
        })).ToList();
        readers.ForEach(t => t.Start());
        // The readers are reading values before the block is taken from under them.
        Snapshot("p").TrySave();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref read) > 0, TimeSpan.FromSeconds(10)), "no reader got a value");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int closes = 0;
        while (clock.ElapsedMilliseconds < 1000)
        {
            Snapshot("p").TrySave();
            SharedPublication.Fps.Close(writer: closes % 2 == 0, reader: true); // unmapped under their feet
            closes++;
        }
        stop.Set();
        readers.ForEach(t => t.Join());
        Assert.Equal(0, Volatile.Read(ref failed));
        Assert.True(closes > 50, "closes: " + closes);
    }

    [Fact]
    public void Reading_and_publishing_go_on_side_by_side_without_either_holding_the_other_up()
    {
        if (!OperatingSystem.IsWindows()) return;
        SharedPublication.PrefixOverride = _prefix;
        using var stop = new ManualResetEventSlim(false);
        int published = 0;
        long slowestPublish = 0;
        var service = new Thread(() =>
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; !stop.IsSet; i++)
            {
                long before = timer.ElapsedMilliseconds;
                Snapshot("p" + i).TrySave();
                slowestPublish = Math.Max(slowestPublish, timer.ElapsedMilliseconds - before);
                Interlocked.Increment(ref published);
            }
        });
        service.Start();
        int read = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long slowestRead = 0;
        try
        {
            while (clock.ElapsedMilliseconds < 1000)
            {
                long before = clock.ElapsedMilliseconds;
                if (FpsSnapshot.TryRead() != null) read++;
                slowestRead = Math.Max(slowestRead, clock.ElapsedMilliseconds - before);
            }
        }
        finally
        {
            stop.Set();
            service.Join();
        }
        Assert.True(read > 50 && Volatile.Read(ref published) > 50, $"read {read}, published {published}");
        Assert.True(slowestRead < 500, "a read took " + slowestRead + " ms");
        Assert.True(slowestPublish < 500, "a publication took " + slowestPublish + " ms");
        Assert.False(File.Exists(FpsSnapshot.FilePath));
    }
}
