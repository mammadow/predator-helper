namespace PredatorHelper.App.Infrastructure;

/// <summary>
/// Draws the tray icon: the six-blade fan from <see cref="FanGlyph"/> in the active mode's color, at
/// the exact size the taskbar asks for, so it stays sharp at every display scaling. (The app icon,
/// Assets/PredatorHelper.ico, is built from art/app-icon.jpg by art/make-icons.py.)
/// </summary>
public static class TrayIconRenderer
{
    private const int Samples = 8;

    // The fan's edge on light taskbars: the dark tile color at 85% opacity, about 1 px wide.
    private const uint EdgeRgb = 0x0C0F14;
    private const double EdgeOpacity = 0.85;

    /// <summary>
    /// The tray icon at <paramref name="size"/> px: the fan in <paramref name="argb"/>'s color on a
    /// transparent background, as straight-alpha 0xAARRGGBB pixels, top row first. With
    /// <paramref name="outlined"/>, the fan gets a dark edge about 1 px wide, so light colors such as
    /// Quiet's white still show on a light taskbar.
    /// </summary>
    public static uint[] Render(int size, uint argb, bool outlined = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);

        // A margin keeps the anti-aliased blade tips (and the dark edge) inside the icon.
        double fit = (size - (outlined ? 2.0 : 1.0)) / size;
        bool[] inside = FillOutline(size * Samples, fit);
        double[] fill = Coverage(inside, size);
        double[] edge = outlined ? Coverage(Dilate(inside, size * Samples, Samples), size) : new double[size * size];

        var pixels = new uint[size * size];
        for (int i = 0; i < pixels.Length; i++)
        {
            // The fan sits on top of its dark edge.
            double under = EdgeOpacity * edge[i] * (1 - fill[i]);
            double alpha = fill[i] + under;
            uint a = (uint)Math.Round(255 * alpha);
            if (a == 0)
            {
                continue;
            }

            uint Channel(int shift) =>
                (uint)Math.Round(((((argb >> shift) & 0xFF) * fill[i]) + (((EdgeRgb >> shift) & 0xFF) * under)) / alpha);

            pixels[i] = (a << 24) | (Channel(16) << 16) | (Channel(8) << 8) | Channel(0);
        }

        return pixels;
    }

    // Which of the samples x samples points lie inside FanGlyph's outline, scaled by fit. One row at a
    // time: the row's crossings with the outline are sorted once, and a point is inside when an odd
    // number of them lie to its left.
    private static bool[] FillOutline(int samples, double fit)
    {
        double[] outline = FanGlyph.Outline;
        int points = outline.Length / 2;
        var inside = new bool[samples * samples];
        var crossings = new List<double>();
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

                inside[(row * samples) + column] = (left & 1) == 1;
            }
        }

        return inside;
    }

    // The share of each pixel's Samples x Samples points that are set.
    private static double[] Coverage(bool[] set, int size)
    {
        int samples = size * Samples;
        var counts = new int[size * size];
        for (int row = 0; row < samples; row++)
        {
            for (int column = 0; column < samples; column++)
            {
                if (set[(row * samples) + column])
                {
                    counts[((row / Samples) * size) + (column / Samples)]++;
                }
            }
        }

        return [.. counts.Select(count => count / (double)(Samples * Samples))];
    }

    // Grows the set points by `reach` in every direction (a square, which is close enough to round at
    // 1 px): a horizontal pass, then a vertical one.
    private static bool[] Dilate(bool[] set, int samples, int reach)
    {
        var wide = new bool[set.Length];
        for (int row = 0; row < samples; row++)
        {
            for (int column = 0; column < samples; column++)
            {
                if (set[(row * samples) + column])
                {
                    for (int c = Math.Max(0, column - reach); c <= Math.Min(samples - 1, column + reach); c++)
                    {
                        wide[(row * samples) + c] = true;
                    }
                }
            }
        }

        var grown = new bool[set.Length];
        for (int column = 0; column < samples; column++)
        {
            for (int row = 0; row < samples; row++)
            {
                if (wide[(row * samples) + column])
                {
                    for (int r = Math.Max(0, row - reach); r <= Math.Min(samples - 1, row + reach); r++)
                    {
                        grown[(r * samples) + column] = true;
                    }
                }
            }
        }

        return grown;
    }
}
