using System.Collections.Frozen;
using System.Globalization;

namespace PredatorHelper.Core.Hardware;

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static bool TryParseHex(string? hex, out RgbColor color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.StartsWith('#'))
        {
            span = span[1..];
        }

        if (span.Length != 6)
        {
            return false;
        }

        foreach (char ch in span)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return false;
            }
        }

        if (!byte.TryParse(span[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
            !byte.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
            !byte.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return false;
        }

        color = new RgbColor(r, g, b);
        return true;
    }
}

public readonly record struct KeyboardZones(
    RgbColor Zone1,
    RgbColor Zone2,
    RgbColor Zone3,
    RgbColor Zone4,
    byte Brightness);

public enum PulsarEffect : byte
{
    Static = 0,
    Breathing = 1,
    Neon = 2,
    Wave = 3,
    Shifting = 4,
    Zoom = 5,
}

public readonly record struct PulsarEffectConfig(
    PulsarEffect Effect,
    byte Speed,
    byte Brightness,
    byte Direction,
    RgbColor Color);

public enum ModeLedEffect : byte
{
    Static = 0xA0,
    Breathing = 0xA1,
    Cycle = 0xA2,
}

public static class ModeLedPalette
{
    private static readonly (string Name, byte Code)[] Entries =
    [
        ("off", 0),
        ("green", 1),
        ("white", 2),
        ("cyan", 3),
        ("purple", 4),
        ("pink", 5),
        ("orange", 6),
        ("red", 7),
        ("dim-cyan", 8),
        ("dim-white", 9),
        ("dim-orange", 27),
        ("yellow", 37),
        ("salmon", 39),
        ("dim-blue", 43),
        ("lemon", 46),
        ("dim-purple", 50),
        ("rose", 80),
        ("magenta", 81),
        ("light-orange", 83),
        ("blue", 86),
        ("light-blue", 123),
    ];

    private static readonly FrozenDictionary<string, byte> ByName =
        Entries.ToFrozenDictionary(e => e.Name, e => e.Code, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<byte, string> ByCode =
        Entries.ToFrozenDictionary(e => e.Code, e => e.Name);

    public static IReadOnlyDictionary<string, byte> NamedPresets => ByName;

    public static bool TryParse(string? token, out byte code)
    {
        code = 0;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        string trimmed = token.Trim();
        if (ByName.TryGetValue(trimmed, out code))
        {
            return true;
        }

        if (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int numeric) &&
            numeric is >= 0 and <= 127)
        {
            code = (byte)numeric;
            return true;
        }

        return false;
    }

    public static string? GetName(byte code)
    {
        byte masked = (byte)(code & 0x7F);
        return ByCode.TryGetValue(masked, out string? name) ? name : null;
    }
}
