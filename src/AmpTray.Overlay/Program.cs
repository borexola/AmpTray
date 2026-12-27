using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using AmpTray.Overlay;

// Every DLL this program names is one of Windows' own: looked for in System32 only.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace AmpTray.OverlayApp;

/// <summary>
/// AmpTray's in-game overlay window. Started by AmpTray as <c>AmpTray.Overlay.exe /parent:&lt;AmpTray's process id&gt;</c>;
/// shows the lines AmpTray writes to <see cref="OverlayWindowMemory"/> while a full-screen program is in front, and
/// leaves when AmpTray says so or is gone. One per Windows session.
///
/// Exit codes: 0 told to stop or AmpTray gone, 2 another copy runs, 3 no shared memory, 4 not this version's memory,
/// 5 not started by the AmpTray that owns the memory, 6 Windows did not give uiAccess.
/// </summary>
public static class Program
{
    public const string InstanceName = @"Local\AmpTray.Overlay.Instance";

    [STAThread]
    public static int Main(string[] args)
    {
        // Before anything else: from here on no DLL is taken from the working directory or from PATH.
        Native.SetDefaultDllDirectories(Native.LOAD_LIBRARY_SEARCH_SYSTEM32);
        Native.SetDllDirectoryW("");

        using var instance = new Mutex(false, InstanceName);
        bool mine;
        // A copy that was just told to stop may still be on its way out.
        try { mine = instance.WaitOne(3000); }
        catch (AbandonedMutexException) { mine = true; }
        if (!mine) return 2;
        try
        {
            using var memory = OverlayWindowMemory.TryOpen();
            if (memory == null) return 3;
            if (!memory.Valid) return 4;

            if (!TryParentPid(args, out uint parentPid) || parentPid != memory.OwnerPid) return 5;
            IntPtr parent = Native.OpenProcess(Native.SYNCHRONIZE, 0, parentPid);
            if (parent == IntPtr.Zero) return 5;
            try
            {
                uint self = Native.GetCurrentProcessId();
                bool uiAccess = HasUiAccess();
                memory.WriteStatus(OverlayWindowStatus.Started | (uiAccess ? OverlayWindowStatus.UiAccess : 0), self);
                // Without uiAccess this would be one more always-on-top window, which the widget already is.
                if (!uiAccess) return 6;

                OverlayWindow.Run(memory, parent, parentPid, self);
                memory.WriteStatus(OverlayWindowStatus.None, 0);
                return 0;
            }
            finally
            {
                Native.CloseHandle(parent);
            }
        }
        finally
        {
            instance.ReleaseMutex();
        }
    }

    private static bool TryParentPid(string[] args, out uint pid)
    {
        const string name = "/parent:";
        pid = 0;
        foreach (string a in args)
        {
            if (a.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                return uint.TryParse(a.AsSpan(name.Length), NumberStyles.None, CultureInfo.InvariantCulture, out pid);
        }
        return false;
    }

    /// <summary>Whether Windows gave this process uiAccess (TokenUIAccess). It does so only for a trusted signature and a protected folder.</summary>
    private static unsafe bool HasUiAccess()
    {
        if (Native.OpenProcessToken(Native.GetCurrentProcess(), Native.TOKEN_QUERY, out IntPtr token) == 0) return false;
        try
        {
            uint value = 0, returned;
            return Native.GetTokenInformation(token, Native.TokenUIAccess, &value, sizeof(uint), &returned) != 0 && value != 0;
        }
        finally { Native.CloseHandle(token); }
    }
}
