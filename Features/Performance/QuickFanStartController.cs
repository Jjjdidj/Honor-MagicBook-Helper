namespace HonorMagicBookHelper;

using System.Globalization;
using Microsoft.Win32;

internal readonly record struct QuickFanSnapshot(int? Temperature, int? PerformanceMode, int? FanTable);

/// <summary>
/// The verified XWC-P interfaces behind quick fan start: the EC CPU temperature (02 02 00),
/// the performance mode (04 0E), and the active fan table (07 0B). Selecting a table uses
/// 07 08, the same FTSL path the earlier fan research verified with readback. Writing is
/// only allowed inside the privileged task; the tray-side loop only reads and decides when.
/// </summary>
internal sealed class QuickFanStartController
{
    private const ulong TemperatureGetCommand = 0x00000202;
    private const ulong PerformanceModeGetCommand = 0x00000E04;
    private const ulong FanTableGetCommand = 0x00000B07;
    private const ulong FanTableSetCommand = 0x00000807;

    internal static bool IsSupported()
        => IsSupportedProduct(Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS",
            "SystemProductName", null) as string);

    /// <summary>Only the model whose PC Manager scene tables and EC accepted 0xAD.</summary>
    internal static bool IsSupportedProduct(string? productName)
        => string.Equals(productName?.Trim(), "XWC-P", StringComparison.OrdinalIgnoreCase);

    internal static bool TryParseTable(string? value, out int table)
    {
        if (byte.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            && QuickFanStartPolicy.IsWritableTable(parsed))
        {
            table = parsed;
            return true;
        }

        table = 0;
        return false;
    }

    /// <summary>
    /// OemWMIfun rejects a short u8Input with "invalid parameter", so the three
    /// SFID/MFID/argument bytes must travel in a complete 64-byte buffer.
    /// </summary>
    internal static byte[] BuildTableInput(int table)
    {
        var input = new byte[64];
        input[0] = 7;
        input[1] = 0x08;
        input[2] = (byte)table;
        return input;
    }

    internal QuickFanSnapshot Read()
    {
        using var session = new HonorWmiSession();
        return new QuickFanSnapshot(
            ReadTemperature(session),
            ReadPerformanceMode(session),
            ReadFanTable(session));
    }

    /// <summary>
    /// Called only inside the privileged command. Selecting 0xAD is refused here if the EC
    /// has already left high performance or dropped below the gate, closing the window
    /// between the service's read and the write. Restoring an official base table is always
    /// allowed. True means the table was written and read back.
    /// </summary>
    internal bool ApplyTable(int table)
    {
        if (!QuickFanStartPolicy.IsWritableTable(table))
            return false;

        using var session = new HonorWmiSession();
        if (table == QuickFanStartPolicy.QuickTable)
        {
            var mode = ReadPerformanceMode(session);
            var temperature = ReadTemperature(session);
            if (mode != 1 || temperature is not { } current || current < QuickFanStartPolicy.HighTemperature)
                return false;
        }

        session.CallBuffer(BuildTableInput(table), FanTableSetCommand);
        return ReadFanTable(session) == table;
    }

    private static int? ReadTemperature(HonorWmiSession session)
    {
        try
        {
            var output = session.Call(TemperatureGetCommand, logFailure: false);
            return HardwareSensorController.NormalizeCpuTemperature(HardwareSensorController.ParseSignedTemperature(output));
        }
        catch (HonorWmiCommandException)
        {
            return null;
        }
    }

    private static int? ReadPerformanceMode(HonorWmiSession session)
    {
        try
        {
            var output = session.Call(PerformanceModeGetCommand, logFailure: false);
            return output.Length > 1 ? output[1] : null;
        }
        catch (HonorWmiCommandException)
        {
            return null;
        }
    }

    private static int? ReadFanTable(HonorWmiSession session)
    {
        try
        {
            var output = session.Call(FanTableGetCommand, logFailure: false);
            return output.Length > 1 ? output[1] : null;
        }
        catch (HonorWmiCommandException)
        {
            return null;
        }
    }
}
