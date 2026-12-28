using System.Windows.Forms;

namespace HonorMagicBookHelper;

internal enum PerformanceApplyKind { Applied, PowerModeSyncFailed, ConditionsChanged, Rejected }

internal readonly record struct PerformanceApplyResult(
    PerformanceApplyKind Kind,
    HardwareApplyOutcome Outcome,
    string? Error);

/// <summary>
/// Shared EC performance unlock and Windows power-mode binding core. Keeps the post-elevation
/// condition checks and rollback intact for both the battery page and overview tiles.
/// </summary>
internal static class PerformanceApplyService
{
    private static readonly SemaphoreSlim _performanceGate = new(1, 1);

    public static async Task<PerformanceApplyResult> ApplyPerformanceAsync(
        bool enablePerformance,
        WindowsPowerMode? targetWindowsMode,
        string trigger,
        bool manual,
        Action notifyPerformanceModeChanged)
    {
        if (!await _performanceGate.WaitAsync(0))
            return new PerformanceApplyResult(PerformanceApplyKind.Rejected, HardwareApplyOutcome.Busy, null);

        try
        {
            var startPerformanceGen = HardwareSettings.PerformancePreferenceGeneration;
            var startAutoGen = HardwareSettings.AutoPowerModeGeneration;
            if (enablePerformance)
                WindowsPowerModeService.RememberCurrentBeforePerformance();

            var (outcome, error) = await HardwareCommand.ApplyInlineAsync(
                () => PrivilegedHardware.TryRunPowerUnlockTaskAsync(enablePerformance),
                "--set-power-unlock",
                enablePerformance.ToString());

            if (outcome == HardwareApplyOutcome.Applied)
            {
                // BP-03 / BP-04: re-check power policy, HUNTER, and preference/auto-switch
                // generation after awaiting elevation; roll back EC if the conditions changed.
                var currentTarget = !manual
                    ? WindowsPowerModeService.ResolveTargetForPowerLine(
                        HardwareSettings.WindowsPowerModeAutoSwitch,
                        SystemInformation.PowerStatus.PowerLineStatus,
                        HardwareSettings.WindowsPowerModeOnBattery,
                        HardwareSettings.WindowsPowerModeOnAc)
                    : targetWindowsMode;
                var autoStillValid = manual || WindowsPowerModeService.ShouldCommitAutoSwitch(
                    startAutoGen,
                    HardwareSettings.AutoPowerModeGeneration,
                    HardwareSettings.WindowsPowerModeAutoSwitch,
                    targetWindowsMode,
                    currentTarget);
                var manualStillValid = !manual
                    || HardwareSettings.PerformancePreferenceGeneration == startPerformanceGen;
                var powerStillValid = !enablePerformance
                    || (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online
                        && PerformanceModePolicy.CanEnable(out _)
                        && !HardwareSettings.HunterModeActive);

                if (enablePerformance && (!powerStillValid || !autoStillValid || !manualStillValid))
                {
                    await PrivilegedHardware.TryRunPowerUnlockTaskAsync(false, Elevation.Never);
                    HardwareSettings.WindowsPowerModeBeforePerformance = null;
                    notifyPerformanceModeChanged();
                    return new PerformanceApplyResult(PerformanceApplyKind.ConditionsChanged, HardwareApplyOutcome.Failed, null);
                }

                HardwareSettings.PerformanceModeActive = enablePerformance;
                if (manual)
                    HardwareSettings.PreferredPerformanceMode = enablePerformance;

                var winApplied = true;
                if (targetWindowsMode is { } explicitMode)
                {
                    if (!manual && !autoStillValid)
                    {
                        winApplied = false;
                    }
                    else
                    {
                        // BP-06: write the target overlay before clearing the restore snapshot so a
                        // failed write leaves recovery metadata intact.
                        winApplied = !WindowsPowerModeController.IsBalancedSchemeActive()
                            || WindowsPowerModeService.TrySetOverlayIfBalanced(explicitMode, trigger);
                        if (!enablePerformance && winApplied)
                            HardwareSettings.WindowsPowerModeBeforePerformance = null;
                    }
                }
                else
                {
                    winApplied = WindowsPowerModeService.SyncForPerformanceMode(enablePerformance, trigger);
                }

                notifyPerformanceModeChanged();

                return winApplied
                    ? new PerformanceApplyResult(PerformanceApplyKind.Applied, HardwareApplyOutcome.Applied, null)
                    : new PerformanceApplyResult(
                        PerformanceApplyKind.PowerModeSyncFailed,
                        HardwareApplyOutcome.Applied,
                        L.T("Не удалось применить режим питания.", "Could not apply the power mode.", "无法应用电源模式。"));
            }

            if (enablePerformance && !HardwareSettings.PerformanceModeActive)
                HardwareSettings.WindowsPowerModeBeforePerformance = null;

            return new PerformanceApplyResult(PerformanceApplyKind.Rejected, outcome, error);
        }
        finally
        {
            _performanceGate.Release();
        }
    }
}
