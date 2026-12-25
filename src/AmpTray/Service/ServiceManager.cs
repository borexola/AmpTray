using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using System.Threading;

namespace AmpTray.Service;

/// <summary>Installs, removes and queries the "AmpTray" Windows service using sc.exe; needs an elevated process.</summary>
public static class ServiceManager
{
    public const string Name = "AmpTray";
    private const string DisplayName = "AmpTray background monitor";
    private const string Description = "Keeps the AmpTray power-cable logging and auto-shutdown rules running from boot, before anyone signs in. Read-only towards the WireView device.";

    // Asking the Service Control Manager can take as long as it likes: the widget's timers ask on a
    // background thread and work with the last definite answer (see ServiceStatus for the rules).
    private static readonly ServiceStatus Status = new(() => QueryRunning(Name));

    /// <summary>
    /// Raised after every definite answer and when what was known is dropped (install, removal). On a
    /// background thread, or on the caller's after an install or removal; handlers must not block.
    /// </summary>
    public static event Action? StatusUpdated
    {
        add => Status.Updated += value;
        remove => Status.Updated -= value;
    }

    /// <summary>The rule for who reads the PSU, on this status. One per widget, used on its UI thread.</summary>
    public static PsuOwnership NewPsuOwnership() => new(Status);

    public static bool IsInstalled()
    {
        try
        {
            using var sc = new ServiceController(Name);
            _ = sc.Status;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Asks now, on the caller's thread (Settings, on a click). May take as long as the system does.</summary>
    public static bool IsRunning() => QueryRunning(Name) == true;

    private const int ServiceDoesNotExist = 1060;

    /// <summary>
    /// True: running or starting. False: stopped, or no such service. Null: could not tell (the question
    /// failed) or neither (stopping, pausing): then nobody may conclude that the service has let go of
    /// the PSU, nor that it is there to act.
    /// </summary>
    internal static bool? QueryRunning(string name)
    {
        using var diagnostic = Logging.FreezeDiagnostics.Measure(Logging.FreezeEvent.ServiceQuery);
        try
        {
            using var sc = new ServiceController(name);
            return sc.Status switch
            {
                ServiceControllerStatus.Running or ServiceControllerStatus.StartPending => true,
                ServiceControllerStatus.Stopped => false,
                _ => null,
            };
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: ServiceDoesNotExist })
        {
            return false;
        }
        catch (Exception ex)
        {
            Logging.FreezeDiagnostics.Error(Logging.FreezeEvent.ServiceQuery, ex);
            return null;
        }
    }

    /// <summary>True when the service is fully stopped or not installed.</summary>
    private static bool IsStopped()
    {
        try
        {
            using var sc = new ServiceController(Name);
            return sc.Status == ServiceControllerStatus.Stopped;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>IsRunning, re-checked at most every 10 s (called from the widget's sample loop).</summary>
    /// <summary>
    /// The last definite answer to "is the service running", without waiting for one; asked again in the
    /// background when due. Null when there is none yet, or none newer than <paramref name="maxAge"/>.
    /// </summary>
    public static bool? RunningLastKnown(TimeSpan? maxAge = null) => Status.LastKnown(maxAge);

    /// <summary>
    /// For what is shown (the FPS slot's "no service" hint): the last definite answer, however old, and
    /// "running" while there is none. Never blocks. Who reads the PSU is decided by
    /// <see cref="PsuOwnership"/>, which asks for more than this.
    /// </summary>
    public static bool IsRunningCached() => Status.LastKnown() ?? true;

    /// <summary>Elevated entry point (AmpTray.exe /install-service). Returns a process exit code.</summary>
    public static int Install()
    {
        try
        {
            // Machine-wide settings folder; signed-in users must be able to update service.json.
            Directory.CreateDirectory(ServiceSettings.Folder);
            Run("icacls.exe", $"\"{ServiceSettings.Folder}\" /grant *S-1-5-32-545:(OI)(CI)M /T /Q"); // BUILTIN\Users: modify
            if (!File.Exists(ServiceSettings.FilePath))
            {
                // Seed from the invoking user's settings when there are any (UAC keeps the same user profile).
                var seed = File.Exists(Path.Combine(Settings.AppDataFolder, "settings.json"))
                    ? ServiceSettings.FromUser(Settings.Load())
                    : new ServiceSettings();
                seed.TrySave();
            }

            string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the executable path.");
            string bin = $"\\\"{exe}\\\" /service";
            // 1072 = ERROR_SERVICE_MARKED_FOR_DELETE: an uninstall just before (installer upgrade) has not finished.
            const int MarkedForDelete = 1072;
            (int Code, string Output) result = default;
            for (int attempt = 0; attempt < 15; attempt++)
            {
                result = IsInstalled()
                    ? Run("sc.exe", $"config {Name} binPath= \"{bin}\" start= auto DisplayName= \"{DisplayName}\" obj= LocalSystem")
                    : Run("sc.exe", $"create {Name} binPath= \"{bin}\" start= auto DisplayName= \"{DisplayName}\" obj= LocalSystem");
                if (result.Code != MarkedForDelete) break;
                Thread.Sleep(1000);
            }
            Check(result);
            Run("sc.exe", $"description {Name} \"{Description}\"");
            Run("sc.exe", $"failure {Name} reset= 86400 actions= restart/5000/restart/30000/restart/60000");
            // Let signed-in users start and stop the service (installer upgrades and the widget), not reconfigure it.
            Run("sc.exe", $"sdset {Name} D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWRPWPLOCRRC;;;IU)(A;;CCLCSWRPWPLOCRRC;;;SU)(A;;CCLCSWRPWPLOCRRC;;;AU)");
            if (!IsRunning()) Run("sc.exe", $"start {Name}");
            ServiceSettings.Log($"Service installed from {exe}");
            return 0;
        }
        catch (Exception ex)
        {
            ServiceSettings.Log("Service install failed: " + ex.Message);
            return 1;
        }
    }

    /// <summary>Elevated entry point (AmpTray.exe /uninstall-service).</summary>
    public static int Uninstall()
    {
        try
        {
            if (!IsInstalled()) return 0;
            Run("sc.exe", $"stop {Name}");
            // Wait for Stopped, not just "not running": a service still in StopPending is only marked for
            // deletion, and a reinstall right after it fails with 1072.
            for (int i = 0; i < 60 && !IsStopped(); i++) Thread.Sleep(500);
            Check(Run("sc.exe", $"delete {Name}"));
            for (int i = 0; i < 20 && IsInstalled(); i++) Thread.Sleep(500);
            ServiceSettings.Log("Service removed");
            return 0;
        }
        catch (Exception ex)
        {
            ServiceSettings.Log("Service removal failed: " + ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// Stops the service and waits until it has stopped, leaving it registered. For the installer undoing a failed
    /// upgrade: the files can only be put back once nothing runs from them.
    /// </summary>
    public static int Stop()
    {
        try
        {
            if (!IsInstalled()) return 0;
            Run("sc.exe", $"stop {Name}");
            for (int i = 0; i < 60 && !IsStopped(); i++) Thread.Sleep(500);
            ServiceSettings.Log(IsStopped() ? "Service stopped" : "Service did not stop in time");
            return IsStopped() ? 0 : 1;
        }
        catch (Exception ex)
        {
            ServiceSettings.Log("Service stop failed: " + ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// Runs this exe elevated with the given switch (UAC prompt) and waits for it.
    /// Returns false if the user declined or the command failed.
    /// </summary>
    public static bool RunElevated(string switchArg)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, switchArg) { UseShellExecute = true, Verb = "runas" });
            if (p == null) return false;
            p.WaitForExit(120_000);
            // What was known about the service is void now, whatever the exit code says: only the system's
            // answer to a question put from here on counts (a removal can report success with the service
            // still stopping; an install with the service not started).
            Status.Invalidate();
            return p.HasExited && p.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false; // UAC declined
        }
        catch
        {
            return false;
        }
    }

    private static (int Code, string Output) Run(string file, string args)
    {
        using var p = Process.Start(new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException($"{file} could not be started.");
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(60_000);
        return (p.ExitCode, output.Trim());
    }

    private static void Check((int Code, string Output) r)
    {
        if (r.Code != 0) throw new InvalidOperationException(r.Output.Length > 0 ? r.Output : $"exit code {r.Code}");
    }
}
