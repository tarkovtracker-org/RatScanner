#nullable enable

using System;
using System.Collections.Generic;
using RatScanner.Scan;
using Xunit;
using OverlayIndex = RatScanner.Pages.Overlay.Index;

namespace RatScanner.Tests;

public sealed class OverlayScanNotificationTests
{
    [Fact]
    public void A_delayed_notification_cannot_assign_its_timestamp_to_a_new_scan()
    {
        ItemScan first = new DefaultItemScan { PerfSequence = 1 };
        ItemScan second = new DefaultItemScan { PerfSequence = 2 };
        ItemScan latest = first;
        double now = 10;
        List<(ItemScan? Scan, double NotifiedAtMs)> notifications = [];

        Action Capture() =>
            OverlayIndex.CaptureScanNotification(() => latest, () => now, (scan, at) => notifications.Add((scan, at)));

        Action olderCallback = Capture();
        latest = second;
        now = 25;
        Action newerCallback = Capture();

        // The renderer can process both notifications after the latest item has changed.
        now = 100;
        olderCallback();
        newerCallback();

        Assert.Collection(
            notifications,
            obsolete => Assert.Null(obsolete.Scan),
            current =>
            {
                Assert.Same(second, current.Scan);
                Assert.Equal(25, current.NotifiedAtMs);
            }
        );
    }
}
