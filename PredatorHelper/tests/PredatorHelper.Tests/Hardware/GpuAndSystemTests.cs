using System.Runtime.InteropServices;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Tests.Hardware;

public class GpuAndSystemTests
{
    [Theory]
    [InlineData(300, 0)]
    [InlineData(-201, 0)]
    [InlineData(0, 600)]
    [InlineData(0, -501)]
    [InlineData(251, 500)]
    [InlineData(-200, 501)]
    public void NvApiController_RejectsUnsafeClockOffsets(int coreMhz, int memoryMhz)
    {
        using var controller = new NvApiController("__missing_nvapi__.dll");

        HardwareResult result = controller.SetClockOffsets(new GpuClockOffset(coreMhz, memoryMhz));

        Assert.Equal(HardwareStatus.InvalidArgument, result.Status);
    }

    [Theory]
    [InlineData(-200, -500)]
    [InlineData(250, 500)]
    [InlineData(100, 200)]
    [InlineData(0, 0)]
    public void NvApiController_AcceptsBoundaryClockOffsetsThroughValidation_WhenUnavailableReturnsUnavailable(int coreMhz, int memoryMhz)
    {
        using var controller = new NvApiController("__missing_nvapi__.dll");

        HardwareResult result = controller.SetClockOffsets(new GpuClockOffset(coreMhz, memoryMhz));

        Assert.Equal(HardwareStatus.Unavailable, result.Status);
    }

    [Fact]
    public void NvApiController_ReturnsUnavailable_WhenDllCannotLoad()
    {
        using var controller = new NvApiController("__missing_nvapi__.dll");

        Assert.False(controller.IsAvailable);
        Assert.Equal(HardwareStatus.Unavailable, controller.ReadTelemetry().Status);
        Assert.Equal(HardwareStatus.Unavailable, controller.GetClockOffsets().Status);
        Assert.Equal(HardwareStatus.Unavailable, controller.SetClockOffsets(GpuClockOffset.PredatorTurbo).Status);

        HardwareResult resetResult = controller.ResetClockOffsets();
        Assert.Equal(HardwareStatus.Unavailable, resetResult.Status);
    }

    [Fact]
    public void NvApiController_Presets_MatchPredatorDefaults()
    {
        Assert.Equal(new GpuClockOffset(0, 0), GpuClockOffset.Stock);
        Assert.Equal(new GpuClockOffset(100, 200), GpuClockOffset.PredatorTurbo);
    }

    [Fact]
    public void NvApiController_Dispose_IsIdempotentAndThrowsOnSubsequentCalls()
    {
        var controller = new NvApiController("__missing_nvapi__.dll");

        controller.Dispose();
        controller.Dispose();

        Assert.False(controller.IsAvailable);
        Assert.Throws<ObjectDisposedException>(() => controller.ReadTelemetry());
        Assert.Throws<ObjectDisposedException>(() => controller.GetClockOffsets());
        Assert.Throws<ObjectDisposedException>(() => controller.SetClockOffsets(GpuClockOffset.Stock));
        Assert.Throws<ObjectDisposedException>(() => controller.ResetClockOffsets());
    }

    [Fact]
    public void NvApiController_DynamicPstatesStruct_MatchesNvidiaV1LayoutAndClampsUtilization()
    {
        Assert.Equal(0x60DED2EDu, NvApiController.FnGpuGetDynamicPstatesInfoEx);
        Assert.Equal(8, Marshal.SizeOf<NvApiController.NvGpuUtilizationDomain>());
        Assert.Equal(72, Marshal.SizeOf<NvApiController.NvGpuDynamicPstatesInfoEx>());
        Assert.Equal(0x00010048u, NvApiController.DynamicPstatesInfoExVersion);

        var absent = new NvApiController.NvGpuDynamicPstatesInfoEx
        {
            Domain0 = new NvApiController.NvGpuUtilizationDomain { Present = 0u, Percentage = 50u },
        };
        Assert.Null(NvApiController.ExtractUtilizationPercent(in absent));

        var normal = new NvApiController.NvGpuDynamicPstatesInfoEx
        {
            Domain0 = new NvApiController.NvGpuUtilizationDomain { Present = 1u, Percentage = 73u },
        };
        Assert.Equal(73, NvApiController.ExtractUtilizationPercent(in normal));

        var clampedHigh = new NvApiController.NvGpuDynamicPstatesInfoEx
        {
            Domain0 = new NvApiController.NvGpuUtilizationDomain { Present = 1u, Percentage = 150u },
        };
        Assert.Equal(100, NvApiController.ExtractUtilizationPercent(in clampedHigh));

        var clampedMaxUint = new NvApiController.NvGpuDynamicPstatesInfoEx
        {
            Domain0 = new NvApiController.NvGpuUtilizationDomain { Present = 0x80000001u, Percentage = uint.MaxValue },
        };
        Assert.Equal(100, NvApiController.ExtractUtilizationPercent(in clampedMaxUint));
    }

    [Fact]
    public void GammaRampMath_OffIsIdentity_AndHigherLevelsReduceBlueChannel()
    {
        ushort[] off = GammaRampMath.BuildWarmthRamp(BlueLightLevel.Off);
        ushort[] low = GammaRampMath.BuildWarmthRamp(BlueLightLevel.Low);
        ushort[] medium = GammaRampMath.BuildWarmthRamp(BlueLightLevel.Medium);
        ushort[] high = GammaRampMath.BuildWarmthRamp(BlueLightLevel.High);

        Assert.Equal(256 * 3, off.Length);
        Assert.Equal(256 * 3, low.Length);
        Assert.Equal(256 * 3, medium.Length);
        Assert.Equal(256 * 3, high.Length);

        for (int i = 0; i < 256; i++)
        {
            ushort expectedIdentity = (ushort)(i << 8);
            Assert.Equal(expectedIdentity, off[i]);
            Assert.Equal(expectedIdentity, off[256 + i]);
            Assert.Equal(expectedIdentity, off[512 + i]);

            // Red channel stays strictly linear across all warmth levels.
            Assert.Equal(expectedIdentity, low[i]);
            Assert.Equal(expectedIdentity, medium[i]);
            Assert.Equal(expectedIdentity, high[i]);
        }

        const int blueEndpointIndex = 512 + 255;
        Assert.True(off[blueEndpointIndex] > low[blueEndpointIndex]);
        Assert.True(low[blueEndpointIndex] > medium[blueEndpointIndex]);
        Assert.True(medium[blueEndpointIndex] > high[blueEndpointIndex]);

        const int greenEndpointIndex = 256 + 255;
        Assert.True(off[greenEndpointIndex] > low[greenEndpointIndex]);
        Assert.True(low[greenEndpointIndex] > medium[greenEndpointIndex]);
        Assert.True(medium[greenEndpointIndex] > high[greenEndpointIndex]);
    }

    [Theory]
    [InlineData(BlueLightLevel.Off)]
    [InlineData(BlueLightLevel.Low)]
    [InlineData(BlueLightLevel.Medium)]
    [InlineData(BlueLightLevel.High)]
    public void GammaRampMath_ChannelsAreMonotonicAndWithinGdiEndpointBounds(BlueLightLevel level)
    {
        ushort[] ramp = GammaRampMath.BuildWarmthRamp(level);

        for (int ch = 0; ch < 3; ch++)
        {
            int offset = ch * 256;
            Assert.Equal((ushort)0, ramp[offset]);
            Assert.True(ramp[offset + 255] >= 0x8000, $"Channel {ch} endpoint {ramp[offset + 255]} is below 0x8000.");

            for (int i = 1; i < 256; i++)
            {
                Assert.True(ramp[offset + i] >= ramp[offset + i - 1]);
            }
        }
    }

    [Fact]
    public void GammaRampMath_RejectsUndefinedBlueLightLevel()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => GammaRampMath.BuildWarmthRamp((BlueLightLevel)99));
    }

    [Fact]
    public void DisplayController_RejectsInvalidArgumentsWithoutMutatingDisplay()
    {
        using var display = new DisplayController();

        Assert.Equal(HardwareStatus.InvalidArgument, display.SetRefreshRate(0).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, display.SetRefreshRate(-60).Status);
        Assert.Equal(HardwareStatus.InvalidArgument, display.SetBlueLightLevel((BlueLightLevel)99).Status);
    }

    [Fact]
    public void DisplayController_Dispose_IsIdempotentAndThrowsOnSubsequentCalls()
    {
        var display = new DisplayController();

        display.Dispose();
        display.Dispose();

        Assert.Throws<ObjectDisposedException>(() => display.GetSupportedRefreshRates());
        Assert.Throws<ObjectDisposedException>(() => display.GetCurrentRefreshRate());
        Assert.Throws<ObjectDisposedException>(() => display.SetRefreshRate(60));
        Assert.Throws<ObjectDisposedException>(() => display.SetBlueLightLevel(BlueLightLevel.Off));
        Assert.Throws<ObjectDisposedException>(() => display.RestoreGammaRamp());
    }

    [Fact]
    public void DisplayController_TryFindModeForRefreshRate_PrefersMatchingFixedOutput_AndFallsBackWhenAbsent()
    {
        DisplayController.DevModeW current = DisplayController.CreateDevMode();
        current.dmPelsWidth = 2560;
        current.dmPelsHeight = 1600;
        current.dmBitsPerPel = 32;
        current.dmDisplayOrientation = 0;
        current.dmDisplayFixedOutput = 2;
        current.dmDisplayFrequency = 165;

        DisplayController.DevModeW otherScaling = current;
        otherScaling.dmDisplayFrequency = 60;
        otherScaling.dmDisplayFixedOutput = 0;

        DisplayController.DevModeW sameScaling = current;
        sameScaling.dmDisplayFrequency = 60;
        sameScaling.dmDisplayFixedOutput = 2;

        DisplayController.DevModeW[] preferredList = [otherScaling, sameScaling];
        bool foundPreferred = DisplayController.TryFindModeForRefreshRate(
            in current,
            60,
            (int index, ref DisplayController.DevModeW mode) =>
            {
                if (index >= preferredList.Length)
                {
                    return false;
                }

                mode = preferredList[index];
                return true;
            },
            out DisplayController.DevModeW matchedPreferred);

        Assert.True(foundPreferred);
        Assert.Equal(2u, matchedPreferred.dmDisplayFixedOutput);
        Assert.Equal(60u, matchedPreferred.dmDisplayFrequency);

        DisplayController.DevModeW secondFallback = current;
        secondFallback.dmDisplayFrequency = 60;
        secondFallback.dmDisplayFixedOutput = 1;

        DisplayController.DevModeW[] fallbackList = [otherScaling, secondFallback];
        bool foundFallback = DisplayController.TryFindModeForRefreshRate(
            in current,
            60,
            (int index, ref DisplayController.DevModeW mode) =>
            {
                if (index >= fallbackList.Length)
                {
                    return false;
                }

                mode = fallbackList[index];
                return true;
            },
            out DisplayController.DevModeW matchedFallback);

        Assert.True(foundFallback);
        Assert.Equal(0u, matchedFallback.dmDisplayFixedOutput);

        bool foundMissingRate = DisplayController.TryFindModeForRefreshRate(
            in current,
            120,
            (int index, ref DisplayController.DevModeW mode) =>
            {
                if (index >= fallbackList.Length)
                {
                    return false;
                }

                mode = fallbackList[index];
                return true;
            },
            out _);

        Assert.False(foundMissingRate);
    }

    [Theory]
    [InlineData(90000, 81000, 10.0)]
    [InlineData(90000, 90000, 0.0)]
    [InlineData(80000, 85000, 0.0)]
    [InlineData(90000, 0, 100.0)]
    [InlineData(0, 50000, null)]
    [InlineData(-1000, 50000, null)]
    [InlineData(90000, -1, null)]
    public void BatterySmartMonitor_ComputeWearPercent_ClampsAndHandlesInvalidZeroDesign(
        int designMwh,
        int fullChargeMwh,
        double? expectedWear)
    {
        double? actual = BatterySmartMonitor.ComputeWearPercent(designMwh, fullChargeMwh);

        if (expectedWear is null)
        {
            Assert.Null(actual);
        }
        else
        {
            Assert.NotNull(actual);
            Assert.Equal(expectedWear.Value, actual.Value, precision: 6);
        }
    }

    [Fact]
    public void BatterySmartMonitor_ReadMethods_CompleteCleanlyWithoutThrowing()
    {
        var monitor = new BatterySmartMonitor();

        HardwareResult<BatteryTelemetry> batteryResult = monitor.ReadBatteryTelemetry();
        if (batteryResult.IsOk)
        {
            BatteryTelemetry battery = batteryResult.Value;
            if (battery.Percent is int pct)
            {
                Assert.InRange(pct, 0, 100);
            }

            if (battery.WearPercent is double wear)
            {
                Assert.InRange(wear, 0.0, 100.0);
            }
        }
        else
        {
            Assert.True(
                batteryResult.Status is HardwareStatus.Unavailable or HardwareStatus.AccessDenied or HardwareStatus.TransportError);
        }

        HardwareResult<IReadOnlyList<NvmeSmartSummary>> nvmeResult = monitor.ReadNvmeHealth();
        if (nvmeResult.IsOk)
        {
            Assert.NotNull(nvmeResult.Value);
            foreach (NvmeSmartSummary drive in nvmeResult.Value!)
            {
                Assert.False(string.IsNullOrWhiteSpace(drive.Model));
                Assert.DoesNotContain("Virtual Disk", drive.Model, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Theory]
    [InlineData(1900.0, 150.0, 2850)]
    [InlineData(1900.0, 100.0, 1900)]
    [InlineData(2400.0, 125.0, 3000)]
    [InlineData(0.0, 100.0, null)]
    [InlineData(1900.0, 0.0, null)]
    [InlineData(-1900.0, 100.0, null)]
    [InlineData(double.NaN, 100.0, null)]
    [InlineData(1900.0, double.PositiveInfinity, null)]
    [InlineData(null, 100.0, null)]
    [InlineData(1900.0, null, null)]
    public void CpuTelemetryReader_ComputeEffectiveClockMhz_ComputesAndValidates(
        double? baseFrequencyMhz,
        double? performancePercent,
        int? expectedMhz)
    {
        int? actual = CpuTelemetryReader.ComputeEffectiveClockMhz(baseFrequencyMhz, performancePercent);
        Assert.Equal(expectedMhz, actual);
    }

    [Fact]
    public void CpuTelemetryReader_Read_ReadsUserModePdhCountersAndDisposesCleanly()
    {
        using var reader = new CpuTelemetryReader();

        CpuTelemetry sample = reader.Read();
        if (sample.UsagePercent is double usage)
        {
            Assert.InRange(usage, 0.0, 100.0);
        }

        if (sample.EffectiveClockMhz is int clockMhz)
        {
            Assert.True(clockMhz > 0);
        }

        reader.Dispose();
        reader.Dispose();
        Assert.Throws<ObjectDisposedException>(() => reader.Read());
    }
}
