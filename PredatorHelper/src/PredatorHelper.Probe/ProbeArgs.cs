using System.Globalization;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Probe;

public enum ProbeCommand
{
    ReadOnly,
    Hotkeys,
    DiffMisc,
    TestFan,
    TestBattery,
    TestNvapiOc,
    TestEcRgb,
    TestMisc,
    Fps,
}

public sealed record ProbeOptions(
    ProbeCommand Command,
    bool ConfirmedWrite,
    int DurationSeconds,
    byte? MiscId,
    byte? MiscValue,
    string? JsonOutPath);

public static class ProbeArgs
{
    public const int DefaultHotkeysDurationSeconds = 15;

    public static bool IsHelpRequested(string[]? args) =>
        args is { Length: > 0 } &&
        (string.Equals(args[0], "help", StringComparison.OrdinalIgnoreCase) ||
         args.Any(a => a is "-h" or "--help"));

    public static HardwareResult<ProbeOptions> Parse(string[] args)
    {
        if (args is null)
        {
            return HardwareResult<ProbeOptions>.Fail(
                HardwareStatus.InvalidArgument,
                "Arguments array must not be null.");
        }

        bool confirmedWrite = false;
        string? jsonOutPath = null;
        var positionals = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--yes", StringComparison.Ordinal))
            {
                confirmedWrite = true;
                continue;
            }

            if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    return HardwareResult<ProbeOptions>.Fail(
                        HardwareStatus.InvalidArgument,
                        "Option '--json' requires a non-empty file path.");
                }

                jsonOutPath = args[++i];
                continue;
            }

            if (arg.StartsWith('-'))
            {
                return HardwareResult<ProbeOptions>.Fail(
                    HardwareStatus.InvalidArgument,
                    $"Unknown option '{arg}'.");
            }

            positionals.Add(arg);
        }

        ProbeCommand command;
        int durationSeconds = DefaultHotkeysDurationSeconds;
        byte? miscId = null;
        byte? miscValue = null;

        if (positionals.Count == 0)
        {
            command = ProbeCommand.ReadOnly;
        }
        else
        {
            string cmdToken = positionals[0].ToLowerInvariant();
            switch (cmdToken)
            {
                case "readonly":
                    if (positionals.Count != 1)
                    {
                        return InvalidArgs("Command 'readonly' does not accept positional arguments.");
                    }

                    command = ProbeCommand.ReadOnly;
                    break;

                case "hotkeys":
                    if (positionals.Count > 2)
                    {
                        return InvalidArgs("Command 'hotkeys' accepts at most one [seconds] argument.");
                    }

                    if (positionals.Count == 2)
                    {
                        if (!int.TryParse(positionals[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out durationSeconds) ||
                            durationSeconds <= 0)
                        {
                            return InvalidArgs($"Invalid hotkeys duration '{positionals[1]}'. Expected a positive integer.");
                        }
                    }

                    command = ProbeCommand.Hotkeys;
                    break;

                case "diff-misc":
                    if (positionals.Count > 2)
                    {
                        return InvalidArgs("Command 'diff-misc' accepts at most one [seconds] argument.");
                    }

                    if (positionals.Count == 2)
                    {
                        if (!int.TryParse(positionals[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out durationSeconds) ||
                            durationSeconds <= 0)
                        {
                            return InvalidArgs($"Invalid diff-misc duration '{positionals[1]}'. Expected a positive integer.");
                        }
                    }

                    command = ProbeCommand.DiffMisc;
                    break;

                case "fps":
                    if (positionals.Count > 2)
                    {
                        return InvalidArgs("Command 'fps' accepts at most one [seconds] argument.");
                    }

                    if (positionals.Count == 2 &&
                        (!int.TryParse(positionals[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out durationSeconds) || durationSeconds <= 0))
                    {
                        return InvalidArgs($"Invalid fps duration '{positionals[1]}'. Expected a positive integer.");
                    }

                    command = ProbeCommand.Fps;
                    break;

                case "test-fan":
                    if (positionals.Count != 1)
                    {
                        return InvalidArgs("Command 'test-fan' does not accept positional arguments.");
                    }

                    command = ProbeCommand.TestFan;
                    break;

                case "test-battery":
                    if (positionals.Count != 1)
                    {
                        return InvalidArgs("Command 'test-battery' does not accept positional arguments.");
                    }

                    command = ProbeCommand.TestBattery;
                    break;

                case "test-nvapi-oc":
                    if (positionals.Count != 1)
                    {
                        return InvalidArgs("Command 'test-nvapi-oc' does not accept positional arguments.");
                    }

                    command = ProbeCommand.TestNvapiOc;
                    break;

                case "test-ec-rgb":
                    if (positionals.Count != 1)
                    {
                        return InvalidArgs("Command 'test-ec-rgb' does not accept positional arguments.");
                    }

                    command = ProbeCommand.TestEcRgb;
                    break;

                case "test-misc":
                    if (positionals.Count != 3)
                    {
                        return InvalidArgs("Command 'test-misc' requires <hexId> and <hexVal> arguments.");
                    }

                    if (!TryParseHexByte(positionals[1], out byte parsedId))
                    {
                        return InvalidArgs($"Invalid hex byte for <hexId>: '{positionals[1]}'.");
                    }

                    if (!TryParseHexByte(positionals[2], out byte parsedVal))
                    {
                        return InvalidArgs($"Invalid hex byte for <hexVal>: '{positionals[2]}'.");
                    }

                    command = ProbeCommand.TestMisc;
                    miscId = parsedId;
                    miscValue = parsedVal;
                    break;

                default:
                    return InvalidArgs($"Unknown probe command '{positionals[0]}'.");
            }
        }

        if (jsonOutPath is not null && command != ProbeCommand.ReadOnly)
        {
            return InvalidArgs("Option '--json' is only supported with the 'readonly' command.");
        }

        if (IsWriteCommand(command) && !confirmedWrite)
        {
            return InvalidArgs($"Write command '{command}' requires explicit '--yes' confirmation.");
        }

        return HardwareResult<ProbeOptions>.Ok(new ProbeOptions(
            command,
            confirmedWrite,
            durationSeconds,
            miscId,
            miscValue,
            jsonOutPath));
    }

    private static bool IsWriteCommand(ProbeCommand command) =>
        command is ProbeCommand.TestFan
            or ProbeCommand.TestBattery
            or ProbeCommand.TestNvapiOc
            or ProbeCommand.TestEcRgb
            or ProbeCommand.TestMisc;

    private static bool TryParseHexByte(string token, out byte value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        ReadOnlySpan<char> span = token.AsSpan().Trim();
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            span = span[2..];
        }

        if (span.IsEmpty || span.Length > 2)
        {
            return false;
        }

        return byte.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private static HardwareResult<ProbeOptions> InvalidArgs(string message) =>
        HardwareResult<ProbeOptions>.Fail(HardwareStatus.InvalidArgument, message);
}
