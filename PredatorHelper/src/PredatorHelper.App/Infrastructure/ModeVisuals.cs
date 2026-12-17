using System.Windows.Media;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.App.Infrastructure;

/// <summary>
/// Single source of truth for how each thermal mode looks and reads across the tray icon,
/// tray menu, main popup, and OSD toast so the colors never drift between surfaces.
/// </summary>
public static class ModeVisuals
{
    // Frozen brushes are immutable and safe to share, so bindings don't allocate one per update.
    private static readonly SolidColorBrush[] ModeBrushes = Enum.GetValues<ThermalMode>().Select(CreateBrush).ToArray();
    private static readonly SolidColorBrush FallbackBrush = CreateBrush(ThermalMode.Balanced);

    public static Color GetColor(ThermalMode mode) => mode switch
    {
        ThermalMode.Eco => Color.FromRgb(0x22, 0xC5, 0x5E),
        ThermalMode.Quiet => Color.FromRgb(0x14, 0xB8, 0xA6),
        ThermalMode.Balanced => Color.FromRgb(0x00, 0xAE, 0xC7),
        ThermalMode.Performance => Color.FromRgb(0xF5, 0x9E, 0x0B),
        ThermalMode.Turbo => Color.FromRgb(0xEF, 0x44, 0x44),
        _ => Color.FromRgb(0x00, 0xAE, 0xC7),
    };

    /// <summary>Packed 0xAARRGGBB value for 32-bpp BGRA DIB pixels (little-endian memory order).</summary>
    public static uint GetArgb(ThermalMode mode)
    {
        Color c = GetColor(mode);
        return 0xFF000000u | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
    }

    /// <summary>The mode's accent as a shared, frozen brush.</summary>
    public static SolidColorBrush GetBrush(ThermalMode mode) =>
        (uint)mode < (uint)ModeBrushes.Length ? ModeBrushes[(int)mode] : FallbackBrush;

    public static string GetDisplayName(ThermalMode mode) => mode switch
    {
        ThermalMode.Performance => "Performance",
        _ => mode.ToString(),
    };

    public static string GetShortLabel(ThermalMode mode) => mode switch
    {
        ThermalMode.Performance => "Perf",
        _ => mode.ToString(),
    };

    public static string GetDescription(ThermalMode mode) => mode switch
    {
        ThermalMode.Eco => "Lowest power draw for the longest battery life.",
        ThermalMode.Quiet => "Low fan noise with reduced CPU/GPU power limits.",
        ThermalMode.Balanced => "Everyday mix of performance, noise and temperature.",
        ThermalMode.Performance => "Higher power limits and more aggressive fans.",
        ThermalMode.Turbo => "Maximum power limits, fans and GPU overclock. Needs AC power.",
        _ => string.Empty,
    };

    /// <summary>Keyboard shortcut digit used in the popup (1..5).</summary>
    public static int GetShortcutDigit(ThermalMode mode) => mode switch
    {
        ThermalMode.Eco => 1,
        ThermalMode.Quiet => 2,
        ThermalMode.Balanced => 3,
        ThermalMode.Performance => 4,
        ThermalMode.Turbo => 5,
        _ => 0,
    };

    private static SolidColorBrush CreateBrush(ThermalMode mode)
    {
        var brush = new SolidColorBrush(GetColor(mode));
        brush.Freeze();
        return brush;
    }

    public static ThermalMode? FromShortcutDigit(int digit) => digit switch
    {
        1 => ThermalMode.Eco,
        2 => ThermalMode.Quiet,
        3 => ThermalMode.Balanced,
        4 => ThermalMode.Performance,
        5 => ThermalMode.Turbo,
        _ => null,
    };
}
