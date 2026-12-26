using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using AmpTray.Logging;

namespace AmpTray.Service;

public sealed record FpsEntry(int Pid, string Name, double Fps);

/// <summary>
/// Present rates per process, published by the background service twice a second and read by the widget.
/// On Windows it goes through shared memory (<see cref="SharedPublication"/>): opening the file that
/// was used before can take as long as the system likes (a user's widget waited up to 84 s for it,
/// again and again under load). The file in the service folder remains for where there is no shared
/// memory: Linux, and a service that could not create the block. Reading the file may block, so the
/// widget reads on a background thread (<see cref="LatestValue{T}"/>), never on its UI thread.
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
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(this);
            if (SharedPublication.Fps.TryPublish(json)) return; // no file: nothing for anyone to wait on
            string tmp = FilePath + ".tmp";
            File.WriteAllBytes(tmp, json);
            PublishedFile.Replace(tmp, FilePath);
        }
        catch (Exception ex)
        {
            FreezeDiagnostics.Error(FreezeEvent.FpsPublish, ex);
            // Next tick writes again.
        }
    }

    private static FpsSnapshot? _lastShared; // the last one taken from shared memory

    /// <summary>What a snapshot must be to be shown: of now, and a short list of distinct processes.</summary>
    private bool Usable()
    {
        if (IsStale || Timestamp > DateTime.Now.AddSeconds(3)) return false; // from the future: the clock was set back
        if (Processes == null || Processes.Count > 64) return false;
        var seen = new HashSet<int>();
        foreach (var entry in Processes)
            if (entry == null || entry.Name == null || !double.IsFinite(entry.Fps) || !seen.Add(entry.Pid)) return false;
        return true;
    }

    /// <summary>
    /// Looks in shared memory. True when that settles it (<paramref name="snapshot"/> is the answer,
    /// which may be none); false when the file has to be read. Never blocks.
    /// </summary>
    private static bool FromMemory(out FpsSnapshot? snapshot)
    {
        snapshot = null;
        try
        {
            switch (SharedPublication.Fps.TryRead(out byte[]? bytes))
            {
                case SharedRead.Value:
                    FpsSnapshot? s = null;
                    try { s = JsonSerializer.Deserialize<FpsSnapshot>(bytes!); }
                    catch (JsonException) { }
                    if (s == null || !s.Usable())
                    {
                        Volatile.Write(ref _lastShared, null); // not to come back when the service is next caught writing
                        SharedPublication.Fps.Note(3); // the service stopped, or is an older one that writes the file
                        return false;
                    }
                    Volatile.Write(ref _lastShared, s);
                    SharedPublication.Fps.Note(0);
                    FreezeDiagnostics.Record(FreezeEvent.FpsResult, 5, (long)(DateTime.Now - s.Timestamp).TotalMilliseconds, s.Processes.Count);
                    snapshot = s;
                    return true;
                case SharedRead.Busy:
                    // The service is writing this very moment. What we had a moment ago stays, and no
                    // file is opened for it: that open is what can take a minute.
                    var last = Volatile.Read(ref _lastShared);
                    snapshot = last != null && last.Usable() ? last : null;
                    return true;
                default:
                    Volatile.Write(ref _lastShared, null); // cleared, or no block: what we had is over
                    return false;
            }
        }
        catch (Exception ex)
        {
            FreezeDiagnostics.Error(FreezeEvent.SharedRead, ex);
            return false;
        }
    }

    /// <summary>A snapshot is a few hundred bytes (eight processes at most); more than this is not one.</summary>
    internal const int MaxFileBytes = 256 * 1024;

    /// <summary>
    /// Reads the latest snapshot: from shared memory when a fresh one is there, else from the file; a
    /// file read that collides with the service replacing the file is retried. The file read may
    /// block for as long as the file system does: call it from a background thread.
    /// </summary>
    public static FpsSnapshot? TryRead()
    {
        // FpsResult a: 0 read from the file, 1 no file, 2 stale, 3 still unreadable after the retries,
        // 4 not a snapshot, 5 read from shared memory.
        if (FromMemory(out FpsSnapshot? shared)) return shared;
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
