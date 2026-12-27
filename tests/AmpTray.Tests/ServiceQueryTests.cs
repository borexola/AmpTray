using System;
using System.Collections.Generic;
using System.Linq;
using System.ServiceProcess;
using AmpTray.Service;
using Xunit;

namespace AmpTray.Tests;

/// <summary>
/// What the Windows service controller's answers are taken to mean. Asks about services that are
/// on any Windows and about one that is on none; changes nothing.
/// </summary>
public sealed class ServiceQueryTests
{
    [Fact]
    public void A_service_that_does_not_exist_is_definitely_not_running()
    {
        Assert.False(ServiceManager.QueryRunning("AmpTrayNoSuchService" + Guid.NewGuid().ToString("N")));
    }

    /// <summary>
    /// Services found in the wanted state before and after the question, with the answers they got.
    /// One that changed state meanwhile proves nothing either way and is left out.
    /// </summary>
    private static List<bool?> AnswersFor(ServiceControllerStatus wanted)
    {
        var answers = new List<bool?>();
        var services = ServiceController.GetServices();
        try
        {
            foreach (var service in services.Where(s => s.Status == wanted).Take(12))
            {
                bool? answer = ServiceManager.QueryRunning(service.ServiceName);
                service.Refresh();
                if (service.Status == wanted) answers.Add(answer);
            }
        }
        finally { foreach (var s in services) s.Dispose(); }
        return answers;
    }

    [Fact]
    public void A_running_service_is_running()
    {
        var answers = AnswersFor(ServiceControllerStatus.Running);
        Assert.NotEmpty(answers); // Windows without a single running service does not run this test either
        Assert.All(answers, answer => Assert.True(answer));
    }

    [Fact]
    public void A_stopped_service_is_definitely_not_running()
    {
        var answers = AnswersFor(ServiceControllerStatus.Stopped);
        Assert.NotEmpty(answers); // every Windows has stopped, manually started services
        Assert.All(answers, answer => Assert.False(answer));
    }

    [Fact]
    public void A_name_the_service_controller_rejects_is_unknown_not_stopped()
    {
        // Not "no such service": the question itself cannot be put. Nobody may read that as "stopped".
        Assert.Null(ServiceManager.QueryRunning(new string('x', 300)));
    }
}
