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

    /// <summary>
    /// Roughly what the Mode button shows for a preset, from the palette scan in docs/ec-research.md
    /// (bit 7 is ignored, so 128–255 repeat 0–127). For previews only: the controller can't be read back.
    /// Codes the scan describes only as white or tinted white at some brightness get a neutral white.
    /// Black means the LED is off.
    /// </summary>
    public static RgbColor ApproximateColor(byte code)
    {
        byte masked = (byte)(code & 0x7F);
        if (masked is >= 10 and <= 20)
        {
            // White, getting brighter as the code rises.
            byte level = (byte)(0x90 + ((masked - 10) * (0xF0 - 0x90) / 10));
            return new RgbColor(level, level, (byte)(level - 6));
        }

        return masked switch
        {
            0 or 42 or 85 or 93 => new RgbColor(0, 0, 0),                  // off
            1 or 38 or 84 or 92 => new RgbColor(0x22, 0xC5, 0x5E),        // green
            2 => new RgbColor(0xFA, 0xF6, 0xE6),                           // white, slightly yellowish
            3 or 47 or 48 or 87 or 124 => new RgbColor(0x00, 0xAE, 0xC7), // cyan
            4 or 49 => new RgbColor(0xA8, 0x55, 0xF7),                     // purple
            5 or 41 or 44 or 88 => new RgbColor(0xEC, 0x48, 0x99),        // pink
            6 or 89 => new RgbColor(0xF9, 0x73, 0x16),                     // orange
            7 or 127 => new RgbColor(0xEF, 0x44, 0x44),                    // red
            8 or 113 => new RgbColor(0x00, 0x6E, 0x7E),                    // dim cyan
            9 => new RgbColor(0x9C, 0x9C, 0x96),                           // dim white
            27 => new RgbColor(0x9A, 0x48, 0x0E),                          // dim orange
            37 or 45 or 90 or 126 => new RgbColor(0xEA, 0xB3, 0x08),      // yellow
            39 => new RgbColor(0xFF, 0x9E, 0x8A),                          // salmon
            43 => new RgbColor(0x1E, 0x4E, 0x9A),                          // dim blue
            46 => new RgbColor(0xE8, 0xE0, 0x4A),                          // lemon
            50 or 70 => new RgbColor(0x6B, 0x35, 0xA0),                    // dim purple
            80 => new RgbColor(0xF4, 0x3F, 0x5E),                          // rose
            81 => new RgbColor(0xD9, 0x46, 0xEF),                          // magenta
            83 => new RgbColor(0xFD, 0xBA, 0x74),                          // light orange
            86 => new RgbColor(0x3B, 0x82, 0xF6),                          // blue
            123 => new RgbColor(0x93, 0xC5, 0xFD),                         // light blue
            _ => new RgbColor(0xDC, 0xDC, 0xD4),                           // white or tinted white
        };
    }
}
