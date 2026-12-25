using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using AmpTray.Service;
using AmpTray.Logging;

namespace AmpTray.Psu;

/// <summary>Local service-to-widget telemetry. The service is the sole PSU reader while running.</summary>
public sealed class MsiPsuServiceFeed
{
    public DateTime Published { get; set; }
    public string Configuration { get; set; } = "";
    public DateTime SampleTime { get; set; }
    public double[]? Values { get; set; }
    public string Status { get; set; } = "";
    public static string FilePath => Path.Combine(ServiceSettings.Folder, "psu.json");

    public static string ConfigurationKey(MsiPsuSettings settings, ShutdownSettings shutdown, int pollMs) =>
        JsonSerializer.Serialize(new
        {
            Monitoring = settings.Enabled, settings.AcceptedNotice, settings.DeviceId, settings.ShutdownRules,
            Armed = shutdown.Enabled, shutdown.CountdownSeconds, PollMs = pollMs,
        });

    public static void Publish(MsiPsuState state, ServiceSettings config)
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.FeedPublish, state.Sample == null ? 0 : 1);
        try
        {
            var feed = new MsiPsuServiceFeed
            {
                Published = DateTime.Now, Configuration = ConfigurationKey(config.MsiPsu.ToSettings(), config.Shutdown, config.PollMs),
                SampleTime = state.Sample?.Timestamp ?? default, Values = state.Sample?.Values(), Status = state.Status,
            };
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(feed));
            PublishedFile.Replace(tmp, FilePath);
        }
        catch (Exception ex)
        {
            FreezeDiagnostics.Error(FreezeEvent.FeedPublish, ex);
            /* The widget displays unavailable; a file error must not stop background protection. */
        }
    }

    /// <summary>A publication is about a kilobyte; more than this is not one.</summary>
    internal const int MaxFileBytes = 256 * 1024;

    /// <summary>
    /// The file's content, or null when it is missing, unreadable or not a publication. This is the
    /// part that can block for as long as the file system does: the widget calls it from a background
    /// thread (<see cref="LatestValue{T}"/>) and judges the result with <see cref="Evaluate"/> on its own.
    /// </summary>
    public static MsiPsuServiceFeed? Load()
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.FeedRead);
        try
        {
            // Shared for deleting too: with that, the service can still replace the file while this
            // handle is open (PublishedFile.Replace). A reader that shared for reading only cost the
            // service that publication ("access denied" in a user's trace).
            FileStream file;
            using (FreezeDiagnostics.Measure(FreezeEvent.FeedOpen))
                file = PublishedFile.OpenRead(FilePath);
            using (file)
            using (FreezeDiagnostics.Measure(FreezeEvent.FeedParse))
                return file.Length > MaxFileBytes ? null : JsonSerializer.Deserialize<MsiPsuServiceFeed>(file);
        }
        catch (Exception ex)
        {
            FreezeDiagnostics.Error(FreezeEvent.FeedRead, ex);
            return null;
        }
    }

    /// <summary>Reads and judges in one call, on the caller's thread. Not for a UI thread.</summary>
    public static MsiPsuState Read(MsiPsuSettings settings, ShutdownSettings shutdown, int pollMs, DateTime now) =>
        settings.CanMonitor ? Evaluate(Load(), settings, shutdown, pollMs, now) : new(false, null, "");

    /// <summary>
    /// What a loaded publication means at <paramref name="now"/> for these settings. No I/O. Age is judged
    /// here, each time it is shown, so a publication that stopped being refreshed (service gone, or the
    /// read of it stuck) turns into "waiting" and then into no sample by itself.
    /// </summary>
    public static MsiPsuState Evaluate(MsiPsuServiceFeed? feed, MsiPsuSettings settings, ShutdownSettings shutdown, int pollMs, DateTime now)
    {
        const string waiting = "Waiting for background PSU monitoring. Install the matching beta service and check Settings → Logs.";
        if (!settings.CanMonitor) return new(false, null, "");
        try
        {
            if (feed == null || feed.Configuration != ConfigurationKey(settings, shutdown, pollMs)
                || now < feed.Published || now - feed.Published > TimeSpan.FromSeconds(5))
            {
                FreezeDiagnostics.Record(FreezeEvent.FeedResult, 1); // missing/mismatched/expired publication
                return new(true, null, waiting);
            }
            if (feed.Values == null)
            {
                FreezeDiagnostics.Record(FreezeEvent.FeedResult, 2); // worker has no sample
                return new(true, null, feed.Status);
            }
            double[] values = feed.Values;
            if (values.Length != 22 || values.Where((v, i) => !double.IsFinite(v) || v < 0 || v > MsiPsuProtocol.Maximum(i)).Any()
                || (values[19] == 0 && values[20] == 0 && values[21] == 0) || feed.SampleTime > feed.Published
                || now < feed.SampleTime || now - feed.SampleTime > TimeSpan.FromSeconds(Math.Max(10, pollMs * 4 / 1000.0)))
            {
                FreezeDiagnostics.Record(FreezeEvent.FeedResult, 3); // sample invalid/stale
                return new(true, null, "PSU readings are unavailable or stale.");
            }
            FreezeDiagnostics.Record(FreezeEvent.FeedResult, 0, (long)(now - feed.SampleTime).TotalMilliseconds,
                (long)(now - feed.Published).TotalMilliseconds);
            return new(true, new MsiPsuSnapshot(feed.SampleTime, values), "");
        }
        catch (Exception ex)
        {
            FreezeDiagnostics.Error(FreezeEvent.FeedRead, ex);
            return new(true, null, waiting);
        }
    }

    public static void Clear()
    {
        try { File.Delete(FilePath); } catch { }
    }
}
