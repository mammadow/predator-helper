using PredatorHelper.Core.Config;

namespace PredatorHelper.Core.Services;

public static class FanCurveEvaluator
{
    public static int EvaluateRawPercent(IReadOnlyList<FanCurvePoint> points, int tempC)
    {
        ArgumentNullException.ThrowIfNull(points);

        if (points.Count == 0)
        {
            throw new ArgumentException("Fan curve must contain at least one point.", nameof(points));
        }

        if (points.Any(static p => p is null))
        {
            throw new ArgumentException("Fan curve points cannot contain null entries.", nameof(points));
        }

        FanCurvePoint[] sorted = points
            .OrderBy(static p => p.TempC)
            .ThenBy(static p => p.SpeedPercent)
            .ToArray();

        if (tempC <= sorted[0].TempC)
        {
            return Math.Clamp(sorted[0].SpeedPercent, 0, 100);
        }

        if (tempC >= sorted[^1].TempC)
        {
            return Math.Clamp(sorted[^1].SpeedPercent, 0, 100);
        }

        for (int i = 0; i < sorted.Length - 1; i++)
        {
            FanCurvePoint low = sorted[i];
            FanCurvePoint high = sorted[i + 1];
            if (tempC > high.TempC)
            {
                continue;
            }

            if (high.TempC == low.TempC || tempC == high.TempC)
            {
                return Math.Clamp(high.SpeedPercent, 0, 100);
            }

            if (tempC == low.TempC)
            {
                return Math.Clamp(low.SpeedPercent, 0, 100);
            }

            double ratio = ((double)tempC - low.TempC) / ((double)high.TempC - low.TempC);
            double interpolated = low.SpeedPercent + (((double)high.SpeedPercent - low.SpeedPercent) * ratio);
            return Math.Clamp((int)Math.Round(interpolated, MidpointRounding.AwayFromZero), 0, 100);
        }

        return Math.Clamp(sorted[^1].SpeedPercent, 0, 100);
    }

    public static int ApplyHysteresisAndDeadband(
        IReadOnlyList<FanCurvePoint> points,
        int currentTempC,
        int? lastAppliedTempC,
        int? lastAppliedPercent,
        int hysteresisC,
        int minStepPercent)
    {
        int targetPercent = EvaluateRawPercent(points, currentTempC);

        if (!lastAppliedTempC.HasValue || !lastAppliedPercent.HasValue)
        {
            return targetPercent;
        }

        int previousPercent = Math.Clamp(lastAppliedPercent.Value, 0, 100);
        if (targetPercent == previousPercent)
        {
            return previousPercent;
        }

        int effectiveMinStep = Math.Max(0, minStepPercent);
        if (targetPercent > previousPercent)
        {
            return targetPercent - previousPercent >= effectiveMinStep
                ? targetPercent
                : previousPercent;
        }

        int effectiveHysteresis = Math.Max(0, hysteresisC);
        int tempDrop = lastAppliedTempC.Value - currentTempC;
        if (tempDrop >= effectiveHysteresis && previousPercent - targetPercent >= effectiveMinStep)
        {
            return targetPercent;
        }

        return previousPercent;
    }
}
