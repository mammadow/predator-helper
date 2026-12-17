using PredatorHelper.Core.Hardware.System;

namespace PredatorHelper.Core.Hardware;

/// <summary>
/// How one keyboard model's RGB backlight turns the bytes it is sent into light, measured on camera
/// (method and numbers in docs/keyboard-color-calibration.md). <see cref="KeyboardColorCorrection"/>
/// uses it to make the keys show the requested sRGB color and to preview what the keys really look like.
/// </summary>
public sealed class KeyboardColorProfile
{
    private readonly double[] _toneDrive;
    private readonly double[] _toneLight;
    private readonly double[] _rawDrive;
    private readonly double[] _rawLight;

    /// <param name="model">Model name the measurements were taken on.</param>
    /// <param name="neutralWhite">Bytes that make the keys look white (D65, the laptop screen's white).</param>
    /// <param name="toneCurve">
    /// Light of the neutral white scaled by a fraction: (fraction of <paramref name="neutralWhite"/>, relative light).
    /// Must start at (0, 0), end at (1, 1) and rise in both columns.
    /// </param>
    /// <param name="rawGreyCurve">
    /// Light of an uncorrected grey (v, v, v): (v / 255, light relative to #FFFFFF). Same rules as <paramref name="toneCurve"/>.
    /// </param>
    /// <param name="rawWhiteLight">
    /// Light of uncorrected #FFFFFF per channel, relative to the same channel of <paramref name="neutralWhite"/>.
    /// Previews use only the ratios between the channels (its hue).
    /// </param>
    public KeyboardColorProfile(
        string model,
        RgbColor neutralWhite,
        IReadOnlyList<(double Drive, double Light)> toneCurve,
        IReadOnlyList<(double Drive, double Light)> rawGreyCurve,
        (double R, double G, double B) rawWhiteLight)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(toneCurve);
        ArgumentNullException.ThrowIfNull(rawGreyCurve);

        Model = model;
        NeutralWhite = neutralWhite;
        (_toneDrive, _toneLight) = Validate(toneCurve, nameof(toneCurve));
        (_rawDrive, _rawLight) = Validate(rawGreyCurve, nameof(rawGreyCurve));
        if (rawWhiteLight.R <= 0 || rawWhiteLight.G <= 0 || rawWhiteLight.B <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rawWhiteLight), "Light must be positive.");
        }

        RawWhiteLight = rawWhiteLight;
    }

    public string Model { get; }

    public RgbColor NeutralWhite { get; }

    public (double R, double G, double B) RawWhiteLight { get; }

    /// <summary>
    /// Acer Predator Helios Neo 16 (PHN16-71), measured with an iPhone camera at fixed exposure and white
    /// balance against the laptop's own screen white. #FFFFFF shows blue-cyan on this keyboard; #FFB770
    /// looks white. Each channel alone is close to linear in its byte value, but colors that mix channels
    /// are not, so the curves come from mixed (white) light.
    /// </summary>
    public static KeyboardColorProfile Phn1671 { get; } = new(
        HardwareCompatibility.SupportedModel,
        new RgbColor(0xFF, 0xB7, 0x70),
        [
            (0.0, 0.0), (0.03125, 0.025), (0.0625, 0.050), (0.125, 0.113), (0.1875, 0.169), (0.25, 0.226),
            (0.375, 0.322), (0.5, 0.418), (0.625, 0.512), (0.75, 0.621), (0.875, 0.805), (1.0, 1.0),
        ],
        [
            (0.0, 0.0), (4 / 255.0, 0.0094), (8 / 255.0, 0.0196), (16 / 255.0, 0.0418), (32 / 255.0, 0.0865),
            (48 / 255.0, 0.1287), (64 / 255.0, 0.1653), (96 / 255.0, 0.2409), (128 / 255.0, 0.3184),
            (160 / 255.0, 0.4879), (192 / 255.0, 0.6846), (224 / 255.0, 0.8538), (1.0, 1.0),
        ],
        (1.217, 1.905, 2.618));

    /// <summary>
    /// The measured profile for this laptop model, or null when the keyboard isn't one that was measured
    /// (colors are then sent and previewed unchanged).
    /// </summary>
    public static KeyboardColorProfile? ForModel(string? model) =>
        model is not null && model.Contains(HardwareCompatibility.SupportedModel, StringComparison.OrdinalIgnoreCase)
            ? Phn1671
            : null;

    /// <summary>Relative light of the neutral white scaled by <paramref name="fraction"/> (0–1).</summary>
    public double ToneLight(double fraction) => Interpolate(_toneDrive, _toneLight, fraction);

    /// <summary>Fraction of the neutral white that gives <paramref name="light"/> (0–1). Inverse of <see cref="ToneLight"/>.</summary>
    public double ToneDrive(double light) => Interpolate(_toneLight, _toneDrive, light);

    /// <summary>Relative light of an uncorrected grey whose bytes are <paramref name="fraction"/> × 255.</summary>
    public double RawGreyLight(double fraction) => Interpolate(_rawDrive, _rawLight, fraction);

    private static (double[] X, double[] Y) Validate(IReadOnlyList<(double Drive, double Light)> curve, string name)
    {
        if (curve.Count < 2 || curve[0] != (0.0, 0.0) || curve[^1] != (1.0, 1.0))
        {
            throw new ArgumentException("A curve must run from (0, 0) to (1, 1).", name);
        }

        double[] x = new double[curve.Count];
        double[] y = new double[curve.Count];
        for (int i = 0; i < curve.Count; i++)
        {
            x[i] = curve[i].Drive;
            y[i] = curve[i].Light;
            if (i > 0 && (x[i] <= x[i - 1] || y[i] <= y[i - 1]))
            {
                throw new ArgumentException("A curve must rise in both columns.", name);
            }
        }

        return (x, y);
    }

    private static double Interpolate(double[] xs, double[] ys, double x)
    {
        if (double.IsNaN(x) || x <= xs[0])
        {
            return ys[0];
        }

        if (x >= xs[^1])
        {
            return ys[^1];
        }

        int hi = Array.BinarySearch(xs, x);
        if (hi >= 0)
        {
            return ys[hi];
        }

        hi = ~hi;
        int lo = hi - 1;
        double t = (x - xs[lo]) / (xs[hi] - xs[lo]);
        return ys[lo] + (t * (ys[hi] - ys[lo]));
    }
}
