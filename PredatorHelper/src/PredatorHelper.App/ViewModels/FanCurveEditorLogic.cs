using PredatorHelper.Core.Config;

namespace PredatorHelper.App.ViewModels;

public static class FanCurveEditorLogic
{
    public const int MinPoints = 5;
    public const int MaxPoints = 8;
    public const int MinTempC = 30;
    public const int MaxTempC = 100;
    public const int MinSpeedPercent = 0;
    public const int MaxSpeedPercent = 100;

    public static FanCurvePoint ClampPoint(int tempC, int speedPercent) =>
        new(
            Math.Clamp(tempC, MinTempC, MaxTempC),
            Math.Clamp(speedPercent, MinSpeedPercent, MaxSpeedPercent));

    public static List<FanCurvePoint> NormalizeAndSort(IReadOnlyList<FanCurvePoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);

        List<FanCurvePoint> sorted = points
            .Select(p => ClampPoint(p.TempC, p.SpeedPercent))
            .OrderBy(p => p.TempC)
            .ThenBy(p => p.SpeedPercent)
            .ToList();

        while (sorted.Count > MaxPoints)
        {
            sorted.RemoveAt(sorted.Count - 2);
        }

        if (sorted.Count == 0)
        {
            return [.. AppConfig.CreateDefaultFanCurve().CpuPoints];
        }

        while (sorted.Count < MinPoints)
        {
            FanCurvePoint last = sorted[^1];
            sorted.Add(ClampPoint(Math.Min(MaxTempC, last.TempC + 5), Math.Min(MaxSpeedPercent, last.SpeedPercent + 10)));
        }

        return sorted;
    }

    public static bool TryAddPoint(
        IReadOnlyList<FanCurvePoint> current,
        int tempC,
        int speedPercent,
        out List<FanCurvePoint> updated)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (current.Count >= MaxPoints)
        {
            updated = [.. current];
            return false;
        }

        List<FanCurvePoint> next = [.. current, ClampPoint(tempC, speedPercent)];
        updated = NormalizeAndSort(next);
        return true;
    }

    public static bool TryRemovePoint(
        IReadOnlyList<FanCurvePoint> current,
        int index,
        out List<FanCurvePoint> updated)
    {
        ArgumentNullException.ThrowIfNull(current);

        if (current.Count <= MinPoints || index < 0 || index >= current.Count)
        {
            updated = [.. current];
            return false;
        }

        List<FanCurvePoint> next = [.. current];
        next.RemoveAt(index);
        updated = NormalizeAndSort(next);
        return true;
    }

    public static List<FanCurvePoint> MovePoint(
        IReadOnlyList<FanCurvePoint> current,
        int index,
        int targetTempC,
        int targetSpeedPercent)
    {
        ArgumentNullException.ThrowIfNull(current);
        List<FanCurvePoint> next = [.. current];
        if (index < 0 || index >= next.Count)
        {
            return next;
        }

        int minTemp = index > 0 ? next[index - 1].TempC : MinTempC;
        int maxTemp = index < next.Count - 1 ? next[index + 1].TempC : MaxTempC;
        int clampedTemp = Math.Clamp(targetTempC, minTemp, maxTemp);
        int clampedSpeed = Math.Clamp(targetSpeedPercent, MinSpeedPercent, MaxSpeedPercent);
        next[index] = new FanCurvePoint(clampedTemp, clampedSpeed);
        return next;
    }

    public static (double X, double Y) ToCanvasCoords(FanCurvePoint point, double width, double height)
    {
        double w = Math.Max(1.0, width);
        double h = Math.Max(1.0, height);
        double normX = Math.Clamp((point.TempC - MinTempC) / (double)(MaxTempC - MinTempC), 0.0, 1.0);
        double normY = Math.Clamp(point.SpeedPercent / (double)MaxSpeedPercent, 0.0, 1.0);
        return (normX * w, (1.0 - normY) * h);
    }

    public static FanCurvePoint FromCanvasCoords(double x, double y, double width, double height)
    {
        double w = Math.Max(1.0, width);
        double h = Math.Max(1.0, height);
        double normX = Math.Clamp(x / w, 0.0, 1.0);
        double normY = Math.Clamp(1.0 - (y / h), 0.0, 1.0);
        int tempC = (int)Math.Round(MinTempC + (normX * (MaxTempC - MinTempC)), MidpointRounding.AwayFromZero);
        int speed = (int)Math.Round(normY * MaxSpeedPercent, MidpointRounding.AwayFromZero);
        return ClampPoint(tempC, speed);
    }
}
