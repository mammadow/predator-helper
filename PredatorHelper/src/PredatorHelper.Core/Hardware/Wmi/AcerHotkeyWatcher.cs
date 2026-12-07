namespace PredatorHelper.Core.Hardware.Wmi;

public readonly record struct AcerHotkeyEvent(
    string SourceClass,
    byte[] EventDetail,
    DateTimeOffset Timestamp);

public sealed class AcerHotkeyWatcher : IDisposable
{
    public const string AcerGenericEventClass = "AcerGenericEvent";
    public const string ApGeEventClass = "APGeEvent";

    private static readonly string[] EventClasses = [AcerGenericEventClass, ApGeEventClass];

    private readonly IWmiTransport _transport;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly object _gate = new();
    private int _disposed;

    public AcerHotkeyWatcher(IWmiTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
    }

    public event Action<AcerHotkeyEvent>? HotkeyReceived;

    public HardwareResult Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_subscriptions.Count > 0)
            {
                return HardwareResult.Ok();
            }

            foreach (string eventClass in EventClasses)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    DisposeSubscriptionsLocked();
                    ObjectDisposedException.ThrowIf(true, this);
                }

                HardwareResult<IDisposable> subscription = _transport.SubscribeEvent(
                    eventClass,
                    detail => OnEventArrived(eventClass, detail));

                if (!subscription.IsOk)
                {
                    DisposeSubscriptionsLocked();
                    return HardwareResult.Fail(subscription.Status, subscription.Message, subscription.FirmwareCode);
                }

                if (Volatile.Read(ref _disposed) != 0)
                {
                    subscription.Value!.Dispose();
                    DisposeSubscriptionsLocked();
                    ObjectDisposedException.ThrowIf(true, this);
                }

                _subscriptions.Add(subscription.Value!);
            }

            return HardwareResult.Ok();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            DisposeSubscriptionsLocked();
        }
    }

    private void OnEventArrived(string sourceClass, byte[] detail)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        byte[] payload = detail ?? [];
        HotkeyReceived?.Invoke(new AcerHotkeyEvent(sourceClass, payload, DateTimeOffset.UtcNow));
    }

    private void DisposeSubscriptionsLocked()
    {
        try
        {
            foreach (IDisposable subscription in _subscriptions)
            {
                subscription.Dispose();
            }
        }
        finally
        {
            _subscriptions.Clear();
        }
    }
}
