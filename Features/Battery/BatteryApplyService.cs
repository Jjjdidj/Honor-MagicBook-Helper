namespace HonorMagicBookHelper;

/// <summary>
/// Shared battery protection and lid-open power-on apply cores for the battery page and overview tiles.
/// </summary>
internal static class BatteryApplyService
{
    private static readonly SemaphoreSlim _batteryGate = new(1, 1);
    private static readonly SemaphoreSlim _lidOpenGate = new(1, 1);

    public static async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyBatteryModeAsync(BatteryProtectionMode mode)
    {
        if (!await _batteryGate.WaitAsync(0))
            return (HardwareApplyOutcome.Busy, null);

        try
        {
            var (outcome, error) = await HardwareCommand.ApplyInlineAsync(
                () => PrivilegedHardware.TryRunBatteryTaskAsync(mode),
                "--set-battery-mode",
                mode.ToString());
            if (outcome == HardwareApplyOutcome.Applied)
            {
                BatteryProtectionService.ClearOneTimeFullCharge();
                HardwareSettings.BatteryProtection = mode;
                // The person's choice is needed after wake-up: polling the sensors will overwrite
                // BatteryProtection with what is left in the EC.
                HardwareSettings.PreferredBatteryProtection = mode;
            }
            return (outcome, error);
        }
        finally
        {
            _batteryGate.Release();
        }
    }

    public static async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyOneTimeFullChargeAsync(
        BatteryProtectionMode restoreMode)
    {
        if (!await _batteryGate.WaitAsync(0))
            return (HardwareApplyOutcome.Busy, null);

        try
        {
            var (outcome, error) = await HardwareCommand.ApplyInlineAsync(
                () => PrivilegedHardware.TryRunBatteryTaskAsync(BatteryProtectionMode.Disabled),
                "--set-battery-mode",
                BatteryProtectionMode.Disabled.ToString());
            if (outcome == HardwareApplyOutcome.Applied)
                BatteryProtectionService.StartOneTimeFullCharge(restoreMode);
            return (outcome, error);
        }
        finally
        {
            _batteryGate.Release();
        }
    }

    public static async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyLidOpenPowerOnAsync(bool enabled)
    {
        if (!await _lidOpenGate.WaitAsync(0))
            return (HardwareApplyOutcome.Busy, null);

        try
        {
            var (outcome, error) = await HardwareCommand.ApplyInlineAsync(
                () => PrivilegedHardware.TryRunLidOpenPowerOnTaskAsync(enabled),
                "--set-lid-open-power-on",
                enabled.ToString());
            if (outcome == HardwareApplyOutcome.Applied)
                HardwareSettings.LidOpenPowerOn = enabled;
            return (outcome, error);
        }
        finally
        {
            _lidOpenGate.Release();
        }
    }
}
