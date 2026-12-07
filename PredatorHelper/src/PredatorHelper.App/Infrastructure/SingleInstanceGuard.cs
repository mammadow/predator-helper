using System.Diagnostics;

namespace PredatorHelper.App.Infrastructure;

public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Local\PredatorHelper_SingleInstance";
    public const string DefaultWakeupEventName = @"Local\PredatorHelper_ShowPopupEvent";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _wakeupEvent;
    private readonly CancellationTokenSource _disposeCts = new();

    private Thread? _listenerThread;
    private int _disposed;

    public SingleInstanceGuard(
        string mutexName = DefaultMutexName,
        string wakeupEventName = DefaultWakeupEventName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mutexName);
        ArgumentException.ThrowIfNullOrWhiteSpace(wakeupEventName);

        _mutex = new Mutex(initiallyOwned: true, name: mutexName, out bool createdNew);
        IsPrimaryInstance = createdNew;
        _wakeupEvent = new EventWaitHandle(initialState: false, mode: EventResetMode.AutoReset, name: wakeupEventName);
    }

    public bool IsPrimaryInstance { get; }

    public event Action? WakeupRequested;

    public void StartListeningForWakeups()
    {
        if (!IsPrimaryInstance || Volatile.Read(ref _disposed) != 0 || _listenerThread is not null)
        {
            return;
        }

        _listenerThread = new Thread(ListenLoop)
        {
            IsBackground = true,
            Name = "PredatorHelper.SingleInstanceWakeup",
        };
        _listenerThread.Start();
    }

    public void SignalPrimaryWakeup()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _ = _wakeupEvent.Set();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[SingleInstanceGuard] Wakeup signal failed: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch
        {
            // Ignore dispose cancellation races.
        }

        if (_listenerThread is not null && Thread.CurrentThread.ManagedThreadId != _listenerThread.ManagedThreadId)
        {
            _ = _listenerThread.Join(TimeSpan.FromSeconds(1));
        }

        _wakeupEvent.Dispose();
        if (IsPrimaryInstance)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch
            {
                // Ignore if mutex ownership changed.
            }
        }

        _mutex.Dispose();
        _disposeCts.Dispose();
    }

    private void ListenLoop()
    {
        WaitHandle[] handles = [_wakeupEvent, _disposeCts.Token.WaitHandle];
        while (Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                int signaledIndex = WaitHandle.WaitAny(handles);
                if (signaledIndex == 0 && Volatile.Read(ref _disposed) == 0)
                {
                    WakeupRequested?.Invoke();
                }
                else
                {
                    break;
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[SingleInstanceGuard] Wakeup loop error: {ex.Message}");
                break;
            }
        }
    }
}
