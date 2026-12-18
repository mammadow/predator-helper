using System.ComponentModel;

namespace PredatorHelper.Core.Hardware.Ec;

public sealed class ModeLedController
{
    private const byte CmdSelectPage = 0x00;
    private const byte CmdExecute = 0x01;
    private const byte CmdWriteData = 0x03;

    private const ushort PageModePreset = 0xFC81;
    private const ushort PageEffect = 0xFD81;
    private const ushort PageCommit = 0xE080;

    // In the 81 bank the page byte is a start address: the button's own R, G, B live at F2–F4 and its
    // brightness at F8 (docs/ec-research.md, "Mode button RGB (page F281)").
    private const ushort PageButtonColor = 0xF281;
    private const ushort PageButtonBrightness = 0xF881;

    private const byte OpcodeApplyPreset = 0xCD;
    private const byte PresetMask = 0x7F;
    private const byte MaxEffectSpeed = 9;

    /// <summary>Brightness for <see cref="ApplyColor"/>: 0 is off, the LED looks full from about 80.</summary>
    public const byte MaxBrightness = 100;

    private readonly IIt5570EcClient _ecClient;

    public ModeLedController(IIt5570EcClient ecClient)
    {
        ArgumentNullException.ThrowIfNull(ecClient);
        _ecClient = ecClient;
    }

    public HardwareResult ApplyPreset(byte presetCode)
    {
        if (!_ecClient.IsAvailable)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "IT5570 EC client is not available.");
        }

        byte code = (byte)(presetCode & PresetMask);
        SmbusStep[] steps =
        [
            new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageModePreset),
            new SmbusStep(SmbusStepKind.BlockWrite, CmdWriteData, 0, [code]),
            new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageCommit),
            new SmbusStep(SmbusStepKind.WriteByte, CmdExecute, OpcodeApplyPreset),
        ];

        return _ecClient.RunLightingSequence(steps);
    }

    public HardwareResult ApplyEffect(ModeLedEffect effect, byte speed = 0)
    {
        if (!Enum.IsDefined(effect))
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Unknown mode LED effect '{effect}'.");
        }

        if (!_ecClient.IsAvailable)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "IT5570 EC client is not available.");
        }

        byte clampedSpeed = Math.Clamp(speed, (byte)0, MaxEffectSpeed);
        SmbusStep[] steps =
        [
            new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageEffect),
            new SmbusStep(SmbusStepKind.BlockWrite, CmdWriteData, 0, [0x01, clampedSpeed]),
            new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageCommit),
            new SmbusStep(SmbusStepKind.WriteByte, CmdExecute, (byte)effect),
        ];

        return _ecClient.RunLightingSequence(steps);
    }

    /// <summary>
    /// Shows any colour on the Mode button without the preset flash: writes the button's RGB and brightness,
    /// commits, then starts the effect. The colour stays until the next <c>0xCD</c> preset, which the EC sends
    /// on every mode change and which also resets the brightness, so callers re-apply it after a mode change.
    /// </summary>
    /// <param name="brightness">0 (off) to 100; higher values are clamped.</param>
    /// <param name="effect">
    /// Static, or breathing in this colour. The hardware cycle (0xA2) plays the chip's own fixed colours at
    /// this brightness; the colour only shows while it fades in.
    /// </param>
    /// <param name="speed">Effect speed 0–9, sent only for the non-static effects.</param>
    public HardwareResult ApplyColor(RgbColor color, byte brightness, ModeLedEffect effect = ModeLedEffect.Static, byte speed = 0)
    {
        if (!Enum.IsDefined(effect))
        {
            return HardwareResult.Fail(
                HardwareStatus.InvalidArgument,
                $"Unknown mode LED effect '{effect}'.");
        }

        if (!_ecClient.IsAvailable)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "IT5570 EC client is not available.");
        }

        byte clampedBrightness = Math.Min(brightness, MaxBrightness);
        var steps = new List<SmbusStep>(8)
        {
            new(SmbusStepKind.WriteWord, CmdSelectPage, PageButtonColor),
            new(SmbusStepKind.BlockWrite, CmdWriteData, 0, [color.R, color.G, color.B]),
            new(SmbusStepKind.WriteWord, CmdSelectPage, PageButtonBrightness),
            new(SmbusStepKind.BlockWrite, CmdWriteData, 0, [clampedBrightness]),
        };

        // Static needs no effect page; breathing and the cycle take their speed from it, as in ApplyEffect.
        if (effect != ModeLedEffect.Static)
        {
            byte clampedSpeed = Math.Clamp(speed, (byte)0, MaxEffectSpeed);
            steps.Add(new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageEffect));
            steps.Add(new SmbusStep(SmbusStepKind.BlockWrite, CmdWriteData, 0, [0x01, clampedSpeed]));
        }

        steps.Add(new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageCommit));
        steps.Add(new SmbusStep(SmbusStepKind.WriteByte, CmdExecute, (byte)effect));

        return _ecClient.RunLightingSequence(steps);
    }

    /// <summary>
    /// One frame of a software colour animation: the button's RGB, commit and static, without waiting for a
    /// quiet bus window (that wait takes about a second). The brightness stays latched from
    /// <see cref="ApplyColor"/>, so it isn't sent. A write that collides with the EC's own sensor reads fails;
    /// the next frame covers it, and <see cref="RecommendedBackoffDelay"/> says how long to hold off.
    /// </summary>
    public HardwareResult ApplyColorFrame(RgbColor color)
    {
        if (!_ecClient.IsAvailable)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "IT5570 EC client is not available.");
        }

        SmbusStep[] steps =
        [
            new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageButtonColor),
            new SmbusStep(SmbusStepKind.BlockWrite, CmdWriteData, 0, [color.R, color.G, color.B]),
            new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageCommit),
            new SmbusStep(SmbusStepKind.WriteByte, CmdExecute, (byte)ModeLedEffect.Static),
        ];

        return _ecClient.RunLightingSequence(steps, waitQuietWindow: false);
    }

    public TimeSpan RecommendedBackoffDelay => EcBusBackoff.For(_ecClient.ConsecutiveBusErrors);

    public HardwareResult RestoreStockForCurrentMode()
    {
        if (!_ecClient.IsAvailable)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "IT5570 EC client is not available.");
        }

        ThermalMode? currentMode;
        try
        {
            currentMode = _ecClient.ReadCurrentEcMode();
        }
        catch (TimeoutException ex)
        {
            return HardwareResult.Fail(
                HardwareStatus.BusError,
                $"Timed out reading current EC thermal mode: {ex.Message}");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            return HardwareResult.Fail(
                HardwareStatus.TransportError,
                $"Failed reading current EC thermal mode: {ex.Message}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                $"IT5570 EC client is not available: {ex.Message}");
        }

        if (currentMode is null)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "Current EC thermal mode could not be determined.");
        }

        return ApplyPreset(ThermalModeMap.ToStockLedCode(currentMode.Value));
    }
}
