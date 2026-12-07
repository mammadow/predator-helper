using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;

namespace PredatorHelper.Tests.Hardware.Ec;

public class It5570EcClientTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _timestamp;
        private readonly long _stepTicks;

        public FakeTimeProvider(TimeSpan? autoAdvancePerRead = null)
        {
            _stepTicks = (autoAdvancePerRead ?? TimeSpan.Zero).Ticks;
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan delta) => _timestamp += delta.Ticks;

        public void StepAuto()
        {
            if (_stepTicks > 0)
            {
                _timestamp += _stepTicks;
            }
        }
    }

    private sealed class FakeIt5570PortIo : IPortIo
    {
        private readonly byte[] _xram = new byte[65536];
        private readonly Queue<Func<byte>> _hostaReadHandlers = new();
        private readonly FakeTimeProvider? _timeProvider;

        private byte _sioIndex;
        private byte _d2Index;
        private byte _i2ecAddrHigh;
        private byte _i2ecAddrLow;
        private int _activeLockDepth;

        public FakeIt5570PortIo(FakeTimeProvider? timeProvider = null)
        {
            _timeProvider = timeProvider;
            _xram[0x2000] = 0x55;
            _xram[0x2001] = 0x70;
        }

        public bool IsAvailable { get; private set; }
        public HardwareResult OpenResult { get; set; } = HardwareResult.Ok();
        public int BusLockAcquisitions { get; private set; }
        public int ActiveLockDepth => _activeLockDepth;

        public List<(ushort Port, byte Value)> PortWrites { get; } = [];
        public List<ushort> PortReads { get; } = [];
        public List<(ushort Addr, byte Value)> I2ecDataWrites { get; } = [];

        public void SetXram(ushort addr, byte value) => _xram[addr] = value;

        public byte GetXram(ushort addr) => _xram[addr];

        public void EnqueueHostaReads(params byte[] values)
        {
            foreach (byte v in values)
            {
                byte captured = v;
                _hostaReadHandlers.Enqueue(() => captured);
            }
        }

        public void EnqueueHostaHandler(Func<byte> handler) => _hostaReadHandlers.Enqueue(handler);

        public HardwareResult Open()
        {
            if (!OpenResult.IsOk)
            {
                IsAvailable = false;
                return OpenResult;
            }

            IsAvailable = true;
            return HardwareResult.Ok();
        }

        public IDisposable AcquireBusLock(TimeSpan timeout)
        {
            Assert.True(IsAvailable, "AcquireBusLock called when IPortIo is not open.");
            BusLockAcquisitions++;
            _activeLockDepth++;
            return new LockReleaser(this);
        }

        public byte ReadPort(ushort port)
        {
            Assert.True(IsAvailable, "ReadPort called when IPortIo is not open.");
            Assert.True(_activeLockDepth > 0, "I2EC ReadPort must happen inside AcquireBusLock.");
            PortReads.Add(port);

            if (port == 0x2F && _sioIndex == 0x2F && _d2Index == 0x12)
            {
                ushort addr = (ushort)((_i2ecAddrHigh << 8) | _i2ecAddrLow);
                if (addr == 0x1C35)
                {
                    _timeProvider?.StepAuto();
                    if (_hostaReadHandlers.Count > 0)
                    {
                        byte next = _hostaReadHandlers.Dequeue()();
                        _xram[0x1C35] = next;
                        return next;
                    }
                }

                return _xram[addr];
            }

            return 0xFF;
        }

        public void WritePort(ushort port, byte value)
        {
            Assert.True(IsAvailable, "WritePort called when IPortIo is not open.");
            Assert.True(_activeLockDepth > 0, "I2EC WritePort must happen inside AcquireBusLock.");
            PortWrites.Add((port, value));

            if (port == 0x2E)
            {
                _sioIndex = value;
                return;
            }

            if (port == 0x2F)
            {
                if (_sioIndex == 0x2E)
                {
                    _d2Index = value;
                    return;
                }

                if (_sioIndex == 0x2F)
                {
                    switch (_d2Index)
                    {
                        case 0x10:
                            _i2ecAddrLow = value;
                            break;
                        case 0x11:
                            _i2ecAddrHigh = value;
                            break;
                        case 0x12:
                            ushort addr = (ushort)((_i2ecAddrHigh << 8) | _i2ecAddrLow);
                            I2ecDataWrites.Add((addr, value));
                            if (addr == 0x1C35)
                            {
                                // HOSTA is write-1-to-clear on bits 7:1.
                                _xram[addr] = (byte)(_xram[addr] & ~(value & 0xFE));
                            }
                            else
                            {
                                _xram[addr] = value;
                            }
                            break;
                    }
                }
            }
        }

        public void ClearRecordedTraffic()
        {
            PortWrites.Clear();
            PortReads.Clear();
            I2ecDataWrites.Clear();
            BusLockAcquisitions = 0;
        }

        public void Dispose()
        {
            IsAvailable = false;
        }

        private sealed class LockReleaser(FakeIt5570PortIo owner) : IDisposable
        {
            private int _released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    owner._activeLockDepth--;
                }
            }
        }
    }

    [Fact]
    public void InpoutIoctlConstants_MatchPredatorI2ecCtlCode()
    {
        Assert.Equal(@"\\.\inpoutx64", InpoutPortIo.DevicePath);
        Assert.Equal(@"Global\Access_ISABUS.HTP.Method", InpoutPortIo.IsaMutexName);
        Assert.Equal(0x9C402004u, InpoutPortIo.IoctlReadPortUchar);
        Assert.Equal(0x9C402008u, InpoutPortIo.IoctlWritePortUchar);

        using var io = new InpoutPortIo();
        Assert.False(io.IsAvailable);
        Assert.Throws<InvalidOperationException>(() => io.ReadPort(0x2E));
        Assert.Throws<InvalidOperationException>(() => io.WritePort(0x2E, 0x2E));
    }

    [Fact]
    public void Initialize_RejectsWrongChipId_AndBlocksWrites()
    {
        var fake = new FakeIt5570PortIo();
        fake.SetXram(0x2000, 0xFF);
        fake.SetXram(0x2001, 0xFF);
        using var client = new It5570EcClient(fake);

        HardwareResult init = client.Initialize();

        Assert.False(init.IsOk);
        Assert.Equal(HardwareStatus.Unavailable, init.Status);
        Assert.False(client.IsAvailable);
        Assert.Equal(0, fake.ActiveLockDepth);

        fake.ClearRecordedTraffic();

        Assert.Throws<InvalidOperationException>(() => client.WriteSmbusDRegister(0x1C36, 0x02));
        Assert.Throws<InvalidOperationException>(() => client.ReadXram(0x0554));
        HardwareResult seq = client.RunLightingSequence([new SmbusStep(SmbusStepKind.WriteByte, 0x01, 0xCD)], waitQuietWindow: false);
        Assert.Equal(HardwareStatus.Unavailable, seq.Status);

        Assert.Empty(fake.I2ecDataWrites);
        Assert.Empty(fake.PortWrites);
        Assert.Empty(fake.PortReads);
        Assert.Equal(0, fake.BusLockAcquisitions);
    }

    [Theory]
    [InlineData(0x1C34)]
    [InlineData(0x1C3D)]
    [InlineData(0x0554)]
    [InlineData(0x1610)]
    [InlineData(0x0000)]
    [InlineData(0xFFFF)]
    public void WriteSmbusDRegister_ThrowsOutside0x1C35To0x1C3C_WithZeroPortWrites(ushort forbiddenAddr)
    {
        var fake = new FakeIt5570PortIo();
        using var client = new It5570EcClient(fake);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        Assert.Throws<ArgumentOutOfRangeException>(() => client.WriteSmbusDRegister(forbiddenAddr, 0xAA));

        Assert.Empty(fake.PortWrites);
        Assert.Empty(fake.PortReads);
        Assert.Empty(fake.I2ecDataWrites);
        Assert.Equal(0, fake.BusLockAcquisitions);
    }

    [Fact]
    public void Initialize_SucceedsForIt5570ChipId_ReadsModeAndFanPwm_AndWhitelists0x1C35To0x1C3C()
    {
        var fake = new FakeIt5570PortIo();
        fake.SetXram(0x0554, 0x03); // Turbo
        fake.SetXram(0x1807, 0x64); // FanA
        fake.SetXram(0x1808, 0x50); // FanB

        using var client = new It5570EcClient(fake);
        HardwareResult init = client.Initialize();

        Assert.True(init.IsOk);
        Assert.True(client.IsAvailable);
        Assert.Equal(2, fake.BusLockAcquisitions); // 0x2000 and 0x2001

        Assert.Equal(ThermalMode.Turbo, client.ReadCurrentEcMode());
        Assert.Equal(((byte)0x64, (byte)0x50), client.ReadFanPwmDuty());

        fake.SetXram(0x0554, 0x99);
        Assert.Null(client.ReadCurrentEcMode());

        client.WriteSmbusDRegister(0x1C35, 0xFE);
        client.WriteSmbusDRegister(0x1C3C, 0x42);
        Assert.Equal((byte)0x42, fake.GetXram(0x1C3C));
        Assert.Equal(0, fake.ActiveLockDepth);
    }

    [Fact]
    public void RunLightingSequence_OnHostaError_SendsKillAndClearsStatus_AndIncrementsBackoff()
    {
        var fake = new FakeIt5570PortIo();
        using var client = new It5570EcClient(fake);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        // First HOSTA read (initial idle check) -> 0x00; mid-transfer poll -> 0x04 (dev err)
        fake.EnqueueHostaReads(0x00, 0x04);

        HardwareResult result = client.RunLightingSequence(
            [
                new SmbusStep(SmbusStepKind.WriteWord, 0x00, 0xFC81),
                new SmbusStep(SmbusStepKind.WriteByte, 0x01, 0xCD),
            ],
            waitQuietWindow: false);

        Assert.Equal(HardwareStatus.BusError, result.Status);
        Assert.Equal(1, client.ConsecutiveBusErrors);
        Assert.Equal(0, fake.ActiveLockDepth);

        // Verify the sequence aborted after step 1 and sent HOCTL_KILL then HOSTA=0xFE.
        int killIdx = fake.I2ecDataWrites.FindIndex(w => w == ((ushort)0x1C36, (byte)0x02));
        Assert.True(killIdx >= 0, "Expected HOCTL_KILL (0x02) write to 0x1C36.");
        Assert.True(killIdx + 1 < fake.I2ecDataWrites.Count);
        Assert.Equal(((ushort)0x1C35, (byte)0xFE), fake.I2ecDataWrites[killIdx + 1]);
        Assert.DoesNotContain(fake.I2ecDataWrites, w => w.Addr == 0x1C37 && w.Value == 0x01);
    }

    [Fact]
    public void RunLightingSequence_BlockWrite_StreamsAllBytesViaHobdbAndClearsBds()
    {
        var fake = new FakeIt5570PortIo();
        using var client = new It5570EcClient(fake);
        Assert.True(client.Initialize().IsOk);

        // Drive ConsecutiveBusErrors to 1 first so we prove success resets it to 0.
        fake.EnqueueHostaReads(0x00, 0x04);
        Assert.Equal(
            HardwareStatus.BusError,
            client.RunLightingSequence([new SmbusStep(SmbusStepKind.WriteByte, 0x01, 0xCD)], waitQuietWindow: false).Status);
        Assert.Equal(1, client.ConsecutiveBusErrors);

        fake.ClearRecordedTraffic();

        byte[] payload = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x64];
        // Pre-transfer idle check (0x00), 12x HOSTA_BDS|BUSY (0x81), then HOSTA_DONE (0x02).
        fake.EnqueueHostaReads(0x00);
        for (int i = 0; i < 12; i++)
        {
            fake.EnqueueHostaReads(0x81);
        }
        fake.EnqueueHostaReads(0x02);

        HardwareResult result = client.RunLightingSequence(
            [new SmbusStep(SmbusStepKind.BlockWrite, 0x03, 0, payload)],
            waitQuietWindow: false);

        Assert.True(result.IsOk);
        Assert.Equal(0, client.ConsecutiveBusErrors);
        Assert.Equal(0, fake.ActiveLockDepth);

        Assert.Equal(
            new (ushort Addr, byte Value)[]
            {
                (0x1C35, 0xFE), // initial clear
                (0x1C38, 0xCE), // TRASLA = LED_SLAVE_W
                (0x1C37, 0x03), // HOCMD = 0x03
                (0x1C39, 13),   // D0 = block length
                (0x1C3B, payload[0]),
                (0x1C36, 0x54), // HOCTL_SRT | SMCD_BLOCK
            },
            fake.I2ecDataWrites.Take(6));

        var streamedBytes = fake.I2ecDataWrites
            .Where(w => w.Addr == 0x1C3B)
            .Select(w => w.Value)
            .ToArray();
        Assert.Equal(payload, streamedBytes);

        // Every intermediate HOBDB write (bytes 1..12) must be followed immediately by clearing HOSTA_BDS (0x80).
        int startIdx = 6;
        for (int i = 1; i < payload.Length; i++)
        {
            Assert.Equal(((ushort)0x1C3B, payload[i]), fake.I2ecDataWrites[startIdx]);
            Assert.Equal(((ushort)0x1C35, (byte)0x80), fake.I2ecDataWrites[startIdx + 1]);
            startIdx += 2;
        }

        Assert.Equal(((ushort)0x1C35, (byte)0xFE), fake.I2ecDataWrites[^1]);
    }

    [Fact]
    public void RunLightingSequence_WriteWordAndWriteByte_WriteExactRegisters()
    {
        var fake = new FakeIt5570PortIo();
        using var client = new It5570EcClient(fake);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        // Step 1 (WriteWord): pre-check 0x00, poll DONE 0x02
        // Step 2 (WriteByte): pre-check 0x00, poll DONE 0x02
        fake.EnqueueHostaReads(0x00, 0x02, 0x00, 0x02);

        HardwareResult result = client.RunLightingSequence(
            [
                new SmbusStep(SmbusStepKind.WriteWord, 0x00, 0xFC81),
                new SmbusStep(SmbusStepKind.WriteByte, 0x01, 0xCD),
            ],
            waitQuietWindow: false);

        Assert.True(result.IsOk);
        Assert.Equal(
            new (ushort Addr, byte Value)[]
            {
                (0x1C35, 0xFE),
                (0x1C38, 0xCE),
                (0x1C37, 0x00),
                (0x1C39, 0x81), // low byte in D0
                (0x1C3A, 0xFC), // high byte in D1
                (0x1C36, 0x4C), // HOCTL_SRT | SMCD_WORDDATA
                (0x1C35, 0xFE),

                (0x1C35, 0xFE),
                (0x1C38, 0xCE),
                (0x1C37, 0x01),
                (0x1C39, 0xCD),
                (0x1C3A, 0x00),
                (0x1C36, 0x48), // HOCTL_SRT | SMCD_BYTEDATA
                (0x1C35, 0xFE),
            },
            fake.I2ecDataWrites);
    }

    [Fact]
    public void RunLightingSequence_WaitQuietWindow_WaitsForBusyPulseThen20MsIdle()
    {
        var clock = new FakeTimeProvider(TimeSpan.FromMilliseconds(5));
        var fake = new FakeIt5570PortIo(clock);
        using var client = new It5570EcClient(fake, clock);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        // Quiet-window reads: 0x00 (before poll), 0x01 (BUSY seen), 5x 0x00 (25ms > 20ms idle),
        // then xfer pre-check 0x00, then DONE 0x02.
        fake.EnqueueHostaReads(0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02);

        HardwareResult result = client.RunLightingSequence(
            [new SmbusStep(SmbusStepKind.WriteByte, 0x01, 0xCD)],
            waitQuietWindow: true);

        Assert.True(result.IsOk);
        Assert.Equal(0, client.ConsecutiveBusErrors);
        Assert.Contains(fake.I2ecDataWrites, w => w == ((ushort)0x1C36, (byte)0x48));
    }

    [Fact]
    public void RunLightingSequence_WaitQuietWindow_TimesOutWhenNoBusyWindowFound()
    {
        var clock = new FakeTimeProvider(TimeSpan.FromMilliseconds(500));
        var fake = new FakeIt5570PortIo(clock);
        using var client = new It5570EcClient(fake, clock);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        // HOSTA stays 0x00 forever (no EC poll pulse seen within 3s)
        HardwareResult result = client.RunLightingSequence(
            [new SmbusStep(SmbusStepKind.WriteByte, 0x01, 0xCD)],
            waitQuietWindow: true);

        Assert.Equal(HardwareStatus.BusError, result.Status);
        Assert.Equal(1, client.ConsecutiveBusErrors);
        Assert.Empty(fake.I2ecDataWrites);
    }

    [Fact]
    public void RunLightingSequence_TransferTimeout_SendsKillAndClearsStatus_AndIncrementsBackoff()
    {
        var clock = new FakeTimeProvider(TimeSpan.FromMilliseconds(10));
        var fake = new FakeIt5570PortIo(clock);
        using var client = new It5570EcClient(fake, clock);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        // Pre-check is 0x00, then HOSTA stays 0x01 (BUSY) until > 30ms timeout.
        fake.EnqueueHostaReads(0x00, 0x01, 0x01, 0x01, 0x01, 0x01);

        HardwareResult result = client.RunLightingSequence(
            [new SmbusStep(SmbusStepKind.WriteWord, 0x00, 0xFC81)],
            waitQuietWindow: false);

        Assert.Equal(HardwareStatus.BusError, result.Status);
        Assert.Equal(1, client.ConsecutiveBusErrors);
        int killIdx = fake.I2ecDataWrites.FindIndex(w => w == ((ushort)0x1C36, (byte)0x02));
        Assert.True(killIdx >= 0);
        Assert.Equal(((ushort)0x1C35, (byte)0xFE), fake.I2ecDataWrites[killIdx + 1]);
    }

    [Fact]
    public void RunLightingSequence_BlockWriteEndingEarly_KillsAndFails()
    {
        var fake = new FakeIt5570PortIo();
        using var client = new It5570EcClient(fake);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        // 4-byte block write, but HOSTA immediately reports DONE after only byte 0 was loaded.
        fake.EnqueueHostaReads(0x00, 0x02);

        HardwareResult result = client.RunLightingSequence(
            [new SmbusStep(SmbusStepKind.BlockWrite, 0x03, 0, [1, 2, 3, 4])],
            waitQuietWindow: false);

        Assert.Equal(HardwareStatus.BusError, result.Status);
        Assert.Equal(1, client.ConsecutiveBusErrors);
        Assert.Contains(fake.I2ecDataWrites, w => w == ((ushort)0x1C36, (byte)0x02));
        Assert.Equal(((ushort)0x1C35, (byte)0xFE), fake.I2ecDataWrites[^1]);
    }

    [Fact]
    public void RunLightingSequence_InvalidArguments_ReturnInvalidArgumentWithZeroPortWrites()
    {
        var fake = new FakeIt5570PortIo();
        using var client = new It5570EcClient(fake);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        Assert.Throws<ArgumentNullException>(() => client.RunLightingSequence(null!));

        Assert.Equal(
            HardwareStatus.InvalidArgument,
            client.RunLightingSequence([new SmbusStep(SmbusStepKind.BlockWrite, 0x03, 0, null)], waitQuietWindow: false).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            client.RunLightingSequence([new SmbusStep(SmbusStepKind.BlockWrite, 0x03, 0, [])], waitQuietWindow: false).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            client.RunLightingSequence([new SmbusStep(SmbusStepKind.BlockWrite, 0x03, 0, new byte[33])], waitQuietWindow: false).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            client.RunLightingSequence([new SmbusStep((SmbusStepKind)99, 0x00, 0)], waitQuietWindow: false).Status);

        Assert.Equal(0, client.ConsecutiveBusErrors);
        Assert.Empty(fake.PortWrites);
        Assert.Empty(fake.PortReads);
    }

    [Fact]
    public void RunLightingSequence_WhenBusAlreadyBusyAndNoQuietWait_AbortsImmediatelyWithZeroWrites()
    {
        var fake = new FakeIt5570PortIo();
        using var client = new It5570EcClient(fake);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        fake.EnqueueHostaReads(0x01); // HOSTA_BUSY

        HardwareResult result = client.RunLightingSequence(
            [new SmbusStep(SmbusStepKind.WriteByte, 0x01, 0xCD)],
            waitQuietWindow: false);

        Assert.Equal(HardwareStatus.BusError, result.Status);
        Assert.Equal(1, client.ConsecutiveBusErrors);
        Assert.Empty(fake.I2ecDataWrites);
    }

    [Fact]
    public void RunLightingSequence_SingleByteBlockWrite_CompletesWithoutOverreadingPayload()
    {
        var fake = new FakeIt5570PortIo();
        using var client = new It5570EcClient(fake);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        fake.EnqueueHostaReads(0x00, 0x80, 0x02);

        HardwareResult result = client.RunLightingSequence(
            [new SmbusStep(SmbusStepKind.BlockWrite, 0x03, 0, [0x07])],
            waitQuietWindow: false);

        Assert.True(result.IsOk);
        Assert.Equal(
            new (ushort Addr, byte Value)[]
            {
                (0x1C35, 0xFE),
                (0x1C38, 0xCE),
                (0x1C37, 0x03),
                (0x1C39, 0x01),
                (0x1C3B, 0x07),
                (0x1C36, 0x54),
                (0x1C35, 0x80),
                (0x1C35, 0xFE),
            },
            fake.I2ecDataWrites);
    }

    [Fact]
    public void RunLightingSequence_StuckHostaBds_TimesOutAndSendsKill()
    {
        var clock = new FakeTimeProvider(TimeSpan.FromMilliseconds(25));
        var fake = new FakeIt5570PortIo(clock);
        using var client = new It5570EcClient(fake, clock);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        // Pre-check 0x00, then HOSTA stays 0x81 (BDS | BUSY) past 80ms timeout.
        fake.EnqueueHostaReads(0x00, 0x81, 0x81, 0x81, 0x81, 0x81);

        HardwareResult result = client.RunLightingSequence(
            [new SmbusStep(SmbusStepKind.BlockWrite, 0x03, 0, [0x01, 0x02])],
            waitQuietWindow: false);

        Assert.Equal(HardwareStatus.BusError, result.Status);
        Assert.Equal(1, client.ConsecutiveBusErrors);
        Assert.Contains(fake.I2ecDataWrites, w => w == ((ushort)0x1C36, (byte)0x02));
        Assert.Equal(((ushort)0x1C35, (byte)0xFE), fake.I2ecDataWrites[^1]);
    }

    [Fact]
    public void Dispose_RespectsOwnsPortIoFlag_AndThrowsObjectDisposedOnSubsequentCalls()
    {
        var ownedPortIo = new FakeIt5570PortIo();
        var ownedClient = new It5570EcClient(ownedPortIo, ownsPortIo: true);
        Assert.True(ownedClient.Initialize().IsOk);
        Assert.True(ownedPortIo.IsAvailable);

        ownedClient.Dispose();
        ownedClient.Dispose();

        Assert.False(ownedPortIo.IsAvailable);
        Assert.False(ownedClient.IsAvailable);
        Assert.Throws<ObjectDisposedException>(() => ownedClient.Initialize());
        Assert.Throws<ObjectDisposedException>(() => ownedClient.ReadXram(0x0554));
        Assert.Throws<ObjectDisposedException>(() => ownedClient.ReadCurrentEcMode());
        Assert.Throws<ObjectDisposedException>(() => ownedClient.ReadFanPwmDuty());
        Assert.Throws<ObjectDisposedException>(() => ownedClient.WriteSmbusDRegister(0x1C35, 0xFE));
        Assert.Throws<ObjectDisposedException>(() => ownedClient.RunLightingSequence([], waitQuietWindow: false));

        var sharedPortIo = new FakeIt5570PortIo();
        var nonOwningClient = new It5570EcClient(sharedPortIo, ownsPortIo: false);
        Assert.True(nonOwningClient.Initialize().IsOk);

        nonOwningClient.Dispose();

        Assert.True(sharedPortIo.IsAvailable);
        Assert.False(nonOwningClient.IsAvailable);
        Assert.Throws<ObjectDisposedException>(() => nonOwningClient.ReadXram(0x0554));
    }

    [Fact]
    public void RunLightingSequence_RejectsWriteByteAbove0xFF_AndScalarBlockData()
    {
        var fake = new FakeIt5570PortIo();
        using var client = new It5570EcClient(fake);
        Assert.True(client.Initialize().IsOk);
        fake.ClearRecordedTraffic();

        Assert.Equal(
            HardwareStatus.InvalidArgument,
            client.RunLightingSequence([new SmbusStep(SmbusStepKind.WriteByte, 0x01, 0x0100)], waitQuietWindow: false).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            client.RunLightingSequence([new SmbusStep(SmbusStepKind.WriteByte, 0x01, 0xABCD)], waitQuietWindow: false).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            client.RunLightingSequence([new SmbusStep(SmbusStepKind.WriteByte, 0x01, 0xCD, [0x01])], waitQuietWindow: false).Status);
        Assert.Equal(
            HardwareStatus.InvalidArgument,
            client.RunLightingSequence([new SmbusStep(SmbusStepKind.WriteWord, 0x00, 0xFC81, [0x01])], waitQuietWindow: false).Status);

        Assert.Equal(0, client.ConsecutiveBusErrors);
        Assert.Empty(fake.PortWrites);
        Assert.Empty(fake.PortReads);
    }

    [Fact]
    public void InpoutPortIo_AcquireBusLock_RejectsNegativeTimeout_AndThrowsAfterDispose()
    {
        var io = new InpoutPortIo();

        Assert.Throws<ArgumentOutOfRangeException>(() => io.AcquireBusLock(TimeSpan.FromMilliseconds(-2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => io.AcquireBusLock(TimeSpan.FromSeconds(-1)));

        io.Dispose();
        io.Dispose();

        Assert.Throws<ObjectDisposedException>(() => io.Open());
        Assert.Throws<ObjectDisposedException>(() => io.AcquireBusLock(TimeSpan.Zero));
    }
}
