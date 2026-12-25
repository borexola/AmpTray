using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using AmpTray.Logging;

namespace AmpTray.Service;

public sealed record FpsEntry(int Pid, string Name, double Fps);

/// <summary>
/// Present rates per process, written by the background service twice a second and read by the widget.
/// A plain file in ProgramData keeps it simple across the session boundary (service runs in session 0).
/// Reading it can take as long as the system likes (a user's widget once waited 42 s and 84 s in it):
/// the widget reads it on a background thread (<see cref="LatestValue{T}"/>), never on its UI thread.
/// </summary>
public sealed class FpsSnapshot
{
    public DateTime Timestamp { get; set; }
    public List<FpsEntry> Processes { get; set; } = new();

    public static string FilePath => Path.Combine(ServiceSettings.Folder, "fps.json");

    public bool IsStale => (DateTime.Now - Timestamp).TotalSeconds > 3;

    public void TrySave()
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.FpsPublish, Processes.Count);
        try
        {
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this));
            PublishedFile.Replace(tmp, FilePath);
        }
        catch (Exception ex)
        {
            FreezeDiagnostics.Error(FreezeEvent.FpsPublish, ex);
            // Next tick writes again.
        }
    }

    /// <summary>A snapshot is a few hundred bytes (eight processes at most); more than this is not one.</summary>
    internal const int MaxFileBytes = 256 * 1024;

    /// <summary>
    /// Reads the latest snapshot; a read that collides with the service replacing the file is retried.
    /// May block for as long as the file system does: call it from a background thread.
    /// </summary>
    public static FpsSnapshot? TryRead()
    {
        // FpsResult a: 0 read, 1 no file, 2 stale, 3 still unreadable after the retries, 4 not a snapshot.
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.FpsRead);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                FileStream fs;
                using (FreezeDiagnostics.Measure(FreezeEvent.FpsOpen, attempt))
                    fs = PublishedFile.OpenRead(FilePath);
                FpsSnapshot? s;
                using (fs)
                using (FreezeDiagnostics.Measure(FreezeEvent.FpsParse, attempt))
                    s = fs.Length > MaxFileBytes ? null : JsonSerializer.Deserialize<FpsSnapshot>(fs);
                if (s == null)
                {
                    FreezeDiagnostics.Record(FreezeEvent.FpsResult, 4);
                    return null;
                }
                long age = (long)(DateTime.Now - s.Timestamp).TotalMilliseconds;
                FreezeDiagnostics.Record(FreezeEvent.FpsResult, s.IsStale ? 2 : 0, age, s.Processes.Count);
                return s.IsStale ? null : s;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // No service, or it has published nothing yet. Not worth a retry.
                FreezeDiagnostics.Record(FreezeEvent.FpsResult, 1);
                return null;
            }
            catch (IOException ex)
            {
                FreezeDiagnostics.Error(FreezeEvent.FpsRead, ex);
                System.Threading.Thread.Sleep(15);
            }
            catch (Exception ex)
            {
                FreezeDiagnostics.Error(FreezeEvent.FpsRead, ex);
                FreezeDiagnostics.Record(FreezeEvent.FpsResult, 4);
                return null;
            }
        }
        FreezeDiagnostics.Record(FreezeEvent.FpsResult, 3);
        return null;
    }
}
