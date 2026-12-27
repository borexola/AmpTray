using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AmpTray.Psu;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

public sealed class MsiPsuProtectionTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0);
    internal static MsiPsuSnapshot Sample(DateTime at, double delta = 5) => new(at, new double[]
    {
        20, 1, 1, 1, 1, 1, 1, 1, 1 + delta, 0, 0, 0, 0, 0, 0,
        500, 92, 35, 800, 12, 5, 3.3,
    });
    private static MsiPsuSettings Options() => new()
    {
        Enabled = true, AcceptedNotice = MsiPsuSettings.CurrentConsent, DeviceId = "fixture",
        ShutdownRules = new() { new() { Id = "delta", Reading = AlertReading.PsuDelta1, Value = 4, Seconds = 10 } },
        Alerts = new() { new() { Id = "alarm", Reading = AlertReading.PsuDelta1, Value = 4, Seconds = 0 } },
    };

    [Fact]
    public void DeltaUsesAllSixPinsSeparatelyIncludingZeros()
    {
        var sample = Sample(Start);
        Assert.Equal(5, sample.Connector1DeltaA);
        Assert.Equal(0, sample.Connector2DeltaA);
        Assert.Equal(6, AlertReading.Find(AlertReading.PsuCurrent1)!.PsuValue(sample));
        Assert.Equal(0, AlertReading.Find(AlertReading.PsuCurrent2)!.PsuValue(sample));
        Assert.Equal(12, AlertReading.Find(AlertReading.Psu12V)!.PsuValue(sample));
        Assert.Equal(35, AlertReading.Find(AlertReading.PsuTemp)!.PsuValue(sample));
        Assert.All(AlertReading.PsuReadings, r => Assert.Null(r.PsuValue(null)));
        Assert.DoesNotContain(AlertReading.All, r => r.Psu);
    }

    [Fact]
    public void ShutdownNeedsTimeAndFreshConfirmationNotRepeatedGpuOrUiTicks()
    {
        var rules = new MsiPsuProtection();
        var cfg = Options();
        var first = Sample(Start);
        Assert.Null(rules.EvaluateShutdown(first, Start, cfg, true).Triggered);
        Assert.Null(rules.EvaluateShutdown(first, Start.AddSeconds(10), cfg, true).Triggered);
        Assert.NotNull(rules.EvaluateShutdown(Sample(Start.AddSeconds(10)), Start.AddSeconds(10), cfg, true).Triggered);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("disarmed")]
    [InlineData("disabled")]
    [InlineData("consent")]
    [InlineData("clock")]
    public void InvalidSourceOrPermissionCancelsPendingAndRequiresANewHold(string kind)
    {
        var rules = new MsiPsuProtection();
        var cfg = Options();
        rules.EvaluateShutdown(Sample(Start), Start, cfg, true);
        MsiPsuSnapshot? next = Sample(Start.AddSeconds(5));
        var now = Start.AddSeconds(5);
        if (kind == "missing") next = null;
        if (kind == "stale") { next = Sample(Start); now = Start.AddSeconds(11); }
        if (kind == "disabled") cfg.Enabled = false;
        if (kind == "consent") cfg.AcceptedNotice = 1;
        if (kind == "clock") now = Start.AddSeconds(-1);
        Assert.Empty(rules.EvaluateShutdown(next, now, cfg, kind != "disarmed").Pending);
        cfg = Options();
        var resumed = Start.AddSeconds(20);
        Assert.Null(rules.EvaluateShutdown(Sample(resumed), resumed, cfg, true).Triggered);
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(rules.EvaluateShutdown(Sample(resumed), resumed, cfg, true).Pending).Remaining);
    }

    [Fact]
    public void EditsHaveANewPendingIdentityAndRemovedRulesDisappear()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        string old = Assert.Single(monitor.EvaluateShutdown(Sample(Start), Start, cfg, true).Pending).Card;
        cfg.ShutdownRules[0].Value = 3;
        var next = Assert.Single(monitor.EvaluateShutdown(Sample(Start.AddSeconds(9)), Start.AddSeconds(9), cfg, true).Pending);
        Assert.NotEqual(old, next.Card);
        Assert.Equal(TimeSpan.FromSeconds(10), next.Remaining);
        cfg.ShutdownRules.Clear();
        Assert.Empty(monitor.EvaluateShutdown(Sample(Start.AddSeconds(10)), Start.AddSeconds(10), cfg, true).Pending);
    }

    [Fact]
    public void CancelSuppressesOnlyActiveRuleUntilClearGraceThenRearms()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        var p = Assert.Single(monitor.EvaluateShutdown(Sample(Start), Start, cfg, true).Pending);
        monitor.Suppress(p.Card);
        Assert.Empty(monitor.EvaluateShutdown(Sample(Start.AddSeconds(1)), Start.AddSeconds(1), cfg, true).Pending);
        Assert.Empty(monitor.EvaluateShutdown(Sample(Start.AddSeconds(9), 0), Start.AddSeconds(9), cfg, true).Pending);
        Assert.Empty(monitor.EvaluateShutdown(Sample(Start.AddSeconds(12), 0), Start.AddSeconds(12), cfg, true).Pending);
        var next = Assert.Single(monitor.EvaluateShutdown(Sample(Start.AddSeconds(13)), Start.AddSeconds(13), cfg, true).Pending);
        Assert.Equal(TimeSpan.FromSeconds(10), next.Remaining);
    }

    [Fact]
    public void ACancelledRuleStaysCancelledThroughALossOfReadingsUntilItIsSeenClear()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        ShutdownEvaluation At(double seconds, double? delta) =>
            monitor.EvaluateShutdown(delta is double d ? Sample(Start.AddSeconds(seconds), d) : null, Start.AddSeconds(seconds), cfg, true);
        monitor.Suppress(Assert.Single(At(0, 5).Pending).Card);
        Assert.Empty(At(1, 5).Pending);
        Assert.Empty(At(2, null).Pending);   // a read failed
        // Back two seconds later, still over the limit, and for longer than the rule's hold: nothing counts down.
        foreach (double t in new double[] { 4, 5, 10, 15, 20 })
        {
            var result = At(t, 5);
            Assert.Empty(result.Pending);
            Assert.Null(result.Triggered);
        }
        Assert.Empty(At(21, 0).Pending);     // in range, but not yet for the ten seconds that make it clear
        Assert.Empty(At(30, 0).Pending);
        Assert.Empty(At(32, 0).Pending);     // clear: the rule is live again
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(At(33, 5).Pending).Remaining);
    }

    [Fact]
    public void ACancelThatArrivesJustAfterTheReadingsStoppedStillCancels()
    {
        // The service: the countdown is cancelled in the widget, a read fails, then the request gets here.
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        ShutdownEvaluation At(double seconds, double? delta) =>
            monitor.EvaluateShutdown(delta is double d ? Sample(Start.AddSeconds(seconds), d) : null, Start.AddSeconds(seconds), cfg, true);
        Assert.Single(At(0, 5).Pending);
        Assert.Empty(At(1, null).Pending);
        monitor.Suppress();
        foreach (double t in new double[] { 3, 8, 13, 18 })
        {
            var result = At(t, 5);
            Assert.Empty(result.Pending);
            Assert.Null(result.Triggered);
        }
    }

    [Fact]
    public void WithoutACancelReadingsThatComeBackStartANewHoldAndALateCancelFindsNothing()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        ShutdownEvaluation At(double seconds, double? delta) =>
            monitor.EvaluateShutdown(delta is double d ? Sample(Start.AddSeconds(seconds), d) : null, Start.AddSeconds(seconds), cfg, true);
        Assert.Single(At(0, 5).Pending);
        Assert.Equal(TimeSpan.FromSeconds(1), Assert.Single(At(9, 5).Pending).Remaining);
        Assert.Empty(At(10, null).Pending);
        var back = At(12, 5);
        Assert.Null(back.Triggered);
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(back.Pending).Remaining);

        // Away for longer than a Cancel can be on its way: one pressed then (for something else) is not about this rule.
        Assert.Empty(At(13, null).Pending);
        Assert.Empty(At(24, null).Pending);
        monitor.Suppress();
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(At(25, 5).Pending).Remaining);

        // The same when nothing was judged between the loss and that Cancel (the service takes the Cancel first).
        Assert.Empty(At(26, null).Pending);
        monitor.Suppress(now: Start.AddSeconds(37));
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(At(38, 5).Pending).Remaining);
        // And one that comes in time counts, with or without the time given.
        Assert.Empty(At(39, null).Pending);
        monitor.Suppress(now: Start.AddSeconds(45));
        Assert.Empty(At(46, 5).Pending);
    }

    [Fact]
    public void AReadingFurtherThanTheGapFromTheLastOneEndsTheCountdownFirstAndStartsTheHoldOnTheNextCall()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        ShutdownEvaluation At(double seconds, double sampled) =>
            monitor.EvaluateShutdown(Sample(Start.AddSeconds(sampled)), Start.AddSeconds(seconds), cfg, true, 7);
        Assert.Single(At(0, 0).Pending);
        Assert.NotNull(At(10, 10).Triggered);
        var late = At(21, 21);               // same run of readings, but eleven seconds without one
        Assert.Empty(late.Pending);          // what calls the caller's countdown off
        Assert.Null(late.Triggered);
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(At(21, 21).Pending).Remaining);
        var older = At(22, 20);              // a reading older than the last one
        Assert.Empty(older.Pending);
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(At(23, 23).Pending).Remaining);
    }

    [Theory]
    [InlineData("off and on")]
    [InlineData("edited and back")]
    [InlineData("other device")]
    public void ACancellationDoesNotOutliveItsRuleOrItsDeviceWhileTheReadingsAreAway(string kind)
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        ShutdownEvaluation At(double seconds, double? delta) =>
            monitor.EvaluateShutdown(delta is double d ? Sample(Start.AddSeconds(seconds), d) : null, Start.AddSeconds(seconds), cfg, true);
        monitor.Suppress(Assert.Single(At(0, 5).Pending).Card);
        Assert.Empty(At(1, null).Pending);
        if (kind == "off and on") cfg.ShutdownRules[0].Enabled = false;
        if (kind == "edited and back") cfg.ShutdownRules[0].Value = 3;
        if (kind == "other device") cfg.DeviceId = "another";
        Assert.Empty(At(2, null).Pending);
        if (kind == "off and on") cfg.ShutdownRules[0].Enabled = true;
        if (kind == "edited and back") cfg.ShutdownRules[0].Value = 4;
        Assert.Empty(At(3, null).Pending);
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(At(4, 5).Pending).Remaining);
    }

    [Fact]
    public void TheServicesNumberForItsRunOfReadingsReachesTheWidget()
    {
        using var dir = new TempDir();
        ServiceSettings.FolderOverride = dir.Path;
        try
        {
            var cfg = new ServiceSettings { MsiPsu = Options().ForService(), PollMs = 500, LogFolder = dir.Path };
            var now = DateTime.Now;
            MsiPsuServiceFeed.Publish(new(true, Sample(now), "", 1234567890123), cfg);
            var read = MsiPsuServiceFeed.Read(cfg.MsiPsu.ToSettings(), cfg.Shutdown, cfg.PollMs, DateTime.Now);
            Assert.NotNull(read.Sample);
            Assert.Equal(1234567890123, read.Interruptions);
            // A publication of a service older than this has no such number: 0, every time.
            string old = File.ReadAllText(MsiPsuServiceFeed.FilePath).Replace("\"Interruptions\":1234567890123", "\"Other\":1");
            Assert.DoesNotContain("Interruptions", old);
            File.WriteAllText(MsiPsuServiceFeed.FilePath, old);
            read = MsiPsuServiceFeed.Read(cfg.MsiPsu.ToSettings(), cfg.Shutdown, cfg.PollMs, DateTime.Now);
            Assert.NotNull(read.Sample);
            Assert.Equal(0, read.Interruptions);
        }
        finally { ServiceSettings.FolderOverride = null; }
    }

    [Fact]
    public void AfterALossOfReadingsClearCountsFromWhatIsSeenNotFromBeforeTheLoss()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        ShutdownEvaluation At(double seconds, double? delta) =>
            monitor.EvaluateShutdown(delta is double d ? Sample(Start.AddSeconds(seconds), d) : null, Start.AddSeconds(seconds), cfg, true);
        monitor.Suppress(Assert.Single(At(0, 5).Pending).Card);
        Assert.Empty(At(5, null).Pending);
        Assert.Empty(At(100, 0).Pending);    // the first reading after a long loss is in range: one reading is not "clear"
        Assert.Empty(At(105, 5).Pending);    // over the limit again within the grace: the same cancelled occurrence
        Assert.Empty(At(110, 0).Pending);
        Assert.Empty(At(116, 0).Pending);    // in range since 105 + 11 s: clear
        Assert.Single(At(117, 5).Pending);
    }

    [Theory]
    [InlineData("disarmed")]
    [InlineData("disabled")]
    public void SwitchingTheRulesOrMonitoringOffStillEndsACancellation(string kind)
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        monitor.Suppress(Assert.Single(monitor.EvaluateShutdown(Sample(Start), Start, cfg, true).Pending).Card);
        if (kind == "disabled") cfg.Enabled = false;
        Assert.Empty(monitor.EvaluateShutdown(Sample(Start.AddSeconds(1)), Start.AddSeconds(1), cfg, kind != "disarmed").Pending);
        cfg = Options();
        Assert.Equal(TimeSpan.FromSeconds(10),
            Assert.Single(monitor.EvaluateShutdown(Sample(Start.AddSeconds(2)), Start.AddSeconds(2), cfg, true).Pending).Remaining);
    }

    [Fact]
    public void ReadingsThatStoppedAndCameBackUnseenStillEndTheCountdownAndStartANewHold()
    {
        // The reader failed and was back two seconds later while the caller was busy: it never saw "no reading".
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        ShutdownEvaluation At(double seconds, long run) =>
            monitor.EvaluateShutdown(Sample(Start.AddSeconds(seconds)), Start.AddSeconds(seconds), cfg, true, run);
        Assert.Single(At(0, 7).Pending);
        Assert.Equal(TimeSpan.FromSeconds(1), Assert.Single(At(9, 7).Pending).Remaining);
        var missed = At(11, 8);
        Assert.Empty(missed.Pending);        // what the caller's running countdown is called off by
        Assert.Null(missed.Triggered);
        var again = At(11, 8);
        Assert.Null(again.Triggered);
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(again.Pending).Remaining);
        Assert.Null(At(20, 8).Triggered);
        Assert.NotNull(At(21, 8).Triggered);

        // The same for a cancelled rule: it stays cancelled.
        monitor.Suppress();
        Assert.Empty(At(22, 9).Pending);
        Assert.Empty(At(22, 9).Pending);
        Assert.Empty(At(40, 9).Pending);
    }

    [Fact]
    public void ReadingsThatStoppedAndCameBackUnseenStartAlarmTimingAgain()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        cfg.Alerts[0].Seconds = 5;
        IReadOnlyList<ActiveAlert> At(double seconds, long run) =>
            monitor.EvaluateAlerts(Sample(Start.AddSeconds(seconds)), Start.AddSeconds(seconds), cfg, run);
        var unbroken = new MsiPsuProtection();
        foreach (double t in new double[] { 0, 4 })
            Assert.Empty(unbroken.EvaluateAlerts(Sample(Start.AddSeconds(t)), Start.AddSeconds(t), cfg, 7));
        Assert.Single(unbroken.EvaluateAlerts(Sample(Start.AddSeconds(6)), Start.AddSeconds(6), cfg, 7));

        Assert.Empty(At(0, 7));
        Assert.Empty(At(4, 7));
        Assert.Empty(At(6, 8));              // raised here in the unbroken run above; not after the readings stopped in between
        Assert.Empty(At(6, 8));
        Assert.Empty(At(10, 8));
        Assert.Single(At(12, 8));
    }

    [Fact]
    public void BriefDipKeepsHoldButCannotTriggerUntilFreshBeyondLimit()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        monitor.EvaluateShutdown(Sample(Start), Start, cfg, true);
        monitor.EvaluateShutdown(Sample(Start.AddSeconds(5)), Start.AddSeconds(5), cfg, true);
        Assert.Null(monitor.EvaluateShutdown(Sample(Start.AddSeconds(10), 0), Start.AddSeconds(10), cfg, true).Triggered);
        Assert.NotNull(monitor.EvaluateShutdown(Sample(Start.AddSeconds(11)), Start.AddSeconds(11), cfg, true).Triggered);
    }

    [Fact]
    public void ConnectorsAreIndependentAndHiddenPanelsStillProtect()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        cfg.ShowPanel = cfg.ShowConnector1 = cfg.ShowConnector2 = false;
        cfg.ShutdownRules.Add(new() { Id = "other", Reading = AlertReading.PsuDelta2, Value = 4, Seconds = 10 });
        Assert.Single(monitor.EvaluateShutdown(Sample(Start), Start, cfg, true).Pending);
        var p = monitor.EvaluateShutdown(Sample(Start.AddSeconds(10)), Start.AddSeconds(10), cfg, true).Triggered;
        Assert.NotNull(p);
        Assert.Contains("connector 1", p.Condition);
    }

    [Fact]
    public void BelowVoltageAndZeroHoldStillRequireTenSeconds()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        cfg.ShutdownRules[0] = new() { Reading = AlertReading.Psu12V, Below = true, Value = 12.1, Seconds = 0 };
        Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(monitor.EvaluateShutdown(Sample(Start), Start, cfg, true).Pending).Remaining);
        Assert.Null(monitor.EvaluateShutdown(Sample(Start.AddSeconds(9)), Start.AddSeconds(9), cfg, true).Triggered);
        Assert.NotNull(monitor.EvaluateShutdown(Sample(Start.AddSeconds(10)), Start.AddSeconds(10), cfg, true).Triggered);
    }

    [Fact]
    public void AlarmsNeedFreshSamplesAndClearImmediatelyOnTelemetryLoss()
    {
        var monitor = new MsiPsuProtection();
        var cfg = Options();
        var sample = Sample(Start);
        Assert.Empty(monitor.EvaluateAlerts(sample, Start, cfg));
        Assert.Empty(monitor.EvaluateAlerts(sample, Start.AddSeconds(1), cfg));
        Assert.Single(monitor.EvaluateAlerts(Sample(Start.AddSeconds(2)), Start.AddSeconds(2), cfg));
        Assert.Empty(monitor.EvaluateAlerts(null, Start.AddSeconds(3), cfg));
        Assert.Empty(monitor.EvaluateAlerts(Sample(Start.AddSeconds(4)), Start.AddSeconds(4), cfg));
    }

    [Fact]
    public void ServiceCopyPreservesRulesWithoutSharingUiObjectsOrAlarmOptions()
    {
        var cfg = Options();
        cfg.Look.Opacity = .4;
        var user = new Settings { MsiPsu = cfg };
        var service = ServiceSettings.FromUser(user);
        Assert.True(service.MsiPsu.CanMonitor);
        Assert.DoesNotContain("\"Alerts\"", JsonSerializer.Serialize(service.MsiPsu));
        Assert.DoesNotContain("\"Look\"", JsonSerializer.Serialize(service.MsiPsu));
        service.MsiPsu.ShutdownRules[0].Value = 20;
        Assert.Equal(4, cfg.ShutdownRules[0].Value);
        var restored = JsonSerializer.Deserialize<MsiPsuSettings>(JsonSerializer.Serialize(cfg))!;
        restored.Normalize();
        Assert.Single(restored.Alerts);
        Assert.Single(restored.ShutdownRules);
        restored.AcceptedNotice = 1;
        restored.Normalize();
        Assert.False(restored.CanMonitor); // old app-only permission never enables service polling
    }

    [Fact]
    public void NormalizeDropsForeignRulesAndBoundsNumbers()
    {
        var cfg = Options();
        cfg.ShutdownRules.Add(new() { Reading = AlertReading.WireCurrent });
        cfg.ShutdownRules[0].Value = double.NaN;
        cfg.ShutdownRules[0].Seconds = -50;
        cfg.Normalize();
        Assert.Equal(2, Assert.Single(cfg.ShutdownRules).Value);
        Assert.Equal(0, cfg.ShutdownRules[0].Seconds);
    }

    [Fact]
    public void ServiceFeedRejectsStaleMismatchedAndMalformedReadings()
    {
        using var dir = new TempDir();
        ServiceSettings.FolderOverride = dir.Path;
        try
        {
            var settings = Options();
            var cfg = new ServiceSettings { MsiPsu = settings.ForService() };
            var now = DateTime.Now;
            MsiPsuServiceFeed.Publish(new(true, Sample(now), ""), cfg);
            Assert.Equal(5, MsiPsuServiceFeed.Read(settings, cfg.Shutdown, cfg.PollMs, DateTime.Now).Sample!.Connector1DeltaA);
            Assert.Null(MsiPsuServiceFeed.Read(settings, cfg.Shutdown, cfg.PollMs, now.AddSeconds(6)).Sample);
            settings.ShutdownRules[0].Value++;
            Assert.Null(MsiPsuServiceFeed.Read(settings, cfg.Shutdown, cfg.PollMs, DateTime.Now).Sample);
            cfg.MsiPsu = settings.ForService();
            MsiPsuServiceFeed.Publish(new(true, null, "Unavailable"), cfg);
            Assert.Equal("Unavailable", MsiPsuServiceFeed.Read(settings, cfg.Shutdown, cfg.PollMs, DateTime.Now).Status);
            File.WriteAllText(MsiPsuServiceFeed.FilePath, "{}");
            Assert.Null(MsiPsuServiceFeed.Read(settings, cfg.Shutdown, cfg.PollMs, DateTime.Now).Sample);
        }
        finally { ServiceSettings.FolderOverride = null; }
    }

    [Fact]
    public void ServiceFeedIsLoadedOnceAndJudgedAgainEachTimeItIsShown()
    {
        using var dir = new TempDir();
        ServiceSettings.FolderOverride = dir.Path;
        try
        {
            var settings = Options();
            var cfg = new ServiceSettings { MsiPsu = settings.ForService() };
            Assert.Null(MsiPsuServiceFeed.Load()); // no publication yet
            Assert.Null(MsiPsuServiceFeed.Evaluate(null, settings, cfg.Shutdown, cfg.PollMs, DateTime.Now).Sample);
            Assert.True(MsiPsuServiceFeed.Evaluate(null, settings, cfg.Shutdown, cfg.PollMs, DateTime.Now).Enabled);

            var now = DateTime.Now;
            MsiPsuServiceFeed.Publish(new(true, Sample(now), ""), cfg);
            var loaded = MsiPsuServiceFeed.Load();
            Assert.NotNull(loaded);
            // The widget's background reader loaded this; the file is not touched again below.
            File.Delete(MsiPsuServiceFeed.FilePath);
            Assert.Equal(5, MsiPsuServiceFeed.Evaluate(loaded, settings, cfg.Shutdown, cfg.PollMs, now.AddSeconds(1)).Sample!.Connector1DeltaA);
            // A reader that is stuck leaves the widget with this same publication: it must expire by itself.
            var expired = MsiPsuServiceFeed.Evaluate(loaded, settings, cfg.Shutdown, cfg.PollMs, now.AddSeconds(6));
            Assert.Null(expired.Sample);
            Assert.True(expired.Enabled);
            Assert.StartsWith("Waiting for background PSU monitoring", expired.Status);
            // Settings changed since it was loaded: not this configuration's readings.
            settings.ShutdownRules[0].Value++;
            Assert.Null(MsiPsuServiceFeed.Evaluate(loaded, settings, cfg.Shutdown, cfg.PollMs, now.AddSeconds(1)).Sample);
            // Monitoring switched off: nothing, whatever was loaded.
            Assert.False(MsiPsuServiceFeed.Evaluate(loaded, new MsiPsuSettings(), cfg.Shutdown, cfg.PollMs, now).Enabled);

            File.WriteAllText(MsiPsuServiceFeed.FilePath, new string(' ', 1000) + "{}");
            Assert.NotNull(MsiPsuServiceFeed.Load());
            File.WriteAllText(MsiPsuServiceFeed.FilePath, new string(' ', MsiPsuServiceFeed.MaxFileBytes) + "{}");
            Assert.Null(MsiPsuServiceFeed.Load()); // far too large to be a publication
            File.WriteAllText(MsiPsuServiceFeed.FilePath, "{");
            Assert.Null(MsiPsuServiceFeed.Load());
        }
        finally { ServiceSettings.FolderOverride = null; }
    }

    [Fact]
    public void ServiceCanReplaceTheFeedWhileTheWidgetHasItOpen()
    {
        using var dir = new TempDir();
        ServiceSettings.FolderOverride = dir.Path;
        try
        {
            var settings = Options();
            var cfg = new ServiceSettings { MsiPsu = settings.ForService() };
            MsiPsuServiceFeed.Publish(new(true, null, "first"), cfg);
            // On Windows a plain move over an open file is refused whatever the reader shares; the
            // publisher then replaces it, which a reader sharing for delete allows.
            using (var held = PublishedFile.OpenRead(MsiPsuServiceFeed.FilePath)) // the way Load opens it
            {
                MsiPsuServiceFeed.Publish(new(true, null, "second"), cfg);
                Assert.Equal("second", MsiPsuServiceFeed.Load()!.Status);
                // The handle opened before still reads the publication it was opened on, whole.
                Assert.Equal("first", System.Text.Json.JsonSerializer.Deserialize<MsiPsuServiceFeed>(held)!.Status);
            }
            Assert.False(File.Exists(MsiPsuServiceFeed.FilePath + ".tmp"));
            MsiPsuServiceFeed.Publish(new(true, null, "third"), cfg);
            Assert.Equal("third", MsiPsuServiceFeed.Load()!.Status);

            // A reader that shares for reading only (the widget's old one) still costs a publication
            // on Windows. That must stay a lost publication, never an exception in the service.
            using (new FileStream(MsiPsuServiceFeed.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                MsiPsuServiceFeed.Publish(new(true, null, "fourth"), cfg);
                Assert.Equal(OperatingSystem.IsWindows() ? "third" : "fourth", MsiPsuServiceFeed.Load()!.Status);
            }
            MsiPsuServiceFeed.Publish(new(true, null, "fifth"), cfg);
            Assert.Equal("fifth", MsiPsuServiceFeed.Load()!.Status);
        }
        finally { ServiceSettings.FolderOverride = null; }
    }

    [Fact]
    public async Task BackgroundReaderNeedsNewConsentAndStopsWithoutAnyUi()
    {
        using var dir = new TempDir();
        var logField = typeof(ServiceSettings).GetField("_log", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousLog = logField.GetValue(null);
        logField.SetValue(null, null);
        ServiceSettings.FolderOverride = dir.Path;
        try
        {
            var cfg = new ServiceSettings { MsiPsu = Options().ForService(), PollMs = 500, LogFolder = dir.Path };
            cfg.MsiPsu.AcceptedNotice = 1; // app-only consent from the previous beta
            Assert.True(cfg.TrySave());
            // These three writes deliberately happen faster than Windows' file timestamp granularity.
            File.SetLastWriteTimeUtc(ServiceSettings.FilePath, Start);
            var access = new BackgroundAccess();
            using var service = new BackgroundMonitor(access);
            var reload = typeof(BackgroundMonitor).GetMethod("ReloadIfChanged", BindingFlags.NonPublic | BindingFlags.Instance)!;
            reload.Invoke(service, null); // exercise the real settings-to-reader boundary without starting unrelated GPU/meter pollers
            Assert.Equal(0, access.Opens);
            cfg.MsiPsu.AcceptedNotice = MsiPsuSettings.CurrentConsent;
            Assert.True(cfg.TrySave());
            File.SetLastWriteTimeUtc(ServiceSettings.FilePath, Start.AddSeconds(1));
            reload.Invoke(service, null);
            await access.Ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, access.Opens);
            cfg.MsiPsu.Enabled = false;
            Assert.True(cfg.TrySave());
            File.SetLastWriteTimeUtc(ServiceSettings.FilePath, Start.AddSeconds(2));
            reload.Invoke(service, null);
            await access.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, access.Opens);
            Assert.Null(MsiPsuServiceFeed.Read(cfg.MsiPsu.ToSettings(), cfg.Shutdown, cfg.PollMs, DateTime.Now).Sample);
        }
        finally
        {
            logField.SetValue(null, previousLog);
            ServiceSettings.FolderOverride = null;
        }
    }

    [Fact]
    public async Task BackgroundReaderComesBackByItselfAfterAFirstReadWithoutAReply()
    {
        // What a user's trace showed a second after Windows started: the first request got no reply,
        // and the service then read nothing for the rest of that run.
        using var dir = new TempDir();
        var logField = typeof(ServiceSettings).GetField("_log", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousLog = logField.GetValue(null);
        logField.SetValue(null, null);
        ServiceSettings.FolderOverride = dir.Path;
        try
        {
            var cfg = new ServiceSettings { MsiPsu = Options().ForService(), PollMs = 500, LogFolder = dir.Path };
            Assert.True(cfg.TrySave());
            // The second read waits until the test has seen what the service published about the first.
            var access = new BackgroundAccess { FailFirstRead = true, SecondRead = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            try
            {
                using var service = new BackgroundMonitor(access);
                var reload = typeof(BackgroundMonitor).GetMethod("ReloadIfChanged", BindingFlags.NonPublic | BindingFlags.Instance)!;
                reload.Invoke(service, null);
                MsiPsuState Published() => MsiPsuServiceFeed.Read(cfg.MsiPsu.ToSettings(), cfg.Shutdown, cfg.PollMs, DateTime.Now);
                async Task<MsiPsuState> Until(Func<MsiPsuState, bool> reached, string what)
                {
                    var limit = DateTime.UtcNow.AddSeconds(15); // includes the real first wait of 2 s
                    MsiPsuState state;
                    while (!reached(state = Published()))
                    {
                        Assert.True(DateTime.UtcNow < limit, what);
                        await Task.Delay(20);
                    }
                    return state;
                }
                var failed = await Until(s => s.Status == MsiPsuMonitor.RetryingStatus, "The service did not publish that it is trying again.");
                Assert.Null(failed.Sample);
                Assert.True(access.Closed.Task.IsCompleted); // the handle of the failed read is closed

                access.SecondRead.TrySetResult();
                var back = await Until(s => s.Sample != null, "The service published no reading after its reader came back.");
                Assert.Equal("", back.Status);
                Assert.Equal(2, access.Opens);
            }
            finally { access.SecondRead.TrySetResult(); }
        }
        finally
        {
            logField.SetValue(null, previousLog);
            ServiceSettings.FolderOverride = null;
        }
    }

    private sealed class BackgroundAccess : IMsiPsuAccess
    {
        public int Opens;
        public bool FailFirstRead;
        public TaskCompletionSource? SecondRead; // set: reads on a second or later handle wait for it
        public TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<MsiPsuDevice> Discover() => throw new InvalidOperationException("No UI discovery expected.");
        public IMsiPsuConnection Open(MsiPsuDevice device, CancellationToken token)
        {
            return new Connection(this, Interlocked.Increment(ref Opens));
        }
        private sealed class Connection(BackgroundAccess access, int id) : IMsiPsuConnection
        {
            public MsiPsuSnapshot? Read(CancellationToken token)
            {
                if (access.FailFirstRead && id == 1) throw new TimeoutException("fixture: no reply");
                if (id > 1) access.SecondRead?.Task.Wait(token);
                access.Ready.TrySetResult();
                return Sample(DateTime.Now);
            }
            public void Dispose() => access.Closed.TrySetResult();
        }
    }
}
