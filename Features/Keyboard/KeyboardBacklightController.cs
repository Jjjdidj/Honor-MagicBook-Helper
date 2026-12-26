namespace HonorMagicBookHelper;

internal enum KeyboardBacklightLevel
{
    Off,
    Low,
    High
}

internal sealed class KeyboardBacklightController
{
    private const ulong SetModeCommand = 0x00001406;
    private const ulong SetAutoLevelCommand = 0x00001506;
    private const ulong SetTimeoutCommand = 0x00001106;
    private const byte ModeOff = 0x02;
    private const byte ModeLow = 0x03;
    private const byte ModeHigh = 0x04;
    private const byte ModeAuto = 0x10;

    /// <summary>
    /// Upper bound for values written back to the EC, not for values read from it: a
    /// command line or an older build can carry any ushort, and the value is clamped
    /// rather than rejected because the caller is as often the restore after wake-up
    /// as it is a person. Readings above this are still shown as reported.
    /// </summary>
    internal const ushort MaxTimeoutSeconds = 300;

    internal static ushort ClampTimeout(ushort seconds)
        => seconds > MaxTimeoutSeconds ? MaxTimeoutSeconds : seconds;

    internal void SetLevel(KeyboardBacklightLevel level)
    {
        using var session = new HonorWmiSession();
        SetLevel(session, level);
        HardwareSensorController.NoteWrittenBacklight(level);
    }

    /// <summary>Level and timeout within a single connection to the BIOS.</summary>
    internal void SetState(KeyboardBacklightLevel level, ushort timeoutSeconds)
    {
        var clamped = ClampTimeout(timeoutSeconds);
        using var session = new HonorWmiSession();
        SetLevel(session, level);
        session.Call(SetTimeoutCommand | ((ulong)clamped << 16));
        HardwareSensorController.NoteWrittenBacklight(level);
        HardwareSensorController.NoteWrittenBacklightTimeout(clamped);
    }

    internal static (byte Mode, byte Brightness)? FallbackForError(KeyboardBacklightLevel level, int errorCode)
        => errorCode == 1
            ? (ModeAuto, level switch
            {
                KeyboardBacklightLevel.Off => 0,
                KeyboardBacklightLevel.Low => 50,
                KeyboardBacklightLevel.High => 100,
                _ => 0
            })
            : null;

    private static void SetLevel(HonorWmiSession session, KeyboardBacklightLevel level)
    {
        var mode = level switch
        {
            KeyboardBacklightLevel.Off => ModeOff,
            KeyboardBacklightLevel.Low => ModeLow,
            KeyboardBacklightLevel.High => ModeHigh,
            _ => throw new ArgumentOutOfRangeException(nameof(level))
        };

        try
        {
            session.Call(SetModeCommand | ((ulong)mode << 16));
        }
        catch (HonorWmiCommandException exception)
            when (FallbackForError(level, exception.ErrorCode) is { } fallback)
        {
            session.Call(SetModeCommand | ((ulong)fallback.Mode << 16));
            Thread.Sleep(10);
            session.Call(SetAutoLevelCommand | ((ulong)fallback.Brightness << 16));
        }
    }

    internal void SetTimeout(ushort seconds)
    {
        var clamped = ClampTimeout(seconds);
        HonorWmi.Call(SetTimeoutCommand | ((ulong)clamped << 16));
        HardwareSensorController.NoteWrittenBacklightTimeout(clamped);
    }
}
