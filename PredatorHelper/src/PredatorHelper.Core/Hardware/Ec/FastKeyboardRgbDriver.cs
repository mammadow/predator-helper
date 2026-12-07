namespace PredatorHelper.Core.Hardware.Ec;

public sealed class FastKeyboardRgbDriver
{
    private const byte CmdSelectPage = 0x00;
    private const byte CmdExecute = 0x01;
    private const byte CmdWriteData = 0x03;

    private const ushort PageKeyboardZones = 0xF280;
    private const ushort PageEffect = 0xFD81;
    private const ushort PageCommit = 0xE080;

    private const byte OpcodeApplyKeyboard = 0xC2;
    private const byte MaxBrightness = 100;
    private const int BaseBackoffMs = 50;
    private const int MaxBackoffMs = 2000;

    private readonly IIt5570EcClient _ecClient;

    public FastKeyboardRgbDriver(IIt5570EcClient ecClient)
    {
        ArgumentNullException.ThrowIfNull(ecClient);
        _ecClient = ecClient;
    }

    public TimeSpan RecommendedBackoffDelay
    {
        get
        {
            int errors = _ecClient.ConsecutiveBusErrors;
            if (errors <= 0)
            {
                return TimeSpan.Zero;
            }

            int shift = Math.Min(errors - 1, 10);
            int delayMs = Math.Min(BaseBackoffMs << shift, MaxBackoffMs);
            return TimeSpan.FromMilliseconds(delayMs);
        }
    }

    public HardwareResult ApplyZones(KeyboardZones zones, bool waitQuietWindow = false)
    {
        if (!_ecClient.IsAvailable)
        {
            return HardwareResult.Fail(
                HardwareStatus.Unavailable,
                "IT5570 EC client is not available.");
        }

        byte brightness = Math.Clamp(zones.Brightness, (byte)0, MaxBrightness);
        byte[] payload =
        [
            zones.Zone1.R, zones.Zone1.G, zones.Zone1.B,
            zones.Zone2.R, zones.Zone2.G, zones.Zone2.B,
            zones.Zone3.R, zones.Zone3.G, zones.Zone3.B,
            zones.Zone4.R, zones.Zone4.G, zones.Zone4.B,
            brightness,
        ];

        SmbusStep[] steps =
        [
            new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageKeyboardZones),
            new SmbusStep(SmbusStepKind.BlockWrite, CmdWriteData, 0, payload),
            new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageEffect),
            new SmbusStep(SmbusStepKind.BlockWrite, CmdWriteData, 0, [0x01, 0x00]),
            new SmbusStep(SmbusStepKind.WriteWord, CmdSelectPage, PageCommit),
            new SmbusStep(SmbusStepKind.WriteByte, CmdExecute, OpcodeApplyKeyboard),
        ];

        return _ecClient.RunLightingSequence(steps, waitQuietWindow);
    }
}
