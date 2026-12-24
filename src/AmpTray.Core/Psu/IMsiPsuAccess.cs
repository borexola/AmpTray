using System;
using System.Collections.Generic;
using System.Threading;

namespace AmpTray.Psu;

/// <summary>An OS-discovered interface. Discovery must not open or query the PSU.</summary>
public sealed record MsiPsuDevice(string Id, string Name);

/// <summary>Discovery is metadata-only; opening is reserved for an explicitly enabled monitor.</summary>
public interface IMsiPsuAccess
{
    IReadOnlyList<MsiPsuDevice> Discover();
    IMsiPsuConnection Open(MsiPsuDevice device, CancellationToken cancellation);
}

/// <summary>Only telemetry reads are exposed. There is deliberately no control/write API.</summary>
public interface IMsiPsuConnection : IDisposable
{
    MsiPsuSnapshot? Read(CancellationToken cancellation);
}
