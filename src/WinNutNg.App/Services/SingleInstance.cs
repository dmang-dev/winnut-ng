using WinNutNg.Core.Settings;

namespace WinNutNg.App.Services;

/// <summary>
/// Keeps one copy running per Windows session; a second launch asks the first to show itself. A copy with its own data
/// folder (<see cref="AppPaths.HomeOverrideVariable"/>: portable use, testing) is a separate setup and runs beside it.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private static readonly string Scope = AppPaths.IsOverridden
        ? "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(AppPaths.RoamingDataDirectory.ToUpperInvariant())))[..16]
        : string.Empty;

    private static readonly string MutexName = @"Local\WinNUT-ng.SingleInstance" + Scope;
    private static readonly string EventName = @"Local\WinNUT-ng.Activate" + Scope;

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

    /// <summary>A copy is running in this session with these data folders.</summary>
    public static bool IsRunning
    {
        get
        {
            if (!Mutex.TryOpenExisting(MutexName, out var mutex))
            {
                return false;
            }

            mutex.Dispose();
            return true;
        }
    }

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
