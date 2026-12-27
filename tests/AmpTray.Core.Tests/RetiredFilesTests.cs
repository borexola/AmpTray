using System;
using System.IO;
using System.Threading.Tasks;
using AmpTray.Logging;
using Xunit;

namespace AmpTray.Tests;

public class RetiredFilesTests
{
    [Fact]
    public void The_trace_files_of_the_test_builds_are_removed_and_nothing_else()
    {
        using var dir = new TempDir();
        string folder = dir.File("data");
        Directory.CreateDirectory(Path.Combine(folder, "Logs"));
        foreach (string name in RetiredFiles.Names) File.WriteAllText(Path.Combine(folder, name), "x");
        string[] kept =
        {
            "service.json", "service.log", "fps.json", "freeze-diagnostics-widget.txt.bak",
            Path.Combine("Logs", "freeze-diagnostics.txt"),
        };
        foreach (string name in kept) File.WriteAllText(Path.Combine(folder, name), "x");

        RetiredFiles.Remove(folder);

        foreach (string name in RetiredFiles.Names) Assert.False(File.Exists(Path.Combine(folder, name)), name);
        foreach (string name in kept) Assert.True(File.Exists(Path.Combine(folder, name)), name);
    }

    [Fact]
    public void A_folder_that_is_not_there_or_has_none_of_them_is_no_error()
    {
        using var dir = new TempDir();
        RetiredFiles.Remove(dir.File("missing"));
        string empty = dir.File("empty");
        Directory.CreateDirectory(empty);
        RetiredFiles.Remove(empty);
        Assert.Empty(Directory.GetFileSystemEntries(empty));
    }

    [Fact]
    public void Nothing_is_deleted_through_a_relative_path_or_a_folder_that_is_a_link()
    {
        using var dir = new TempDir();
        string real = dir.File("real");
        Directory.CreateDirectory(real);
        string file = Path.Combine(real, RetiredFiles.Names[0]);
        File.WriteAllText(file, "x");

        // The same folder, named from the current directory (not possible across Windows drives).
        string relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), real);
        if (!Path.IsPathFullyQualified(relative))
        {
            Assert.True(Directory.Exists(relative));
            RetiredFiles.Remove(relative);
        }
        RetiredFiles.Remove("");
        Assert.True(File.Exists(file));

        string link = dir.File("link");
        try { Directory.CreateSymbolicLink(link, real); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; } // Windows without the right to make links
        RetiredFiles.Remove(link);
        Assert.True(File.Exists(file));

        RetiredFiles.Remove(real); // and through its own path it goes
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void A_file_that_cannot_be_deleted_is_left_and_the_others_still_go()
    {
        using var dir = new TempDir();
        string folder = dir.File("data");
        // A directory under the first name: deleting it as a file fails on every system.
        Directory.CreateDirectory(Path.Combine(folder, RetiredFiles.Names[0]));
        File.WriteAllText(Path.Combine(folder, RetiredFiles.Names[1]), "x");
        File.WriteAllText(Path.Combine(folder, RetiredFiles.Names[2]), "x");

        RetiredFiles.Remove(folder);

        Assert.True(Directory.Exists(Path.Combine(folder, RetiredFiles.Names[0])));
        Assert.False(File.Exists(Path.Combine(folder, RetiredFiles.Names[1])));
        Assert.False(File.Exists(Path.Combine(folder, RetiredFiles.Names[2])));
    }

    [Fact]
    public async Task Removing_later_does_the_same_without_the_caller_waiting_on_a_file()
    {
        using var dir = new TempDir();
        string folder = dir.File("data");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, RetiredFiles.Names[1]), "x");

        await RetiredFiles.RemoveLater(folder).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(File.Exists(Path.Combine(folder, RetiredFiles.Names[1])));
    }
}
