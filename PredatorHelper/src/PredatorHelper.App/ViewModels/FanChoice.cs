using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Services;

namespace PredatorHelper.App.ViewModels;

/// <summary>
/// User-facing fan options. Firmware only knows Auto / Max / Custom; "Curve" and "Fixed" are both
/// firmware Custom, distinguished by <see cref="ScenarioProfile.UseFixedFanSpeed"/>.
/// </summary>
public enum FanChoice
{
    Auto,
    Max,
    Curve,
    Fixed,
}

public static class FanChoiceMap
{
    public static FanChoice FromScenario(ScenarioProfile scenario) => scenario.FanMode switch
    {
        FanMode.Max => FanChoice.Max,
        FanMode.Custom when scenario.UseFixedFanSpeed || scenario.CustomFanCurve is null => FanChoice.Fixed,
        FanMode.Custom => FanChoice.Curve,
        _ => FanChoice.Auto,
    };

    public static FanMode ToFanMode(FanChoice choice) => choice switch
    {
        FanChoice.Max => FanMode.Max,
        FanChoice.Curve or FanChoice.Fixed => FanMode.Custom,
        _ => FanMode.Auto,
    };

    public static FanChoice FromFanMode(FanMode mode) => mode switch
    {
        FanMode.Max => FanChoice.Max,
        FanMode.Custom => FanChoice.Curve,
        _ => FanChoice.Auto,
    };

    /// <summary>Applies a choice to a scenario, seeding a default curve when "Curve" has none yet.</summary>
    public static ScenarioProfile Apply(ScenarioProfile scenario, FanChoice choice) => choice switch
    {
        FanChoice.Curve => scenario with
        {
            FanMode = FanMode.Custom,
            UseFixedFanSpeed = false,
            CustomFanCurve = scenario.CustomFanCurve ?? AppConfig.CreateDefaultFanCurve(),
        },
        FanChoice.Fixed => scenario with
        {
            FanMode = FanMode.Custom,
            UseFixedFanSpeed = true,
            ManualCpuFanPercent = Math.Clamp(scenario.ManualCpuFanPercent, FanCurveEngine.MinFixedFanPercent, 100),
            ManualGpuFanPercent = Math.Clamp(scenario.ManualGpuFanPercent, FanCurveEngine.MinFixedFanPercent, 100),
        },
        _ => scenario with { FanMode = ToFanMode(choice), UseFixedFanSpeed = false },
    };

    public static bool TryParse(object? parameter, out FanChoice choice)
    {
        switch (parameter)
        {
            case FanChoice fc:
                choice = fc;
                return true;
            case FanMode fm:
                choice = FromFanMode(fm);
                return true;
            case string s when string.Equals(s, "Custom", StringComparison.OrdinalIgnoreCase):
                choice = FanChoice.Curve;
                return true;
            case string s when Enum.TryParse(s, ignoreCase: true, out FanChoice parsed):
                choice = parsed;
                return true;
            default:
                choice = FanChoice.Auto;
                return false;
        }
    }

    public static string Describe(FanChoice choice) => choice switch
    {
        FanChoice.Auto => "Firmware controls the fans for the active performance mode.",
        FanChoice.Max => "Both fans at full speed. Loud, but coolest.",
        FanChoice.Curve => "Fans follow your temperature → speed curves.",
        FanChoice.Fixed => $"Fans hold the fixed CPU/GPU speeds you set (minimum {FanCurveEngine.MinFixedFanPercent}%). They still jump to full speed if the laptop overheats.",
        _ => string.Empty,
    };
}
