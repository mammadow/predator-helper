using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb;

public static class RgbColorMath
{
    public static RgbColor Lerp(RgbColor a, RgbColor b, double t)
    {
        double clamped = double.IsNaN(t) ? 0.0 : Math.Clamp(t, 0.0, 1.0);
        return new RgbColor(
            ClampByte(a.R + ((b.R - a.R) * clamped)),
            ClampByte(a.G + ((b.G - a.G) * clamped)),
            ClampByte(a.B + ((b.B - a.B) * clamped)));
    }

    public static RgbColor Scale(RgbColor color, double factor)
    {
        double clamped = double.IsNaN(factor) ? 0.0 : Math.Clamp(factor, 0.0, 1.0);
        return new RgbColor(
            ClampByte(color.R * clamped),
            ClampByte(color.G * clamped),
            ClampByte(color.B * clamped));
    }

    public static RgbColor FromHsv(double hueDegrees, double saturation, double value)
    {
        double h = double.IsFinite(hueDegrees) ? hueDegrees % 360.0 : 0.0;
        if (h < 0.0)
        {
            h += 360.0;
        }

        if (h >= 360.0)
        {
            h = 0.0;
        }

        double s = double.IsNaN(saturation) ? 0.0 : Math.Clamp(saturation, 0.0, 1.0);
        double v = double.IsNaN(value) ? 0.0 : Math.Clamp(value, 0.0, 1.0);

        double c = v * s;
        double sector = h / 60.0;
        double x = c * (1.0 - Math.Abs((sector % 2.0) - 1.0));
        double m = v - c;

        (double r1, double g1, double b1) = sector switch
        {
            < 1.0 => (c, x, 0.0),
            < 2.0 => (x, c, 0.0),
            < 3.0 => (0.0, c, x),
            < 4.0 => (0.0, x, c),
            < 5.0 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };

        return new RgbColor(
            ClampByte((r1 + m) * 255.0),
            ClampByte((g1 + m) * 255.0),
            ClampByte((b1 + m) * 255.0));
    }

    public static RgbColor MaxBlend(RgbColor a, RgbColor b) =>
        new(
            Math.Max(a.R, b.R),
            Math.Max(a.G, b.G),
            Math.Max(a.B, b.B));

    private static byte ClampByte(double value) =>
        (byte)Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 0, 255);
}
