using System.IO;
using TeamConnect.Client.Services;
using Velopack;

namespace TeamConnect.Client;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Must run first: handles Velopack install/update/uninstall hooks and exits early for them.
        VelopackApp.Build()
            .OnAfterInstallFastCallback(_ => TryRun(LaunchLinks.Register))
            .OnAfterUpdateFastCallback(_ => TryRun(LaunchLinks.Register))
            .OnBeforeUninstallFastCallback(_ => TryRun(LaunchLinks.Unregister))
            .Run();

        // A teamconnect:// link goes to a TeamConnect that is already running; only without one does this start a new one.
        var link = LaunchLinks.FindLink(args);
        if (link is not null && LaunchLinks.TrySendToRunningInstance(link))
            return;

        App.PendingLaunchLink = link;
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }

    // The link handler is a convenience: failing to (un)register it must not fail the install or uninstall.
    private static void TryRun(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }
}
