using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.App.Infrastructure;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (Invert ^ (parameter is string p && string.Equals(p, "Invert", StringComparison.OrdinalIgnoreCase)))
        {
            flag = !flag;
        }

        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility v && (Invert ? v != Visibility.Visible : v == Visibility.Visible);
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b && !b;
}

public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null && parameter is not null && string.Equals(value.ToString(), parameter.ToString(), StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Collapses an element when the bound string is null/empty (or the value is null).</summary>
public sealed class EmptyToCollapsedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null || (value is string s && string.IsNullOrWhiteSpace(s)) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>"#RRGGBB" → brush for live swatch previews; invalid text shows a hatched-looking gray.</summary>
public sealed class HexToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush InvalidBrush = CreateFrozen(Color.FromRgb(0x3F, 0x48, 0x59));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && RgbColor.TryParseHex(hex, out RgbColor c))
        {
            return CreateFrozen(Color.FromRgb(c.R, c.G, c.B));
        }

        if (value is Color color)
        {
            return CreateFrozen(color);
        }

        return InvalidBrush;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

/// <summary>Picks black or white text for readable labels on top of an arbitrary color.</summary>
public sealed class ContrastTextBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        Color c = value switch
        {
            Color color => color,
            SolidColorBrush brush => brush.Color,
            string hex when RgbColor.TryParseHex(hex, out RgbColor rgb) => Color.FromRgb(rgb.R, rgb.G, rgb.B),
            _ => Colors.Black,
        };

        double luminance = ((0.2126 * c.R) + (0.7152 * c.G) + (0.0722 * c.B)) / 255.0;
        return luminance > 0.55 ? Brushes.Black : Brushes.White;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Thermal mode → its shared accent brush (see <see cref="ModeVisuals"/>).</summary>
public sealed class ModeToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is ThermalMode mode)
        {
            return ModeVisuals.GetBrush(mode);
        }

        if (parameter is string s && Enum.TryParse(s, ignoreCase: true, out ThermalMode parsed))
        {
            return ModeVisuals.GetBrush(parsed);
        }

        return ModeVisuals.GetBrush(ThermalMode.Balanced);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Thermal mode → the tray icon as an image (the app's six-blade fan in the mode's color).</summary>
public sealed class ModeToTrayIconConverter : IValueConverter
{
    // Big enough for a 16 px image at 300% scaling; WPF scales it down smoothly at lower scaling.
    internal const int RenderSize = 48;

    // Converters run on the UI thread, so the cache needs no locking.
    private static readonly Dictionary<ThermalMode, BitmapSource> Cache = [];

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        ThermalMode mode = value is ThermalMode m ? m : ThermalMode.Balanced;
        if (!Cache.TryGetValue(mode, out BitmapSource? image))
        {
            uint[] pixels = AppIconRenderer.RenderTrayIcon(RenderSize, ModeVisuals.GetArgb(mode));
            image = BitmapSource.Create(RenderSize, RenderSize, 96, 96, PixelFormats.Bgra32, null, pixels, RenderSize * 4);
            image.Freeze();
            Cache[mode] = image;
        }

        return image;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>Temperature (°C) → green/amber/red brush for at-a-glance telemetry.</summary>
public sealed class TemperatureToBrushConverter : IValueConverter
{
    public double WarmThreshold { get; set; } = 75;
    public double HotThreshold { get; set; } = 88;

    private static readonly SolidColorBrush Cool = CreateFrozen(Color.FromRgb(0xF1, 0xF5, 0xF9));
    private static readonly SolidColorBrush Warm = CreateFrozen(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly SolidColorBrush Hot = CreateFrozen(Color.FromRgb(0xEF, 0x44, 0x44));
    private static readonly SolidColorBrush Unknown = CreateFrozen(Color.FromRgb(0x94, 0xA3, 0xB8));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double? temp = value switch
        {
            int i => i,
            double d => d,
            _ => null,
        };

        if (temp is null)
        {
            return Unknown;
        }

        return temp >= HotThreshold ? Hot : temp >= WarmThreshold ? Warm : Cool;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

/// <summary>Frame rate → green when smooth, amber when playable, red when choppy, grey when there's no number.</summary>
public sealed class FpsToBrushConverter : IValueConverter
{
    public double SmoothFps { get; set; } = 60;
    public double PlayableFps { get; set; } = 30;

    internal static readonly SolidColorBrush Smooth = CreateFrozen(Color.FromRgb(0x4A, 0xDE, 0x80));
    internal static readonly SolidColorBrush Playable = CreateFrozen(Color.FromRgb(0xF5, 0x9E, 0x0B));
    internal static readonly SolidColorBrush Choppy = CreateFrozen(Color.FromRgb(0xEF, 0x44, 0x44));
    internal static readonly SolidColorBrush None = CreateFrozen(Color.FromRgb(0x94, 0xA3, 0xB8));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        double fps when fps >= SmoothFps => Smooth,
        double fps when fps >= PlayableFps => Playable,
        double => Choppy,
        _ => None,
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}

/// <summary>Visible when the two bound strings are equal (case-insensitive), e.g. item Id vs. active Id.</summary>
public sealed class StringsEqualToVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Length >= 2 &&
        values[0] is string a &&
        values[1] is string b &&
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
