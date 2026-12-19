using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Services.Rgb.Effects;

namespace PredatorHelper.Core.Services.Rgb;

public readonly record struct AudioBands(
    double Bass,
    double LowMid,
    double HighMid,
    double Treble,
    double Peak);

public readonly record struct TypingPulseSnapshot(
    long LastZone1Ticks,
    long LastZone2Ticks,
    long LastZone3Ticks,
    long LastZone4Ticks);

public readonly record struct ScreenColumnColors(
    RgbColor Zone1,
    RgbColor Zone2,
    RgbColor Zone3,
    RgbColor Zone4);

public sealed record RgbFrameContext(
    TimeSpan Elapsed,
    long ElapsedStopwatchTicks,
    long StopwatchFrequency,
    byte Brightness,
    SoftwareEffectParameters Parameters,
    ThermalSnapshot? Thermal = null,
    int? BatteryPercent = null,
    bool? IsOnAcPower = null,
    AudioBands Audio = default,
    TypingPulseSnapshot Typing = default,
    ScreenColumnColors Screen = default);

public sealed record RgbEffectMetadata(
    string Id,
    string DisplayName,
    bool RequiresAudio = false,
    bool RequiresTypingHook = false,
    bool RequiresScreenCapture = false);

public interface IRgbEffect
{
    RgbEffectMetadata Metadata { get; }
    KeyboardZones RenderFrame(RgbFrameContext context);
}

public sealed class RgbEffectRegistry
{
    public const string DefaultEffectId = "gradient-wave";

    private readonly IReadOnlyList<IRgbEffect> _effects;
    private readonly FrozenDictionary<string, IRgbEffect> _byId;

    public RgbEffectRegistry(IEnumerable<IRgbEffect> effects)
    {
        ArgumentNullException.ThrowIfNull(effects);

        var list = new List<IRgbEffect>();
        var map = new Dictionary<string, IRgbEffect>(StringComparer.OrdinalIgnoreCase);

        foreach (IRgbEffect effect in effects)
        {
            if (effect is null)
            {
                throw new ArgumentException("RGB effect registry cannot contain null entries.", nameof(effects));
            }

            string id = effect.Metadata?.Id ?? string.Empty;
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("RGB effect Metadata.Id cannot be null or whitespace.", nameof(effects));
            }

            if (!map.TryAdd(id, effect))
            {
                throw new ArgumentException($"Duplicate RGB effect ID '{id}'.", nameof(effects));
            }

            list.Add(effect);
        }

        if (list.Count == 0)
        {
            throw new ArgumentException("RGB effect registry must contain at least one effect.", nameof(effects));
        }

        _effects = list.AsReadOnly();
        _byId = map.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<IRgbEffect> Effects => _effects;

    public bool TryGetEffect(string? id, [MaybeNullWhen(false)] out IRgbEffect effect)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            effect = null;
            return false;
        }

        return _byId.TryGetValue(id.Trim(), out effect);
    }

    public IRgbEffect GetOrFallback(string? id)
    {
        if (TryGetEffect(id, out IRgbEffect? found))
        {
            return found;
        }

        if (_byId.TryGetValue(DefaultEffectId, out IRgbEffect? fallback))
        {
            return fallback;
        }

        return _effects[0];
    }

    public static RgbEffectRegistry CreateBuiltIn() =>
        new(
        [
            new GradientWaveEffect(),
            new RainbowWaveEffect(),
            new BreathingEffect(),
            new SparkleEffect(),
            new ChristmasTreeEffect(),
            new CustomTimelineEffect(),
            new TempReactiveEffect(),
            new BatteryBarEffect(),
            new AudioVisualizerEffect(),
            new TypingReactiveEffect(),
            new ScreenAmbientEffect(),
        ]);
}

internal static class RgbEffectFrameHelper
{
    public static (SoftwareEffectParameters Parameters, double Speed, byte Brightness, double ElapsedSeconds) Normalize(
        RgbFrameContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        SoftwareEffectParameters parameters = context.Parameters ?? SoftwareEffectParameters.CreateDefault();
        double speed = double.IsFinite(parameters.Speed) ? Math.Clamp(parameters.Speed, 0.1, 5.0) : 1.0;
        byte brightness = Math.Clamp(context.Brightness, (byte)0, (byte)100);
        double elapsedSeconds = Math.Max(0.0, context.Elapsed.TotalSeconds);
        return (parameters, speed, brightness, elapsedSeconds);
    }

    public static (RgbColor Primary, RgbColor Secondary) ResolveColorPair(SoftwareEffectParameters parameters) =>
        parameters.PrimaryColor == default && parameters.SecondaryColor == default
            ? (SoftwareEffectParameters.DefaultPrimaryColor, SoftwareEffectParameters.DefaultSecondaryColor)
            : (parameters.PrimaryColor, parameters.SecondaryColor);

    public static double WrapUnit(double value)
    {
        double wrapped = value % 1.0;
        if (wrapped < 0.0)
        {
            wrapped += 1.0;
        }

        return wrapped >= 1.0 ? 0.0 : wrapped;
    }
}
