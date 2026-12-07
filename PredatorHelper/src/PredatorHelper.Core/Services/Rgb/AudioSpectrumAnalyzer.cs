using System.Buffers.Binary;
using System.Numerics;

namespace PredatorHelper.Core.Services.Rgb;

public sealed class AudioSpectrumAnalyzer
{
    private const double SilenceThreshold = 1e-6;
    private const double SilenceSnapThreshold = 0.005;
    private const double DecayMultiplier = 0.82;
    private const double RiseSmoothing = 0.65;
    private const double FallSmoothing = 0.28;
    private const double ReferencePeakFloor = 0.05;

    private readonly int _fftSize;
    private readonly double[] _window;
    private readonly double[] _ring;
    private readonly double[] _real;
    private readonly double[] _imag;
    private readonly int[] _bitReversed;

    private int _ringIndex;
    private int _samplesFilled;
    private double _smoothedPeak = ReferencePeakFloor;
    private double _bass;
    private double _lowMid;
    private double _highMid;
    private double _treble;

    public AudioSpectrumAnalyzer(int fftSize = 1024)
    {
        if (fftSize < 256 || fftSize > 4096 || !BitOperations.IsPow2((uint)fftSize))
        {
            throw new ArgumentOutOfRangeException(nameof(fftSize), "FFT size must be a power of two between 256 and 4096.");
        }

        _fftSize = fftSize;
        _window = new double[fftSize];
        _ring = new double[fftSize];
        _real = new double[fftSize];
        _imag = new double[fftSize];
        _bitReversed = new int[fftSize];

        int logN = BitOperations.TrailingZeroCount((uint)fftSize);
        for (int i = 0; i < fftSize; i++)
        {
            _window[i] = 0.5 * (1.0 - Math.Cos((2.0 * Math.PI * i) / (fftSize - 1)));
            int reversed = 0;
            int value = i;
            for (int bit = 0; bit < logN; bit++)
            {
                reversed = (reversed << 1) | (value & 1);
                value >>= 1;
            }

            _bitReversed[i] = reversed;
        }
    }

    public AudioBands LatestBands => new(_bass, _lowMid, _highMid, _treble, _smoothedPeak);

    public AudioBands ProcessAudioFrames(
        ReadOnlySpan<byte> buffer,
        int channels,
        int bitsPerSample,
        bool isFloat,
        int sampleRateHz)
    {
        if (buffer.IsEmpty || channels <= 0 || sampleRateHz <= 0)
        {
            return DecaySilence();
        }

        int bytesPerSample = bitsPerSample / 8;
        if (bytesPerSample <= 0)
        {
            return DecaySilence();
        }

        int blockAlign = channels * bytesPerSample;
        int frameCount = buffer.Length / blockAlign;
        if (frameCount <= 0)
        {
            return DecaySilence();
        }

        double maxSampleAbs = 0.0;
        for (int frame = 0; frame < frameCount; frame++)
        {
            double mono = 0.0;
            int frameOffset = frame * blockAlign;
            for (int ch = 0; ch < channels; ch++)
            {
                mono += ReadNormalizedSample(buffer.Slice(frameOffset + (ch * bytesPerSample), bytesPerSample), bitsPerSample, isFloat);
            }

            mono /= channels;
            maxSampleAbs = Math.Max(maxSampleAbs, Math.Abs(mono));
            _ring[_ringIndex] = mono;
            _ringIndex = (_ringIndex + 1) % _fftSize;
            if (_samplesFilled < _fftSize)
            {
                _samplesFilled++;
            }
        }

        if (_samplesFilled < _fftSize && maxSampleAbs < SilenceThreshold)
        {
            return DecaySilence();
        }

        for (int i = 0; i < _fftSize; i++)
        {
            int srcIndex = (_ringIndex + i) % _fftSize;
            double sample = _ring[srcIndex] * _window[i];
            int dst = _bitReversed[i];
            _real[dst] = sample;
            _imag[dst] = 0.0;
        }

        ComputeRadix2Fft();

        double rawBass = MeasureBandRms(20.0, 180.0, sampleRateHz);
        double rawLowMid = MeasureBandRms(180.0, 600.0, sampleRateHz);
        double rawHighMid = MeasureBandRms(600.0, 2500.0, sampleRateHz);
        double rawTreble = MeasureBandRms(2500.0, 12000.0, sampleRateHz);

        double frameMax = Math.Max(Math.Max(rawBass, rawLowMid), Math.Max(rawHighMid, rawTreble));
        if (frameMax < SilenceThreshold)
        {
            return DecaySilence();
        }

        _smoothedPeak = Math.Max(ReferencePeakFloor, Math.Max(frameMax, (_smoothedPeak * 0.96) + (frameMax * 0.04)));

        _bass = SmoothBand(_bass, NormalizeBand(rawBass, _smoothedPeak));
        _lowMid = SmoothBand(_lowMid, NormalizeBand(rawLowMid, _smoothedPeak));
        _highMid = SmoothBand(_highMid, NormalizeBand(rawHighMid, _smoothedPeak));
        _treble = SmoothBand(_treble, NormalizeBand(rawTreble, _smoothedPeak));

        return LatestBands;
    }

    public AudioBands DecaySilence()
    {
        _bass = DecayValue(_bass);
        _lowMid = DecayValue(_lowMid);
        _highMid = DecayValue(_highMid);
        _treble = DecayValue(_treble);
        _smoothedPeak = Math.Max(ReferencePeakFloor, _smoothedPeak * 0.96);
        return LatestBands;
    }

    public void Reset()
    {
        Array.Clear(_ring);
        _ringIndex = 0;
        _samplesFilled = 0;
        _smoothedPeak = ReferencePeakFloor;
        _bass = 0.0;
        _lowMid = 0.0;
        _highMid = 0.0;
        _treble = 0.0;
    }

    private void ComputeRadix2Fft()
    {
        for (int size = 2; size <= _fftSize; size <<= 1)
        {
            int halfSize = size >> 1;
            double angleStep = -2.0 * Math.PI / size;
            for (int start = 0; start < _fftSize; start += size)
            {
                for (int k = 0; k < halfSize; k++)
                {
                    double angle = angleStep * k;
                    double wr = Math.Cos(angle);
                    double wi = Math.Sin(angle);

                    int even = start + k;
                    int odd = even + halfSize;
                    double tr = (wr * _real[odd]) - (wi * _imag[odd]);
                    double ti = (wr * _imag[odd]) + (wi * _real[odd]);

                    _real[odd] = _real[even] - tr;
                    _imag[odd] = _imag[even] - ti;
                    _real[even] += tr;
                    _imag[even] += ti;
                }
            }
        }
    }

    private double MeasureBandRms(double minHz, double maxHz, int sampleRateHz)
    {
        double binHz = (double)sampleRateHz / _fftSize;
        int maxNyquistBin = (_fftSize / 2) - 1;
        int minBin = Math.Clamp((int)Math.Floor(minHz / binHz), 1, maxNyquistBin);
        int maxBin = Math.Clamp((int)Math.Ceiling(maxHz / binHz), minBin, maxNyquistBin);

        double sumSq = 0.0;
        int count = 0;
        double scale = 2.0 / _fftSize;
        for (int bin = minBin; bin <= maxBin; bin++)
        {
            double re = _real[bin] * scale;
            double im = _imag[bin] * scale;
            sumSq += (re * re) + (im * im);
            count++;
        }

        return count > 0 ? Math.Sqrt(sumSq / count) : 0.0;
    }

    private static double ReadNormalizedSample(ReadOnlySpan<byte> sampleBytes, int bitsPerSample, bool isFloat)
    {
        if (isFloat && bitsPerSample == 32 && sampleBytes.Length >= 4)
        {
            float f = BinaryPrimitives.ReadSingleLittleEndian(sampleBytes);
            return float.IsFinite(f) ? Math.Clamp((double)f, -1.0, 1.0) : 0.0;
        }

        if (!isFloat && bitsPerSample == 16 && sampleBytes.Length >= 2)
        {
            return BinaryPrimitives.ReadInt16LittleEndian(sampleBytes) / 32768.0;
        }

        if (!isFloat && bitsPerSample == 32 && sampleBytes.Length >= 4)
        {
            return BinaryPrimitives.ReadInt32LittleEndian(sampleBytes) / 2147483648.0;
        }

        if (!isFloat && bitsPerSample == 24 && sampleBytes.Length >= 3)
        {
            int raw = sampleBytes[0] | (sampleBytes[1] << 8) | ((sbyte)sampleBytes[2] << 16);
            return raw / 8388608.0;
        }

        return 0.0;
    }

    private static double NormalizeBand(double raw, double peak)
    {
        double ratio = Math.Clamp(raw / Math.Max(peak, ReferencePeakFloor), 0.0, 1.0);
        return Math.Clamp(Math.Pow(ratio, 0.72), 0.0, 1.0);
    }

    private static double SmoothBand(double previous, double target)
    {
        double alpha = target >= previous ? RiseSmoothing : FallSmoothing;
        double next = previous + ((target - previous) * alpha);
        return Math.Clamp(double.IsFinite(next) ? next : 0.0, 0.0, 1.0);
    }

    private static double DecayValue(double current)
    {
        double next = current * DecayMultiplier;
        return next < SilenceSnapThreshold ? 0.0 : next;
    }
}
