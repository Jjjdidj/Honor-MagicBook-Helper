namespace HonorMagicBookHelper;

using System.Globalization;

/// <summary>
/// Software gate for the 0xAD fan table. While quick fan start and high performance are both
/// on and the EC CPU temperature reaches the high threshold, the table is switched through
/// the privileged task. It returns to the base table with hysteresis, when high performance
/// is left, when the option is turned off, or on application exit. The persisted base-table
/// marker lets the next start repair an abnormal termination.
/// </summary>
internal sealed class QuickFanStartService : IDisposable
{
    private const int ActivePollMilliseconds = 2_000;
    private const int IdlePollMilliseconds = 5_000;
    private const int RetryPollMilliseconds = 3_000;
    private const int RetryLogIntervalMilliseconds = 60_000;
    private const int ExitRestoreWaitMilliseconds = 6_000;
    private const int LoopStopWaitMilliseconds = 2_000;
    private const int GateStopWaitMilliseconds = 3_000;

    private static QuickFanStartService? _current;

    private readonly QuickFanStartController _controller = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Task _loop;
    private long _lastFailureLog = -RetryLogIntervalMilliseconds;
    private int _disposed;

    internal QuickFanStartService()
    {
        Volatile.Write(ref _current, this);
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Asks the loop to evaluate now; used after a mode or preference change.</summary>
    internal static void RequestEvaluation()
        => Volatile.Read(ref _current)?.Wake();

    private void Wake()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            if (_wake.CurrentCount == 0)
                _wake.Release();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private async Task RunAsync()
    {
        var token = _cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                int delay;
                try
                {
                    delay = await EvaluateOnceAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception exception)
                {
                    LogFailure("Quick fan start evaluation failed", exception);
                    delay = RetryPollMilliseconds;
                }

                try
                {
                    if (delay == Timeout.Infinite)
                        await _wake.WaitAsync(token).ConfigureAwait(false);
                    else
                        await _wake.WaitAsync(delay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (Exception exception)
        {
            AppLog.Error("Quick fan start loop stopped unexpectedly", exception);
        }
    }

    private async Task<int> EvaluateOnceAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var enabled = HardwareSettings.QuickFanStartEnabled;
            var storedBase = HardwareSettings.QuickFanStartBaseTable;
            if (!enabled && storedBase is null)
                return Timeout.Infinite;

            var supported = QuickFanStartController.IsSupported();
            QuickFanSnapshot snapshot;
            try
            {
                snapshot = _controller.Read();
            }
            catch (Exception exception)
            {
                LogFailure("Quick fan start could not read the EC state", exception);
                return RetryPollMilliseconds;
            }

            var action = QuickFanStartPolicy.Decide(
                supported, enabled, snapshot.PerformanceMode, snapshot.Temperature,
                snapshot.FanTable, storedBase);

            if (action == QuickFanStartAction.ClearMarker)
            {
                HardwareSettings.QuickFanStartBaseTable = null;
                storedBase = null;
                action = QuickFanStartPolicy.Decide(
                    supported, enabled, snapshot.PerformanceMode, snapshot.Temperature,
                    snapshot.FanTable, storedBase);
            }

            switch (action)
            {
                case QuickFanStartAction.Adopt:
                {
                    var adoptedBase = QuickFanStartPolicy.ChooseBaseTable(null);
                    HardwareSettings.QuickFanStartBaseTable = adoptedBase;
                    AppLog.Info($"Quick fan start adopted the active fan table 0x{QuickFanStartPolicy.QuickTable:X2}; base 0x{adoptedBase:X2}");
                    break;
                }
                case QuickFanStartAction.Restore:
                {
                    var baseTable = QuickFanStartPolicy.ChooseBaseTable(storedBase);
                    if (await PrivilegedHardware.TryRunFanTableTaskAsync(baseTable).ConfigureAwait(false))
                    {
                        HardwareSettings.QuickFanStartBaseTable = null;
                        AppLog.Info($"Quick fan start restored fan table 0x{baseTable:X2} at {Describe(snapshot.Temperature)}; mode {Describe(snapshot.PerformanceMode)}");
                    }
                    else
                    {
                        LogFailureOnce("Quick fan start could not restore the base fan table; it will retry");
                    }
                    break;
                }
                case QuickFanStartAction.Engage when snapshot.FanTable is { } currentTable:
                {
                    var baseTable = QuickFanStartPolicy.ChooseBaseTable(currentTable);
                    // Persist before the write: a crash between the write and the next
                    // decision must still leave the table that has to be restored.
                    HardwareSettings.QuickFanStartBaseTable = baseTable;
                    if (await PrivilegedHardware.TryRunFanTableTaskAsync(QuickFanStartPolicy.QuickTable).ConfigureAwait(false))
                        AppLog.Info($"Quick fan start selected fan table 0x{QuickFanStartPolicy.QuickTable:X2} at {Describe(snapshot.Temperature)}; base 0x{baseTable:X2}");
                    else
                        LogFailureOnce("Quick fan start could not switch to the 0xAD fan table; it will retry");
                    break;
                }
            }

            if (!enabled)
                return HardwareSettings.QuickFanStartBaseTable is null
                    ? Timeout.Infinite
                    : ActivePollMilliseconds;
            return snapshot.PerformanceMode == 1 || HardwareSettings.QuickFanStartBaseTable is not null
                ? ActivePollMilliseconds
                : IdlePollMilliseconds;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Last chance on a graceful exit. The loop is stopped first so no automatic write can
    /// race with the restore; if it cannot be stopped in time the marker stays and the next
    /// start performs the same restore before doing anything else.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (ReferenceEquals(Volatile.Read(ref _current), this))
            Volatile.Write(ref _current, null);

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        var loopStopped = false;
        try
        {
            loopStopped = _loop.Wait(LoopStopWaitMilliseconds);
        }
        catch (AggregateException)
        {
            loopStopped = _loop.IsCompleted;
        }

        if (loopStopped && _gate.Wait(GateStopWaitMilliseconds))
        {
            try
            {
                RestoreOnExit();
            }
            catch (Exception exception)
            {
                AppLog.Error("Quick fan start restore on exit failed", exception);
            }
            finally
            {
                _gate.Release();
            }
        }
        else
        {
            AppLog.Error("Quick fan start could not stop in time for the exit restore; the next start will reconcile");
        }

        if (loopStopped)
        {
            _cts.Dispose();
            _wake.Dispose();
            _gate.Dispose();
        }
    }

    private void RestoreOnExit()
    {
        var storedBase = HardwareSettings.QuickFanStartBaseTable;
        if (storedBase is null)
            return;

        var snapshot = _controller.Read();
        if (snapshot.FanTable is not { } table)
        {
            AppLog.Error("Quick fan start exit restore skipped: fan table could not be read");
            return;
        }

        if (table != QuickFanStartPolicy.QuickTable)
        {
            HardwareSettings.QuickFanStartBaseTable = null;
            return;
        }

        var baseTable = QuickFanStartPolicy.ChooseBaseTable(storedBase);
        var restore = Task.Run(() => PrivilegedHardware.TryRunFanTableTaskAsync(baseTable));
        try
        {
            if (restore.Wait(ExitRestoreWaitMilliseconds) && restore.Result)
            {
                HardwareSettings.QuickFanStartBaseTable = null;
                AppLog.Info($"Quick fan start restored fan table 0x{baseTable:X2} on exit");
            }
            else
            {
                AppLog.Error("Quick fan start could not restore the base fan table on exit; the next start will retry");
            }
        }
        catch (AggregateException exception)
        {
            AppLog.Error("Quick fan start restore on exit failed; the next start will retry", exception.InnerException ?? exception);
        }
    }

    private static string Describe(int? value) => value is { } current ? current.ToString(CultureInfo.InvariantCulture) : "unknown";

    private void LogFailureOnce(string message)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastFailureLog) < RetryLogIntervalMilliseconds)
            return;
        Interlocked.Exchange(ref _lastFailureLog, now);
        AppLog.Error(message);
    }

    private void LogFailure(string message, Exception exception)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastFailureLog) < RetryLogIntervalMilliseconds)
            return;
        Interlocked.Exchange(ref _lastFailureLog, now);
        AppLog.Error(message, exception);
    }
}
