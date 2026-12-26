using System;
using System.Collections.Generic;
using AmpTray.Device;
using AmpTray.Platform;
using Xunit;

namespace AmpTray.Tests;

/// <summary>
/// The lock shared with other programs that read the WireView (the official app, the widget beside
/// the service). While another of them has the device, a port has not failed identification.
/// </summary>
public sealed class DeviceLockBusyTests : IDisposable
{
    private readonly IPlatform _platform = PlatformServices.Current;

    public void Dispose() => PlatformServices.Current = _platform;

    private sealed class BusyLock : IDeviceLock
    {
        public int Waits, Releases;
        public bool Wait(int timeoutMs) { Waits++; return false; } // another program has the device
        public void Release() => Releases++;
        public void Dispose() { }
    }

    private sealed class OnePort(IPlatform inner, string port, IDeviceLock shared) : IPlatform
    {
        public IReadOnlyCollection<UsbSerialPort> FindUsbSerialPorts(ushort vendorId, ushort productId) => new[] { new UsbSerialPort(port, "S1") };
        public IDeviceLock? OpenDeviceLock(out string? problem) { problem = null; return shared; }
        public bool StartShutdown(int delaySeconds, string comment, Action<string> onFailure) => false;
        public void AbortShutdown() { }
        public IFpsSource CreateFpsSource() => inner.CreateFpsSource();
        public void TrimMemory() { }
    }

    [Fact]
    public void A_port_is_not_set_aside_because_another_program_had_the_device()
    {
        // A port name of the test's own: with the lock never ours, no port is ever opened.
        const string port = "AMPTRAY-TEST-PORT";
        var shared = new BusyLock();
        PlatformServices.Current = new OnePort(_platform, port, shared);
        using var reader = new WireViewReader { PortNames = () => new[] { port } };

        Assert.False(reader.TryConnect());
        Assert.Equal(1, shared.Waits);
        Assert.Null(reader.PortName);
        // The next scan asks for the device again. A port that had failed identification would be
        // passed over for 20 seconds, although the device is fine and the other program long done.
        Assert.False(reader.TryConnect());
        Assert.Equal(2, shared.Waits);
        Assert.Equal(0, shared.Releases); // and a lock that was never ours is never let go of
    }
}
