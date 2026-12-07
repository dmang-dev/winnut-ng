using System.ServiceProcess;
using WinNutNg.Core.Settings;
using WinNutNg.Service;

namespace WinNutNg.App;

/// <summary>
/// One exe for both roles: <c>--service</c> runs the Windows service (started by the Service Control Manager), anything
/// else the app. Keeping one self-contained exe avoids shipping the .NET runtime twice.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (Has(args, "--service"))
        {
            // SYSTEM has no language setting of its own: {message} follows the machine's display language.
            ServiceBase.Run(new WinNutService(AppController.Version, Localization.EventText.Describe));
            return 0;
        }

        if (Has(args, "--service-console"))
        {
            // The service's work without the Service Control Manager, for development. Runs until the process is ended.
            var host = new ServiceHost(new ServiceHostOptions
            {
                Version = AppController.Version,
                SecureDataDirectory = !AppPaths.IsOverridden,
                Engine = new WinNutNg.Core.Engine.MonitoringEngineOptions { DescribeEvent = Localization.EventText.Describe },
            });
            host.Start();
            using var sleep = host.FollowSleep();
            Thread.Sleep(Timeout.Infinite);
            GC.KeepAlive(host);
            return 0;
        }

        if (Has(args, Services.CommandLineStatus.Switch))
        {
            return Services.CommandLineStatus.Run(args);
        }

        if (Services.CommandLineImport.IsRequested(args))
        {
            return Services.CommandLineImport.Run(args);
        }

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static bool Has(string[] args, string flag) => args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
}
