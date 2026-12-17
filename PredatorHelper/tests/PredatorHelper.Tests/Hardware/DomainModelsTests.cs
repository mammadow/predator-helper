using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Tests.Hardware;

public class DomainModelsTests
{
    [Theory]
    [InlineData(ThermalMode.Eco, 0x06, 0x04, 1)]
    [InlineData(ThermalMode.Quiet, 0x00, 0x01, 2)]
    [InlineData(ThermalMode.Balanced, 0x01, 0x00, 3)]
    [InlineData(ThermalMode.Performance, 0x04, 0x02, 4)]
    [InlineData(ThermalMode.Turbo, 0x05, 0x03, 5)]
    public void ThermalModeMap_MatchesVerifiedPhn1671Tables(ThermalMode mode, byte wmi, byte ec, byte led)
    {
        Assert.Equal(wmi, ThermalModeMap.ToWmiValue(mode));
        Assert.Equal(mode, ThermalModeMap.FromWmiValue(wmi));
        Assert.Equal(mode, ThermalModeMap.FromEcByte(ec));
        Assert.Equal(led, ThermalModeMap.ToStockLedCode(mode));
    }

    [Theory]
    [InlineData(0x02)]
    [InlineData(0x03)]
    [InlineData(0xFF)]
    public void ThermalModeMap_FromWmiValue_ReturnsNullForUnknownByte(byte unknown)
    {
        Assert.Null(ThermalModeMap.FromWmiValue(unknown));
    }

    [Theory]
    [InlineData(0x05)]
    [InlineData(0xFF)]
    public void ThermalModeMap_FromEcByte_ReturnsNullForUnknownByte(byte unknown)
    {
        Assert.Null(ThermalModeMap.FromEcByte(unknown));
    }

    [Fact]
    public void ModeLedPalette_ParsesNamedAndNumericAndRejectsOutOfRange()
    {
        Assert.True(ModeLedPalette.TryParse("red", out var red));
        Assert.Equal(7, red);
        Assert.True(ModeLedPalette.TryParse("light-blue", out var lb));
        Assert.Equal(123, lb);
        Assert.True(ModeLedPalette.TryParse("42", out var num));
        Assert.Equal(42, num);
        Assert.False(ModeLedPalette.TryParse("128", out _));
        Assert.False(ModeLedPalette.TryParse("not-a-color", out _));
    }

    [Fact]
    public void ModeLedPalette_NamedPresetsHasAll21EntriesAndSupportsCaseInsensitiveLookup()
    {
        Assert.Equal(21, ModeLedPalette.NamedPresets.Count);

        Assert.True(ModeLedPalette.TryParse("RED", out var red));
        Assert.Equal(7, red);
        Assert.True(ModeLedPalette.TryParse("Dim-Cyan", out var dimCyan));
        Assert.Equal(8, dimCyan);
        Assert.True(ModeLedPalette.TryParse("0", out var zero));
        Assert.Equal(0, zero);
        Assert.True(ModeLedPalette.TryParse("127", out var max));
        Assert.Equal(127, max);

        Assert.False(ModeLedPalette.TryParse("-1", out _));
        Assert.False(ModeLedPalette.TryParse("", out _));
        Assert.False(ModeLedPalette.TryParse("   ", out _));

        Assert.Equal("red", ModeLedPalette.GetName(7));
        Assert.Equal("light-blue", ModeLedPalette.GetName(123));
        Assert.Equal("red", ModeLedPalette.GetName(128 + 7));
        Assert.Null(ModeLedPalette.GetName(42));
    }

    [Fact]
    public void ModeLedPalette_ApproximateColor_FollowsTheCameraScan()
    {
        // Bit 7 is ignored.
        Assert.Equal(ModeLedPalette.ApproximateColor(7), ModeLedPalette.ApproximateColor(128 + 7));
        Assert.Equal(ModeLedPalette.ApproximateColor(3), ModeLedPalette.ApproximateColor(128 + 3));

        // Off codes are black.
        foreach (byte off in new byte[] { 0, 42, 85, 93, 128 })
        {
            Assert.Equal(new RgbColor(0, 0, 0), ModeLedPalette.ApproximateColor(off));
        }

        // The stock mode colours and their repeats keep their hue family.
        foreach (byte green in new byte[] { 1, 38, 84, 92 })
        {
            RgbColor c = ModeLedPalette.ApproximateColor(green);
            Assert.True(c.G > c.R && c.G > c.B, $"code {green} should be green, got {c}");
        }

        foreach (byte red in new byte[] { 5, 7, 41, 44, 80, 88, 127 })
        {
            RgbColor c = ModeLedPalette.ApproximateColor(red);
            Assert.True(c.R > 2 * c.G && c.R > c.B, $"code {red} should be red or pink, got {c}");
        }

        // The cyan codes are teal on camera: green first, then more blue than red.
        foreach (byte cyan in new byte[] { 3, 47, 48, 124 })
        {
            RgbColor c = ModeLedPalette.ApproximateColor(cyan);
            Assert.True(c.G > c.B && c.B > c.R, $"code {cyan} should be teal, got {c}");
        }

        // 9-19 are a warm white getting brighter.
        RgbColor previous = ModeLedPalette.ApproximateColor(9);
        for (byte code = 10; code <= 19; code++)
        {
            RgbColor c = ModeLedPalette.ApproximateColor(code);
            Assert.True(c.R > c.G && c.G > c.B, $"code {code} should be a warm white, got {c}");
            Assert.True(c.R >= previous.R && c.G >= previous.G, $"code {code} should not be dimmer than {code - 1}");
            previous = c;
        }
    }

    [Fact]
    public void RgbColor_TryParseHex_HandlesOptionalHash()
    {
        Assert.True(RgbColor.TryParseHex("#00AEC7", out var c));
        Assert.Equal(new RgbColor(0x00, 0xAE, 0xC7), c);
        Assert.False(RgbColor.TryParseHex("ZZZZZZ", out _));
    }

    [Theory]
    [InlineData("00aec7", 0x00, 0xAE, 0xC7)]
    [InlineData("#ffffff", 0xFF, 0xFF, 0xFF)]
    [InlineData("010203", 0x01, 0x02, 0x03)]
    public void RgbColor_TryParseHex_AcceptsLowercaseAndBareHex(string hex, byte r, byte g, byte b)
    {
        Assert.True(RgbColor.TryParseHex(hex, out var c));
        Assert.Equal(new RgbColor(r, g, b), c);
    }

    [Theory]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("#12345")]
    [InlineData("1234567")]
    [InlineData("0x112233")]
    public void RgbColor_TryParseHex_RejectsMalformedInputs(string hex)
    {
        Assert.False(RgbColor.TryParseHex(hex, out _));
    }

    [Fact]
    public void HardwareResult_FactoriesSetStatusAndIsOkCorrectly()
    {
        var ok = HardwareResult.Ok();
        Assert.True(ok.IsOk);
        Assert.Equal(HardwareStatus.Ok, ok.Status);
        Assert.Null(ok.Message);
        Assert.Equal(0u, ok.FirmwareCode);

        var fail = HardwareResult.Fail(HardwareStatus.RejectedByFirmware, "Turbo blocked on battery", 0x102u);
        Assert.False(fail.IsOk);
        Assert.Equal(HardwareStatus.RejectedByFirmware, fail.Status);
        Assert.Equal("Turbo blocked on battery", fail.Message);
        Assert.Equal(0x102u, fail.FirmwareCode);

        var typedOk = HardwareResult<int>.Ok(42);
        Assert.True(typedOk.IsOk);
        Assert.Equal(HardwareStatus.Ok, typedOk.Status);
        Assert.Equal(42, typedOk.Value);

        var typedFail = HardwareResult<int>.Fail(HardwareStatus.AccessDenied, "Admin required");
        Assert.False(typedFail.IsOk);
        Assert.Equal(HardwareStatus.AccessDenied, typedFail.Status);
        Assert.Equal(default, typedFail.Value);
        Assert.Equal("Admin required", typedFail.Message);
    }

    [Fact]
    public void FanAndLightingModels_HaveExpectedValuesAndValuesCompose()
    {
        Assert.Equal((byte)1, (byte)FanMode.Auto);
        Assert.Equal((byte)2, (byte)FanMode.Max);
        Assert.Equal((byte)3, (byte)FanMode.Custom);

        Assert.Equal((byte)1, (byte)FanIndex.Cpu);
        Assert.Equal((byte)4, (byte)FanIndex.Gpu);

        Assert.Equal((ushort)0x1, (ushort)FanChannel.Cpu);
        Assert.Equal((ushort)0x8, (ushort)FanChannel.Gpu);
        Assert.Equal((ushort)0x9, (ushort)FanChannel.Both);
        Assert.Equal(FanChannel.Both, FanChannel.Cpu | FanChannel.Gpu);

        var fans = new FanBehaviorState(FanMode.Custom, FanMode.Auto);
        Assert.Equal(FanMode.Custom, fans.CpuMode);
        Assert.Equal(FanMode.Auto, fans.GpuMode);

        var snapshot = new ThermalSnapshot(65, 58, 42, 2400, 2100);
        Assert.Equal(65, snapshot.CpuTempC);
        Assert.Equal(2100, snapshot.GpuFanRpm);

        Assert.Equal((byte)0, (byte)PulsarEffect.Static);
        Assert.Equal((byte)5, (byte)PulsarEffect.Zoom);

        Assert.Equal((byte)0xA0, (byte)ModeLedEffect.Static);
        Assert.Equal((byte)0xA1, (byte)ModeLedEffect.Breathing);
        Assert.Equal((byte)0xA2, (byte)ModeLedEffect.Cycle);

        var color = new RgbColor(0x10, 0x20, 0x30);
        var zones = new KeyboardZones(color, color, color, color, 100);
        Assert.Equal(100, zones.Brightness);

        var pulsar = new PulsarEffectConfig(PulsarEffect.Wave, 5, 80, 1, color);
        Assert.Equal(PulsarEffect.Wave, pulsar.Effect);
        Assert.Equal(color, pulsar.Color);
    }
}
