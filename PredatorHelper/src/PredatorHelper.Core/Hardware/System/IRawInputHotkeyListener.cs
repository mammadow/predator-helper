namespace PredatorHelper.Core.Hardware.System;

public enum RawInputEventKind
{
    Keyboard,
    Hid,
}

public readonly record struct RawInputKeyEvent(
    RawInputEventKind Kind,
    ushort MakeCode,
    ushort Flags,
    ushort VKey,
    byte[]? RawHidBytes,
    DateTimeOffset Timestamp);

public interface IRawInputHotkeyListener : IDisposable
{
    HardwareResult Start();
    event Action<RawInputKeyEvent>? InputReceived;
}
