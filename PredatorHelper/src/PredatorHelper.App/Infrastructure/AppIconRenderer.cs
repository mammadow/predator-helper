namespace PredatorHelper.App.Infrastructure;

/// <summary>
/// Draws the PredatorHelper icons. The app icon is a cyan swept-fan rotor in a cyan ring on a dark
/// rounded tile; the tray icon is the six-blade fan from <see cref="FanGlyph"/> in the active mode's color.
/// </summary>
/// <remarks>
/// <c>Assets/make-icon.ps1</c> compiles this file and <c>FanGlyph.cs</c> on their own to write
/// <c>Assets/PredatorHelper.ico</c>, so they must not depend on implicit usings or on other files of the
/// app. Every size is drawn from geometry (no bitmap scaling), with small sizes simplified so they stay
/// readable.
/// </remarks>
public static class AppIconRenderer
{
    /// <summary>The app's cyan accent (#00AEC7).</summary>
    public const uint AccentArgb = 0xFF00AEC7;

    /// <summary>The sizes written to PredatorHelper.ico.</summary>
    public static readonly int[] IcoSizes = [16, 20, 24, 32, 40, 48, 64, 256];

    private static readonly Paint TileTop = new(0xFF1F2632);
    private static readonly Paint TileBottom = new(0xFF0C0F14);
    private static readonly Paint TileRim = new(0xFF3A4458);
    private static readonly Paint Dark = new(0xFF0C0F14);

    /// <summary>The app icon at <paramref name="size"/> px, as straight-alpha 0xAARRGGBB pixels, top row first.</summary>
    public static uint[] RenderAppIcon(int size)
    {
        if (size < 1)
        {
            throw new System.ArgumentOutOfRangeException(nameof(size));
        }

        // Supersample each pixel and average the premultiplied samples, so edges are anti-aliased and
        // neighbouring shapes blend correctly.
        int grid = size <= 64 ? 8 : 4;
        double sampleCount = grid * grid;
        var accent = new Paint(AccentArgb);
        var pixels = new uint[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double r = 0, g = 0, b = 0, a = 0;
                for (int sy = 0; sy < grid; sy++)
                {
                    for (int sx = 0; sx < grid; sx++)
                    {
                        double u = ((x + ((sx + 0.5) / grid)) / size * 2) - 1;
                        double v = ((y + ((sy + 0.5) / grid)) / size * 2) - 1;
                        Paint p = SampleApp(u, v, size, accent);
                        r += p.R * p.A;
                        g += p.G * p.A;
                        b += p.B * p.A;
                        a += p.A;
                    }
                }

                if (a <= 0)
                {
                    continue;
                }

                uint alpha = (uint)System.Math.Round(255 * a / sampleCount);
                uint red = (uint)System.Math.Round(r / a);
                uint green = (uint)System.Math.Round(g / a);
                uint blue = (uint)System.Math.Round(b / a);
                pixels[(y * size) + x] = (alpha << 24) | (red << 16) | (green << 8) | blue;
            }
        }

        return pixels;
    }

    // u and v run from -1 to 1 across the icon, y pointing down; one pixel is 2 / size long.
    private static Paint SampleApp(double u, double v, int size, Paint accent)
    {
        double pixel = 2.0 / size;
        bool small = size <= 24;

        // Small sizes use the whole square; larger ones keep a little margin like other app icons.
        double half = small ? 1.0 : 0.94;
        double edge = RoundedSquareDistance(u, v, half, half * 0.40);
        if (edge > 0)
        {
            return Paint.None;
        }

        Paint tile = Paint.Lerp(TileTop, TileBottom, (v + 1) / 2);
        if (size >= 32 && edge > -pixel)
        {
            tile = Paint.Lerp(tile, TileRim, 0.8);
        }

        double radius = System.Math.Sqrt((u * u) + (v * v));
        double angle = System.Math.Atan2(v, u);

        double ringOuter = small ? 0.86 : 0.80;
        double ringWidth = System.Math.Max(0.075, 1.4 * pixel);
        if (radius <= ringOuter && radius >= ringOuter - ringWidth)
        {
            return accent;
        }

        double hub = small ? 0.18 : 0.19;
        if (radius <= hub)
        {
            bool hole = size >= 32 && radius <= hub * 0.42;
            return hole ? Dark : accent;
        }

        // Odd blade counts only: four swept blades read as a bent-arm cross at small sizes.
        var rotor = new Rotor(
            blades: small ? 3 : 5,
            hub: hub,
            tip: ringOuter - ringWidth - System.Math.Max(0.07, pixel),
            sweep: small ? 0.6 : 0.95,
            rootHalfWidth: small ? 0.12 : 0.07,
            tipHalfWidth: small ? 0.31 : 0.19);
        return rotor.Contains(radius, angle) ? accent : tile;
    }

    /// <summary>
    /// The tray icon at <paramref name="size"/> px: the six-blade fan in <paramref name="argb"/>'s color
    /// on a transparent background, as straight-alpha 0xAARRGGBB pixels, top row first.
    /// </summary>
    public static uint[] RenderTrayIcon(int size, uint argb)
    {
        if (size < 1)
        {
            throw new System.ArgumentOutOfRangeException(nameof(size));
        }

        // Fills FanGlyph's outline with 8 x 8 samples per pixel, one row of samples at a time: the row's
        // crossings with the outline are sorted once, and a sample is inside when an odd number of them
        // lie to its left. Half a pixel of margin on each side keeps the blade tips inside the icon.
        const int grid = 8;
        int samples = size * grid;
        double fit = (size - 1.0) / size;
        double[] outline = FanGlyph.Outline;
        int points = outline.Length / 2;
        var covered = new int[size * size];
        var crossings = new System.Collections.Generic.List<double>();
        for (int row = 0; row < samples; row++)
        {
            double y = ((((row + 0.5) / samples) * 2) - 1) / fit;
            crossings.Clear();
            for (int i = 0, j = points - 1; i < points; j = i++)
            {
                double yi = outline[(2 * i) + 1];
                double yj = outline[(2 * j) + 1];
                if ((yi <= y) != (yj <= y))
                {
                    double xi = outline[2 * i];
                    double xj = outline[2 * j];
                    crossings.Add(xi + ((y - yi) * (xj - xi) / (yj - yi)));
                }
            }

            crossings.Sort();
            int left = 0;
            for (int column = 0; column < samples; column++)
            {
                double x = ((((column + 0.5) / samples) * 2) - 1) / fit;
                while (left < crossings.Count && crossings[left] <= x)
                {
                    left++;
                }

                if ((left & 1) == 1)
                {
                    covered[((row / grid) * size) + (column / grid)]++;
                }
            }
        }

        uint rgb = argb & 0x00FFFFFF;
        var pixels = new uint[size * size];
        for (int i = 0; i < pixels.Length; i++)
        {
            uint alpha = (uint)System.Math.Round(255.0 * covered[i] / (grid * grid));
            pixels[i] = alpha == 0 ? 0 : (alpha << 24) | rgb;
        }

        return pixels;
    }

    private static double RoundedSquareDistance(double u, double v, double half, double cornerRadius)
    {
        double qx = System.Math.Abs(u) - half + cornerRadius;
        double qy = System.Math.Abs(v) - half + cornerRadius;
        double ox = System.Math.Max(qx, 0);
        double oy = System.Math.Max(qy, 0);
        return System.Math.Sqrt((ox * ox) + (oy * oy)) + System.Math.Min(System.Math.Max(qx, qy), 0) - cornerRadius;
    }

    /// <summary>
    /// Blades that sweep by <c>sweep</c> radians from hub to tip and widen from root to tip, with a
    /// rounded tip. The first blade starts straight up. (A plain struct rather than a record, so the
    /// generator script can compile this file without extra references.)
    /// </summary>
    private readonly struct Rotor(int blades, double hub, double tip, double sweep, double rootHalfWidth, double tipHalfWidth)
    {
        public bool Contains(double radius, double angle)
        {
            if (radius > tip || radius < hub * 0.6)
            {
                return false;
            }

            double t = System.Math.Clamp((radius - hub) / (tip - hub), 0, 1);
            double halfWidth = rootHalfWidth + ((tipHalfWidth - rootHalfWidth) * t);
            double fromTip = (tip - radius) / halfWidth;
            if (fromTip < 1)
            {
                halfWidth *= System.Math.Sqrt(1 - ((1 - fromTip) * (1 - fromTip)));
            }

            for (int k = 0; k < blades; k++)
            {
                double centre = (-System.Math.PI / 2) + (k * 2 * System.Math.PI / blades) + (sweep * t);
                double offset = System.Math.IEEERemainder(angle - centre, 2 * System.Math.PI);
                if (System.Math.Abs(offset) * radius <= halfWidth)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private readonly struct Paint
    {
        public static readonly Paint None = default;

        public Paint(uint argb)
        {
            R = (argb >> 16) & 0xFF;
            G = (argb >> 8) & 0xFF;
            B = argb & 0xFF;
            A = (argb >> 24) / 255.0;
        }

        private Paint(double r, double g, double b, double a)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }

        public double R { get; }

        public double G { get; }

        public double B { get; }

        public double A { get; }

        public static Paint Lerp(Paint from, Paint to, double t) => new(
            from.R + ((to.R - from.R) * t),
            from.G + ((to.G - from.G) * t),
            from.B + ((to.B - from.B) * t),
            from.A + ((to.A - from.A) * t));
    }
}
