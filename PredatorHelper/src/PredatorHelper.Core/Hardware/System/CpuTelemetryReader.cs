using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PredatorHelper.Core.Hardware.System;

public readonly record struct CpuTelemetry(double? UsagePercent, int? EffectiveClockMhz);

public sealed class CpuTelemetryReader : IDisposable
{
    private const uint ErrorSuccess = 0u;
    private const uint PdhCstatusValidData = 0x00000000u;
    private const uint PdhCstatusNewData = 0x00000001u;
    private const uint PdhFmtDouble = 0x00000200u;
    private const uint PdhFmtNoCap100 = 0x00008000u;
    private const int InitialSampleMinIntervalMs = 60;

    private const string CounterUsageUtility = @"\Processor Information(_Total)\% Processor Utility";
    private const string CounterUsageTimeFallback = @"\Processor(_Total)\% Processor Time";
    private const string CounterPerformance = @"\Processor Information(_Total)\% Processor Performance";
    private const string CounterBaseFrequency = @"\Processor Information(_Total)\Processor Frequency";

    private readonly object _sync = new();
    private IntPtr _queryHandle;
    private IntPtr _usageCounter;
    private IntPtr _performanceCounter;
    private IntPtr _frequencyCounter;
    private long _lastCollectTimestamp;
    private bool _secondSampleCollected;
    private int _disposed;

    public CpuTelemetryReader()
    {
        try
        {
            if (NativeMethods.PdhOpenQueryW(null, IntPtr.Zero, out IntPtr queryHandle) != ErrorSuccess ||
                queryHandle == IntPtr.Zero)
            {
                return;
            }

            IntPtr usageCounter = TryAddCounter(queryHandle, CounterUsageUtility);
            if (usageCounter == IntPtr.Zero)
            {
                usageCounter = TryAddCounter(queryHandle, CounterUsageTimeFallback);
            }

            IntPtr perfCounter = TryAddCounter(queryHandle, CounterPerformance);
            IntPtr freqCounter = TryAddCounter(queryHandle, CounterBaseFrequency);

            if (usageCounter == IntPtr.Zero && perfCounter == IntPtr.Zero && freqCounter == IntPtr.Zero)
            {
                _ = NativeMethods.PdhCloseQuery(queryHandle);
                return;
            }

            _ = NativeMethods.PdhCollectQueryData(queryHandle);
            _lastCollectTimestamp = Stopwatch.GetTimestamp();

            _queryHandle = queryHandle;
            _usageCounter = usageCounter;
            _performanceCounter = perfCounter;
            _frequencyCounter = freqCounter;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            CloseQueryCore();
        }
    }

    public static int? ComputeEffectiveClockMhz(double? baseFrequencyMhz, double? performancePercent)
    {
        if (baseFrequencyMhz is not double baseMhz ||
            performancePercent is not double perfPct ||
            !double.IsFinite(baseMhz) ||
            !double.IsFinite(perfPct) ||
            baseMhz <= 0.0 ||
            perfPct <= 0.0)
        {
            return null;
        }

        double effective = baseMhz * (perfPct / 100.0);
        if (!double.IsFinite(effective) || effective <= 0.0)
        {
            return null;
        }

        return (int)Math.Round(effective, MidpointRounding.AwayFromZero);
    }

    public CpuTelemetry Read()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_queryHandle == IntPtr.Zero)
            {
                return new CpuTelemetry(null, null);
            }

            if (!_secondSampleCollected)
            {
                double elapsedMs = Stopwatch.GetElapsedTime(_lastCollectTimestamp).TotalMilliseconds;
                if (elapsedMs < InitialSampleMinIntervalMs)
                {
                    int waitMs = Math.Clamp((int)Math.Ceiling(InitialSampleMinIntervalMs - elapsedMs), 1, InitialSampleMinIntervalMs);
                    Thread.Sleep(waitMs);
                }

                _secondSampleCollected = true;
            }

            if (NativeMethods.PdhCollectQueryData(_queryHandle) != ErrorSuccess)
            {
                return new CpuTelemetry(null, null);
            }

            _lastCollectTimestamp = Stopwatch.GetTimestamp();

            double? rawUsage = TryReadDoubleCounter(_usageCounter, PdhFmtDouble | PdhFmtNoCap100);
            double? usagePercent = rawUsage is double usage && double.IsFinite(usage)
                ? Math.Clamp(usage, 0.0, 100.0)
                : null;

            double? perfPercent = TryReadDoubleCounter(_performanceCounter, PdhFmtDouble | PdhFmtNoCap100);
            double? baseFreqMhz = TryReadDoubleCounter(_frequencyCounter, PdhFmtDouble);
            int? effectiveClockMhz = ComputeEffectiveClockMhz(baseFreqMhz, perfPercent);

            return new CpuTelemetry(usagePercent, effectiveClockMhz);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_sync)
        {
            CloseQueryCore();
        }
    }

    private static IntPtr TryAddCounter(IntPtr queryHandle, string counterPath) =>
        NativeMethods.PdhAddEnglishCounterW(queryHandle, counterPath, IntPtr.Zero, out IntPtr counterHandle) == ErrorSuccess
            ? counterHandle
            : IntPtr.Zero;

    private static double? TryReadDoubleCounter(IntPtr counterHandle, uint format)
    {
        if (counterHandle == IntPtr.Zero)
        {
            return null;
        }

        uint status = NativeMethods.PdhGetFormattedCounterValue(
            counterHandle,
            format,
            out _,
            out PdhFmtCounterValue value);

        if (status != ErrorSuccess ||
            (value.CStatus != PdhCstatusValidData && value.CStatus != PdhCstatusNewData) ||
            !double.IsFinite(value.DoubleValue))
        {
            return null;
        }

        return value.DoubleValue;
    }

    private void CloseQueryCore()
    {
        _usageCounter = IntPtr.Zero;
        _performanceCounter = IntPtr.Zero;
        _frequencyCounter = IntPtr.Zero;

        if (_queryHandle != IntPtr.Zero)
        {
            try
            {
                _ = NativeMethods.PdhCloseQuery(_queryHandle);
            }
            catch
            {
            }

            _queryHandle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct PdhFmtCounterValue
    {
        [FieldOffset(0)]
        public uint CStatus;

        [FieldOffset(8)]
        public double DoubleValue;
    }

    private static class NativeMethods
    {
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        public static extern uint PdhOpenQueryW(
            string? szDataSource,
            IntPtr dwUserData,
            out IntPtr phQuery);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        public static extern uint PdhAddEnglishCounterW(
            IntPtr hQuery,
            string szFullCounterPath,
            IntPtr dwUserData,
            out IntPtr phCounter);

        [DllImport("pdh.dll")]
        public static extern uint PdhCollectQueryData(IntPtr hQuery);

        [DllImport("pdh.dll")]
        public static extern uint PdhGetFormattedCounterValue(
            IntPtr hCounter,
            uint dwFormat,
            out uint lpdwType,
            out PdhFmtCounterValue pValue);

        [DllImport("pdh.dll")]
        public static extern uint PdhCloseQuery(IntPtr hQuery);
    }
}
