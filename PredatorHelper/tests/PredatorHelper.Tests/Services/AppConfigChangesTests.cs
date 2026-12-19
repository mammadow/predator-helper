using PredatorHelper.Core.Config;
using PredatorHelper.Core.Hardware;
using Xunit;

namespace PredatorHelper.Tests.Services;

public sealed class AppConfigChangesTests
{
    private static readonly AppConfig Base = AppConfig.CreateDefault();

    private static AppConfig WithScenario(int index, Func<ScenarioProfile, ScenarioProfile> edit) =>
        Base with { Scenarios = Base.Scenarios.Select((s, i) => i == index ? edit(s) : s).ToList() };

    [Fact]
    public void SameConfig_CountsAsLightingOnly()
    {
        Assert.True(AppConfigChanges.OnlyLightingChanged(Base, Base));
        Assert.True(AppConfigChanges.OnlyLightingChanged(Base, Base with { }));
    }

    [Fact]
    public void ScenarioLightingAndModeLedSettings_AreLightingOnly()
    {
        AppConfig lighting = WithScenario(1, s => s with
        {
            Lighting = s.Lighting with
            {
                ActiveLayer = KeyboardLightingLayer.HardwarePulsar,
                Pulsar = s.Lighting.Pulsar with { Effect = PulsarEffect.Wave, Speed = 3 },
            },
        });
        Assert.True(AppConfigChanges.OnlyLightingChanged(Base, lighting));

        AppConfig rules = Base with
        {
            Global = Base.Global with
            {
                ModeLedRules = new Dictionary<ThermalMode, ModeLedRule>(Base.Global.ModeLedRules)
                {
                    [ThermalMode.Turbo] = new ModeLedRule(9),
                },
                RestoreStockModeLedOnExit = !Base.Global.RestoreStockModeLedOnExit,
            },
        };
        Assert.True(AppConfigChanges.OnlyLightingChanged(Base, rules));
    }

    [Fact]
    public void OtherScenarioSettings_AreNotLightingOnly()
    {
        Assert.False(AppConfigChanges.OnlyLightingChanged(
            Base,
            WithScenario(0, s => s with { AcMode = s.AcMode == ThermalMode.Turbo ? ThermalMode.Quiet : ThermalMode.Turbo })));
        Assert.False(AppConfigChanges.OnlyLightingChanged(
            Base,
            WithScenario(0, s => s with { LockWindowsKey = !s.LockWindowsKey })));
        Assert.False(AppConfigChanges.OnlyLightingChanged(
            Base,
            WithScenario(0, s => s with
            {
                Name = s.Name + " 2",
                Lighting = s.Lighting with { SoftwareBrightness = 10 },
            })));
    }

    [Fact]
    public void GlobalAndScenarioListChanges_AreNotLightingOnly()
    {
        Assert.False(AppConfigChanges.OnlyLightingChanged(
            Base,
            Base with { Global = Base.Global with { BatteryChargeLimit80 = !Base.Global.BatteryChargeLimit80 } }));
        Assert.False(AppConfigChanges.OnlyLightingChanged(
            Base,
            Base with { ActiveBaseScenarioId = Base.Scenarios[^1].Id }));

        var reordered = Base.Scenarios.ToList();
        reordered.Reverse();
        Assert.False(AppConfigChanges.OnlyLightingChanged(Base, Base with { Scenarios = reordered }));
        Assert.False(AppConfigChanges.OnlyLightingChanged(Base, Base with { Scenarios = Base.Scenarios.Skip(1).ToList() }));
    }
}
