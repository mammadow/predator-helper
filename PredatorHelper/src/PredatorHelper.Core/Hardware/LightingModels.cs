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
    /// What the Mode button shows for each preset, measured on camera against the laptop screen's white
    /// (docs/keyboard-color-calibration.md): the hue of each code, with brightness relative to the brightest code
    /// (square root, so dim codes stay readable). Bit 7 is ignored, so 128–255 repeat 0–127. Black means the LED
    /// is off. Most codes the eye calls white are a warm white; the cyan codes lean green on camera.
    /// </summary>
    private static readonly uint[] MeasuredColors =
    [
        0x000000, 0x65F962, 0xECDD7E, 0x4DEC72, 0xC14B78, 0xEE2D63, 0xE95F53, 0xF73141, // 0–7
        0x2D5A3A, 0x8D705C, 0xA47B64, 0xB08266, 0xB98669, 0xC08A6B, 0xC68D6C, 0xCC906D, // 8–15
        0xD0936D, 0xD4966F, 0xD89770, 0xDB9870, 0xD8916D, 0xD48E6B, 0xCE896A, 0xC78568, // 16–23
        0xC07F64, 0xB67660, 0xAA6757, 0x894641, 0x94AE7B, 0xDDB27B, 0xF0BE7B, 0xF8C47F, // 24–31
        0xFAC280, 0xF9B879, 0xF2A570, 0xDE8264, 0xA16C5B, 0xDA9765, 0x70EB62, 0xF98971, // 32–39
        0xFBBD76, 0xF42C4A, 0x000000, 0x0F0C3F, 0xF93D57, 0xFC935E, 0xEFBE6D, 0x5DF074, // 40–47
        0x4CFD6B, 0xC43482, 0x6E262F, 0x6B6C55, 0x97745D, 0xA87D64, 0xB48266, 0xBC8769, // 48–55
        0xC38A6B, 0xC88E6B, 0xCD916D, 0xD2946D, 0xD6956E, 0xD99870, 0xDB956C, 0xD8906E, // 56–63
        0xD28C6A, 0xCC8869, 0xC58467, 0xBD7C62, 0xB3715E, 0xA06052, 0x702B41, 0xC3AC7E, // 64–71
        0xE7B57A, 0xF4C17D, 0xF9C681, 0xF9C17F, 0xF6B677, 0xEC9C6D, 0xD4725B, 0x9E807A, // 72–79
        0xDA2F46, 0xED2D62, 0xE2E48B, 0xFA8971, 0x49C555, 0x000000, 0x4786A1, 0x6EE27D, // 80–87
        0xE52B5D, 0xF55550, 0xF6B467, 0xFD9162, 0x4AFF5C, 0x000000, 0x806D59, 0x9E7862, // 88–95
        0xAE7F63, 0xB88368, 0xBF876B, 0xC48C6C, 0xCB8E6C, 0xCF916F, 0xD3946F, 0xD89570, // 96–103
        0xDB9870, 0xDA936E, 0xD6906C, 0xD08B6A, 0xC98768, 0xC38064, 0xBB7960, 0xAE6D59, // 104–111
        0x97554E, 0x468E66, 0xD2AD7C, 0xEDB97C, 0xF7C380, 0xFAC481, 0xF9BE7D, 0xF4B06D, // 112–119
        0xEA8C66, 0xC45051, 0x83C976, 0x738C99, 0x49FB65, 0xF9C37A, 0xE5E56F, 0xCB263D, // 120–127
    ];

    /// <summary>
    /// What the Mode button looks like for a preset code (see <see cref="MeasuredColors"/>). For previews only:
    /// the controller can't be read back.
    /// </summary>
    public static RgbColor ApproximateColor(byte code)
    {
        uint rgb = MeasuredColors[code & 0x7F];
        return new RgbColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }
}
