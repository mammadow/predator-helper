using System.ComponentModel;

namespace PredatorHelper.Core.Hardware.Ec;

public enum SmbusStepKind
{
    WriteByte,
    WriteWord,
    BlockWrite,
}

public readonly record struct SmbusStep(
    SmbusStepKind Kind,
    byte Command,
    ushort WordOrByte,
    byte[]? BlockData = null);

public interface IIt5570EcClient : IDisposable
{
    bool IsAvailable { get; }
    int ConsecutiveBusErrors { get; }
    HardwareResult Initialize();
    byte ReadXram(ushort addr);
    ThermalMode? ReadCurrentEcMode();
    (byte FanA, byte FanB) ReadFanPwmDuty();
    void WriteSmbusDRegister(ushort addr, byte value);
    HardwareResult RunLightingSequence(IReadOnlyList<SmbusStep> steps, bool waitQuietWindow = true);
}

public sealed class It5570EcClient : IIt5570EcClient
{
    public const ushort SioIndexPort = 0x2E;
    public const ushort SioDataPort = 0x2F;
    public const byte SioD2AddrReg = 0x2E;
    public const byte SioD2DataReg = 0x2F;
    public const byte D2I2ecAddrLow = 0x10;
    public const byte D2I2ecAddrHigh = 0x11;
    public const byte D2I2ecData = 0x12;

    public const ushort XramChipId1 = 0x2000;
    public const ushort XramChipId2 = 0x2001;
    public const byte ExpectedChipId1 = 0x55;
    public const byte ExpectedChipId2 = 0x70;

    public const ushort XramModeAcpi = 0x0554;
    public const ushort XramFanDutyA = 0x1807;
    public const ushort XramFanDutyB = 0x1808;

    public const ushort SmbdMinAddr = 0x1C35;
    public const ushort SmbdMaxAddr = 0x1C3C;
    public const ushort SmbdHosta = 0x1C35;
    public const ushort SmbdHoctl = 0x1C36;
    public const ushort SmbdHocmd = 0x1C37;
    public const ushort SmbdTrasla = 0x1C38;
    public const ushort SmbdD0 = 0x1C39;
    public const ushort SmbdD1 = 0x1C3A;
    public const ushort SmbdHobdb = 0x1C3B;

    public const byte LedSlaveWrite = 0xCE;
    public const byte HoctlStart = 0x40;
    public const byte HoctlKill = 0x02;
    public const byte SmcdByteData = 0x02 << 2;
    public const byte SmcdWordData = 0x03 << 2;
    public const byte SmcdBlock = 0x05 << 2;

    public const byte HostaBusy = 0x01;
    public const byte HostaDone = 0x02;
    public const byte HostaErrorMask = 0x1C;
    public const byte HostaBds = 0x80;
    public const byte HostaClearAll = 0xFE;

    private static readonly TimeSpan BusLockTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QuietWindowTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan QuietWindowIdleDelay = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan NoBusyDoneFallbackDelay = TimeSpan.FromMilliseconds(2);
    private static readonly TimeSpan ScalarTransferTimeout = TimeSpan.FromMilliseconds(30);
    private static readonly TimeSpan BlockTransferTimeout = TimeSpan.FromMilliseconds(80);

    private readonly IPortIo _portIo;
    private readonly TimeProvider _timeProvider;
    private readonly bool _ownsPortIo;
    private readonly object _sync = new();

    private bool _initialized;
    private int _consecutiveBusErrors;
    private int _disposed;

    public It5570EcClient(IPortIo portIo, TimeProvider? timeProvider = null, bool ownsPortIo = true)
    {
        ArgumentNullException.ThrowIfNull(portIo);
        _portIo = portIo;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _ownsPortIo = ownsPortIo;
    }

    public bool IsAvailable =>
        Volatile.Read(ref _disposed) == 0 &&
        Volatile.Read(ref _initialized) &&
        _portIo.IsAvailable;

    public int ConsecutiveBusErrors => Volatile.Read(ref _consecutiveBusErrors);

    public HardwareResult Initialize()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_initialized && _portIo.IsAvailable)
            {
                return HardwareResult.Ok();
            }

            _initialized = false;

            HardwareResult openResult = _portIo.Open();
            if (!openResult.IsOk)
            {
                return openResult;
            }

            try
            {
                byte id1 = ReadXramCore(XramChipId1);
                byte id2 = ReadXramCore(XramChipId2);
                if (id1 != ExpectedChipId1 || id2 != ExpectedChipId2)
                {
                    return HardwareResult.Fail(
                        HardwareStatus.Unavailable,
                        $"I2EC chip ID check failed: read 0x{id1:X2}{id2:X2}, expected 0x5570 (ITE IT5570E).");
                }

                _initialized = true;
                return HardwareResult.Ok();
            }
            catch (TimeoutException ex)
            {
                return HardwareResult.Fail(
                    HardwareStatus.BusError,
                    $"I2EC initialization timed out acquiring ISA bus lock: {ex.Message}");
            }
            catch (Exception ex) when (ex is Win32Exception or IOException)
            {
                return HardwareResult.Fail(
                    HardwareStatus.TransportError,
                    $"I2EC initialization failed: {ex.Message}");
            }
        }
    }

    public byte ReadXram(ushort addr)
    {
        lock (_sync)
        {
            EnsureReady();
            return ReadXramCore(addr);
        }
    }

    public ThermalMode? ReadCurrentEcMode()
    {
        byte raw = ReadXram(XramModeAcpi);
        return ThermalModeMap.FromEcByte(raw);
    }

    public (byte FanA, byte FanB) ReadFanPwmDuty()
    {
        lock (_sync)
        {
            EnsureReady();
            return (ReadXramCore(XramFanDutyA), ReadXramCore(XramFanDutyB));
        }
    }

    public void WriteSmbusDRegister(ushort addr, byte value)
    {
        if (addr < SmbdMinAddr || addr > SmbdMaxAddr)
        {
            throw new ArgumentOutOfRangeException(
                nameof(addr),
                addr,
                $"Refusing EC write outside SMBus-D host registers (0x{SmbdMinAddr:X4}..0x{SmbdMaxAddr:X4}); got 0x{addr:X4}.");
        }

        lock (_sync)
        {
            EnsureReady();
            WriteSmbusDRegisterCore(addr, value);
        }
    }

    public HardwareResult RunLightingSequence(IReadOnlyList<SmbusStep> steps, bool waitQuietWindow = true)
    {
        ArgumentNullException.ThrowIfNull(steps);

        for (int i = 0; i < steps.Count; i++)
        {
            SmbusStep step = steps[i];
            switch (step.Kind)
            {
                case SmbusStepKind.WriteByte:
                    if (step.WordOrByte > 0xFF)
                    {
                        return HardwareResult.Fail(
                            HardwareStatus.InvalidArgument,
                            $"SMBus-D byte write at step {i} value 0x{step.WordOrByte:X4} exceeds 0xFF.");
                    }

                    if (step.BlockData is not null)
                    {
                        return HardwareResult.Fail(
                            HardwareStatus.InvalidArgument,
                            $"SMBus-D byte write at step {i} must not supply BlockData.");
                    }
                    break;
                case SmbusStepKind.WriteWord:
                    if (step.BlockData is not null)
                    {
                        return HardwareResult.Fail(
                            HardwareStatus.InvalidArgument,
                            $"SMBus-D word write at step {i} must not supply BlockData.");
                    }
                    break;
                case SmbusStepKind.BlockWrite:
                    if (step.BlockData is null || step.BlockData.Length < 1 || step.BlockData.Length > 32)
                    {
                        return HardwareResult.Fail(
                            HardwareStatus.InvalidArgument,
                            $"SMBus-D block write at step {i} must contain 1..32 bytes.");
                    }
                    break;
                default:
                    return HardwareResult.Fail(
                        HardwareStatus.InvalidArgument,
                        $"Unknown SMBus step kind '{step.Kind}' at step {i}.");
            }
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (!_initialized || !_portIo.IsAvailable)
            {
                return HardwareResult.Fail(
                    HardwareStatus.Unavailable,
                    "IT5570 EC client is not initialized or chip ID did not match IT5570E.");
            }

            if (steps.Count == 0)
            {
                return HardwareResult.Ok();
            }

            try
            {
                if (waitQuietWindow && !WaitQuietWindowCore())
                {
                    return FailBusError("Timed out waiting for an idle window on SMBus-D.");
                }

                foreach (SmbusStep step in steps)
                {
                    HardwareResult stepResult = step.Kind switch
                    {
                        SmbusStepKind.WriteWord => ExecuteSmbusTransactionCore(
                            SmcdWordData,
                            step.Command,
                            (byte)(step.WordOrByte & 0xFF),
                            (byte)(step.WordOrByte >> 8),
                            blockData: null,
                            ScalarTransferTimeout),
                        SmbusStepKind.WriteByte => ExecuteSmbusTransactionCore(
                            SmcdByteData,
                            step.Command,
                            (byte)step.WordOrByte,
                            0,
                            blockData: null,
                            ScalarTransferTimeout),
                        SmbusStepKind.BlockWrite => ExecuteSmbusTransactionCore(
                            SmcdBlock,
                            step.Command,
                            (byte)step.BlockData!.Length,
                            0,
                            step.BlockData,
                            BlockTransferTimeout),
                        _ => HardwareResult.Fail(HardwareStatus.InvalidArgument, $"Unknown SMBus step kind '{step.Kind}'."),
                    };

                    if (!stepResult.IsOk)
                    {
                        return stepResult;
                    }
                }

                Volatile.Write(ref _consecutiveBusErrors, 0);
                return HardwareResult.Ok();
            }
            catch (TimeoutException ex)
            {
                return FailBusError($"ISA bus lock timed out during SMBus-D sequence: {ex.Message}");
            }
            catch (Exception ex) when (ex is Win32Exception or IOException)
            {
                return HardwareResult.Fail(
                    HardwareStatus.TransportError,
                    $"Port I/O error during SMBus-D sequence: {ex.Message}");
            }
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
            _initialized = false;
            if (_ownsPortIo)
            {
                _portIo.Dispose();
            }
        }
    }

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_initialized || !_portIo.IsAvailable)
        {
            throw new InvalidOperationException(
                "IT5570 EC client is not initialized or failed chip ID verification.");
        }
    }

    private byte ReadXramCore(ushort addr)
    {
        using IDisposable busLock = _portIo.AcquireBusLock(BusLockTimeout);
        D2Write(D2I2ecAddrHigh, (byte)(addr >> 8));
        D2Write(D2I2ecAddrLow, (byte)(addr & 0xFF));
        return D2Read(D2I2ecData);
    }

    private void WriteSmbusDRegisterCore(ushort addr, byte value)
    {
        // Defense-in-depth whitelist guard directly at the I2EC write point.
        if (addr < SmbdMinAddr || addr > SmbdMaxAddr)
        {
            throw new ArgumentOutOfRangeException(
                nameof(addr),
                addr,
                $"Refusing EC write outside SMBus-D (0x{addr:X4}).");
        }

        using IDisposable busLock = _portIo.AcquireBusLock(BusLockTimeout);
        D2Write(D2I2ecAddrHigh, (byte)(addr >> 8));
        D2Write(D2I2ecAddrLow, (byte)(addr & 0xFF));
        D2Write(D2I2ecData, value);
    }

    private void SioWrite(byte reg, byte val)
    {
        _portIo.WritePort(SioIndexPort, reg);
        _portIo.WritePort(SioDataPort, val);
    }

    private byte SioRead(byte reg)
    {
        _portIo.WritePort(SioIndexPort, reg);
        return _portIo.ReadPort(SioDataPort);
    }

    private void D2Write(byte reg, byte val)
    {
        SioWrite(SioD2AddrReg, reg);
        SioWrite(SioD2DataReg, val);
    }

    private byte D2Read(byte reg)
    {
        SioWrite(SioD2AddrReg, reg);
        return SioRead(SioD2DataReg);
    }

    private bool WaitQuietWindowCore()
    {
        long start = _timeProvider.GetTimestamp();
        long lastBusy = 0;
        bool seenBusy = false;

        while (_timeProvider.GetElapsedTime(start) < QuietWindowTimeout)
        {
            if ((ReadXramCore(SmbdHosta) & HostaBusy) != 0)
            {
                seenBusy = true;
                lastBusy = _timeProvider.GetTimestamp();
            }
            else if (seenBusy && _timeProvider.GetElapsedTime(lastBusy) > QuietWindowIdleDelay)
            {
                return true;
            }
        }

        return false;
    }

    private HardwareResult ExecuteSmbusTransactionCore(
        byte smcd,
        byte cmd,
        byte d0,
        byte d1,
        byte[]? blockData,
        TimeSpan timeout)
    {
        if ((ReadXramCore(SmbdHosta) & HostaBusy) != 0)
        {
            return FailBusError($"SMBus-D bus busy before cmd 0x{cmd:X2}.");
        }

        WriteSmbusDRegisterCore(SmbdHosta, HostaClearAll);
        WriteSmbusDRegisterCore(SmbdTrasla, LedSlaveWrite);
        WriteSmbusDRegisterCore(SmbdHocmd, cmd);
        WriteSmbusDRegisterCore(SmbdD0, d0);
        if (blockData is null)
        {
            WriteSmbusDRegisterCore(SmbdD1, d1);
        }
        else
        {
            WriteSmbusDRegisterCore(SmbdHobdb, blockData[0]);
        }

        WriteSmbusDRegisterCore(SmbdHoctl, (byte)(HoctlStart | smcd));

        long start = _timeProvider.GetTimestamp();
        int idx = 1;
        bool failed = false;
        string? error = null;

        for (;;)
        {
            byte status = ReadXramCore(SmbdHosta);
            if ((status & HostaErrorMask) != 0)
            {
                failed = true;
                error = $"SMBus-D error on cmd 0x{cmd:X2}: HOSTA=0x{status:X2}.";
                break;
            }

            if ((status & HostaBds) != 0)
            {
                if (blockData is not null)
                {
                    if (idx < blockData.Length)
                    {
                        WriteSmbusDRegisterCore(SmbdHobdb, blockData[idx++]);
                    }

                    WriteSmbusDRegisterCore(SmbdHosta, HostaBds);
                }
                else
                {
                    WriteSmbusDRegisterCore(SmbdHosta, HostaClearAll);
                }
            }
            else if ((status & HostaBusy) == 0 &&
                     ((status & HostaDone) != 0 || _timeProvider.GetElapsedTime(start) > NoBusyDoneFallbackDelay))
            {
                break;
            }

            if (_timeProvider.GetElapsedTime(start) > timeout)
            {
                failed = true;
                error = $"SMBus-D timeout on cmd 0x{cmd:X2}: HOSTA=0x{status:X2}.";
                break;
            }
        }

        if (!failed && blockData is not null && idx < blockData.Length)
        {
            failed = true;
            error = $"SMBus-D block write ended after {idx} of {blockData.Length} bytes on cmd 0x{cmd:X2}.";
        }

        if (failed)
        {
            WriteSmbusDRegisterCore(SmbdHoctl, HoctlKill);
        }

        WriteSmbusDRegisterCore(SmbdHosta, HostaClearAll);

        return failed ? FailBusError(error!) : HardwareResult.Ok();
    }

    private HardwareResult FailBusError(string message)
    {
        Interlocked.Increment(ref _consecutiveBusErrors);
        return HardwareResult.Fail(HardwareStatus.BusError, message);
    }
}
