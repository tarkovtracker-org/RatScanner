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
    public async Task A_click_during_cooldown_is_delivered_without_another_click()
    {
        TaskCompletionSource firstFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource latestFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using LatestIconScanScheduler scheduler = new(
            300,
            request =>
            {
                if (request.Position.X == 1)
                    firstFinished.SetResult();
                else
                    latestFinished.SetResult();
            },
            () => { }
        );

        scheduler.Submit(new Vector2(1, 0), 0);
        await firstFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        scheduler.Submit(new Vector2(2, 0), 0);
        await latestFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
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
            () => Interlocked.Increment(ref replaced)
        );

        scheduler.Submit(new Vector2(1, 0), 0);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        scheduler.Submit(new Vector2(2, 0), 0);
        scheduler.Submit(new Vector2(3, 0), 0);
        scheduler.Submit(new Vector2(4, 0), 0);
        releaseFirst.Set();
        await latestFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal([1, 4], executed.ToArray());
        Assert.Equal([4], presented.ToArray());
        Assert.Equal(2, replaced);
    }
}
