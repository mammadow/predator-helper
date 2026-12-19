using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

/// <summary>
/// Christmas lights: every zone shows a different festive colour, and every step the colours move to other zones.
/// A zone whose colour changes goes dark for a moment first, so each change reads as a flash, and one zone a step
/// twinkles off briefly. A step is 0.8 s at speed 1 (8 of the keyboard's 10 frames a second), 0.2 s at the top speed.
/// </summary>
public sealed class ChristmasTreeEffect : IRgbEffect
{
    public const string EffectId = "christmas-tree";

    private const double BaseStepSeconds = 0.8;

    // Part of a step a zone that just changed colour stays dark.
    private const double FlashGapFraction = 0.15;

    // Part of a step the twinkling zone is dark.
    private const double TwinkleStartFraction = 0.55;
    private const double TwinkleEndFraction = 0.7;

    // Five colours, so the four zones can always differ. Five is prime: zone z gets Palette[(a·z + offset) mod 5].
    internal static readonly RgbColor[] Palette =
    [
        new(255, 0, 0),      // red
        new(0, 255, 40),     // green
        new(255, 170, 0),    // gold
        new(0, 60, 255),     // blue
        new(255, 210, 150),  // warm white
    ];

    private static readonly RgbColor Dark = default;

    public RgbEffectMetadata Metadata { get; } = new(
        Id: EffectId,
        DisplayName: "Christmas Tree");

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (_, double speed, byte brightness, double elapsedSeconds) = RgbEffectFrameHelper.Normalize(context);

        double totalSteps = elapsedSeconds / (BaseStepSeconds / speed);
        long step = (long)Math.Floor(totalSteps);
        double phase = totalSteps - step;

        int twinkleZone = (int)(HashToUnit(step, salt: 2) * 4);
        var zones = new RgbColor[4];
        for (int zone = 0; zone < zones.Length; zone++)
        {
            RgbColor now = ColorFor(step, zone);
            bool justChanged = step > 0 && ColorFor(step - 1, zone) != now;
            bool dark = (justChanged && phase < FlashGapFraction) ||
                        (zone == twinkleZone && phase >= TwinkleStartFraction && phase < TwinkleEndFraction);
            zones[zone] = dark ? Dark : now;
        }

        return new KeyboardZones(zones[0], zones[1], zones[2], zones[3], brightness);
    }

    /// <summary>The colour of <paramref name="zone"/> during <paramref name="step"/>, before any flash or twinkle.</summary>
    internal static RgbColor ColorFor(long step, int zone)
    {
        // The multiplier changes every step, so at most one zone keeps its colour from one step to the next
        // ((a − a′)·z ≡ offset′ − offset has one solution mod 5). The offset mixes the order up.
        int multiplier = 1 + (int)(step % 4);
        int offset = (int)(HashToUnit(step, salt: 1) * Palette.Length);
        return Palette[((multiplier * zone) + offset) % Palette.Length];
    }

    private static double HashToUnit(long step, uint salt)
    {
        ulong x = unchecked((ulong)step * 0x9E3779B97F4A7C15UL) ^ unchecked((ulong)(salt + 1) * 0x94D049BB133111EBUL);
        x ^= x >> 30;
        x *= 0xBF58476D1CE4E5B9UL;
        x ^= x >> 27;
        x *= 0x94D049BB133111EBUL;
        x ^= x >> 31;
        return (x >> 11) * (1.0 / (1UL << 53));
    }
}
