using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using AmpTray.Logging;
using AmpTray.Overlay;

namespace AmpTray.Platform;

/// <summary>What AmpTray's overlay window is doing, for the status line in Settings.</summary>
public enum OverlayWindowState
{
    /// <summary>Not asked for, or being started.</summary>
    Off,
    /// <summary>Running with uiAccess; no full-screen program is in front.</summary>
    Waiting,
    /// <summary>On screen above a full-screen program.</summary>
    Shown,
    /// <summary>The overlay program is missing, not signed for this PC, or Windows did not give it uiAccess.</summary>
    NotAvailable,
    /// <summary>Something else went wrong; <see cref="OverlayWindowHost.Error"/> says what.</summary>
    Failed,
}

/// <summary>
/// Runs AmpTray's overlay program (AmpTray.Overlay.exe, in AmpTray's folder) while the in-game overlay is drawn by
/// AmpTray's own window: creates the shared memory, starts the program, hands it the lines and tells it to stop.
/// The program has a uiAccess manifest, so it starts only when it is signed for this PC (the installer's overlay
/// option) and is under Program Files; anything else ends as <see cref="OverlayWindowState.NotAvailable"/>, logged
/// once, and is tried again at most every <see cref="RetryAfter"/> or when the setting is switched again.
/// </summary>
public sealed class OverlayWindowHost
{
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(60);
    /// <summary>How long the overlay program gets to leave by itself before it is ended.</summary>
    public static readonly TimeSpan LeaveWithin = TimeSpan.FromSeconds(2);
    /// <summary>A uiAccess program that Windows refuses to start: "The requested operation requires elevation" / "A referral was returned from the server".</summary>
    private const int ERROR_ELEVATION_REQUIRED = 740, ERROR_DS_REFERRAL = 8235;

    public static string ExePath => Path.Combine(AppContext.BaseDirectory, OverlaySigning.OverlayExe);

    private readonly object _gate = new();
    private OverlayWindowMemory? _memory;
    private Process? _process;
    private Task _leaving = Task.CompletedTask;
    private bool _running;          // started and not yet seen to have ended
    private DateTime _triedAt = DateTime.MinValue;
    private OverlayWindowState _failure = OverlayWindowState.Off;
    private string _error = "";
    private bool _logged, _closed;

    /// <summary>The text of what went wrong while <see cref="State"/> is <see cref="OverlayWindowState.Failed"/>.</summary>
    public string Error { get { lock (_gate) return _error; } }

    public OverlayWindowState State
    {
        get
        {
            lock (_gate)
            {
                if (_failure != OverlayWindowState.Off) return _failure;
                if (!_running || _memory == null) return OverlayWindowState.Off;
                var status = _memory.Status;
                if (!status.HasFlag(OverlayWindowStatus.Started)) return OverlayWindowState.Off;
                if (!status.HasFlag(OverlayWindowStatus.UiAccess)) return OverlayWindowState.NotAvailable;
                return status.HasFlag(OverlayWindowStatus.Shown) ? OverlayWindowState.Shown : OverlayWindowState.Waiting;
            }
        }
    }

    /// <summary>
    /// Called while the overlay is on (twice a second): writes the lines when they changed and keeps the overlay
    /// program running, within the limits on trying again.
    /// </summary>
    public void Update(IReadOnlyList<OverlayLine> lines)
    {
        lock (_gate)
        {
            if (_closed) return;
            try
            {
                _memory ??= OverlayWindowMemory.Create((uint)Environment.ProcessId);
                _memory.WriteLines(lines);
            }
            catch (Exception ex)
            {
                Fail(OverlayWindowState.Failed, ex.Message, "The overlay window's shared memory could not be made", ex);
                return;
            }

            if (_running && HasEnded()) Ended();
            if (_running || !_leaving.IsCompleted) return; // one at a time: the last one is still on its way out
            if (DateTime.UtcNow - _triedAt < RetryAfter) return;
            Start();
        }
    }

    private void Start()
    {
        _triedAt = DateTime.UtcNow;
        string exe = ExePath;
        if (!File.Exists(exe))
        {
            Fail(OverlayWindowState.NotAvailable, "", "The overlay window is not available: AmpTray.Overlay.exe is not in AmpTray's folder");
            return;
        }
        // Windows starts a uiAccess program only with a signature it trusts on this PC. Looked at first, so that an
        // unsigned copy (the portable zip, an install without the overlay option) is never handed to the shell.
        int trust = Authenticode.Verify(exe);
        if (trust != 0)
        {
            Fail(OverlayWindowState.NotAvailable, "", "The overlay window is not available: AmpTray.Overlay.exe is not signed for this PC (install AmpTray with the installer's overlay option)", null, ("code", $"0x{trust:X8}"));
            return;
        }
        try
        {
            _memory!.SetStop(false);
            _memory.ClearStatus();
            // Through the shell: CreateProcess refuses a uiAccess program (error 740).
            _process = Process.Start(new ProcessStartInfo(exe, "/parent:" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                UseShellExecute = true,
                ErrorDialog = false,
                WorkingDirectory = AppContext.BaseDirectory,
            });
            _running = true;
            _failure = OverlayWindowState.Off;
            _error = "";
            AppLog.Info("overlay", "window-start", "Overlay window started", ("pid", _process?.Id));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is ERROR_ELEVATION_REQUIRED or ERROR_DS_REFERRAL)
        {
            Fail(OverlayWindowState.NotAvailable, "", "The overlay window is not available: Windows did not start AmpTray.Overlay.exe with uiAccess", ex, ("code", ex.NativeErrorCode));
        }
        catch (Exception ex)
        {
            Fail(OverlayWindowState.Failed, ex.Message, "The overlay window could not be started", ex, ("code", (ex as Win32Exception)?.NativeErrorCode));
        }
    }

    /// <summary>The overlay program we started is no longer there.</summary>
    private bool HasEnded()
    {
        try
        {
            if (_process != null) return _process.HasExited;
        }
        catch
        {
            // The handle does not let us ask (the overlay program runs a level above AmpTray): go by the process list.
        }
        // No handle from the shell, or one that tells nothing: go by what the program wrote about itself.
        uint pid = _memory!.OverlayPid;
        if (pid == 0) return DateTime.UtcNow - _triedAt > TimeSpan.FromSeconds(10);
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return false;
        }
        catch (ArgumentException)
        {
            return true; // no such process
        }
        catch
        {
            return false;
        }
    }

    /// <summary>It ended without being told to: say why once, and try again after <see cref="RetryAfter"/>.</summary>
    private void Ended()
    {
        int? code = null;
        try { code = _process?.ExitCode; } catch { }
        var status = _memory!.Status;
        _process?.Dispose();
        _process = null;
        _running = false;
        _triedAt = DateTime.UtcNow;
        if (status.HasFlag(OverlayWindowStatus.Started) && !status.HasFlag(OverlayWindowStatus.UiAccess))
            Fail(OverlayWindowState.NotAvailable, "", "The overlay window is not available: Windows did not give AmpTray.Overlay.exe uiAccess", null, ("code", code));
        else
            Fail(OverlayWindowState.Failed, "AmpTray.Overlay.exe: " + (code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"), "The overlay window ended by itself", null, ("code", code));
    }

    private void Fail(OverlayWindowState state, string error, string message, Exception? ex = null, params (string Key, object? Value)[] data)
    {
        _failure = state;
        _error = error;
        _triedAt = DateTime.UtcNow;
        if (_logged) return;
        _logged = true; // once, until the setting is switched again
        AppLog.Warn("overlay", "window-unavailable", message, ex, data);
    }

    /// <summary>
    /// The overlay is switched off or drawn by something else: tells the overlay program to exit, and ends it if it
    /// has not left within <see cref="LeaveWithin"/>. Does not wait. The next <see cref="Update"/> starts afresh.
    /// </summary>
    public void Stop()
    {
        lock (_gate) StopLocked();
    }

    private void StopLocked()
    {
        _failure = OverlayWindowState.Off;
        _error = "";
        _logged = false;
        _triedAt = DateTime.MinValue;
        if (_memory == null) return;
        try { _memory.SetStop(true); } catch { }
        if (!_running) return;
        _running = false;
        var process = _process;
        _process = null;
        if (process == null)
        {
            try { process = Process.GetProcessById((int)_memory.OverlayPid); } catch { return; }
        }
        AppLog.Info("overlay", "window-stop", "Overlay window told to stop");
        _leaving = Task.Run(() =>
        {
            try
            {
                if (process.WaitForExit((int)LeaveWithin.TotalMilliseconds)) return;
                AppLog.Warn("overlay", "window-kill", "The overlay window did not leave in time and is ended");
                process.Kill();
            }
            catch (Exception ex)
            {
                AppLog.Warn("overlay", "window-kill", "The overlay window could not be ended", ex);
            }
            finally
            {
                process.Dispose();
            }
        });
    }

    /// <summary>AmpTray exits: as <see cref="Stop"/>, then waits until the overlay program is gone and frees the memory. Nothing starts after this.</summary>
    public void Close()
    {
        Task leaving;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            StopLocked();
            leaving = _leaving;
        }
        try { leaving.Wait(LeaveWithin + TimeSpan.FromSeconds(1)); } catch { }
        lock (_gate)
        {
            _memory?.Dispose();
            _memory = null;
        }
    }
}
