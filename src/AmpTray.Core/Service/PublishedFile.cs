using System;
using System.IO;
using AmpTray.Logging;

namespace AmpTray.Service;

/// <summary>
/// Puts a freshly written file in the place of the one the other process reads (fps.json, psu.json).
/// </summary>
internal static class PublishedFile
{
    /// <summary>
    /// Opens a published file for reading the way that lets its publisher go on replacing it: shared
    /// for deleting as well. Without that, <see cref="Replace"/> fails for as long as this handle is open.
    /// </summary>
    public static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>
    /// Moves <paramref name="tmp"/> over <paramref name="path"/>. On Windows that move is refused
    /// ("access denied") for as long as anyone has the old file open, whatever they share; a reader
    /// that shares for deleting (ours do) still lets the file be replaced, which is tried next.
    /// Measured on Windows build 26100, NTFS, 2026-12-25. Elsewhere the move replaces an open file.
    /// Throws what the last attempt threw; the caller publishes again on its next turn anyway.
    /// </summary>
    public static void Replace(string tmp, string path)
    {
        try
        {
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception moved) when (OperatingSystem.IsWindows() && moved is UnauthorizedAccessException or IOException)
        {
            // Trace: a = why the move failed, b = 0 when the replace worked, else why it failed too.
            try
            {
                File.Replace(tmp, path, null);
                FreezeDiagnostics.Record(FreezeEvent.PublishFallback, moved.HResult, 0);
            }
            catch (Exception replaced)
            {
                FreezeDiagnostics.Record(FreezeEvent.PublishFallback, moved.HResult, replaced.HResult);
                throw;
            }
        }
    }
}
