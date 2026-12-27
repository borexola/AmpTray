using System;
using System.IO;
using System.Threading.Tasks;

namespace AmpTray.Logging;

/// <summary>
/// Files that test builds of 0.0.22 wrote beside the service's settings while a widget freeze was
/// looked into (up to 5 MB together). Nothing writes them any more; they are removed when found.
/// </summary>
public static class RetiredFiles
{
    internal static readonly string[] Names =
    {
        "freeze-diagnostics.txt", "freeze-diagnostics-widget.txt", "freeze-diagnostics-service.txt",
    };

    /// <summary>
    /// Removes them from <paramref name="folder"/> on a background thread: deleting can wait on the
    /// file system, and neither the widget nor the service waits for this. Never throws.
    /// </summary>
    public static Task RemoveLater(string folder) => Task.Run(() => Remove(folder));

    /// <summary>
    /// Only these names, only in this folder. One that cannot be deleted (held open by an older copy
    /// still running, or not ours to delete) is left for the next start. Nothing is deleted through a
    /// path that is not a full one (it would be looked up from wherever the process was started), nor
    /// through a folder that is a link to somewhere else.
    /// </summary>
    internal static void Remove(string folder)
    {
        try
        {
            if (!Path.IsPathFullyQualified(folder)) return;
            var info = new DirectoryInfo(folder);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return;
        }
        catch { return; }
        foreach (string name in Names)
        {
            try { File.Delete(Path.Combine(folder, name)); } // no error when it is not there
            catch { }
        }
    }
}
