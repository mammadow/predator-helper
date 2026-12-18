using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;

namespace PredatorHelper.Tests.Hardware.Ec;

public class EcLightingControllersTests
{
    private sealed class FakeIt5570EcClient : IIt5570EcClient
    {
        public bool IsAvailable { get; set; } = true;
        public int ConsecutiveBusErrors { get; set; }
        public ThermalMode? CurrentEcMode { get; set; } = ThermalMode.Balanced;
        public Exception? ReadModeException { get; set; }
        public HardwareResult NextSequenceResult { get; set; } = HardwareResult.Ok();

        public List<(IReadOnlyList<SmbusStep> Steps, bool WaitQuietWindow)> Sequences { get; } = [];

        public HardwareResult Initialize() =>
            IsAvailable
                ? HardwareResult.Ok()
                : HardwareResult.Fail(HardwareStatus.Unavailable, "Unavailable");

        public byte ReadXram(ushort addr) => 0;

        public ThermalMode? ReadCurrentEcMode() =>
            ReadModeException is not null ? throw ReadModeException : CurrentEcMode;

        public (byte FanA, byte FanB) ReadFanPwmDuty() => (0, 0);

        public void WriteSmbusDRegister(ushort addr, byte value)
        {
        }

        public HardwareResult RunLightingSequence(IReadOnlyList<SmbusStep> steps, bool waitQuietWindow = true)
        {
            Sequences.Add((steps.ToArray(), waitQuietWindow));
            return NextSequenceResult;
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void ModeLedController_ApplyPreset_SendsExactFourStepSequence()
    {
        var fakeEc = new FakeIt5570EcClient();
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.ApplyPreset(7);

        Assert.True(result.IsOk);
        (IReadOnlyList<SmbusStep> steps, bool waitQuiet) = Assert.Single(fakeEc.Sequences);
        Assert.True(waitQuiet);
        Assert.Equal(4, steps.Count);
        AssertWriteWord(steps[0], 0x00, 0xFC81);
        AssertBlockWrite(steps[1], 0x03, [7]);
        AssertWriteWord(steps[2], 0x00, 0xE080);
        AssertWriteByte(steps[3], 0x01, 0xCD);
    }

    [Fact]
    public void ModeLedController_ApplyPreset_MasksBit7()
    {
        var fakeEc = new FakeIt5570EcClient();
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.ApplyPreset(0x87);

        Assert.True(result.IsOk);
        (IReadOnlyList<SmbusStep> steps, _) = Assert.Single(fakeEc.Sequences);
        AssertBlockWrite(steps[1], 0x03, [7]);
    }

    [Fact]
    public void ModeLedController_ApplyEffect_SendsFdCommitAndOpcode()
    {
        var fakeEc = new FakeIt5570EcClient();
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.ApplyEffect(ModeLedEffect.Cycle, 9);

        Assert.True(result.IsOk);
        (IReadOnlyList<SmbusStep> steps, bool waitQuiet) = Assert.Single(fakeEc.Sequences);
        Assert.True(waitQuiet);
        Assert.Equal(4, steps.Count);
        AssertWriteWord(steps[0], 0x00, 0xFD81);
        AssertBlockWrite(steps[1], 0x03, [0x01, 9]);
        AssertWriteWord(steps[2], 0x00, 0xE080);
        AssertWriteByte(steps[3], 0x01, 0xA2);
    }

    [Fact]
    public void ModeLedController_ApplyEffect_ClampsSpeedToNine()
    {
        var fakeEc = new FakeIt5570EcClient();
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.ApplyEffect(ModeLedEffect.Breathing, 25);

        Assert.True(result.IsOk);
        (IReadOnlyList<SmbusStep> steps, _) = Assert.Single(fakeEc.Sequences);
        AssertBlockWrite(steps[1], 0x03, [0x01, 9]);
        AssertWriteByte(steps[3], 0x01, 0xA1);
    }

    [Fact]
    public void ModeLedController_ApplyEffect_RejectsInvalidEnum()
    {
        var fakeEc = new FakeIt5570EcClient();
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.ApplyEffect((ModeLedEffect)0xFF, 0);

        Assert.Equal(HardwareStatus.InvalidArgument, result.Status);
        Assert.Empty(fakeEc.Sequences);
    }

    [Fact]
    public void ModeLedController_ApplyColor_Static_WritesColourBrightnessCommitAndA0()
    {
        var fakeEc = new FakeIt5570EcClient();
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.ApplyColor(new RgbColor(0x12, 0x34, 0x56), 60, ModeLedEffect.Static, 7);

        Assert.True(result.IsOk);
        (IReadOnlyList<SmbusStep> steps, bool waitQuiet) = Assert.Single(fakeEc.Sequences);
        Assert.True(waitQuiet);
        Assert.Equal(6, steps.Count);
        AssertWriteWord(steps[0], 0x00, 0xF281);
        AssertBlockWrite(steps[1], 0x03, [0x12, 0x34, 0x56]);
        AssertWriteWord(steps[2], 0x00, 0xF881);
        AssertBlockWrite(steps[3], 0x03, [60]);
        AssertWriteWord(steps[4], 0x00, 0xE080);
        AssertWriteByte(steps[5], 0x01, 0xA0);
    }

    [Fact]
    public void ModeLedController_ApplyColor_Breathing_AddsEffectPageWithSpeedBeforeCommit()
    {
        var fakeEc = new FakeIt5570EcClient();
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.ApplyColor(new RgbColor(0xFF, 0x00, 0x00), 100, ModeLedEffect.Breathing, 4);

        Assert.True(result.IsOk);
        (IReadOnlyList<SmbusStep> steps, _) = Assert.Single(fakeEc.Sequences);
        Assert.Equal(8, steps.Count);
        AssertWriteWord(steps[0], 0x00, 0xF281);
        AssertBlockWrite(steps[1], 0x03, [0xFF, 0x00, 0x00]);
        AssertWriteWord(steps[2], 0x00, 0xF881);
        AssertBlockWrite(steps[3], 0x03, [100]);
        AssertWriteWord(steps[4], 0x00, 0xFD81);
        AssertBlockWrite(steps[5], 0x03, [0x01, 4]);
        AssertWriteWord(steps[6], 0x00, 0xE080);
        AssertWriteByte(steps[7], 0x01, 0xA1);
    }

    [Fact]
    public void ModeLedController_ApplyColor_ClampsBrightnessTo100AndSpeedToNine()
    {
        var fakeEc = new FakeIt5570EcClient();
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.ApplyColor(new RgbColor(1, 2, 3), 0xFF, ModeLedEffect.Breathing, 25);

        Assert.True(result.IsOk);
        (IReadOnlyList<SmbusStep> steps, _) = Assert.Single(fakeEc.Sequences);
        AssertBlockWrite(steps[3], 0x03, [100]);
        AssertBlockWrite(steps[5], 0x03, [0x01, 9]);
    }

    [Fact]
    public void ModeLedController_ApplyColor_BrightnessZero_IsSentAsOff()
    {
        var fakeEc = new FakeIt5570EcClient();
        var controller = new ModeLedController(fakeEc);

        Assert.True(controller.ApplyColor(new RgbColor(0xFF, 0xFF, 0xFF), 0).IsOk);

        (IReadOnlyList<SmbusStep> steps, _) = Assert.Single(fakeEc.Sequences);
        AssertBlockWrite(steps[3], 0x03, [0]);
        AssertWriteByte(steps[5], 0x01, 0xA0);
    }

    [Fact]
    public void ModeLedController_ApplyColor_RejectsInvalidEffect_AndUnavailableEc()
    {
        var fakeEc = new FakeIt5570EcClient();
        var controller = new ModeLedController(fakeEc);

        Assert.Equal(
            HardwareStatus.InvalidArgument,
            controller.ApplyColor(new RgbColor(1, 2, 3), 50, (ModeLedEffect)0xFF).Status);

        fakeEc.IsAvailable = false;
        Assert.Equal(
            HardwareStatus.Unavailable,
            controller.ApplyColor(new RgbColor(1, 2, 3), 50).Status);
        Assert.Empty(fakeEc.Sequences);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 50)]
    [InlineData(2, 100)]
    [InlineData(6, 1600)]
    [InlineData(7, 2000)]
    [InlineData(40, 2000)]
    public void EcBusBackoff_DoublesFrom50msUpTo2s(int errors, int expectedMs)
    {
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), EcBusBackoff.For(errors));
        var fakeEc = new FakeIt5570EcClient { ConsecutiveBusErrors = errors };
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), new ModeLedController(fakeEc).RecommendedBackoffDelay);
    }

    [Fact]
    public void ModeLedController_RestoreStockForCurrentMode_SendsStockLedCode()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = ThermalMode.Turbo };
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.RestoreStockForCurrentMode();

        Assert.True(result.IsOk);
        (IReadOnlyList<SmbusStep> steps, bool waitQuiet) = Assert.Single(fakeEc.Sequences);
        Assert.True(waitQuiet);
        Assert.Equal(4, steps.Count);
        AssertWriteWord(steps[0], 0x00, 0xFC81);
        AssertBlockWrite(steps[1], 0x03, [5]);
        AssertWriteWord(steps[2], 0x00, 0xE080);
        AssertWriteByte(steps[3], 0x01, 0xCD);
    }

    [Fact]
    public void ModeLedController_RestoreStockForCurrentMode_ReturnsUnavailableWhenModeUnknown()
    {
        var fakeEc = new FakeIt5570EcClient { CurrentEcMode = null };
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.RestoreStockForCurrentMode();

        Assert.Equal(HardwareStatus.Unavailable, result.Status);
        Assert.Empty(fakeEc.Sequences);
    }

    [Fact]
    public void ModeLedController_RestoreStockForCurrentMode_ReturnsBusErrorOnReadTimeout()
    {
        var fakeEc = new FakeIt5570EcClient { ReadModeException = new TimeoutException("ISA lock timeout") };
        var controller = new ModeLedController(fakeEc);

        HardwareResult result = controller.RestoreStockForCurrentMode();

        Assert.Equal(HardwareStatus.BusError, result.Status);
        Assert.Empty(fakeEc.Sequences);
    }

    [Fact]
    public void ModeLedController_ReturnsUnavailableGracefully_WhenEcNotAvailable()
    {
        var fakeEc = new FakeIt5570EcClient { IsAvailable = false };
        var modeLed = new ModeLedController(fakeEc);

        HardwareResult presetResult = modeLed.ApplyPreset(7);
        HardwareResult effectResult = modeLed.ApplyEffect(ModeLedEffect.Static, 0);
        HardwareResult restoreResult = modeLed.RestoreStockForCurrentMode();

        Assert.Equal(HardwareStatus.Unavailable, presetResult.Status);
        Assert.Equal(HardwareStatus.Unavailable, effectResult.Status);
        Assert.Equal(HardwareStatus.Unavailable, restoreResult.Status);
        Assert.Empty(fakeEc.Sequences);
    }

    private static void AssertWriteWord(SmbusStep step, byte command, ushort word)
    {
        Assert.Equal(SmbusStepKind.WriteWord, step.Kind);
        Assert.Equal(command, step.Command);
        Assert.Equal(word, step.WordOrByte);
        Assert.Null(step.BlockData);
    }

    private static void AssertWriteByte(SmbusStep step, byte command, byte value)
    {
        Assert.Equal(SmbusStepKind.WriteByte, step.Kind);
        Assert.Equal(command, step.Command);
        Assert.Equal(value, step.WordOrByte);
        Assert.Null(step.BlockData);
    }

    private static void AssertBlockWrite(SmbusStep step, byte command, byte[] expectedData)
    {
        Assert.Equal(SmbusStepKind.BlockWrite, step.Kind);
        Assert.Equal(command, step.Command);
        Assert.Equal(expectedData, step.BlockData);
    }
}
