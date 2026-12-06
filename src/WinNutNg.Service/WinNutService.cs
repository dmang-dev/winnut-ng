using System.ServiceProcess;

namespace WinNutNg.Service;

/// <summary>The Windows service wrapper around <see cref="ServiceHost"/>. Run it with <see cref="ServiceBase.Run(ServiceBase)"/>.</summary>
public sealed class WinNutService : ServiceBase
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);

    private readonly string _version;
    private readonly Func<WinNutNg.Core.Engine.UpsEvent, string>? _describeEvent;
    private ServiceHost? _host;
    private IDisposable? _sleep;

    /// <param name="describeEvent">Words an event for <c>{message}</c> in actions; English if not given.</param>
    public WinNutService(string version, Func<WinNutNg.Core.Engine.UpsEvent, string>? describeEvent = null)
    {
        _version = version;
        _describeEvent = describeEvent;
        ServiceName = ServiceHost.ServiceName;
        // Sleep and wake come from ServiceHost.FollowSleep instead: .NET queues OnPowerEvent on the thread pool, so it
        // neither holds sleep up nor keeps suspend and resume in order.
        CanShutdown = true;
        CanStop = true;
    }

    protected override void OnStart(string[] args)
    {
        _host = new ServiceHost(new ServiceHostOptions
        {
            Version = _version,
            AutoUpdate = true,
            WriteEventLog = true,
            Engine = new WinNutNg.Core.Engine.MonitoringEngineOptions { DescribeEvent = _describeEvent },
        });
        _host.Start();
        _sleep = _host.FollowSleep();
    }

    protected override void OnStop() => StopHost();

    protected override void OnShutdown() => StopHost();

    private void StopHost()
    {
        Interlocked.Exchange(ref _sleep, null)?.Dispose();
        var host = Interlocked.Exchange(ref _host, null);
        host?.DisposeAsync().AsTask().Wait(StopTimeout);
    }
}
