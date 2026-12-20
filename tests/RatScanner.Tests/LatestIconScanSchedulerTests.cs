#nullable enable

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using RatEye;
using RatScanner.Scan;
using Xunit;

namespace RatScanner.Tests;

public sealed class LatestIconScanSchedulerTests
{
    [Fact]
    public async Task The_newest_click_waits_for_cooldown_then_runs_without_another_click()
    {
        var clock = new CooldownClock();
        TaskCompletionSource firstFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<(int Position, long InputOrder)> latestFinished = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using LatestIconScanScheduler scheduler = new(
            300,
            request =>
            {
                if (request.Position.X == 1)
                    firstFinished.SetResult();
                else
                    latestFinished.SetResult((request.Position.X, request.InputOrder));
            },
            () => { },
            clock
        );

        scheduler.Submit(new Vector2(1, 0), 0);
        await firstFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        scheduler.Submit(new Vector2(2, 0), 0);
        TimeSpan delay = await clock.TimerScheduled.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(TimeSpan.FromMilliseconds(300), delay);
        scheduler.Submit(new Vector2(3, 0), 0, inputOrder: 42);
        Assert.False(latestFinished.Task.IsCompleted);
        clock.CompleteCooldown(delay);
        Assert.Equal(
            (3, 42L),
            await latestFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task A_slow_scan_keeps_only_the_latest_pending_click_and_cannot_publish()
    {
        using ManualResetEventSlim releaseFirst = new(false);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource latestFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<int> executed = new();
        ConcurrentQueue<int> presented = new();
        int replaced = 0;
        int refreshed = 0;
        using LatestIconScanScheduler scheduler = new(
            0,
            request =>
            {
                executed.Enqueue(request.Position.X);
                if (request.Position.X == 1)
                {
                    started.SetResult();
                    releaseFirst.Wait(TimeSpan.FromSeconds(5));
                }
                if (request.IsCurrent)
                    presented.Enqueue(request.Position.X);
                if (request.Position.X == 4)
                    latestFinished.SetResult();
            },
            () => Interlocked.Increment(ref replaced),
            requestChanged: () => Interlocked.Increment(ref refreshed)
        );

        scheduler.Submit(new Vector2(1, 0), 0);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        scheduler.Submit(new Vector2(2, 0), 0);
        scheduler.Submit(new Vector2(3, 0), 0);
        scheduler.Submit(new Vector2(4, 0), 0);
        Assert.Equal(4, refreshed);
        releaseFirst.Set();
        await latestFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal([1, 4], executed.ToArray());
        Assert.Equal([4], presented.ToArray());
        Assert.Equal(2, replaced);
    }

    private sealed class CooldownClock : TimeProvider
    {
        private long _timestamp;
        private TimerCallback? _callback;
        private object? _state;

        internal TaskCompletionSource<TimeSpan> TimerScheduled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            _state = state;
            TimerScheduled.SetResult(dueTime);
            return new TestTimer();
        }

        internal void CompleteCooldown(TimeSpan elapsed)
        {
            Interlocked.Add(ref _timestamp, elapsed.Ticks);
            _callback!(_state);
        }

        private sealed class TestTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() { }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
