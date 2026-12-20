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
        TaskCompletionSource<KeyUpEventArgs> latestFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using LatestIconScanScheduler scheduler = new(
            300,
            request =>
            {
                if (request.Position.X == 1)
                    firstFinished.SetResult();
                else
                    latestFinished.SetResult(request.Input);
            },
            () => { },
            clock
        );

        scheduler.Submit(CreateClick(1));
        await firstFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        scheduler.Submit(CreateClick(2));
        TimeSpan delay = await clock.TimerScheduled.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(TimeSpan.FromMilliseconds(300), delay);
        KeyUpEventArgs latestClick = CreateClick(3);
        scheduler.Submit(latestClick);
        Assert.False(latestFinished.Task.IsCompleted);
        clock.CompleteCooldown(delay);
        Assert.Same(
            latestClick,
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

        scheduler.Submit(CreateClick(1));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        scheduler.Submit(CreateClick(2));
        scheduler.Submit(CreateClick(3));
        scheduler.Submit(CreateClick(4));
        Assert.Equal(4, refreshed);
        releaseFirst.Set();
        await latestFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal([1, 4], executed.ToArray());
        Assert.Equal([4], presented.ToArray());
        Assert.Equal(2, replaced);
    }

    private static KeyUpEventArgs CreateClick(int x) => new(0, Device.Mouse, new Vector2(x, 0));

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
