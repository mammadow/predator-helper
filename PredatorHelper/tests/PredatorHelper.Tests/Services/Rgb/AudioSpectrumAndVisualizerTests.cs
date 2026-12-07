using System.Buffers.Binary;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.System;
using PredatorHelper.Core.Services.Rgb;
using PredatorHelper.Core.Services.Rgb.Effects;

namespace PredatorHelper.Tests.Services.Rgb;

public sealed class AudioSpectrumAndVisualizerTests
{
    private static readonly Guid KsSubtypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid KsSubtypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AudioSpectrumAnalyzer_PureBassSineWave_IsolatesBassBandIntoZone1(bool isFloat)
    {
        var analyzer = new AudioSpectrumAnalyzer(fftSize: 1024);
        int channels = 2;
        int bitsPerSample = isFloat ? 32 : 16;
        int sampleRate = 48000;
        byte[] buffer = GenerateStereoSineBuffer(sampleRate, frames: 2048, freqHz: 60.0, amplitude: 0.85, isFloat);

        AudioBands bands = analyzer.ProcessAudioFrames(buffer, channels, bitsPerSample, isFloat, sampleRate);

        Assert.InRange(bands.Bass, 0.25, 1.0);
        Assert.True(bands.Bass > bands.LowMid * 2.0, $"Expected Bass ({bands.Bass}) > 2x LowMid ({bands.LowMid})");
        Assert.True(bands.Bass > bands.HighMid * 4.0, $"Expected Bass ({bands.Bass}) > 4x HighMid ({bands.HighMid})");
        Assert.True(bands.Bass > bands.Treble * 4.0, $"Expected Bass ({bands.Bass}) > 4x Treble ({bands.Treble})");
    }

    [Fact]
    public void AudioSpectrumAnalyzer_HighFrequencySineWave_IsolatesTrebleBand()
    {
        var analyzer = new AudioSpectrumAnalyzer(fftSize: 1024);
        byte[] buffer = GenerateStereoSineBuffer(48000, frames: 2048, freqHz: 6000.0, amplitude: 0.85, isFloat: true);

        AudioBands bands = analyzer.ProcessAudioFrames(buffer, channels: 2, bitsPerSample: 32, isFloat: true, sampleRateHz: 48000);

        Assert.InRange(bands.Treble, 0.25, 1.0);
        Assert.True(bands.Treble > bands.Bass * 4.0, $"Expected Treble ({bands.Treble}) > 4x Bass ({bands.Bass})");
        Assert.True(bands.Treble > bands.LowMid * 4.0, $"Expected Treble ({bands.Treble}) > 4x LowMid ({bands.LowMid})");
    }

    [Fact]
    public void AudioSpectrumAnalyzer_SilenceDecay_DropsToZeroSmoothly()
    {
        var analyzer = new AudioSpectrumAnalyzer(fftSize: 1024);
        byte[] loud = GenerateStereoSineBuffer(48000, frames: 1024, freqHz: 100.0, amplitude: 0.9, isFloat: true);
        AudioBands initial = analyzer.ProcessAudioFrames(loud, 2, 32, true, 48000);
        Assert.True(initial.Bass > 0.2);

        double prevBass = initial.Bass;
        AudioBands current = initial;
        for (int i = 0; i < 40; i++)
        {
            current = analyzer.DecaySilence();
            Assert.False(double.IsNaN(current.Bass));
            Assert.False(double.IsInfinity(current.Bass));
            Assert.True(current.Bass <= prevBass + 1e-9);
            prevBass = current.Bass;
        }

        Assert.Equal(0.0, current.Bass);
        Assert.Equal(0.0, current.LowMid);
        Assert.Equal(0.0, current.HighMid);
        Assert.Equal(0.0, current.Treble);
    }

    [Fact]
    public void AudioVisualizerEffect_MapsFourBandsToFourZones_AndRegistersInBuiltInRegistry()
    {
        RgbEffectRegistry registry = RgbEffectRegistry.CreateBuiltIn();
        Assert.True(registry.TryGetEffect("audio-visualizer", out IRgbEffect? registered));
        Assert.IsType<AudioVisualizerEffect>(registered);

        var effect = new AudioVisualizerEffect();
        Assert.Equal("audio-visualizer", effect.Metadata.Id);
        Assert.True(effect.Metadata.RequiresAudio);
        Assert.False(effect.Metadata.RequiresTypingHook);
        Assert.False(effect.Metadata.RequiresScreenCapture);

        var parameters = new SoftwareEffectParameters(
            Speed: 1.0,
            Reversed: false,
            PrimaryColor: new RgbColor(0, 100, 255),
            SecondaryColor: new RgbColor(255, 0, 80));

        var context = new RgbFrameContext(
            Elapsed: TimeSpan.FromMilliseconds(16),
            ElapsedStopwatchTicks: 100,
            StopwatchFrequency: 1000,
            Brightness: 75,
            Parameters: parameters,
            Audio: new AudioBands(Bass: 1.0, LowMid: 0.5, HighMid: 0.25, Treble: 0.0, Peak: 1.0));

        KeyboardZones zones = effect.RenderFrame(context);

        Assert.Equal(75, zones.Brightness);
        Assert.Equal(parameters.SecondaryColor, zones.Zone1);
        Assert.Equal(new RgbColor(0, 0, 0), zones.Zone4);
        Assert.True(zones.Zone2.R > zones.Zone3.R);
        Assert.True(zones.Zone3.B > 0);
    }

    [Fact]
    public void WasapiLoopbackSpectrumProvider_WaveFormatParsing_SupportsPcmAndExtensible()
    {
        byte[] pcm16 = BuildWaveFormatEx(formatTag: 1, channels: 2, sampleRate: 48000, bitsPerSample: 16);
        Assert.True(WasapiLoopbackSpectrumProvider.TryParseWaveFormat(pcm16, out WaveAudioFormat parsedPcm));
        Assert.False(parsedPcm.IsFloat);
        Assert.Equal(2, parsedPcm.Channels);
        Assert.Equal(16, parsedPcm.BitsPerSample);
        Assert.Equal(48000, parsedPcm.SampleRateHz);

        byte[] extFloat = BuildWaveFormatExtensible(channels: 6, sampleRate: 48000, bitsPerSample: 32, validBits: 32, KsSubtypeIeeeFloat);
        Assert.True(WasapiLoopbackSpectrumProvider.TryParseWaveFormat(extFloat, out WaveAudioFormat parsedFloat));
        Assert.True(parsedFloat.IsFloat);
        Assert.Equal(6, parsedFloat.Channels);
        Assert.Equal(32, parsedFloat.BitsPerSample);

        byte[] extPcm = BuildWaveFormatExtensible(channels: 2, sampleRate: 44100, bitsPerSample: 16, validBits: 16, KsSubtypePcm);
        Assert.True(WasapiLoopbackSpectrumProvider.TryParseWaveFormat(extPcm, out WaveAudioFormat parsedExtPcm));
        Assert.False(parsedExtPcm.IsFloat);
        Assert.Equal(44100, parsedExtPcm.SampleRateHz);

        Assert.Equal(HardwareStatus.AccessDenied, WasapiLoopbackSpectrumProvider.MapHresult(unchecked((int)0x80070005)));
        Assert.Equal(HardwareStatus.Unavailable, WasapiLoopbackSpectrumProvider.MapHresult(WasapiLoopbackSpectrumProvider.AudclntEDeviceInvalidated));
    }

    [Fact]
    public async Task WasapiLoopbackSpectrumProvider_ProcessesPackets_RecoversDeviceInvalidation_AndStopsCleanly()
    {
        byte[] bassPacket = GenerateStereoSineBuffer(48000, frames: 1024, freqHz: 70.0, amplitude: 0.9, isFloat: true);
        var fakeSession = new FakeWasapiLoopbackSession(
            new WaveAudioFormat(48000, 2, 32, IsFloat: true),
            packets:
            [
                FakePacket.Data(bassPacket, frames: 1024),
                FakePacket.Silent(),
                FakePacket.InvalidateDevice(),
                FakePacket.Data(bassPacket, frames: 1024),
            ]);

        var time = new FakeTimeProvider();
        using var provider = new WasapiLoopbackSpectrumProvider(
            sessionFactory: () => fakeSession,
            timeProvider: time);

        HardwareResult startRes = provider.Start();
        Assert.True(startRes.IsOk);
        Assert.True(provider.IsActive);

        bool sawBass = await WaitUntilAsync(() => provider.GetLatestBands().Bass > 0.2, TimeSpan.FromSeconds(2));
        Assert.True(sawBass, "Expected simulated WASAPI session to populate Bass band.");

        for (int i = 0; i < 6 && fakeSession.OpenCount < 2; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Delay(20);
        }

        Assert.True(fakeSession.OpenCount >= 2, $"Expected device invalidation recovery open, got OpenCount={fakeSession.OpenCount}.");

        provider.Stop();
        Assert.False(provider.IsActive);
        Assert.True(fakeSession.DisposedCount >= 2);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(15);
        }

        return predicate();
    }

    private static byte[] GenerateStereoSineBuffer(int sampleRate, int frames, double freqHz, double amplitude, bool isFloat)
    {
        int bytesPerSample = isFloat ? 4 : 2;
        byte[] buffer = new byte[frames * 2 * bytesPerSample];
        Span<byte> span = buffer;

        for (int i = 0; i < frames; i++)
        {
            double sample = amplitude * Math.Sin((2.0 * Math.PI * freqHz * i) / sampleRate);
            int offset = i * 2 * bytesPerSample;
            if (isFloat)
            {
                float f = (float)sample;
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset, 4), f);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 4, 4), f);
            }
            else
            {
                short s = (short)Math.Clamp((int)Math.Round(sample * 32767.0), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(span.Slice(offset, 2), s);
                BinaryPrimitives.WriteInt16LittleEndian(span.Slice(offset + 2, 2), s);
            }
        }

        return buffer;
    }

    private static byte[] BuildWaveFormatEx(ushort formatTag, ushort channels, int sampleRate, ushort bitsPerSample)
    {
        byte[] bytes = new byte[18];
        Span<byte> s = bytes;
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], formatTag);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], channels);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..8], sampleRate);
        int blockAlign = channels * (bitsPerSample / 8);
        BinaryPrimitives.WriteInt32LittleEndian(s[8..12], sampleRate * blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..14], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..16], bitsPerSample);
        BinaryPrimitives.WriteUInt16LittleEndian(s[16..18], 0);
        return bytes;
    }

    private static byte[] BuildWaveFormatExtensible(
        ushort channels,
        int sampleRate,
        ushort bitsPerSample,
        ushort validBits,
        Guid subFormat)
    {
        byte[] bytes = new byte[40];
        Span<byte> s = bytes;
        BinaryPrimitives.WriteUInt16LittleEndian(s[0..2], 0xFFFE);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..4], channels);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..8], sampleRate);
        int blockAlign = channels * (bitsPerSample / 8);
        BinaryPrimitives.WriteInt32LittleEndian(s[8..12], sampleRate * blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..14], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(s[14..16], bitsPerSample);
        BinaryPrimitives.WriteUInt16LittleEndian(s[16..18], 22);
        BinaryPrimitives.WriteUInt16LittleEndian(s[18..20], validBits);
        BinaryPrimitives.WriteUInt32LittleEndian(s[20..24], 0x3u);
        subFormat.TryWriteBytes(s.Slice(24, 16));
        return bytes;
    }

    private sealed record FakePacket(byte[]? Bytes, int Frames, bool IsSilent, int HResult)
    {
        public static FakePacket Data(byte[] bytes, int frames) => new(bytes, frames, false, 0);
        public static FakePacket Silent() => new([], 480, true, 0);
        public static FakePacket InvalidateDevice() => new(null, 0, false, WasapiLoopbackSpectrumProvider.AudclntEDeviceInvalidated);
    }

    private sealed class FakeWasapiLoopbackSession : IWasapiLoopbackSession
    {
        private readonly WaveAudioFormat _format;
        private readonly Queue<FakePacket> _packets;

        public FakeWasapiLoopbackSession(WaveAudioFormat format, IEnumerable<FakePacket> packets)
        {
            _format = format;
            _packets = new Queue<FakePacket>(packets);
        }

        public int OpenCount { get; private set; }
        public int DisposedCount { get; private set; }

        public HardwareResult<WaveAudioFormat> Open()
        {
            OpenCount++;
            return HardwareResult<WaveAudioFormat>.Ok(_format);
        }

        public WasapiReadStatus ReadNextPacket(AudioSpectrumAnalyzer analyzer, WaveAudioFormat format)
        {
            if (_packets.Count == 0)
            {
                return WasapiReadStatus.Empty;
            }

            FakePacket next = _packets.Dequeue();
            if (next.HResult != 0)
            {
                return next.HResult == WasapiLoopbackSpectrumProvider.AudclntEDeviceInvalidated
                    ? WasapiReadStatus.DeviceInvalidated
                    : WasapiReadStatus.Error;
            }

            if (next.IsSilent || next.Bytes is null)
            {
                analyzer.DecaySilence();
                return WasapiReadStatus.PacketRead;
            }

            analyzer.ProcessAudioFrames(next.Bytes, format.Channels, format.BitsPerSample, format.IsFloat, format.SampleRateHz);
            return WasapiReadStatus.PacketRead;
        }

        public void Dispose()
        {
            DisposedCount++;
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        private long _timestamp;

        public override DateTimeOffset GetUtcNow() => _utcNow;
        public override long GetTimestamp() => _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan delta)
        {
            _utcNow += delta;
            _timestamp += delta.Ticks;
        }
    }
}
