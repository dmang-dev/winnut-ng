namespace WinNutNg.App.Services;

/// <summary>Keeps one copy running per Windows session; a second launch asks the first to show itself.</summary>
public sealed class SingleInstance : IDisposable
{
    private const string MutexName = @"Local\WinNUT-ng.SingleInstance";
    private const string EventName = @"Local\WinNUT-ng.Activate";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle? _activate;
    private RegisteredWaitHandle? _wait;

    public SingleInstance()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        IsFirst = createdNew;
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
    }

    public bool IsFirst { get; }

    public void SignalFirstInstance() => _activate?.Set();

    public void ListenForActivation(Action onActivate)
    {
        if (_activate is null)
        {
            return;
        }

        _wait = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) => onActivate(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public void Dispose()
    {
        _wait?.Unregister(null);
        _activate?.Dispose();
        if (IsFirst)
        {
            _mutex.ReleaseMutex();
        }

        _mutex.Dispose();
    }
}
