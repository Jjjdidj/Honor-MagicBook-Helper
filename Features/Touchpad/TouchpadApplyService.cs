namespace HonorMagicBookHelper;

/// <summary>
/// Shared touchpad and touchscreen apply cores for the touchpad page and overview tiles.
/// </summary>
internal static class TouchpadApplyService
{
    private static readonly SemaphoreSlim _touchpadGate = new(1, 1);

    private static (HardwareApplyOutcome Outcome, string? Error) BusyResult()
        => (HardwareApplyOutcome.Busy, L.T(
            "Предыдущее изменение тачпада ещё применяется",
            "The previous touchpad change is still applying",
            "上一项触控设置仍在应用中"));

    internal static async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyPressureAsync(TouchpadPressureSensitivity level)
    {
        if (!await _touchpadGate.WaitAsync(0))
            return BusyResult();

        try
        {
            try
            {
                await Task.Run(() => TouchpadPressureController.SetLevel(level));
                HardwareSettings.TouchpadPressure = level;
                return (HardwareApplyOutcome.Applied, null);
            }
            catch (Exception ex)
            {
                AppLog.Error("Touchpad pressure apply failed", ex);
                return (HardwareApplyOutcome.Failed, ex.Message);
            }
        }
        finally
        {
            _touchpadGate.Release();
        }
    }

    internal static async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyHapticsAsync(TouchpadHapticsLevel level)
    {
        if (!await _touchpadGate.WaitAsync(0))
            return BusyResult();

        try
        {
            try
            {
                await Task.Run(() => TouchpadHapticsController.SetLevel(level));
                HardwareSettings.TouchpadHaptics = level;
                return (HardwareApplyOutcome.Applied, null);
            }
            catch (Exception ex)
            {
                AppLog.Error("Touchpad haptics apply failed", ex);
                return (HardwareApplyOutcome.Failed, ex.Message);
            }
        }
        finally
        {
            _touchpadGate.Release();
        }
    }

    internal static async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyGestureAsync(TouchpadEdgeGesture gesture, bool enabled)
    {
        if (!await _touchpadGate.WaitAsync(0))
            return BusyResult();

        try
        {
            try
            {
                await Task.Run(() => TouchpadGesturesController.Apply(gesture, enabled));
                return (HardwareApplyOutcome.Applied, null);
            }
            catch (Exception ex)
            {
                AppLog.Error("Touchpad gesture apply failed", ex);
                return (HardwareApplyOutcome.Failed, ex.Message);
            }
        }
        finally
        {
            _touchpadGate.Release();
        }
    }

    internal static async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyTouchscreenOffAsync(bool off)
    {
        if (!await _touchpadGate.WaitAsync(0))
            return BusyResult();

        try
        {
            try
            {
                return await HardwareCommand.ApplyInlineAsync(
                    () => PrivilegedHardware.TryRunTouchscreenTaskAsync(off),
                    "--set-touchscreen-off",
                    off.ToString());
            }
            catch (Exception ex)
            {
                AppLog.Error("Touchscreen apply failed", ex);
                return (HardwareApplyOutcome.Failed, ex.Message);
            }
        }
        finally
        {
            _touchpadGate.Release();
        }
    }
}
