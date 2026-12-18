using System;
using System.IO;
using AmpTray.Logging;
using Xunit;

namespace AmpTray.Tests;

public class EventLogDeleteTests
{
    private static string NewFolder() => Path.Combine(Path.GetTempPath(), "amptray-del-" + Guid.NewGuid().ToString("N"));

    private static void Remove(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void A_missing_file_counts_as_cleared()
    {
        string folder = NewFolder();
        try
        {
            Directory.CreateDirectory(folder);
            Assert.True(EventLog.TryDelete(Path.Combine(folder, "service.log")));
        }
        finally { Remove(folder); }
    }

    [Fact]
    public void A_missing_folder_counts_as_cleared()
    {
        string folder = NewFolder();
        try
        {
            Assert.True(EventLog.TryDelete(Path.Combine(folder, "service.log")));
            Assert.False(Directory.Exists(folder));
        }
        finally { Remove(folder); }
    }

    [Fact]
    public void An_existing_log_is_removed_and_the_next_write_starts_it_again()
    {
        string folder = NewFolder();
        try
        {
            string file = Path.Combine(folder, "service.log");
            var log = new EventLog(file);
            log.Write(LogLevel.Info, "service", "x", "one");
            log.Write(LogLevel.Info, "service", "x", "two");
            Assert.Equal(2, EventLog.Read(file).Count);

            Assert.True(EventLog.TryDelete(file));
            Assert.False(File.Exists(file));

            log.Write(LogLevel.Info, "service", "x", "three");
            var events = EventLog.Read(file);
            Assert.Single(events);
            Assert.Equal("three", events[0].Message);
        }
        finally { Remove(folder); }
    }
}
