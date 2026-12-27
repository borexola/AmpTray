using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using AmpTray.Linux;
using Xunit;

namespace AmpTray.Tests;

public sealed class VulkanFpsTests
{
    private static long At(double seconds) => (long)(seconds * Stopwatch.Frequency);

    [Fact]
    public void Busiest_swapchain_is_used_not_the_sum_and_stale_samples_expire()
    {
        var tally = new VulkanFpsTally(pid => "game" + pid);
        tally.Add("ATFPS1 10 1 1 30 500000000", At(1));
        tally.Add("ATFPS1 10 1 2 60 500000000", At(1));
        tally.Add("ATFPS1 11 2 1 45 500000000", At(1.5));
        var entries = tally.Snapshot(At(2));
        Assert.Equal(new[] { 10, 11 }, entries.Select(e => e.Pid));
        Assert.Equal(new[] { 120.0, 90.0 }, entries.Select(e => e.Fps));
        Assert.Equal(11, Assert.Single(tally.Snapshot(At(3))).Pid);
        Assert.Empty(tally.Snapshot(At(3.5)));
    }

    [Theory]
    [InlineData("ATFPS2 1 1 1 30 500000000")]
    [InlineData("ATFPS1 -1 1 1 30 500000000")]
    [InlineData("ATFPS1 1 0 1 30 500000000")]
    [InlineData("ATFPS1 1 1 0 30 500000000")]
    [InlineData("ATFPS1 1 1 1 0 500000000")]
    [InlineData("ATFPS1 1 1 1 30 0")]
    [InlineData("ATFPS1 1 1 1 30 999999999999")]
    [InlineData("ATFPS1 1 1 1 99999999999999999999 500000000")]
    [InlineData("ATFPS1 1 1 1 999999 500000000")]
    [InlineData("ATFPS1 1 1 1 NaN 500000000")]
    [InlineData("ATFPS1 1 1 1 30 500000000 extra")]
    public void Malformed_samples_do_not_create_readings(string data)
    {
        var tally = new VulkanFpsTally(_ => "game");
        tally.Add(data, At(1));
        Assert.Empty(tally.Snapshot(At(1)));
    }

    [Fact]
    public void Missing_processes_are_ignored_and_storage_is_bounded()
    {
        var missing = new VulkanFpsTally(_ => null);
        missing.Add("ATFPS1 1 1 1 30 500000000", At(1));
        Assert.Empty(missing.Snapshot(At(1)));
        int lookups = 0;
        var tally = new VulkanFpsTally(_ => { lookups++; return "game"; });
        for (int i = 1; i <= 1000; i++) tally.Add($"ATFPS1 1 1 {i} 30 500000000", At(1));
        Assert.Equal(256, lookups);
        // Expired slots become available again.
        tally.Add("ATFPS1 2 1 1 60 500000000", At(4));
        Assert.Equal(2, Assert.Single(tally.Snapshot(At(4))).Pid);
    }

    [Fact]
    public void Manifest_is_automatic_points_at_the_library_and_disable_preserves_other_layers()
    {
        string dir = Path.Combine(Path.GetTempPath(), "amptray-fps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string lib = Path.Combine(dir, "library.so");
            Assert.Throws<FileNotFoundException>(() => VulkanFpsLayer.SetEnabled(true, dir, lib));
            File.WriteAllText(lib, "test");
            File.WriteAllText(Path.Combine(dir, "other.json"), "other");
            VulkanFpsLayer.SetEnabled(true, dir, lib);
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "amptray_fps.json")));
            var layer = doc.RootElement.GetProperty("layer");
            Assert.Equal(lib, layer.GetProperty("library_path").GetString());
            Assert.False(layer.TryGetProperty("enable_environment", out _));
            Assert.Equal("1", layer.GetProperty("disable_environment").GetProperty("AMPTRAY_FPS_DISABLE").GetString());
            VulkanFpsLayer.SetEnabled(false, dir, lib);
            Assert.False(File.Exists(Path.Combine(dir, "amptray_fps.json")));
            Assert.Equal("other", File.ReadAllText(Path.Combine(dir, "other.json")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("/run/user/1000", "/run/user/1000/amptray-fps.sock")]
    [InlineData("/run/user/1000/", "/run/user/1000/amptray-fps.sock")]
    [InlineData("/run/user/1000//", "/run/user/1000/amptray-fps.sock")]
    [InlineData("/", "/amptray-fps.sock")]
    public void Endpoint_is_an_abstract_name_spelled_as_the_layer_spells_it(string runtime, string afterNul) =>
        Assert.Equal("\0" + afterNul, VulkanFpsSource.EndpointName(runtime));

    [Fact]
    public void Real_socket_receives_samples_rejects_second_receiver_and_cleans_up()
    {
        if (!OperatingSystem.IsLinux()) return;
        string dir = Path.Combine(Path.GetTempPath(), "afps-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            using (var source = new VulkanFpsSource(dir, _ => "test game"))
            {
                Assert.Throws<IOException>(() => new VulkanFpsSource(dir));
                Assert.False(File.Exists(Path.Combine(dir, "amptray-fps.sock")));
                // No filesystem socket: a container can hide or replace the runtime directory.
                Directory.Delete(dir);
                using var sender = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
                sender.SendTo(Encoding.ASCII.GetBytes("ATFPS1 999999 1 1 30 500000000"),
                    new UnixDomainSocketEndPoint("\0" + Path.Combine(dir, "amptray-fps.sock")));
                Assert.True(SpinWait.SpinUntil(() => source.Snapshot().Count == 1, 3000));
                Assert.Equal(60, Assert.Single(source.Snapshot()).Fps);
                Assert.Equal(Environment.ProcessId, Assert.Single(source.Snapshot()).Pid); // kernel credentials, not the packet's PID
            }
            Assert.False(File.Exists(Path.Combine(dir, "amptray-fps.sock")));
            Directory.CreateDirectory(dir);
            using var restarted = new VulkanFpsSource(dir);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }
}
