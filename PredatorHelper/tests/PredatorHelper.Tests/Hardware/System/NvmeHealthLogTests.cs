using System.Buffers.Binary;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using Xunit;
using Xunit.Abstractions;

namespace PredatorHelper.Tests.Hardware.System;

public sealed class NvmeHealthLogTests(ITestOutputHelper output)
{
    [Fact]
    public void BuildQuery_AsksForTheSmartHealthLogPage()
    {
        byte[] q = NvmeHealthLogReader.BuildQuery();

        Assert.Equal(8 + 40 + NvmeHealthLogReader.LogSize, q.Length);
        Assert.Equal(50, BinaryPrimitives.ReadInt32LittleEndian(q.AsSpan(0)));   // StorageDeviceProtocolSpecificProperty
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(q.AsSpan(4)));    // standard query
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(q.AsSpan(8)));    // NVMe
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(q.AsSpan(12)));   // log page
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(q.AsSpan(16)));   // SMART / health log
        Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(q.AsSpan(24)));  // data right after the 40-byte header
        Assert.Equal(512, BinaryPrimitives.ReadInt32LittleEndian(q.AsSpan(28))); // one log page
    }

    [Fact]
    public void TryParseResponse_ReadsTemperatureWearAndWarnings()
    {
        byte[] reply = Reply(kelvin: 319, percentageUsed: 7, criticalWarning: 0);

        Assert.True(NvmeHealthLogReader.TryParseResponse(reply, out NvmeHealthLog log));

        Assert.Equal(46, log.TemperatureC);
        Assert.Equal(7, log.PercentageUsed);
        Assert.False(log.HasHealthWarning);
    }

    [Theory]
    [InlineData(0x02, false)] // temperature past a threshold: the temperature shows it, the drive is fine
    [InlineData(0x01, true)]  // spare below threshold
    [InlineData(0x04, true)]  // reliability degraded
    [InlineData(0x08, true)]  // read-only
    [InlineData(0x06, true)]
    public void HasHealthWarning_IgnoresOnlyTheTemperatureBit(byte criticalWarning, bool expected)
    {
        byte[] reply = Reply(kelvin: 300, percentageUsed: 1, criticalWarning);

        Assert.True(NvmeHealthLogReader.TryParseResponse(reply, out NvmeHealthLog log));
        Assert.Equal(expected, log.HasHealthWarning);
    }

    [Theory]
    [InlineData(0)]    // not reported
    [InlineData(100)]  // -173 °C
    [InlineData(500)]  // 227 °C
    public void TryParseLog_DropsMissingOrImpossibleTemperatures(int kelvin)
    {
        byte[] page = new byte[NvmeHealthLogReader.LogSize];
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(1), (ushort)kelvin);
        page[5] = 3;

        Assert.True(NvmeHealthLogReader.TryParseLog(page, out NvmeHealthLog log));
        Assert.Null(log.TemperatureC);
        Assert.Equal(3, log.PercentageUsed);
    }

    [Fact]
    public void TryParseLog_KeepsWearPast100Percent()
    {
        byte[] page = new byte[NvmeHealthLogReader.LogSize];
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(1), 310);
        page[5] = 130;

        Assert.True(NvmeHealthLogReader.TryParseLog(page, out NvmeHealthLog log));
        Assert.Equal(130, log.PercentageUsed);
    }

    [Fact]
    public void TryParseResponse_RejectsShortOrMalformedReplies()
    {
        Assert.False(NvmeHealthLogReader.TryParseResponse(new byte[20], out _));

        byte[] badVersion = Reply(kelvin: 300, percentageUsed: 1, criticalWarning: 0);
        BinaryPrimitives.WriteUInt32LittleEndian(badVersion.AsSpan(0), 12);
        Assert.False(NvmeHealthLogReader.TryParseResponse(badVersion, out _));

        byte[] badOffset = Reply(kelvin: 300, percentageUsed: 1, criticalWarning: 0);
        BinaryPrimitives.WriteUInt32LittleEndian(badOffset.AsSpan(8 + 16), 4000);
        Assert.False(NvmeHealthLogReader.TryParseResponse(badOffset, out _));

        byte[] shortLength = Reply(kelvin: 300, percentageUsed: 1, criticalWarning: 0);
        BinaryPrimitives.WriteUInt32LittleEndian(shortLength.AsSpan(8 + 20), 64);
        Assert.False(NvmeHealthLogReader.TryParseResponse(shortLength, out _));

        Assert.False(NvmeHealthLogReader.TryParseResponse(
            Reply(kelvin: 300, percentageUsed: 1, criticalWarning: 0).AsSpan(0, 100),
            out _));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData(" 12 ", 12)]
    [InlineData(@"\\.\PHYSICALDRIVE1", 1)]
    [InlineData(@"\\.\PhysicalDrive3", 3)]
    public void TryParseDiskNumber_ReadsStorageAndWin32Ids(string deviceId, int expected)
    {
        Assert.True(BatterySmartMonitor.TryParseDiskNumber(deviceId, out int number));
        Assert.Equal(expected, number);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{6ee1b119-08d2}")]
    [InlineData(@"\\.\PHYSICALDRIVE")]
    [InlineData("-1")]
    [InlineData("1a")]
    public void TryParseDiskNumber_RejectsOtherIds(string deviceId)
    {
        Assert.False(BatterySmartMonitor.TryParseDiskNumber(deviceId, out _));
    }

    [Fact]
    public void Read_RejectsNegativeDiskNumbers()
    {
        Assert.Equal(HardwareStatus.InvalidArgument, NvmeHealthLogReader.Read(-1).Status);
    }

    // Reads this machine's NVMe drives, when it has any. Prints what it read: compare with a SMART tool.
    [Fact]
    public void ReadNvmeHealth_OnThisMachine_GivesPlausibleTemperatures()
    {
        HardwareResult<IReadOnlyList<NvmeSmartSummary>> result = new BatterySmartMonitor().ReadNvmeHealth();
        if (!result.IsOk)
        {
            return;
        }

        foreach (NvmeSmartSummary drive in result.Value!)
        {
            output.WriteLine($"{drive.DeviceId} {drive.Model}: {drive.TemperatureC} °C, {drive.WearPercent} % used, healthy {drive.Healthy}");
            if (drive.TemperatureC is int t)
            {
                Assert.InRange(t, -40, 150);
            }
        }
    }

    private static byte[] Reply(int kelvin, byte percentageUsed, byte criticalWarning)
    {
        // STORAGE_PROTOCOL_DATA_DESCRIPTOR (Version, Size, STORAGE_PROTOCOL_SPECIFIC_DATA) followed by the log.
        byte[] reply = new byte[8 + 40 + NvmeHealthLogReader.LogSize];
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(0), 48);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(4), 48);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8 + 16), 40);
        BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(8 + 20), (uint)NvmeHealthLogReader.LogSize);

        Span<byte> page = reply.AsSpan(8 + 40);
        page[0] = criticalWarning;
        BinaryPrimitives.WriteUInt16LittleEndian(page[1..], (ushort)kelvin);
        page[5] = percentageUsed;
        return reply;
    }
}
