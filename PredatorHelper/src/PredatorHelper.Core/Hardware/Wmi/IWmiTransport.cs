namespace PredatorHelper.Core.Hardware.Wmi;

public sealed record WmiMethodOutput(IReadOnlyDictionary<string, object?> Properties);

public interface IWmiTransport
{
    HardwareResult<WmiMethodOutput> InvokeInstanceMethod(
        string className,
        string methodName,
        IReadOnlyDictionary<string, object> inputs);

    HardwareResult<IDisposable> SubscribeEvent(
        string className,
        Action<byte[]> onEventDetail);
}
