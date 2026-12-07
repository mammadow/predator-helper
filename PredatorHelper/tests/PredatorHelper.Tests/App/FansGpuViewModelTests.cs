using PredatorHelper.App.ViewModels;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Gpu;
using PredatorHelper.Core.Services;

namespace PredatorHelper.Tests.App;

public sealed class FansGpuViewModelTests
{
    [Fact]
    public void FanCurveEditorLogic_EnforcesBoundsClampingSortingAndNeighborConstraints()
    {
        List<FanCurvePoint> raw =
        [
            new(110, 120),
            new(20, -10),
            new(65, 50),
            new(50, 30),
            new(80, 80),
        ];

        List<FanCurvePoint> normalized = FanCurveEditorLogic.NormalizeAndSort(raw);
        Assert.Equal(5, normalized.Count);
        Assert.Equal(new FanCurvePoint(30, 0), normalized[0]);
        Assert.Equal(new FanCurvePoint(100, 100), normalized[^1]);

        for (int i = 1; i < normalized.Count; i++)
        {
            Assert.True(normalized[i].TempC >= normalized[i - 1].TempC);
        }

        // Cannot remove below MinPoints (5)
        Assert.False(FanCurveEditorLogic.TryRemovePoint(normalized, 2, out _));

        // Can add up to MaxPoints (8)
        List<FanCurvePoint> grown = new(normalized);
        Assert.True(FanCurveEditorLogic.TryAddPoint(grown, 72, 62, out grown));
        Assert.True(FanCurveEditorLogic.TryAddPoint(grown, 88, 90, out grown));
        Assert.True(FanCurveEditorLogic.TryAddPoint(grown, 95, 97, out grown));
        Assert.Equal(8, grown.Count);
        Assert.False(FanCurveEditorLogic.TryAddPoint(grown, 40, 20, out _));

        // Moving an interior point clamps temp between adjacent neighbors and speed within 0..100.
        List<FanCurvePoint> moved = FanCurveEditorLogic.MovePoint(normalized, index: 2, targetTempC: 99, targetSpeedPercent: 150);
        Assert.Equal(normalized[3].TempC, moved[2].TempC);
        Assert.Equal(100, moved[2].SpeedPercent);

        // Coordinate conversion round-trip.
        (double cx, double cy) = FanCurveEditorLogic.ToCanvasCoords(new FanCurvePoint(65, 50), width: 350, height: 200);
        FanCurvePoint roundTrip = FanCurveEditorLogic.FromCanvasCoords(cx, cy, width: 350, height: 200);
        Assert.Equal(65, roundTrip.TempC);
        Assert.Equal(50, roundTrip.SpeedPercent);
    }

    [Fact]
    public async Task FansGpuViewModel_PerModeGpuOcIsolationAndClamping_AndCustomFanCurvePersistence()
    {
        using var rig = new AppTestRig();
        await rig.InitializeAsync();

        using var vm = new FansGpuViewModel(rig.Host);

        // Edit Balanced OC to +1000 / -1000 -> clamped to NVAPI safe bounds [-200..250], [-500..500].
        vm.SelectedOcMode = ThermalMode.Balanced;
        vm.OcCoreOffsetMhz = 1000;
        vm.OcMemoryOffsetMhz = -1000;
        Assert.Equal(INvApiController.MaxCoreOffsetMhz, vm.OcCoreOffsetMhz);
        Assert.Equal(INvApiController.MinMemOffsetMhz, vm.OcMemoryOffsetMhz);
        Assert.True((await vm.SaveGpuOcAsync()).IsOk);

        // Switch to Performance and apply Predator Turbo (+100 / +200); Balanced stays untouched.
        vm.SelectedOcMode = ThermalMode.Performance;
        vm.ApplyPredatorTurboPresetCommand.Execute(null);
        Assert.Equal(GpuClockOffset.PredatorTurbo.CoreMhz, vm.OcCoreOffsetMhz);
        Assert.Equal(GpuClockOffset.PredatorTurbo.MemoryMhz, vm.OcMemoryOffsetMhz);
        Assert.True((await vm.SaveGpuOcAsync()).IsOk);

        // Reset Turbo OC to Stock
        vm.SelectedOcMode = ThermalMode.Turbo;
        vm.ResetOcStockCommand.Execute(null);
        Assert.True((await vm.SaveGpuOcAsync()).IsOk);

        ConfigLoadResult reloaded = rig.ConfigStore.Load();
        Assert.Equal(new GpuClockOffset(250, -500), reloaded.Config.ModeGpuOcDefaults[ThermalMode.Balanced]);
        Assert.Equal(GpuClockOffset.PredatorTurbo, reloaded.Config.ModeGpuOcDefaults[ThermalMode.Performance]);
        Assert.Equal(GpuClockOffset.Stock, reloaded.Config.ModeGpuOcDefaults[ThermalMode.Turbo]);

        // Update Custom Curve point + Hysteresis and Save
        vm.SelectedFanMode = FanMode.Custom;
        vm.HysteresisC = 4;
        vm.MoveCpuPoint(index: 2, tempC: 67, speedPercent: 58);
        Assert.True((await vm.SaveFansAsync()).IsOk);

        ConfigLoadResult reloadedFans = rig.ConfigStore.Load();
        ScenarioProfile active = reloadedFans.Config.Scenarios.First(s => s.Id == reloadedFans.Config.ActiveBaseScenarioId);
        Assert.Equal(FanMode.Custom, active.FanMode);
        Assert.Equal(4, active.CustomFanCurve!.HysteresisC);
        Assert.Contains(active.CustomFanCurve.CpuPoints, p => p.TempC == 67 && p.SpeedPercent == 58);
    }
}
