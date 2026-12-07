using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Core.Services.Rgb.Effects;

public sealed class CustomTimelineEffect : IRgbEffect
{
    public RgbEffectMetadata Metadata { get; } = new(
        Id: "custom-timeline",
        DisplayName: "Custom Timeline");

    public KeyboardZones RenderFrame(RgbFrameContext context)
    {
        (SoftwareEffectParameters parameters, double speed, byte brightness, double elapsedSeconds) =
            RgbEffectFrameHelper.Normalize(context);
        (RgbColor primary, _) = RgbEffectFrameHelper.ResolveColorPair(parameters);

        IReadOnlyList<RgbTimelineKeyframe>? keyframes = parameters.CustomKeyframes;
        if (keyframes is null || keyframes.Count == 0)
        {
            return UniformZones(primary, brightness);
        }

        int validCount = 0;
        long totalDurationMs = 0;
        RgbTimelineKeyframe? firstValid = null;

        for (int i = 0; i < keyframes.Count; i++)
        {
            RgbTimelineKeyframe? kf = keyframes[i];
            if (kf is null)
            {
                continue;
            }

            firstValid ??= kf;
            validCount++;
            totalDurationMs += Math.Max(1, kf.DurationMs);
        }

        if (validCount == 0 || firstValid is null)
        {
            return UniformZones(primary, brightness);
        }

        if (validCount == 1)
        {
            return ToKeyboardZones(firstValid, brightness);
        }

        double scaledMs = (elapsedSeconds * 1000.0 * speed) % totalDurationMs;
        if (parameters.Reversed)
        {
            scaledMs = (totalDurationMs - scaledMs) % totalDurationMs;
        }

        if (scaledMs < 0.0 || scaledMs >= totalDurationMs)
        {
            scaledMs = 0.0;
        }

        long accumMs = 0;
        for (int i = 0; i < keyframes.Count; i++)
        {
            RgbTimelineKeyframe? current = keyframes[i];
            if (current is null)
            {
                continue;
            }

            int durationMs = Math.Max(1, current.DurationMs);
            if (scaledMs < accumMs + durationMs || i == keyframes.Count - 1)
            {
                if (!current.SmoothTransition)
                {
                    return ToKeyboardZones(current, brightness);
                }

                RgbTimelineKeyframe next = FindNextValid(keyframes, i) ?? firstValid;
                double t = (scaledMs - accumMs) / durationMs;
                return new KeyboardZones(
                    RgbColorMath.Lerp(current.Zone1, next.Zone1, t),
                    RgbColorMath.Lerp(current.Zone2, next.Zone2, t),
                    RgbColorMath.Lerp(current.Zone3, next.Zone3, t),
                    RgbColorMath.Lerp(current.Zone4, next.Zone4, t),
                    brightness);
            }

            accumMs += durationMs;
        }

        return ToKeyboardZones(firstValid, brightness);
    }

    private static RgbTimelineKeyframe? FindNextValid(IReadOnlyList<RgbTimelineKeyframe> keyframes, int startIndex)
    {
        for (int i = startIndex + 1; i < keyframes.Count; i++)
        {
            if (keyframes[i] is not null)
            {
                return keyframes[i];
            }
        }

        return null;
    }

    private static KeyboardZones UniformZones(RgbColor color, byte brightness) =>
        new(color, color, color, color, brightness);

    private static KeyboardZones ToKeyboardZones(RgbTimelineKeyframe keyframe, byte brightness) =>
        new(keyframe.Zone1, keyframe.Zone2, keyframe.Zone3, keyframe.Zone4, brightness);
}
