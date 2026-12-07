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

    private const byte OpcodeApplyPreset = 0xCD;
    private const byte PresetMask = 0x7F;
    private const byte MaxEffectSpeed = 9;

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
