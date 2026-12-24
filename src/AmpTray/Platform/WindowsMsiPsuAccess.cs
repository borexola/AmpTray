using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AmpTray.Psu;
using AmpTray.Logging;
using Microsoft.Win32.SafeHandles;

namespace AmpTray.Platform;

/// <summary>
/// Experimental exact-model access. Discover reads Windows metadata only; the caller must obtain
/// explicit enablement and consent before Open. Open/Read belong on the controller's worker thread.
/// </summary>
public sealed class WindowsMsiPsuAccess : IMsiPsuAccess
{
    private const string ModelName = "MSI MPG Ai1300TS PCIE5";
    private const string SharedMutexName = @"Global\MSI_PSU_Mutex";
    private static readonly Guid HidInterfaceClass = new("4d1e55b2-f16f-11cf-88cb-001111000030");
    internal const int ReportLength = 65;
    internal const int MaxForeignReports = 16;
    private const int TransactionTimeoutMs = 750;
    private readonly Func<IReadOnlyList<string>> _interfacePaths;

    public WindowsMsiPsuAccess() : this(EnumerateInterfacePaths) { }

    // Only the metadata enumerator is replaceable. Discovery has no handle-opening seam.
    internal WindowsMsiPsuAccess(Func<IReadOnlyList<string>> interfacePaths)
        => _interfacePaths = interfacePaths;

    public IReadOnlyList<MsiPsuDevice> Discover()
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.PsuDiscover);
        var found = new List<MsiPsuDevice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in _interfacePaths())
            if (IsExactModelInterface(path) && seen.Add(path))
                found.Add(new MsiPsuDevice(path, ModelName));
        return found;
    }

    internal static bool IsExactModelInterface(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0')) return false;
        string[] parts = path.Split('#');
        if (parts.Length != 4
            || !parts[0].Equals(@"\\?\hid", StringComparison.OrdinalIgnoreCase)
            || parts[2].Length == 0
            || !parts[3].Equals("{" + HidInterfaceClass + "}", StringComparison.OrdinalIgnoreCase))
            return false;
        string[] ids = parts[1].Split('&');
        if (ids.Length < 2
            || !ids[0].Equals("vid_0db0", StringComparison.OrdinalIgnoreCase)
            || !ids[1].Equals("pid_aa6f", StringComparison.OrdinalIgnoreCase))
            return false;
        // Reject substring matches, duplicate IDs, or unknown interface suffixes.
        for (int i = 2; i < ids.Length; i++)
        {
            string id = ids[i];
            int prefixLength;
            if (id.StartsWith("mi_", StringComparison.OrdinalIgnoreCase) && id.Length == 5)
                prefixLength = 3;
            else if (id.StartsWith("col", StringComparison.OrdinalIgnoreCase) && id.Length == 5)
                prefixLength = 3;
            else if (id.StartsWith("rev_", StringComparison.OrdinalIgnoreCase) && id.Length == 8)
                prefixLength = 4;
            else return false;
            for (int j = prefixLength; j < id.Length; j++)
                if (!Uri.IsHexDigit(id[j])) return false;
        }
        return true;
    }

    public IMsiPsuConnection Open(MsiPsuDevice device, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(device);
        cancellation.ThrowIfCancellationRequested();
        // Never trust a saved path or caller-supplied display name. Re-enumerate present interfaces.
        bool present = false;
        foreach (MsiPsuDevice current in Discover())
            if (string.Equals(current.Id, device.Id, StringComparison.OrdinalIgnoreCase))
                present = true;
        cancellation.ThrowIfCancellationRequested();
        if (!present) throw new IOException("The exact MSI MPG Ai1300TS HID interface is no longer present.");

        Mutex mutex = OpenSharedMutex();
        SafeFileHandle? handle = null;
        FileStream? stream = null;
        bool acquired = false;
        bool transferred = false;
        try
        {
            AcquireMutex(mutex, cancellation);
            acquired = true;
            cancellation.ThrowIfCancellationRequested();
            using (FreezeDiagnostics.Measure(FreezeEvent.PsuCreateFile))
            {
                handle = Native.CreateFile(device.Id, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                cancellation.ThrowIfCancellationRequested();
                if (handle.IsInvalid) throw NativeError("Could not open the MSI PSU interface.");
            }
            ValidateDescriptor(handle, cancellation);
            // Buffer size 1 disables managed buffering: each read is exactly one Windows HID report.
            // GENERIC_WRITE is needed only for the fixed sensor query, not for PSU setting writes.
            stream = new FileStream(handle, FileAccess.ReadWrite, 1, isAsync: true);
            cancellation.ThrowIfCancellationRequested();
            var connection = new Connection(stream, mutex);
            mutex.ReleaseMutex();
            acquired = false;
            transferred = true;
            return connection;
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
            if (!transferred)
            {
                stream?.Dispose();
                handle?.Dispose();
                mutex.Dispose();
            }
        }
    }

    private static Mutex OpenSharedMutex()
    {
        try { return new Mutex(false, SharedMutexName); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            try { return Mutex.OpenExisting(SharedMutexName); }
            catch (Exception openError) when (openError is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
            {
                throw new IOException("MSI PSU access requires the shared MSI mutex; it could not be opened. No polling was started.", openError);
            }
        }
    }

    private static void AcquireMutex(Mutex mutex, CancellationToken cancellation)
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.PsuMutex, 500);
        cancellation.ThrowIfCancellationRequested();
        int result;
        try { result = WaitHandle.WaitAny(new[] { mutex, cancellation.WaitHandle }, 500); }
        catch (AbandonedMutexException)
        {
            FreezeDiagnostics.Record(FreezeEvent.PsuMutex, -1);
            // WaitAny grants ownership even when reporting abandonment. Do not transact in this state.
            mutex.ReleaseMutex();
            throw new IOException("The shared MSI PSU mutex was abandoned; telemetry was not requested.");
        }
        FreezeDiagnostics.Record(FreezeEvent.PsuMutex, result);
        if (result == WaitHandle.WaitTimeout)
            throw new IOException("The MSI PSU is busy in another application; telemetry was not requested.");
        if (result == 1) cancellation.ThrowIfCancellationRequested();
    }

    internal static bool IsSupportedDescriptor(ushort vendor, ushort product, ushort usagePage,
        ushort usage, ushort inputLength, ushort outputLength, ushort featureLength)
        => vendor == 0x0DB0 && product == 0xAA6F && usagePage == 0xFF00 && usage == 1
            && inputLength == ReportLength && outputLength == ReportLength && featureLength == 0;

    private static void ValidateDescriptor(SafeFileHandle handle, CancellationToken cancellation)
    {
        using var diagnostic = FreezeDiagnostics.Measure(FreezeEvent.PsuDescriptor);
        var attributes = new HidAttributes { Size = Marshal.SizeOf<HidAttributes>() };
        cancellation.ThrowIfCancellationRequested();
        bool attributesValid = Native.HidD_GetAttributes(handle, ref attributes);
        cancellation.ThrowIfCancellationRequested();
        if (!attributesValid)
            throw NativeError("Could not validate MSI PSU identity.");
        if (attributes.VendorId != 0x0DB0 || attributes.ProductId != 0xAA6F)
            throw new NotSupportedException("The opened HID interface is not the supported MSI PSU model.");
        cancellation.ThrowIfCancellationRequested();
        if (!Native.HidD_GetPreparsedData(handle, out IntPtr preparsed))
        {
            cancellation.ThrowIfCancellationRequested();
            throw NativeError("Could not validate the MSI PSU HID descriptor.");
        }
        try
        {
            cancellation.ThrowIfCancellationRequested();
            int status = Native.HidP_GetCaps(preparsed, out HidCapabilities caps);
            cancellation.ThrowIfCancellationRequested();
            if (status != 0x00110000
                || !IsSupportedDescriptor(attributes.VendorId, attributes.ProductId, caps.UsagePage,
                    caps.Usage, caps.InputReportByteLength, caps.OutputReportByteLength, caps.FeatureReportByteLength))
                throw new NotSupportedException("Unsupported MSI PSU identity or HID descriptor; no telemetry request was sent.");
        }
        finally { Native.HidD_FreePreparsedData(preparsed); }
    }

    // Protocol facts, independently implemented (no upstream implementation copied):
    // https://github.com/mortan/PinGuard/blob/276da3611c9655ac0b1b4c813599c4559d7f0b32/src/source/hid.rs
    // https://github.com/DeniDoman/meltalarm/blob/776308614c82d85c144a9c08dfc0abd391329061/crates/source-msi/src/transport.rs
    // This is the entire command allowlist. The output report asks for sensors; it does not change
    // settings. No FA 51 initialization: its firmware side effects are not officially established.
    internal static byte[] CreateTelemetryRequest()
    {
        var report = new byte[ReportLength];
        report[1] = 0x51;
        report[2] = 0xE0;
        return report;
    }

    internal static async Task<byte[]> ReadTelemetryReportAsync(Stream stream, Action discardStale,
        CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TransactionTimeoutMs);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            // Flush only this handle's Windows input queue under the shared mutex. This is a
            // host-side queue operation, not a device command or a "get input report" query.
            using (FreezeDiagnostics.Measure(FreezeEvent.PsuFlush))
                discardStale();
            deadline.Token.ThrowIfCancellationRequested();
            using (FreezeDiagnostics.Measure(FreezeEvent.PsuWrite, TransactionTimeoutMs))
                await stream.WriteAsync(CreateTelemetryRequest().AsMemory(), deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            for (int i = 0; i < MaxForeignReports; i++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var report = new byte[ReportLength];
                int count;
                using (FreezeDiagnostics.Measure(FreezeEvent.PsuReport, i))
                    count = await stream.ReadAsync(report.AsMemory(), deadline.Token).ConfigureAwait(false);
                FreezeDiagnostics.Record(FreezeEvent.PsuReport, count, i,
                    count == ReportLength && report[0] == 0 && report[1] == 0x51 && report[2] == 0xE0 ? 1 : 0);
                deadline.Token.ThrowIfCancellationRequested();
                if (count != ReportLength)
                    throw new InvalidDataException("MSI PSU returned an incomplete HID report.");
                if (report[0] != 0)
                    throw new InvalidDataException("MSI PSU returned an unsupported HID report ID.");
                if (report[1] == 0x51 && report[2] == 0xE0) return report;
            }
            throw new IOException("MSI PSU returned too many unrelated reports; telemetry is unavailable.");
        }
        catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested)
        {
            FreezeDiagnostics.Error(FreezeEvent.PsuReport, ex);
            throw new TimeoutException("MSI PSU telemetry is not ready or unsupported. Firmware requiring OEM initialization is unsupported; AmpTray does not send the initialization command.");
        }
    }

    private sealed class Connection : IMsiPsuConnection
    {
        private readonly FileStream _stream;
        private readonly Mutex _mutex;
        private readonly CancellationTokenSource _stop = new();
        private readonly object _gate = new();
        private bool _reading;
        private bool _disposed;

        internal Connection(FileStream stream, Mutex mutex) { _stream = stream; _mutex = mutex; }

        public MsiPsuSnapshot? Read(CancellationToken cancellation)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_reading) throw new InvalidOperationException("An MSI PSU read is already in progress.");
                _reading = true;
            }
            bool acquired = false;
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stop.Token);
                AcquireMutex(_mutex, stop.Token);
                acquired = true;
                // Mutex acquisition and release stay on THIS worker thread, even though overlapped
                // I/O completes asynchronously. No SynchronizationContext is captured inside the task.
                byte[] report = ReadTelemetryReportAsync(_stream, () =>
                {
                    stop.Token.ThrowIfCancellationRequested();
                    bool flushed = Native.HidD_FlushQueue(_stream.SafeFileHandle);
                    stop.Token.ThrowIfCancellationRequested();
                    if (!flushed)
                        throw NativeError("Could not discard stale MSI PSU reports.");
                }, stop.Token).GetAwaiter().GetResult();
                stop.Token.ThrowIfCancellationRequested();
                if (!MsiPsuProtocol.TryParse(report, out MsiPsuSnapshot? snapshot))
                {
                    FreezeDiagnostics.Record(FreezeEvent.PsuDecode, 0);
                    throw new InvalidDataException("MSI PSU telemetry is invalid or not ready; initialization is not sent.");
                }
                FreezeDiagnostics.Record(FreezeEvent.PsuDecode, 1);
                return snapshot;
            }
            catch
            {
                // Any failed exchange poisons this handle: never reuse it with a late reply queued.
                Dispose();
                throw;
            }
            finally
            {
                if (acquired) _mutex.ReleaseMutex();
                lock (_gate)
                {
                    _reading = false;
                    if (_disposed) CloseResources();
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _stop.Cancel();
                // Do not block a UI caller waiting for an in-flight read. Its worker releases the
                // mutex and closes the stream after overlapped cancellation has completed.
                if (!_reading) CloseResources();
            }
        }

        private void CloseResources()
        {
            _stream.Dispose(); // owns the SafeFileHandle after Open succeeds
            _mutex.Dispose();
            _stop.Dispose();
        }
    }

    private static IReadOnlyList<string> EnumerateInterfacePaths()
    {
        var paths = new List<string>();
        Guid hid = HidInterfaceClass;
        using SafeDeviceInfoSet devices = Native.SetupDiGetClassDevs(ref hid, null, IntPtr.Zero, 0x12);
        if (devices.IsInvalid) throw NativeError("Could not enumerate HID interface metadata.");
        for (uint index = 0; ; index++)
        {
            var info = new DeviceInterfaceData { Size = Marshal.SizeOf<DeviceInterfaceData>() };
            if (!Native.SetupDiEnumDeviceInterfaces(devices, IntPtr.Zero, ref hid, index, ref info))
            {
                if (Marshal.GetLastWin32Error() == 259) break;
                throw NativeError("Could not enumerate HID interface metadata.");
            }
            Native.SetupDiGetDeviceInterfaceDetail(devices, ref info, IntPtr.Zero, 0, out uint required, IntPtr.Zero);
            if (Marshal.GetLastWin32Error() != 122 || required < 6 || required > 65536)
                throw new IOException("Windows returned invalid HID interface metadata.");
            IntPtr detail = Marshal.AllocHGlobal((int)required);
            try
            {
                Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                if (!Native.SetupDiGetDeviceInterfaceDetail(devices, ref info, detail, required, out _, IntPtr.Zero))
                    throw NativeError("Could not read HID interface metadata.");
                string path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4), ((int)required - 4) / 2) ?? "";
                int end = path.IndexOf('\0');
                if (end >= 0) paths.Add(path[..end]);
            }
            finally { Marshal.FreeHGlobal(detail); }
        }
        return paths;
    }

    private static IOException NativeError(string message)
        => new(message, new Win32Exception(Marshal.GetLastWin32Error()));

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInterfaceData
    {
        internal int Size;
        internal Guid InterfaceClass;
        internal int Flags;
        internal UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidAttributes
    {
        internal int Size;
        internal ushort VendorId, ProductId, VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidCapabilities
    {
        internal ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        internal ushort[] Reserved;
        internal ushort LinkCollectionNodes, InputButtonCaps, InputValueCaps, InputDataIndices;
        internal ushort OutputButtonCaps, OutputValueCaps, OutputDataIndices;
        internal ushort FeatureButtonCaps, FeatureValueCaps, FeatureDataIndices;
    }

    private sealed class SafeDeviceInfoSet : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeDeviceInfoSet() : base(true) { }
        protected override bool ReleaseHandle() => Native.SetupDiDestroyDeviceInfoList(handle);
    }

    private static class Native
    {
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeDeviceInfoSet SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiEnumDeviceInterfaces(SafeDeviceInfoSet devices, IntPtr device, ref Guid classGuid, uint index, ref DeviceInterfaceData data);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceInterfaceDetail(SafeDeviceInfoSet devices, ref DeviceInterfaceData data, IntPtr detail, uint size, out uint required, IntPtr device);
        [DllImport("setupapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiDestroyDeviceInfoList(IntPtr devices);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        internal static extern bool HidD_GetAttributes(SafeFileHandle handle, ref HidAttributes attributes);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        internal static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
        [DllImport("hid.dll")]
        [return: MarshalAs(UnmanagedType.U1)]
        internal static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid.dll")]
        internal static extern int HidP_GetCaps(IntPtr data, out HidCapabilities capabilities);
        [DllImport("hid.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        internal static extern bool HidD_FlushQueue(SafeFileHandle handle);
    }
}
