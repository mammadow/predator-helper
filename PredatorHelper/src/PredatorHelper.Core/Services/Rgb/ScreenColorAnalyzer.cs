using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb;

public sealed class ScreenColorAnalyzer
{
    private ScreenColumnColors _previous;
    private bool _hasPrevious;

    public ScreenColumnColors AnalyzeBgra32(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int rowPitchBytes,
        double smoothingAlpha = 0.35,
        int sampleStride = 8)
    {
        if (pixels.IsEmpty || width <= 0 || height <= 0 || rowPitchBytes < width * 4)
        {
            return _previous;
        }

        long requiredBytes = ((long)(height - 1) * rowPitchBytes) + ((long)width * 4);
        if (pixels.Length < requiredBytes)
        {
            return _previous;
        }

        int stride = Math.Max(1, sampleStride);
        double alpha = double.IsFinite(smoothingAlpha) ? Math.Clamp(smoothingAlpha, 0.0, 1.0) : 0.35;

        Span<double> sumR = stackalloc double[4];
        Span<double> sumG = stackalloc double[4];
        Span<double> sumB = stackalloc double[4];
        Span<double> sumWeight = stackalloc double[4];
        Span<double> fallbackR = stackalloc double[4];
        Span<double> fallbackG = stackalloc double[4];
        Span<double> fallbackB = stackalloc double[4];
        Span<int> fallbackCount = stackalloc int[4];

        for (int y = 0; y < height; y += stride)
        {
            int rowStart = y * rowPitchBytes;
            for (int x = 0; x < width; x += stride)
            {
                int offset = rowStart + (x * 4);
                byte b = pixels[offset];
                byte g = pixels[offset + 1];
                byte r = pixels[offset + 2];

                int zone = Math.Clamp((x * 4) / width, 0, 3);
                fallbackR[zone] += r;
                fallbackG[zone] += g;
                fallbackB[zone] += b;
                fallbackCount[zone]++;

                byte maxChannel = Math.Max(r, Math.Max(g, b));
                byte minChannel = Math.Min(r, Math.Min(g, b));
                if (maxChannel < 16)
                {
                    continue;
                }

                double chroma = (maxChannel - minChannel) / 255.0;
                double luma = maxChannel / 255.0;
                double weight = (0.12 + (chroma * chroma * 4.5)) * (0.35 + (0.65 * luma));

                sumR[zone] += r * weight;
                sumG[zone] += g * weight;
                sumB[zone] += b * weight;
                sumWeight[zone] += weight;
            }
        }

        RgbColor z1 = ComputeZoneColor(0, sumR, sumG, sumB, sumWeight, fallbackR, fallbackG, fallbackB, fallbackCount);
        RgbColor z2 = ComputeZoneColor(1, sumR, sumG, sumB, sumWeight, fallbackR, fallbackG, fallbackB, fallbackCount);
        RgbColor z3 = ComputeZoneColor(2, sumR, sumG, sumB, sumWeight, fallbackR, fallbackG, fallbackB, fallbackCount);
        RgbColor z4 = ComputeZoneColor(3, sumR, sumG, sumB, sumWeight, fallbackR, fallbackG, fallbackB, fallbackCount);

        var current = new ScreenColumnColors(z1, z2, z3, z4);
        if (!_hasPrevious || alpha >= 1.0)
        {
            _previous = current;
            _hasPrevious = true;
            return current;
        }

        var smoothed = new ScreenColumnColors(
            RgbColorMath.Lerp(_previous.Zone1, current.Zone1, alpha),
            RgbColorMath.Lerp(_previous.Zone2, current.Zone2, alpha),
            RgbColorMath.Lerp(_previous.Zone3, current.Zone3, alpha),
            RgbColorMath.Lerp(_previous.Zone4, current.Zone4, alpha));
        _previous = smoothed;
        return smoothed;
    }

    public void Reset()
    {
        _previous = default;
        _hasPrevious = false;
    }

    private static RgbColor ComputeZoneColor(
        int zone,
        ReadOnlySpan<double> sumR,
        ReadOnlySpan<double> sumG,
        ReadOnlySpan<double> sumB,
        ReadOnlySpan<double> sumWeight,
        ReadOnlySpan<double> fallbackR,
        ReadOnlySpan<double> fallbackG,
        ReadOnlySpan<double> fallbackB,
        ReadOnlySpan<int> fallbackCount)
    {
        if (sumWeight[zone] > 0.0)
        {
            double inv = 1.0 / sumWeight[zone];
            return new RgbColor(
                ClampByte(sumR[zone] * inv),
                ClampByte(sumG[zone] * inv),
                ClampByte(sumB[zone] * inv));
        }

        if (fallbackCount[zone] > 0)
        {
            double inv = 1.0 / fallbackCount[zone];
            return new RgbColor(
                ClampByte(fallbackR[zone] * inv),
                ClampByte(fallbackG[zone] * inv),
                ClampByte(fallbackB[zone] * inv));
        }

        return default;
    }

    private static byte ClampByte(double value) =>
        (byte)Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 0, 255);
}
