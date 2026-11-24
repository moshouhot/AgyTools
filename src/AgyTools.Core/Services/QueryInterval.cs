using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

/// <summary>
/// Serializes AGY quota queries and enforces a minimum 15-second gap after completion
/// (including failures), optionally coordinated across processes via StateStore.
/// </summary>
public sealed class QueryInterval
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly StateStore? _store;
    private readonly Func<double> _monotonic;
    private readonly Func<double> _wallUnix;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private double _readyAt;
    public double GapSeconds { get; }

    public QueryInterval(
        StateStore? store = null,
        double gapSeconds = 15.0,
        Func<double>? monotonicClock = null,
        Func<double>? wallUnixClock = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _store = store;
        GapSeconds = gapSeconds;
        _monotonic = monotonicClock ?? (() => Environment.TickCount64 / 1000.0);
        _wallUnix = wallUnixClock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _delay = delayAsync ?? ((span, ct) => Task.Delay(span, ct));
    }

    public async Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> action,
        Action<double>? onWait = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _gate.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw new DomainException("usage_cancelled", "The remaining quota queries were cancelled.");
        }
        try
        {
            if (cancellationToken.IsCancellationRequested)
                throw new DomainException("usage_cancelled", "The remaining quota queries were cancelled.");

            var remaining = Math.Max(0.0, _readyAt - _monotonic());
            if (_store is not null)
            {
                try
                {
                    var last = _store.GetLastQueryFinishedUnix();
                    if (last > 0)
                    {
                        var wallRemaining = Math.Max(0.0, (last + GapSeconds) - _wallUnix());
                        if (wallRemaining <= GapSeconds)
                            remaining = Math.Max(remaining, wallRemaining);
                    }
                }
                catch { /* ignore transient store read error */ }
            }

            if (remaining > 0.001)
            {
                onWait?.Invoke(remaining);
                try
                {
                    await _delay(TimeSpan.FromSeconds(remaining), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw new DomainException("usage_cancelled", "The remaining quota queries were cancelled.");
                }
            }

            try
            {
                return await action(cancellationToken);
            }
            finally
            {
                _readyAt = _monotonic() + GapSeconds;
                if (_store is not null)
                {
                    try { _store.MarkQueryFinishedUnix(_wallUnix()); } catch { }
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// Shared automatic-refresh gate used by startup, window wakeup, and periodic ticks (P2-02).
/// Guarantees disabled auto-refresh and hidden/minimized (--tray) windows never trigger background queries.
/// </summary>
public static class AutoRefreshPolicy
{
    public static bool ShouldStartAutomaticRefresh(
        bool autoRefreshEnabled,
        bool windowVisible,
        bool windowMinimized,
        bool isBusy,
        bool hasExpiredCache,
        bool isDue = true,
        int consecutiveFailures = 0,
        bool allowRetryOnFailure = true)
    {
        if (!autoRefreshEnabled) return false;
        if (!windowVisible || windowMinimized) return false;
        if (isBusy) return false;
        if (!allowRetryOnFailure && consecutiveFailures > 0) return false;
        if (!isDue) return false;
        return hasExpiredCache;
    }
}
