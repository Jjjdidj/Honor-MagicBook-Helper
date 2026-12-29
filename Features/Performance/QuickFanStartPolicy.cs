namespace HonorMagicBookHelper;

/// <summary>
/// What the quick fan start service should do with the EC fan table at this evaluation.
/// </summary>
internal enum QuickFanStartAction
{
    None,
    Engage,
    Restore,
    ClearMarker,
    Adopt
}

/// <summary>
/// Pure rules for the 0xAD fan fallback. The EC table id is opaque and only 0xAD was
/// verified on this model to start the fans below the official A0 curve, so the temperature
/// threshold is a software gate around that table. Hysteresis keeps the EC from flapping
/// between the vendor curve and 0xAD while the temperature hovers around the threshold.
/// </summary>
internal static class QuickFanStartPolicy
{
    internal const int HighTemperature = 65;
    internal const int LowTemperature = 55;
    internal const int QuickTable = 0xAD;
    internal const int DefaultTable = 0xA0;
    internal const int OfficialTableMin = 0xA0;
    internal const int OfficialTableMax = 0xAB;

    internal static bool IsOfficialTable(int table) => table is >= OfficialTableMin and <= OfficialTableMax;

    internal static bool IsWritableTable(int table) => table == QuickTable || IsOfficialTable(table);

    /// <summary>
    /// The table that was active before 0xAD. Only official vendor tables are restored:
    /// an external experimental value must not become our restore target.
    /// </summary>
    internal static int ChooseBaseTable(int? table)
        => table is { } value && IsOfficialTable(value) ? value : DefaultTable;

    private static bool ShouldHold(bool supported, bool enabled, int? performanceMode, int? temperature)
        => supported && enabled && performanceMode == 1 && temperature is { } current && current > LowTemperature;

    /// <summary>
    /// <paramref name="storedBase"/> is the persisted restore marker written before 0xAD is
    /// selected. A marker with a table that is no longer 0xAD is stale and is cleared without
    /// a write. When the current table cannot be read nothing is changed.
    /// </summary>
    internal static QuickFanStartAction Decide(
        bool supported,
        bool enabled,
        int? performanceMode,
        int? temperature,
        int? currentTable,
        int? storedBase)
    {
        if (storedBase is not null)
        {
            if (currentTable is null)
                return QuickFanStartAction.None;
            if (currentTable != QuickTable)
                return QuickFanStartAction.ClearMarker;
            return ShouldHold(supported, enabled, performanceMode, temperature)
                ? QuickFanStartAction.None
                : QuickFanStartAction.Restore;
        }

        if (!supported || !enabled || currentTable is null || performanceMode != 1)
            return QuickFanStartAction.None;

        if (currentTable == QuickTable)
        {
            // 0xAD is already active without a marker (for example a marker lost to an
            // external edit). Keep it while the gate would hold, but record a base so the
            // normal exit paths can restore it again.
            return temperature is { } current && current > LowTemperature
                ? QuickFanStartAction.Adopt
                : QuickFanStartAction.None;
        }

        return temperature is { } measured && measured >= HighTemperature
            ? QuickFanStartAction.Engage
            : QuickFanStartAction.None;
    }
}
