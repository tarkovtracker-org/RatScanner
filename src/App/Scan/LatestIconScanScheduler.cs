using System;
using System.Threading;
using System.Threading.Tasks;
using RatEye;
using RatScanner.Diagnostics;

namespace RatScanner.Scan;

internal sealed class LatestIconScanScheduler(
    int cooldownMs,
    Action<LatestIconScanScheduler.Request> scan,
    Action pendingReplaced,
    TimeProvider? timeProvider = null,
    Action? requestChanged = null
) : IDisposable
{
    private readonly object _sync = new();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _cooldown = TimeSpan.FromMilliseconds(cooldownMs);
    private Request? _pending;
    private long _latestSequence;
    private long? _lastStart;
    private bool _running;
    private bool _disposed;

    internal void Submit(Vector2 position, double hookObservedAtMs, long inputOrder = 0)
    {
        bool replaced;
        lock (_sync)
        {
            if (_disposed)
                return;

            replaced = _pending is not null;
            long sequence = Interlocked.Increment(ref _latestSequence);
            _pending = new Request(this, sequence, position, hookObservedAtMs, PerfTrace.MonotonicMs(), inputOrder);
            if (!_running)
            {
                _running = true;
                _ = Task.Run(DrainAsync);
            }
        }

        if (replaced)
            pendingReplaced();
        requestChanged?.Invoke();
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            Request? request = null;
            TimeSpan delay;
            lock (_sync)
            {
                if (_pending is null)
                {
                    _running = false;
                    return;
                }

                long now = _clock.GetTimestamp();
                delay = _lastStart is long last ? _cooldown - _clock.GetElapsedTime(last, now) : TimeSpan.Zero;
                if (delay <= TimeSpan.Zero)
                {
                    request = _pending;
                    _pending = null;
                    _lastStart = now;
                }
            }

            if (request is null)
            {
                await Task.Delay(delay < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : delay, _clock)
                    .ConfigureAwait(false);
                continue;
            }

            try
            {
                scan(request);
            }
            catch (Exception exception)
            {
                Logger.LogWarning("A RatScanner icon scan failed.", exception);
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _pending = null;
            Interlocked.Increment(ref _latestSequence);
        }
    }

    internal sealed class Request(
        LatestIconScanScheduler owner,
        long sequence,
        Vector2 position,
        double hookObservedAtMs,
        double submittedAtMs,
        long inputOrder
    )
    {
        internal Vector2 Position { get; } = position;
        internal double HookObservedAtMs { get; } = hookObservedAtMs;
        internal double SubmittedAtMs { get; } = submittedAtMs;
        internal long InputOrder { get; } = inputOrder;
        internal bool IsCurrent => sequence == Volatile.Read(ref owner._latestSequence);
    }
}
