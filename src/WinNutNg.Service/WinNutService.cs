using System.ServiceProcess;

namespace WinNutNg.Service;

/// <summary>The Windows service wrapper around <see cref="ServiceHost"/>. Run it with <see cref="ServiceBase.Run(ServiceBase)"/>.</summary>
public sealed class WinNutService : ServiceBase
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);

    private readonly string _version;
    private readonly Func<WinNutNg.Core.Engine.UpsEvent, string>? _describeEvent;
    private ServiceHost? _host;

    /// <param name="describeEvent">Words an event for <c>{message}</c> in actions; English if not given.</param>
    public WinNutService(string version, Func<WinNutNg.Core.Engine.UpsEvent, string>? describeEvent = null)
    {
        _version = version;
        _describeEvent = describeEvent;
        ServiceName = ServiceHost.ServiceName;
        CanHandlePowerEvent = true;
        CanShutdown = true;
        CanStop = true;
    }

    protected override void OnStart(string[] args)
    {
        _host = new ServiceHost(new ServiceHostOptions
        {
            Version = _version,
            Engine = new WinNutNg.Core.Engine.MonitoringEngineOptions { DescribeEvent = _describeEvent },
        });
        _host.Start();
    }

    protected override void OnStop() => StopHost();

    protected override void OnShutdown() => StopHost();

    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        switch (powerStatus)
        {
            case PowerBroadcastStatus.Suspend:
                // Windows waits for this to return before sleeping; don't hold it up for long.
                _host?.SuspendAsync().Wait(TimeSpan.FromSeconds(5));
                break;
            case PowerBroadcastStatus.ResumeSuspend or PowerBroadcastStatus.ResumeAutomatic:
                _host?.Resume();
                break;
        }

        return true;
    }

    private void StopHost()
    {
        var host = Interlocked.Exchange(ref _host, null);
        host?.DisposeAsync().AsTask().Wait(StopTimeout);
    }
}
