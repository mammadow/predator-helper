namespace PredatorHelper.Core.Config;

/// <summary>What changed between two configs, for applying only what needs it.</summary>
public static class AppConfigChanges
{
    /// <summary>
    /// True when <paramref name="after"/> differs from <paramref name="before"/> only in scenarios' keyboard lighting and
    /// the Mode LED settings (rules, restore on exit), or not at all. Anything else, the same scenarios in another order
    /// included, is false. Collections are compared by reference, as edits make new ones: a change this can't rule out
    /// counts as a change, so the caller applies the whole config.
    /// </summary>
    public static bool OnlyLightingChanged(AppConfig before, AppConfig after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        if (ReferenceEquals(before, after))
        {
            return true;
        }

        if (before.Scenarios is null || after.Scenarios is null || before.Scenarios.Count != after.Scenarios.Count)
        {
            return false;
        }

        for (int i = 0; i < after.Scenarios.Count; i++)
        {
            ScenarioProfile was = before.Scenarios[i];
            ScenarioProfile now = after.Scenarios[i];
            if (was is null || now is null || was with { Lighting = now.Lighting } != now)
            {
                return false;
            }
        }

        if (before.Global is null || after.Global is null ||
            before.Global with
            {
                ModeLedRules = after.Global.ModeLedRules,
                RestoreStockModeLedOnExit = after.Global.RestoreStockModeLedOnExit,
            } != after.Global)
        {
            return false;
        }

        return before with { Scenarios = after.Scenarios, Global = after.Global } == after;
    }
}
