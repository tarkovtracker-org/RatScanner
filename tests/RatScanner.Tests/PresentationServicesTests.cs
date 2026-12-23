using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RatScanner.FetchModels.TarkovTracker;
using RatScanner.Presentation;
using RatScanner.Scan;
using RatScanner.TarkovDev;
using Xunit;

namespace RatScanner.Tests;

public class PresentationServicesTests
{
    [Fact]
    public void QuestNeedTakesPriority() =>
        Assert.Equal(
            RecommendationType.KeepForQuest,
            RecommendationSelector.Select(10000, 5000, "Mechanic", 2, 0).Type
        );

    [Fact]
    public void HigherFleaValueRecommendsMarket() =>
        Assert.Equal(RecommendationType.SellOnFlea, RecommendationSelector.Select(10000, 5000, "Mechanic", 0, 0).Type);

    [Fact]
    public void HigherTraderValueRecommendsTrader() =>
        Assert.Equal(RecommendationType.SellToTrader, RecommendationSelector.Select(4000, 5000, "Mechanic", 0, 0).Type);

    [Fact]
    public void MissingValuesReportUnavailable() =>
        Assert.Equal(RecommendationType.PriceUnavailable, RecommendationSelector.Select(null, null, null, 0, 0).Type);

    [Fact]
    public void FreshnessUsesElapsedMinutes() =>
        Assert.Equal(
            "Updated 3 min ago",
            FreshnessFormatter.Format(
                new DateTimeOffset(2026, 1, 1, 11, 57, 0, TimeSpan.Zero),
                new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero)
            )
        );

    [Fact]
    public void HigherFleaValueUsesActionableExplanation()
    {
        RecommendationViewModel result = RecommendationSelector.Select(10000, 5000, "Mechanic", 0, 0);
        Assert.Equal(RecommendationType.SellOnFlea, result.Type);
        Assert.Equal($"{PriceFormatter.Format(5000)} more than Mechanic.", result.Explanation);
    }

    [Fact]
    public void ActiveQuestNeedProducesKeepVerdict()
    {
        RecommendationViewModel result = RecommendationSelector.Select(
            10000,
            5000,
            "Mechanic",
            new QuestNeedReport { ActiveNow = 2, ActiveNowFir = 2 },
            default,
            new AcquisitionInfo(CanCraft: true, CraftRecipeCount: 1, CanBarter: false, BarterOfferCount: 0)
        );

        Assert.Equal(RecommendationType.KeepForQuest, result.Type);
        Assert.Equal("2 still required for active quests.", result.Explanation);
    }

    [Fact]
    public void FutureAndConditionalNeedsNeverMasqueradeAsKeep()
    {
        RecommendationViewModel later = RecommendationSelector.Select(
            10000,
            5000,
            "Mechanic",
            new QuestNeedReport { FutureKnown = 1 },
            default,
            default
        );
        Assert.Equal(RecommendationType.NeededLater, later.Type);
        Assert.Equal("1 required later.", later.Explanation);

        RecommendationViewModel conditional = RecommendationSelector.Select(
            10000,
            5000,
            "Mechanic",
            new QuestNeedReport { ConditionalUnknown = 2 },
            default,
            default
        );
        Assert.Equal(RecommendationType.MaybeNeeded, conditional.Type);
        Assert.Equal("2 conditional.", conditional.Explanation);

        RecommendationViewModel mixed = RecommendationSelector.Select(
            10000,
            5000,
            "Mechanic",
            new QuestNeedReport { FutureKnown = 1, ConditionalUnknown = 2 },
            default,
            default
        );
        Assert.Equal(RecommendationType.MaybeNeeded, mixed.Type);
        Assert.Equal("1 required later · 2 conditional.", mixed.Explanation);
    }

    [Fact]
    public void KnownHideoutNeedOutranksConditionalQuestNeed()
    {
        RecommendationViewModel result = RecommendationSelector.Select(
            10000,
            5000,
            "Mechanic",
            new QuestNeedReport { ConditionalUnknown = 1 },
            new RequirementBreakdown(3, 0, 3),
            default
        );

        Assert.Equal(RecommendationType.KeepForHideout, result.Type);
        Assert.Contains("hideout", result.Explanation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AvailableButUnstartedQuestIsSoonNotKeep()
    {
        RecommendationViewModel result = RecommendationSelector.Select(
            10000,
            5000,
            "Mechanic",
            new QuestNeedReport { AvailableNow = 1 },
            default,
            default
        );

        Assert.Equal(RecommendationType.QuestAvailableSoon, result.Type);
        Assert.Equal("1 can be started now.", result.Explanation);
    }

    [Fact]
    public void SellRecommendationMentionsBarterWhenAvailable()
    {
        RecommendationViewModel result = RecommendationSelector.Select(
            10000,
            5000,
            "Mechanic",
            default,
            default,
            new AcquisitionInfo(CanCraft: false, CraftRecipeCount: 0, CanBarter: true, BarterOfferCount: 3)
        );

        Assert.Equal(RecommendationType.SellOnFlea, result.Type);
        Assert.Contains("bartered", result.Explanation, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("ammoBox", "Ammunition container")]
    [InlineData("gun", "Weapon")]
    [InlineData("meds", "Medical item")]
    [InlineData(null, "Item")]
    [InlineData("customThing", "Custom Thing")]
    public void ItemTypeLabelMapsDeveloperNames(string raw, string expected) =>
        Assert.Equal(expected, ItemTypeLabel.Format(raw));
}

public class ItemQueueTests
{
    [Fact]
    public void Enqueue_keeps_live_scans_and_prunes_expired_scans()
    {
        long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        ItemQueue queue = new();

        queue.Enqueue(new TestItemScan(now + 10_000));
        queue.Enqueue(new TestItemScan(now + 10_000));

        Assert.Equal(2, queue.Count);

        queue.Enqueue(new TestItemScan(now - 1));
        Assert.Equal(3, queue.Count);

        Assert.True(queue.PruneExpired(now + 20_000));
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public void PruneExpired_retains_the_latest_scan_for_result_views()
    {
        long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        ItemQueue queue = new();
        queue.Enqueue(new TestItemScan(now - 1));

        Assert.False(queue.PruneExpired(now));
        Assert.Single(queue);
    }

    [Fact]
    public void GetNextExpiration_returns_null_when_no_live_scan_remains()
    {
        long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        ItemQueue queue = new();
        queue.Enqueue(new TestItemScan(now - 1));

        Assert.Null(queue.GetNextExpiration(now));
    }

    [Fact]
    public void GetNextExpiration_returns_the_earliest_live_scan()
    {
        long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        ItemQueue queue = new();
        queue.Enqueue(new TestItemScan(now + 2_000));
        queue.Enqueue(new TestItemScan(now + 1_000));

        Assert.Equal(now + 1_000, queue.GetNextExpiration(now));
    }

    [Fact]
    public void EnqueueRange_notifies_subscribers_with_the_exact_batch()
    {
        ItemQueue queue = new();
        IReadOnlyList<ItemScan> received = [];
        queue.ItemsEnqueued += scans => received = scans;
        List<TestItemScan> expected = [new TestItemScan(long.MaxValue), new TestItemScan(long.MaxValue)];

        queue.EnqueueRange(expected);

        Assert.NotNull(received);
        Assert.Equal(expected, received);
    }

    [Fact]
    public async System.Threading.Tasks.Task Concurrent_enqueues_notify_each_exact_item_once()
    {
        ItemQueue queue = new();
        ConcurrentBag<ItemScan> received = [];
        queue.ItemsEnqueued += scans =>
        {
            foreach (ItemScan scan in scans)
                received.Add(scan);
        };
        TestItemScan first = new(long.MaxValue);
        TestItemScan second = new(long.MaxValue);

        await System.Threading.Tasks.Task.WhenAll(
            System.Threading.Tasks.Task.Run(() => queue.Enqueue(first), TestContext.Current.CancellationToken),
            System.Threading.Tasks.Task.Run(() => queue.Enqueue(second), TestContext.Current.CancellationToken)
        );

        Assert.Equal(2, received.Count);
        Assert.Contains(first, received);
        Assert.Contains(second, received);
    }

    [Fact]
    public void Enqueue_callbacks_can_wait_for_another_enqueue_without_blocking()
    {
        ItemQueue queue = new();
        TestItemScan first = new(long.MaxValue);
        TestItemScan second = new(long.MaxValue);
        List<ItemScan> received = [];
        queue.ItemsEnqueued += scans =>
        {
            received.AddRange(scans);
            if (!ReferenceEquals(scans[0], first))
                return;

            System.Threading.Tasks.Task enqueue = System.Threading.Tasks.Task.Run(
                () => queue.Enqueue(second),
                TestContext.Current.CancellationToken
            );
            Assert.True(
                enqueue.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken),
                "A callback waiting for another producer must not hold the enqueue lock."
            );
        };

        queue.Enqueue(first);

        Assert.Equal([first, second], received);
    }

    [Theory]
    [InlineData("name", "icon")]
    [InlineData("icon", "name")]
    [InlineData("screen", "icon")]
    public async System.Threading.Tasks.Task Older_input_completing_last_cannot_publish(
        string olderPath,
        string newerPath
    )
    {
        ItemQueue queue = new();
        KeyUpEventArgs olderInput = new(0, Device.Mouse, RatEye.Vector2.Zero);
        KeyUpEventArgs newerInput = new(0, Device.Mouse, RatEye.Vector2.Zero);
        TestItemScan older = new(long.MaxValue) { Item = new() { Id = olderPath } };
        TestItemScan newer = new(long.MaxValue) { Item = new() { Id = newerPath } };
        List<ItemScan> notified = [];
        queue.ItemsEnqueued += scans => notified.AddRange(scans);

        TaskCompletionSource<LatestIconScanScheduler.Request> scheduled = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using LatestIconScanScheduler scheduler = new(0, request => scheduled.SetResult(request), () => { });
        scheduler.Submit(olderPath == "icon" ? olderInput : newerInput);
        LatestIconScanScheduler.Request iconRequest = await scheduled.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );

        // Synthesize only the detected items. The scheduler and publication methods are real.
        bool Publish(string path, KeyUpEventArgs input, ItemScan result) =>
            path switch
            {
                "name" => queue.TryPublishNameScan(input, result),
                "screen" => queue.TryPublishScreenScan(input, [result]),
                "icon" => queue.TryPublishIconScan(iconRequest, result),
                _ => throw new ArgumentOutOfRangeException(nameof(path)),
            };

        TaskCompletionSource releaseOlder = new(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> CompleteOlderAsync()
        {
            await releaseOlder.Task;
            return Publish(olderPath, olderInput, older);
        }

        Task<bool> olderCompleted = CompleteOlderAsync();
        bool newerPublished = Publish(newerPath, newerInput, newer);
        releaseOlder.SetResult();
        Assert.True(newerPublished);
        Assert.False(await olderCompleted);

        Assert.Same(newer, queue.Last());
        Assert.Same(newer, Assert.Single(queue)); // The overlay also enumerates this queue.
        Assert.Same(newer, Assert.Single(notified));
    }

    [Fact]
    public async System.Threading.Tasks.Task Superseded_icon_request_cannot_publish_after_newer_empty_click()
    {
        ItemQueue queue = new();
        List<ItemScan> notified = [];
        queue.ItemsEnqueued += scans => notified.AddRange(scans);
        TaskCompletionSource<LatestIconScanScheduler.Request> olderScheduled = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        TaskCompletionSource<LatestIconScanScheduler.Request> newerScheduled = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        using ManualResetEventSlim releaseOlder = new();
        using LatestIconScanScheduler scheduler = new(
            0,
            request =>
            {
                if (olderScheduled.TrySetResult(request))
                {
                    // Keep the older scan in flight while the newer click arrives.
                    releaseOlder.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                    return;
                }

                newerScheduled.TrySetResult(request);
            },
            () => { }
        );

        scheduler.Submit(new KeyUpEventArgs(0, Device.Mouse, RatEye.Vector2.Zero));
        LatestIconScanScheduler.Request olderRequest = await olderScheduled.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );
        scheduler.Submit(new KeyUpEventArgs(0, Device.Mouse, RatEye.Vector2.Zero));
        releaseOlder.Set();
        // The newer click finds nothing, so it never publishes or advances the input order.
        LatestIconScanScheduler.Request newerRequest = await newerScheduled.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken
        );

        Assert.True(newerRequest.IsCurrent);
        Assert.False(queue.TryPublishIconScan(olderRequest, new TestItemScan(long.MaxValue)));
        Assert.Empty(queue);
        Assert.Empty(notified);
    }

    [Fact]
    public void Newer_miss_does_not_block_older_success_and_same_input_can_publish_a_screen_batch()
    {
        ItemQueue queue = new();
        TestItemScan first = new(long.MaxValue);
        TestItemScan second = new(long.MaxValue);
        TestItemScan third = new(long.MaxValue);

        Assert.False(queue.TryEnqueueScans(2, []));
        Assert.True(queue.TryEnqueueScans(1, [first]));
        Assert.True(queue.TryEnqueueScans(1, [second, third]));
        Assert.Equal([first, second, third], queue.ToArray());
    }

    [Fact]
    public void Expiration_and_unordered_items_do_not_reset_the_latest_successful_input()
    {
        ItemQueue queue = new();
        TestItemScan latest = new(long.MaxValue - 1);
        TestItemScan manual = new(long.MaxValue);
        Assert.True(queue.TryEnqueueScans(2, [latest]));
        queue.Enqueue(manual);

        Assert.True(queue.PruneExpired(long.MaxValue - 1));
        Assert.False(queue.TryEnqueueScans(1, [new TestItemScan(long.MaxValue)]));
        Assert.Same(manual, Assert.Single(queue));
    }

    private sealed class TestItemScan : ItemScan
    {
        public TestItemScan(long expiresAt)
        {
            DissapearAt = expiresAt;
        }

        public override RatEye.Vector2 GetToolTipPosition() => RatEye.Vector2.Zero;
    }
}

public class RecentScansServiceTests
{
    [Fact]
    public void Queue_changes_are_recorded_without_a_page_component()
    {
        ItemQueue queue = new();
        using RecentScansService recentScans = new(
            queue,
            scan => ScanResultAdapter.Map(scan, questRemaining: 0, hideoutRemaining: 0, false)
        );
        int changed = 0;
        recentScans.Changed += (_, _) => changed++;

        queue.Enqueue(new DefaultItemScan(CreateItem("seed"), isSeed: true));
        queue.Enqueue(new DefaultItemScan(CreateItem("scanned")));

        ScanResultViewModel result = Assert.Single(recentScans.Items);
        Assert.Equal("scanned", result.Item.Id);
        Assert.True(result.IsHistoricalResult);
        Assert.NotNull(result.ScannedAt);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void Recent_scans_are_capped_at_five_and_duplicates_move_to_the_front()
    {
        ItemQueue queue = new();
        using RecentScansService recentScans = new(
            queue,
            scan => ScanResultAdapter.Map(scan, questRemaining: 0, hideoutRemaining: 0, false)
        );

        for (int index = 0; index < 7; index++)
            queue.Enqueue(new DefaultItemScan(CreateItem($"item-{index}")));

        Assert.Equal(5, recentScans.Items.Count);
        Assert.Equal("item-6", recentScans.Items[0].Item.Id);
        Assert.Equal("item-2", recentScans.Items[^1].Item.Id);

        queue.Enqueue(new DefaultItemScan(CreateItem("item-3")));

        Assert.Equal(5, recentScans.Items.Count);
        Assert.Equal("item-3", recentScans.Items[0].Item.Id);
        Assert.Single(recentScans.Items, result => result.Item.Id == "item-3");
    }

    private static Item CreateItem(string id) =>
        new()
        {
            Id = id,
            Name = id,
            ShortName = id,
            Width = 1,
            Height = 1,
        };
}

public class SimpleConfigTests
{
    [Fact]
    public void Config_round_trips_values_larger_than_the_initial_native_buffer()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"RatScanner-{Guid.NewGuid():N}.cfg");
        try
        {
            SimpleConfig config = new(path, "Test");
            string expected = new('x', 4_096);

            config.WriteString("LongValue", expected);

            Assert.Equal(expected, config.ReadString("LongValue", string.Empty));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }
}

public class TarkovDevApiTests
{
    [Fact]
    public async System.Threading.Tasks.Task FetchCrafts_returns_projected_domain_models()
    {
        Craft[] crafts = await TarkovDevAPI.FetchCraftsAsync(GameMode.Regular);
        // Network may be flaky in CI; when data is returned it must be projected.
        if (crafts.Length == 0)
            return;

        Assert.All(crafts, c => Assert.False(string.IsNullOrWhiteSpace(c.Id)));
        Assert.Contains(crafts, c => !string.IsNullOrWhiteSpace(c.ProductItemId));
    }

    [Fact]
    public async System.Threading.Tasks.Task FetchBarters_returns_projected_domain_models()
    {
        Barter[] barters = await TarkovDevAPI.FetchBartersAsync(GameMode.Regular);
        if (barters.Length == 0)
            return;

        Assert.All(barters, b => Assert.False(string.IsNullOrWhiteSpace(b.Id)));
        Assert.Contains(barters, b => !string.IsNullOrWhiteSpace(b.OfferedItemId));
    }

    [Theory]
    [InlineData("Gun", "Weapon")]
    [InlineData("gun", "Weapon")]
    [InlineData("Ammo", "Ammunition")]
    [InlineData("meds", "Medical item")]
    public void ItemTypeLabel_tolerates_json_and_legacy_casing(string raw, string expected) =>
        Assert.Equal(expected, ItemTypeLabel.Format(raw));
}

public class GitHubUpdateServiceTests
{
    [Theory]
    // This project uses its own 4.x line and full SemVer precedence.
    [InlineData("4.0.0", "v4.0.1", true)]
    [InlineData("4.0.0+build.1", "4.0.0+build.2", false)]
    [InlineData("4.1.0-beta.1", "4.0.9", false)]
    [InlineData("4.0.0", "4.0.1-beta.1", false)]
    [InlineData("4.0.1-alpha.1", "4.0.1-beta.1", true)]
    [InlineData("4.0.1-beta", "4.0.1-beta.1", true)]
    [InlineData("4.0.1-beta.1", "4.0.1-beta.2", true)]
    [InlineData("4.0.1-beta.2", "4.0.1-beta.11", true)]
    [InlineData("4.0.1-alpha.999999999999999999999", "4.0.1-alpha.1000000000000000000000", true)]
    [InlineData("4.0.1-ALPHA", "4.0.1-alpha", true)]
    [InlineData("4.0.1-beta.11", "4.0.1-rc.1", true)]
    [InlineData("4.0.1-rc.1", "4.0.1", true)]
    [InlineData("4.0.1-beta.2", "4.0.1-beta.1", false)]
    [InlineData("4.0.1-beta.1", "4.0.2-beta.1", true)]
    [InlineData("4.0.1", "4.0.2-beta.1", false)]
    [InlineData("unknown", "4.0.1", false)]
    // Upstream-style 3.x would always be older than a 4.x fork install (and vice versa).
    [InlineData("4.0.0", "v3.9.3", false)]
    [InlineData("3.9.3", "v4.0.0", true)]
    public void IsNewerVersion_handles_release_tag_formats(string current, string available, bool expected) =>
        Assert.Equal(expected, GitHubUpdateService.IsNewerVersion(current, available));

    [Fact]
    public void TryParseVersion_preserves_three_component_system_version_shape()
    {
        bool parsed = GitHubUpdateService.TryParseVersion("v4.0.1-beta.1", out Version version);

        Assert.True(parsed);
        Assert.Equal(new Version(4, 0, 1), version);
        Assert.Equal(-1, version.Revision);
    }

    [Fact]
    public void SelectUpdateRelease_keeps_stable_installs_on_the_latest_stable_channel()
    {
        string json = ReleaseListJson(
            ReleaseJson("v4.0.2-beta.1", prerelease: true),
            ReleaseJson("v4.0.1", prerelease: false)
        );

        GitHubUpdateService.LatestRelease release = GitHubUpdateService.SelectUpdateRelease(
            json,
            "4.0.0",
            includePrereleases: false
        );

        Assert.NotNull(release);
        Assert.Equal("4.0.1", release.Version);
    }

    [Fact]
    public void SelectUpdateRelease_allows_opted_in_prerelease_installs_to_advance()
    {
        string json = ReleaseListJson(
            ReleaseJson("v4.0.1-beta.3", prerelease: true),
            ReleaseJson("v4.0.1-beta.2", prerelease: true),
            ReleaseJson("v4.0.0", prerelease: false)
        );

        GitHubUpdateService.LatestRelease release = GitHubUpdateService.SelectUpdateRelease(
            json,
            "4.0.1-beta.1",
            includePrereleases: true
        );

        Assert.NotNull(release);
        Assert.Equal("4.0.1-beta.3", release.Version);
    }

    [Fact]
    public void SelectUpdateRelease_promotes_prerelease_installs_to_matching_stable()
    {
        string json = ReleaseListJson(
            ReleaseJson("v4.0.1", prerelease: false),
            ReleaseJson("v4.0.1-rc.1", prerelease: true)
        );

        GitHubUpdateService.LatestRelease release = GitHubUpdateService.SelectUpdateRelease(
            json,
            "4.0.1-beta.2",
            includePrereleases: true
        );

        Assert.NotNull(release);
        Assert.Equal("4.0.1", release.Version);
    }

    [Fact]
    public void SelectUpdateRelease_ignores_drafts_and_untrusted_or_missing_assets()
    {
        string json = ReleaseListJson(
            ReleaseJson("v4.0.1-beta.4", prerelease: true, draft: true),
            ReleaseJson("v4.0.1-beta.3", prerelease: true, assetUrl: "https://evil.example/RatScanner.zip"),
            ReleaseJson("v4.0.1-beta.2", prerelease: true)
        );

        GitHubUpdateService.LatestRelease release = GitHubUpdateService.SelectUpdateRelease(
            json,
            "4.0.1-beta.1",
            includePrereleases: true
        );

        Assert.NotNull(release);
        Assert.Equal("4.0.1-beta.2", release.Version);
    }

    private static string ReleaseListJson(params string[] releases) => "[" + string.Join(",", releases) + "]";

    private static string ReleaseJson(string tag, bool prerelease, bool draft = false, string assetUrl = null)
    {
        assetUrl ??= $"https://github.com/tarkovtracker-org/RatScanner/releases/download/{tag}/RatScanner.zip";
        return $$"""
            {
              "tag_name": "{{tag}}",
              "html_url": "https://github.com/tarkovtracker-org/RatScanner/releases/tag/{{tag}}",
              "draft": {{draft.ToString().ToLowerInvariant()}},
              "prerelease": {{prerelease.ToString().ToLowerInvariant()}},
              "assets": [
                {
                  "name": "RatScanner.zip",
                  "browser_download_url": "{{assetUrl}}"
                }
              ]
            }
            """;
    }

    [Theory]
    [InlineData("https://github.com/tarkovtracker-org/RatScanner/releases/download/v4.0.0/RatScanner.zip", true)]
    [InlineData(
        "https://objects.githubusercontent.com/github-production-release-asset-2e65be/123/abc?X-Amz-Algorithm=AWS4-HMAC-SHA256",
        true
    )]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/123/abc", true)]
    [InlineData("http://github.com/tarkovtracker-org/RatScanner/releases/download/v4.0.0/RatScanner.zip", false)]
    [InlineData("https://evil.example/RatScanner.zip", false)]
    [InlineData("https://github.evil.com/tarkovtracker-org/RatScanner/RatScanner.zip", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("not-a-url", false)]
    public void IsAllowedReleaseAssetUrl_accepts_only_https_github_asset_hosts(string url, bool expected) =>
        Assert.Equal(expected, GitHubUpdateService.IsAllowedReleaseAssetUrl(url));
}

public class ItemExtensionTests
{
    [Fact]
    public void Task_requirements_count_find_and_hand_over_as_one_item_need()
    {
        Item item = new() { Id = "ofz" };
        UserProgress progress = new();
        IReadOnlyList<TaskObjective> objectives =
        [
            new TaskObjective
            {
                Id = "find",
                Type = "findItem",
                Count = 5,
                FoundInRaid = true,
                ItemIds = [item.Id],
            },
            new TaskObjective
            {
                Id = "give",
                Type = "giveItem",
                Count = 5,
                FoundInRaid = true,
                ItemIds = [item.Id],
            },
        ];

        RequirementBreakdown result = ItemExtensions.GetTaskRequirementBreakdown(
            item,
            objectives,
            progress,
            showNonFir: true
        );

        Assert.Equal(new RequirementBreakdown(Total: 5, FoundInRaid: 5, NonFoundInRaid: 0), result);
    }

    [Fact]
    public void Task_requirements_use_the_further_progress_of_a_find_and_hand_over_pair()
    {
        Item item = new() { Id = "ofz" };
        UserProgress progress = new()
        {
            TaskObjectives = [new Progress { Id = "find", Count = 4 }, new Progress { Id = "give", Count = 2 }],
        };
        IReadOnlyList<TaskObjective> objectives =
        [
            new TaskObjective
            {
                Id = "find",
                Type = "findItem",
                Count = 5,
                FoundInRaid = true,
                ItemIds = [item.Id],
            },
            new TaskObjective
            {
                Id = "give",
                Type = "giveItem",
                Count = 5,
                FoundInRaid = true,
                ItemIds = [item.Id],
            },
        ];

        RequirementBreakdown result = ItemExtensions.GetTaskRequirementBreakdown(
            item,
            objectives,
            progress,
            showNonFir: true
        );

        Assert.Equal(new RequirementBreakdown(Total: 1, FoundInRaid: 1, NonFoundInRaid: 0), result);
    }

    [Fact]
    public void Task_requirements_keep_distinct_hand_over_objectives_for_the_same_item()
    {
        Item item = new() { Id = "armor" };
        UserProgress progress = new();
        IReadOnlyList<TaskObjective> objectives =
        [
            new TaskObjective
            {
                Id = "low-durability",
                Type = "giveItem",
                Count = 1,
                ItemIds = [item.Id],
            },
            new TaskObjective
            {
                Id = "high-durability",
                Type = "giveItem",
                Count = 1,
                ItemIds = [item.Id],
            },
        ];

        RequirementBreakdown result = ItemExtensions.GetTaskRequirementBreakdown(
            item,
            objectives,
            progress,
            showNonFir: true
        );

        Assert.Equal(new RequirementBreakdown(Total: 2, FoundInRaid: 0, NonFoundInRaid: 2), result);
    }

    [Fact]
    public void PricePerSlot_handles_missing_dimensions()
    {
        Item item = new()
        {
            Avg24HPrice = 12_000,
            Width = 0,
            Height = 0,
        };

        Assert.Equal(12_000, item.GetAvg24hMarketPricePerSlot());
    }

    [Fact]
    public void GetWikiLink_prefers_api_link_and_falls_back_to_fandom()
    {
        Item withLink = new() { WikiLink = "https://tarkov.dev/item/foo", Name = "Foo" };
        Assert.Equal("https://tarkov.dev/item/foo", withLink.GetWikiLink());

        Item fallback = new() { Name = "Bolt-action rifle" };
        Assert.Equal("https://escapefromtarkov.fandom.com/wiki/Bolt-action_rifle", fallback.GetWikiLink());
    }

    [Fact]
    public void RatStash_mapping_preserves_template_matching_metadata()
    {
        Item source = new()
        {
            Id = "item",
            Name = "Item",
            ShortName = "I",
            Width = 2,
            Height = 3,
            BackgroundColor = "violet",
        };

        RatStash.Item mapped = RatScannerMain.ToRatStashItem(source);

        Assert.Equal(2, mapped.Width);
        Assert.Equal(3, mapped.Height);
        Assert.Equal(RatStash.TaxonomyColor.Violet, mapped.BackgroundColor);
    }

    [Fact]
    public void Scan_result_mapping_uses_the_scanned_items_metadata()
    {
        Item item = new()
        {
            Id = "historical-item",
            Name = "Historical Item",
            ShortName = "History",
            Avg24HPrice = 12_000,
            Width = 2,
            Height = 1,
            WikiLink = "https://example.test/historical-item",
        };
        DefaultItemScan scan = new(item);

        ScanResultViewModel result = ScanResultAdapter.Map(scan, questRemaining: 2, hideoutRemaining: 0, true);

        Assert.Equal(item.Id, result.Item.Id);
        Assert.Equal(item.WikiLink, result.Item.WikiUrl);
        Assert.Equal(2, result.Quests.Report.ActiveNow);
        Assert.Equal(RecommendationType.KeepForQuest, result.Recommendation.Type);
    }
}
