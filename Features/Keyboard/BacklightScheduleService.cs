namespace HonorMagicBookHelper;

internal sealed class BacklightScheduleService : IDisposable
{
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private readonly Lock _timerLock = new();
    private readonly System.Threading.Timer _timer;
    private DateTime? _manualOverrideUntil;
    private int _manualOverrideGeneration;
    private volatile bool _disposed;
    private volatile bool _pendingSettingsChange;

    internal BacklightScheduleService()
    {
        _timer = new System.Threading.Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
    }

    internal void Start() => _ = ApplyIfNeededAsync();

    /// <summary>True while a manual level choice is in effect, up to the next schedule boundary.</summary>
    internal bool ManualOverrideActive
    {
        get
        {
            lock (_timerLock)
                return _manualOverrideUntil is { } until && until > DateTime.Now;
        }
    }

    internal void PrepareResumeRestore()
    {
        lock (_timerLock)
        {
            // IN-K02: only clear an expired override; preserve an active manual choice
            // across display-off, lock screen, or sleep until the next schedule boundary.
            if (_manualOverrideUntil is { } until && until <= DateTime.Now)
                _manualOverrideUntil = null;
        }
    }

    internal KeyboardBacklightLevel? DesiredResumeLevel()
    {
        if (_disposed)
            return null;
        // IN-K02: keep restoring the user's manual level after wake instead of skipping
        // hardware restoration or snapping back to the schedule level.
        if (ManualOverrideActive)
            return HardwareSettings.PreferredKeyboardBacklight ?? HardwareSettings.KeyboardBacklight;
        return DesiredLevel(DateTime.Now);
    }

    internal KeyboardBacklightLevel? DesiredStartupLevel()
        => _disposed ? null : DesiredLevel(DateTime.Now);

    internal static bool ShouldRestoreBacklightAtStartup(
        KeyboardBacklightLevel? desiredLevel,
        int? snapshotBacklightMode,
        bool hasStoredTimeout,
        int? snapshotBacklightTimeout = null,
        ushort? storedTimeout = null)
    {
        var timeoutNeedsRestore = hasStoredTimeout
            && (!snapshotBacklightTimeout.HasValue
                || !storedTimeout.HasValue
                || snapshotBacklightTimeout.Value != storedTimeout.Value);
        if (desiredLevel is { } level)
        {
            var expectedRaw = level switch
            {
                KeyboardBacklightLevel.Off => 0x02,
                KeyboardBacklightLevel.Low => 0x03,
                KeyboardBacklightLevel.High => 0x04,
                _ => (int?)null
            };
            // When 0x1206 is unavailable (snapshotBacklightTimeout is null), reapply conservatively
            // so a cold-boot EC reset cannot drop an explicit timeout such as 0 = always on.
            return snapshotBacklightMode != expectedRaw || timeoutNeedsRestore;
        }

        return timeoutNeedsRestore;
    }

    internal async Task FinishResumeRestoreAsync(KeyboardBacklightLevel? appliedLevel, bool restored)
    {
        int generation;
        lock (_timerLock)
        {
            if (_disposed || (_manualOverrideUntil is { } until && until > DateTime.Now))
                return;

            generation = _manualOverrideGeneration;
        }

        if (restored && appliedLevel is { } level)
            TryCommitBacklightIfNoOverride(level);

        lock (_timerLock)
        {
            if (generation == _manualOverrideGeneration)
                _manualOverrideUntil = null;
        }

        // Avoid forcing an extra child launch when the level already matches the schedule;
        // ApplyIfNeededAsync still arms the next boundary timer and only writes if the hour flipped.
        await ApplyIfNeededAsync(force: false);
    }

    private static KeyboardBacklightLevel? DesiredLevel(DateTime now)
    {
        if (HardwareSettings.BacklightScheduleEnabled)
            return ShouldBeOn(now)
                ? HardwareSettings.BacklightScheduleLevel
                : KeyboardBacklightLevel.Off;

        // Prefer the user's explicit choice so a cold-boot sensor read of firmware Off
        // never erases the level to restore. When neither has ever been stored, leave the
        // firmware alone instead of forcing the backlight off.
        return HardwareSettings.PreferredKeyboardBacklight ?? HardwareSettings.KeyboardBacklight;
    }

    /// <summary>The schedule settings were changed from the menu - a UAC prompt is appropriate here.</summary>
    internal async Task SettingsChangedAsync()
    {
        ClearManualOverride();
        _pendingSettingsChange = true;
        // Wait for an in-flight inline write instead of dropping the update and letting a
        // later background timer tick see _pendingSettingsChange and prompt for UAC.
        await ApplyIfNeededAsync(force: true, Elevation.Interactive, waitForLock: true);
    }

    /// <summary>
    /// Formats a non-applied schedule outcome for tray notifications, keeping Busy, Declined
    /// and Failed distinct from a silent log entry.
    /// </summary>
    internal static string FormatMenuOutcome(HardwareApplyOutcome outcome, string? error) => outcome switch
    {
        HardwareApplyOutcome.Declined => L.T(
            "Отменено, нужны права администратора.",
            "Cancelled, administrator rights are required.",
            "已取消，需要管理员权限。"),
        HardwareApplyOutcome.Busy => error ?? L.T(
            "Другая настройка ещё применяется. Изменение расписания не сохранено.",
            "Another setting is still being applied. The schedule change was not saved.",
            "另一项设置正在应用，定时更改未保存。"),
        _ => L.T("Не удалось применить расписание: ", "Could not apply the schedule: ", "无法应用定时设置：")
            + (error ?? string.Empty)
    };

    /// <summary>Re-arms or stops the schedule timer to match persisted settings after a rollback.</summary>
    internal void RestoreScheduleTimer()
    {
        if (!HardwareSettings.BacklightScheduleEnabled)
        {
            StopTimer();
            return;
        }

        ScheduleNextCheck(DateTime.Now);
    }

    /// <summary>
    /// Interactive schedule change from the control panel or tray menu: reports the real
    /// hardware outcome instead of swallowing failures behind a background-style catch.
    /// </summary>
    internal async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplySettingsInlineAsync()
    {
        if (_disposed)
            return (HardwareApplyOutcome.Failed, null);

        await _applyLock.WaitAsync();
        try
        {
            if (_disposed)
                return (HardwareApplyOutcome.Failed, null);
            return await ApplyScheduleChangeWithTimerAsync(null);
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>Runs the schedule apply body. The caller must already hold <see cref="_applyLock"/>.</summary>
    private async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplySettingsInlineCoreAsync()
    {
        if (_disposed)
            return (HardwareApplyOutcome.Failed, null);

        DateTime? previousOverrideUntil;
        int previousOverrideGeneration;
        lock (_timerLock)
        {
            previousOverrideUntil = _manualOverrideUntil;
            previousOverrideGeneration = _manualOverrideGeneration;
            _manualOverrideUntil = null;
        }

        var applied = false;
        try
        {
            _pendingSettingsChange = false;
            if (!HardwareSettings.BacklightScheduleEnabled)
            {
                applied = true;
                return (HardwareApplyOutcome.Applied, null);
            }

            var level = ShouldBeOn(DateTime.Now)
                ? HardwareSettings.BacklightScheduleLevel
                : KeyboardBacklightLevel.Off;

            var result = await HardwareCommand.ApplyInlineAsync(
                () => PrivilegedHardware.TryRunBacklightTaskAsync(level),
                "--set-keyboard-backlight",
                level.ToString());
            applied = result.Outcome == HardwareApplyOutcome.Applied;
            if (applied)
            {
                HardwareCommand.RunAppliedCallbackSafely(
                    () => TryCommitBacklightIfNoOverride(level),
                    exception => AppLog.Error("Could not cache the applied scheduled backlight level", exception));
            }
            return result;
        }
        finally
        {
            // Preserve any active manual override when the new schedule did not apply.
            lock (_timerLock)
            {
                if (!applied && _manualOverrideGeneration == previousOverrideGeneration
                    && previousOverrideUntil is { } until && until > DateTime.Now)
                    _manualOverrideUntil = until;
            }
        }
    }

    internal async Task<(HardwareApplyOutcome Outcome, string? Error)> SetEnabledInlineAsync(bool enabled)
    {
        if (_disposed)
            return (HardwareApplyOutcome.Failed, null);

        if (!await _applyLock.WaitAsync(0))
            return (HardwareApplyOutcome.Busy, L.T(
                "Предыдущее изменение подсветки ещё выполняется.",
                "The previous backlight change is still running.",
                "上一项背光设置仍在应用中。"));
        try
        {
            if (_disposed)
                return (HardwareApplyOutcome.Failed, null);

            return await ApplyScheduleChangeWithTimerAsync(enabled);
        }
        finally
        {
            _applyLock.Release();
        }
    }

    private Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyScheduleChangeWithTimerAsync(bool? enabled)
        => ApplyScheduleChangeWithTimerAsync(
            enabled,
            () => HardwareSettings.BacklightScheduleEnabled,
            value => HardwareSettings.BacklightScheduleEnabled = value,
            ApplySettingsInlineCoreAsync,
            RestoreScheduleTimer);

    // The caller holds _applyLock through persistence, rollback, and timer reconciliation.
    internal static async Task<(HardwareApplyOutcome Outcome, string? Error)> ApplyScheduleChangeWithTimerAsync(
        bool? enabled,
        Func<bool> readEnabled,
        Action<bool> writeEnabled,
        Func<Task<(HardwareApplyOutcome Outcome, string? Error)>> apply,
        Action restoreTimer)
    {
        var previous = enabled.HasValue && readEnabled();
        var applied = false;
        try
        {
            if (enabled is { } requested)
                writeEnabled(requested);

            var result = await apply();
            applied = result.Outcome == HardwareApplyOutcome.Applied;
            return result;
        }
        finally
        {
            if (enabled.HasValue && !applied)
            {
                try
                {
                    writeEnabled(previous);
                }
                catch (Exception exception)
                {
                    AppLog.Error("Could not restore the previous backlight schedule setting", exception);
                }
            }

            try
            {
                // Reconcile against the effective setting even if rollback or an auxiliary write failed.
                restoreTimer();
            }
            catch (Exception exception)
            {
                AppLog.Error("Could not reconcile the backlight schedule timer", exception);
            }
        }
    }

    /// <summary>
    /// A failed inline write rolls the persisted switch back; any parameter/toggle change queued
    /// while it was in flight must be dropped instead of running as a misleading "applied" pass.
    /// </summary>
    internal static bool ShouldDiscardPendingApply(HardwareApplyOutcome outcome)
        => outcome != HardwareApplyOutcome.Applied;

    internal static DateTime? ComputeManualOverrideUntil(
        bool scheduleEnabled,
        int onHour,
        int offHour,
        DateTime now)
    {
        if (!scheduleEnabled)
            return null;
        // IN-K03: all-day schedule (on == off) has no boundary transition to reset a manual choice.
        return onHour == offHour ? DateTime.MaxValue : GetNextBoundary(now, onHour, offHour);
    }

    internal bool TryCommitBacklightIfNoOverride(KeyboardBacklightLevel level)
    {
        // IN-K04: check override and commit cached backlight atomically under _timerLock.
        lock (_timerLock)
        {
            if (_manualOverrideUntil is { } until && until > DateTime.Now)
                return false;

            HardwareSettings.KeyboardBacklight = level;
            return true;
        }
    }

    internal void CommitManualBacklight(KeyboardBacklightLevel level)
    {
        var now = DateTime.Now;
        lock (_timerLock)
        {
            HardwareSettings.KeyboardBacklight = level;
            HardwareSettings.PreferredKeyboardBacklight = level;
            if (!HardwareSettings.BacklightScheduleEnabled)
                return;

            _manualOverrideUntil = ComputeManualOverrideUntil(
                true, HardwareSettings.BacklightOnHour, HardwareSettings.BacklightOffHour, now);
            _manualOverrideGeneration++;
            ScheduleNextCheckLocked(now);
        }
    }

    internal void SetManualOverride()
    {
        if (!HardwareSettings.BacklightScheduleEnabled)
            return;

        var now = DateTime.Now;
        lock (_timerLock)
        {
            _manualOverrideUntil = ComputeManualOverrideUntil(
                true, HardwareSettings.BacklightOnHour, HardwareSettings.BacklightOffHour, now);
            _manualOverrideGeneration++;
            ScheduleNextCheckLocked(now);
        }
    }

    private void ClearManualOverride()
    {
        lock (_timerLock)
            _manualOverrideUntil = null;
    }

    /// <summary>
    /// Brings the backlight in line with the schedule. On the timer, at startup and after
    /// wake-up this happens without human involvement, so by default
    /// the command goes only through the background task, without a UAC prompt.
    /// </summary>
    internal async Task ApplyIfNeededAsync(
        bool force = false,
        Elevation elevation = Elevation.Never,
        bool waitForLock = false)
    {
        if (_disposed)
            return;

        if (waitForLock)
            await _applyLock.WaitAsync();
        else if (!await _applyLock.WaitAsync(0))
            return;

        try
        {
            if (_disposed)
                return;
            do
            {
                var rerun = _pendingSettingsChange;
                _pendingSettingsChange = false;

                if (!HardwareSettings.BacklightScheduleEnabled)
                {
                    StopTimer();
                    return;
                }

                var now = DateTime.Now;
                lock (_timerLock)
                {
                    if (_manualOverrideUntil is { } until && now < until)
                    {
                        ScheduleNextCheckLocked(now);
                        return;
                    }

                    _manualOverrideUntil = null;
                }
                var level = ShouldBeOn(now)
                    ? HardwareSettings.BacklightScheduleLevel
                    : KeyboardBacklightLevel.Off;

                try
                {
                    var needed = force || rerun || HardwareSettings.KeyboardBacklight != level;
                    if (needed && await PrivilegedHardware.TryRunBacklightTaskAsync(level, elevation))
                    {
                        // A manual choice made while the command was in flight wins. Check and
                        // commit under _timerLock so a concurrent SetManualOverride cannot lose.
                        TryCommitBacklightIfNoOverride(level);
                    }
                }
                catch (Exception exception)
                {
                    AppLog.Error("Backlight schedule hardware command failed", exception);
                }

                // The command may have crossed a boundary: schedule from the current time,
                // not from the moment the level was computed.
                ScheduleNextCheck(DateTime.Now);
            }
            while (_pendingSettingsChange && !_disposed);
        }
        finally
        {
            _applyLock.Release();
        }
    }

    public void Dispose()
    {
        lock (_timerLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _timer.Dispose();
        }
    }

    private async void OnTimer(object? state)
    {
        try
        {
            await ApplyIfNeededAsync(force: true);
            if (!_disposed && HardwareSettings.BacklightScheduleEnabled)
                ScheduleNextCheck(DateTime.Now);
        }
        catch (Exception exception)
        {
            AppLog.Error("Backlight schedule failed", exception);
        }
    }

    private void StopTimer()
    {
        lock (_timerLock)
        {
            if (!_disposed)
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void ScheduleNextCheck(DateTime now)
    {
        lock (_timerLock)
            ScheduleNextCheckLocked(now);
    }

    private void ScheduleNextCheckLocked(DateTime now)
    {
        if (_disposed || !HardwareSettings.BacklightScheduleEnabled)
            return;

        DateTime next;
        if (HardwareSettings.BacklightOnHour == HardwareSettings.BacklightOffHour)
        {
            // Equal hours mean all-day backlight with no scheduled boundary transition,
            // even when a manual override is active.
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }
        else if (_manualOverrideUntil is { } until && until > now)
        {
            next = until;
        }
        else
        {
            next = GetNextBoundary(now);
        }

        // Subtract in UTC so a DST transition between now and the next boundary does not
        // shift the timer by an hour.
        var due = next.ToUniversalTime() - now.ToUniversalTime();
        _timer.Change(due < TimeSpan.FromMilliseconds(100) ? TimeSpan.FromMilliseconds(100) : due, Timeout.InfiniteTimeSpan);
    }

    private static bool ShouldBeOn(DateTime now)
    {
        var onHour = HardwareSettings.BacklightOnHour;
        var offHour = HardwareSettings.BacklightOffHour;
        return onHour < offHour
            ? now.Hour >= onHour && now.Hour < offHour
            : now.Hour >= onHour || now.Hour < offHour;
    }

    private static DateTime GetNextBoundary(DateTime now)
        => GetNextBoundary(now, HardwareSettings.BacklightOnHour, HardwareSettings.BacklightOffHour);

    private static DateTime GetNextBoundary(DateTime now, int onHour, int offHour)
    {
        var on = now.Date.AddHours(onHour);
        var off = now.Date.AddHours(offHour);
        if (on <= now)
            on = on.AddDays(1);
        if (off <= now)
            off = off.AddDays(1);
        return on < off ? on : off;
    }
}
