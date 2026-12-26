using System;
using System.Linq;
using System.ServiceProcess;
using AmpTray.Platform;
using AmpTray.Service;

namespace AmpTray;

/// <summary>
/// One executable, several modes:
///   (none)              the desktop widget
///   /service            started by the Service Control Manager; headless monitor from boot
///   /install-service    register and start the service (needs elevation; the installer and Settings call it)
///   /uninstall-service  stop and remove the service (needs elevation)
///   /stop-service       stop the service and wait for it, keeping it registered (the installer, undoing an upgrade)
///   /sign-overlay       sign the overlay program for this PC so it may show above games (needs elevation; the installer calls it)
///   /unsign-overlay     remove the certificate that made (needs elevation; the installer calls it on removal)
///   /monitor:N          run the headless monitor in this process for N seconds (developer check)
///   /settings[:Page]    open Settings    /test-alert   fire the 5 s test alert
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Before anything touches the device, the shutdown rules or the FPS counter.
        PlatformServices.Current = new WindowsPlatform();

        if (Has(args, "/service"))
        {
            using var diagnostics = Logging.FreezeDiagnostics.Start(
                ServiceSettings.Folder, Logging.FreezeRole.Service, UpdateChecker.Current);
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                Logging.FreezeDiagnostics.Fatal(e.ExceptionObject as Exception);
            // The installed service, and only it, hands its values to the widget through shared memory.
            SharedPublication.PublishFromThisProcess = true;
            ServiceBase.Run(new AmpTrayService());
            return 0;
        }
        if (Has(args, "/install-service")) return ServiceManager.Install();
        if (Has(args, "/uninstall-service")) return ServiceManager.Uninstall();
        if (Has(args, "/stop-service")) return ServiceManager.Stop();
        if (Has(args, "/sign-overlay")) return OverlaySigning.Sign();
        if (Has(args, "/unsign-overlay")) return OverlaySigning.Unsign();

        var monitor = args.FirstOrDefault(a => a.StartsWith("/monitor", StringComparison.OrdinalIgnoreCase));
        if (monitor != null)
        {
            int seconds = monitor.Contains(':') && int.TryParse(monitor[(monitor.IndexOf(':') + 1)..], out var n) ? n : 30;
            return BackgroundMonitor.RunForSeconds(seconds);
        }

        using var trace = Logging.FreezeDiagnostics.Start(
            ServiceSettings.Folder, Logging.FreezeRole.Widget, UpdateChecker.Current);
        var app = new App();
        Logging.FreezeDiagnostics.AttachUi(action => app.Dispatcher.BeginInvoke(action,
            System.Windows.Threading.DispatcherPriority.Background));
        app.InitializeComponent();
        try
        {
            return app.Run();
        }
        catch (Exception ex)
        {
            Logging.FreezeDiagnostics.Fatal(ex);
            // Nothing above this frame: log it, hand over to a fresh copy and get out of the way.
            Logging.CrashRecovery.Handle(ex, "run", app.ReleaseSingleInstance);
            return 1;
        }
    }

    private static bool Has(string[] args, string sw) => args.Any(a => a.Equals(sw, StringComparison.OrdinalIgnoreCase));
}
