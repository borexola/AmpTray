using System;
using System.ServiceProcess;

namespace AmpTray.Service;

/// <summary>Windows service host: the same exe started by the Service Control Manager with /service.</summary>
public sealed class AmpTrayService : ServiceBase
{
    private BackgroundMonitor? _monitor;

    public AmpTrayService()
    {
        ServiceName = ServiceManager.Name;
        CanStop = true;
        CanShutdown = true;
        CanHandlePowerEvent = true;
        AutoLog = false;
    }

    protected override bool OnPowerEvent(PowerBroadcastStatus status)
    {
        if (status == PowerBroadcastStatus.ResumeSuspend || status == PowerBroadcastStatus.ResumeAutomatic)
            _monitor?.OnResume();
        return true;
    }

    protected override void OnStart(string[] args)
    {
        using var diagnostic = Logging.FreezeDiagnostics.Measure(Logging.FreezeEvent.ServiceStart);
        try
        {
            _monitor = new BackgroundMonitor();
            _monitor.Start();
        }
        catch (Exception ex)
        {
            Logging.FreezeDiagnostics.Fatal(ex);
            ServiceSettings.Log("Service failed to start: " + ex);
            ExitCode = 1;
            throw;
        }
    }

    protected override void OnStop() => StopMonitor();

    protected override void OnShutdown() => StopMonitor();

    private void StopMonitor()
    {
        using var diagnostic = Logging.FreezeDiagnostics.Measure(Logging.FreezeEvent.ServiceStop);
        _monitor?.Dispose();
        _monitor = null;
    }
}
