using System;
using System.Threading;
using System.Threading.Tasks;
using RatEye;
using RatScanner.Diagnostics;

namespace RatScanner.Scan;

internal sealed class LatestIconScanScheduler(
    int cooldownMs,
    Action<LatestIconScanScheduler.Request> scan,
    Action pendingReplaced
) : IDisposable
{
    private readonly object _sync = new();
    private Request? _pending;
    private long _latestSequence;
    private long _nextStartMs;
    private bool _running;
    private bool _disposed;

    internal void Submit(Vector2 position, double hookObservedAtMs)
    {
        bool replaced;
        lock (_sync)
        {
            if (_disposed)
                return;

            replaced = _pending is not null;
            long sequence = Interlocked.Increment(ref _latestSequence);
            _pending = new Request(this, sequence, position, hookObservedAtMs, PerfTrace.MonotonicMs());
            if (!_running)
            {
                _running = true;
                _ = Task.Run(DrainAsync);
            }
        }

        if (replaced)
            pendingReplaced();
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            Request? request = null;
            int delayMs;
            lock (_sync)
            {
                if (_pending is null)
                {
                    _running = false;
                    return;
                }

                long now = Environment.TickCount64;
                delayMs = (int)Math.Max(0, _nextStartMs - now);
                if (delayMs == 0)
                {
                    request = _pending;
                    _pending = null;
                    _nextStartMs = now + cooldownMs;
                }
            }

            if (request is null)
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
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
        double submittedAtMs
    )
    {
        internal Vector2 Position { get; } = position;
        internal double HookObservedAtMs { get; } = hookObservedAtMs;
        internal double SubmittedAtMs { get; } = submittedAtMs;
        internal bool IsCurrent => sequence == Volatile.Read(ref owner._latestSequence);
    }
}
