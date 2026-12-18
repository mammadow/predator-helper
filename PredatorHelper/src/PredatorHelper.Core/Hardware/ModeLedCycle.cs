namespace PredatorHelper.Core.Hardware;

/// <summary>
/// A colour cycle for the Mode button drawn in software: the chip's own cycle (0xA2) has a fixed palette,
/// so cycling through colours the user picks means writing each frame. Each colour lasts
/// <see cref="TimePerColor"/>; with <see cref="Fade"/> the whole time is a blend into the next colour,
/// without it the colour holds and then jumps. After the last colour it starts over.
/// </summary>
public sealed class ModeLedCycle : IEquatable<ModeLedCycle>
{
    public const int MinColors = 2;
    public const int MaxColors = 8;
    public static readonly TimeSpan MinTimePerColor = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan MaxTimePerColor = TimeSpan.FromSeconds(10);

    private readonly RgbColor[] _colors;

    public ModeLedCycle(IEnumerable<RgbColor> colors, TimeSpan timePerColor, bool fade)
    {
        ArgumentNullException.ThrowIfNull(colors);
        _colors = colors.Take(MaxColors).ToArray();
        if (_colors.Length < MinColors)
        {
            throw new ArgumentException($"A cycle needs at least {MinColors} colours.", nameof(colors));
        }

        TimePerColor = timePerColor < MinTimePerColor ? MinTimePerColor
            : timePerColor > MaxTimePerColor ? MaxTimePerColor
            : timePerColor;
        Fade = fade;
    }

    public IReadOnlyList<RgbColor> Colors => _colors;
    public TimeSpan TimePerColor { get; }
    public bool Fade { get; }

    /// <summary>The colour the button shows <paramref name="elapsed"/> after the cycle started.</summary>
    public RgbColor ColorAt(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        long per = TimePerColor.Ticks;
        long round = per * _colors.Length;
        long inRound = elapsed.Ticks % round;
        int index = (int)(inRound / per);
        RgbColor from = _colors[index];
        if (!Fade)
        {
            return from;
        }

        RgbColor to = _colors[(index + 1) % _colors.Length];
        double t = (double)(inRound % per) / per;
        return new RgbColor(Lerp(from.R, to.R, t), Lerp(from.G, to.G, t), Lerp(from.B, to.B, t));
    }

    public bool Equals(ModeLedCycle? other) =>
        other is not null &&
        TimePerColor == other.TimePerColor &&
        Fade == other.Fade &&
        _colors.AsSpan().SequenceEqual(other._colors);

    public override bool Equals(object? obj) => Equals(obj as ModeLedCycle);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(TimePerColor);
        hash.Add(Fade);
        foreach (RgbColor c in _colors)
        {
            hash.Add(c);
        }

        return hash.ToHashCode();
    }

    private static byte Lerp(byte a, byte b, double t) => (byte)Math.Round(a + ((b - a) * t));
}
