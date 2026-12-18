using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.Wmi;

public sealed class SystemManagementWmiTransport : IWmiTransport
{
    private const int HResultAccessDenied = unchecked((int)0x80070005);
    private const int HResultWbemAccessDenied = unchecked((int)0x80041003);
    private const int HResultWbemNotFound = unchecked((int)0x80041002);
    private const int HResultWbemInvalidClass = unchecked((int)0x80041010);

    private const int HResultRpcDisconnected = unchecked((int)0x80010108);
    private const int HResultRpcServerUnavailable = unchecked((int)0x800706BA);
    private const int HResultRpcCallFailed = unchecked((int)0x800706BE);
    private const int HResultWbemTransportFailure = unchecked((int)0x80041015);

    private readonly string _scopePath;
    private readonly object _instanceSync = new();
    private readonly Dictionary<string, ManagementObject> _instances = new(StringComparer.OrdinalIgnoreCase);

    public SystemManagementWmiTransport(string scopePath = @"root\wmi")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopePath);
        _scopePath = scopePath;
    }

    public HardwareResult<WmiMethodOutput> InvokeInstanceMethod(
        string className,
        string methodName,
        IReadOnlyDictionary<string, object> inputs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(className);
        ArgumentException.ThrowIfNullOrWhiteSpace(methodName);
        ArgumentNullException.ThrowIfNull(inputs);

        // One WMI call at a time, on an instance kept per class: reconnecting and looking the instance up again
        // cost about a third of each keyboard frame (14 ms a call instead of 10 on the PHN16-71).
        lock (_instanceSync)
        {
            try
            {
                return InvokeCore(className, methodName, inputs);
            }
            catch (Exception ex) when (IsMappedException(ex))
            {
                DropInstanceLocked(className);
                if (!IsConnectionLost(ex))
                {
                    return MapException<WmiMethodOutput>(ex, $"{className}.{methodName}");
                }
            }

            // The kept connection went away (the WMI service restarted): once more on a new one.
            try
            {
                return InvokeCore(className, methodName, inputs);
            }
            catch (Exception ex) when (IsMappedException(ex))
            {
                DropInstanceLocked(className);
                return MapException<WmiMethodOutput>(ex, $"{className}.{methodName}");
            }
        }
    }

    // Caller holds _instanceSync.
    private HardwareResult<WmiMethodOutput> InvokeCore(
        string className,
        string methodName,
        IReadOnlyDictionary<string, object> inputs)
    {
        if (!_instances.TryGetValue(className, out ManagementObject? instance))
        {
            var scope = new ManagementScope(_scopePath);
            scope.Connect();

            using var managementClass = new ManagementClass(
                scope,
                new ManagementPath(className),
                new ObjectGetOptions());

            instance = GetFirstInstance(managementClass);
            if (instance is null)
            {
                return HardwareResult<WmiMethodOutput>.Fail(
                    HardwareStatus.Unavailable,
                    $"No concrete WMI instance found for '{className}' in '{_scopePath}'.");
            }

            _instances[className] = instance;
        }

        using ManagementBaseObject? inParams = instance.GetMethodParameters(methodName);
        if (inputs.Count > 0)
        {
            if (inParams is null)
            {
                return HardwareResult<WmiMethodOutput>.Fail(
                    HardwareStatus.InvalidArgument,
                    $"WMI method '{className}.{methodName}' does not accept input parameters.");
            }

            if (!TryAssignInputs(inParams, inputs, out string? missingParam))
            {
                return HardwareResult<WmiMethodOutput>.Fail(
                    HardwareStatus.InvalidArgument,
                    $"Unknown WMI input parameter '{missingParam}' for '{className}.{methodName}'.");
            }
        }

        using ManagementBaseObject? outParams = instance.InvokeMethod(methodName, inParams, options: null);
        var properties = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (outParams is not null)
        {
            foreach (PropertyData property in outParams.Properties)
            {
                properties[property.Name] = property.Value;
            }
        }

        return HardwareResult<WmiMethodOutput>.Ok(new WmiMethodOutput(properties));
    }

    private void DropInstanceLocked(string className)
    {
        if (_instances.Remove(className, out ManagementObject? instance))
        {
            instance.Dispose();
        }
    }

    private static bool IsConnectionLost(Exception ex) =>
        ex.HResult is HResultRpcDisconnected or HResultRpcServerUnavailable or HResultRpcCallFailed
            or HResultWbemTransportFailure ||
        ex is ManagementException { ErrorCode: ManagementStatus.TransportFailure };

    public HardwareResult<IDisposable> SubscribeEvent(
        string className,
        Action<byte[]> onEventDetail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(className);
        ArgumentNullException.ThrowIfNull(onEventDetail);

        ManagementEventWatcher? watcher = null;
        try
        {
            var scope = new ManagementScope(_scopePath);
            scope.Connect();

            var query = new WqlEventQuery { EventClassName = className };
            watcher = new ManagementEventWatcher(scope, query);
            watcher.EventArrived += (_, args) =>
            {
                byte[]? detail;
                using (ManagementBaseObject? evt = args.NewEvent)
                {
                    if (!TryExtractEventDetail(evt, out byte[] extracted))
                    {
                        return;
                    }

                    detail = extracted;
                }

                onEventDetail(detail);
            };
            watcher.Start();

            return HardwareResult<IDisposable>.Ok(new WmiEventSubscription(watcher));
        }
        catch (Exception ex) when (IsMappedException(ex))
        {
            watcher?.Dispose();
            return MapException<IDisposable>(ex, className);
        }
    }

    private static ManagementObject? GetFirstInstance(ManagementClass managementClass)
    {
        using ManagementObjectCollection instances = managementClass.GetInstances();
        ManagementObject? first = null;
        try
        {
            foreach (ManagementBaseObject item in instances)
            {
                if (first is null && item is ManagementObject mo)
                {
                    first = mo;
                }
                else
                {
                    item.Dispose();
                }
            }

            return first;
        }
        catch
        {
            first?.Dispose();
            throw;
        }
    }

    private static bool TryAssignInputs(
        ManagementBaseObject inParams,
        IReadOnlyDictionary<string, object> inputs,
        out string? missingParam)
    {
        var validNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PropertyData prop in inParams.Properties)
        {
            validNames.Add(prop.Name);
        }

        foreach (KeyValuePair<string, object> kvp in inputs)
        {
            if (!validNames.Contains(kvp.Key))
            {
                missingParam = kvp.Key;
                return false;
            }

            inParams[kvp.Key] = kvp.Value;
        }

        missingParam = null;
        return true;
    }

    private static bool TryExtractEventDetail(ManagementBaseObject? eventObj, out byte[] detail)
    {
        detail = [];
        if (eventObj is null)
        {
            return false;
        }

        foreach (PropertyData prop in eventObj.Properties)
        {
            if (!string.Equals(prop.Name, "EventDetail", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return TryConvertEventDetailValue(prop.Value, out detail);
        }

        return false;
    }

    internal static bool TryConvertEventDetailValue(object? rawValue, out byte[] detail)
    {
        detail = [];
        if (rawValue is byte[] bytes)
        {
            detail = bytes;
            return true;
        }

        if (rawValue is Array array && array.Rank == 1)
        {
            try
            {
                int lower = array.GetLowerBound(0);
                var buffer = new byte[array.Length];
                for (int i = 0; i < array.Length; i++)
                {
                    buffer[i] = Convert.ToByte(array.GetValue(lower + i), CultureInfo.InvariantCulture);
                }

                detail = buffer;
                return true;
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or ArgumentException)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsMappedException(Exception ex) =>
        ex is UnauthorizedAccessException or ManagementException or COMException or PlatformNotSupportedException;

    private static HardwareResult<T> MapException<T>(Exception ex, string context)
    {
        HardwareStatus status = ex switch
        {
            UnauthorizedAccessException => HardwareStatus.AccessDenied,
            PlatformNotSupportedException => HardwareStatus.Unavailable,
            ManagementException mex => mex.ErrorCode switch
            {
                ManagementStatus.AccessDenied => HardwareStatus.AccessDenied,
                ManagementStatus.InvalidClass
                    or ManagementStatus.NotFound
                    or ManagementStatus.InvalidNamespace
                    or ManagementStatus.InvalidMethod => HardwareStatus.Unavailable,
                ManagementStatus.InvalidParameter => HardwareStatus.InvalidArgument,
                _ => HardwareStatus.TransportError,
            },
            COMException cex => cex.HResult switch
            {
                HResultAccessDenied or HResultWbemAccessDenied => HardwareStatus.AccessDenied,
                HResultWbemNotFound or HResultWbemInvalidClass => HardwareStatus.Unavailable,
                _ => HardwareStatus.TransportError,
            },
            _ => HardwareStatus.TransportError,
        };

        return HardwareResult<T>.Fail(status, $"WMI call '{context}' failed: {ex.Message}");
    }

    private sealed class WmiEventSubscription(ManagementEventWatcher watcher) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                watcher.Stop();
            }
            catch (ManagementException)
            {
            }
            catch (COMException)
            {
            }
            finally
            {
                watcher.Dispose();
            }
        }
    }
}
