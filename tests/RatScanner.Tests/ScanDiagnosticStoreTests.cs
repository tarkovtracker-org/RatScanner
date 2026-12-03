#nullable enable

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RatEye.Diagnostics;
using RatScanner.Display;
using Xunit;

namespace RatScanner.Tests;

[Collection(RatConfigCollection.Name)]
public class ScanDiagnosticStoreTests
{
    [Fact]
    public void Export_without_a_recorded_scan_reports_no_bundle()
    {
        using ScanDiagnosticStore store = new();

        ScanDiagnosticExportResult result = store.Export();

        Assert.False(result.Succeeded);
        Assert.Null(result.Directory);
        Assert.Null(result.Error);
    }

    [Fact]
    public void One_session_export_keeps_replayable_hits_and_misses_with_their_timing_sequences()
    {
        WithDiagnosticDirectory(_ =>
        {
            using ScanDiagnosticStore store = new();
            RecordScan(store, 1, Color.Gray);
            Assert.True(store.StartSession());
            RecordScan(store, 2, Color.Blue);
            Assert.False(store.StartSession());
            RecordScan(store, 3, Color.Red, matched: false);
            store.StopSession();
            RecordScan(store, 4, Color.Green);

            ScanDiagnosticExportResult export = store.Export();
            JObject session = ReadSessionIndex(export);
            Assert.Equal(0, session.Value<int>("droppedCaptures"));
            Assert.True(File.Exists(Path.Combine(export.Directory!, "performance.json")));
            Assert.Collection(
                Assert.IsType<JArray>(session["captures"]),
                first => AssertCapture(export.Directory!, first, 2, Color.Blue, "fixture-item"),
                second => AssertCapture(export.Directory!, second, 3, Color.Red, null)
            );
            Assert.False(store.IsRecordingSession);

            ScanDiagnosticExportResult next = store.Export();
            Assert.True(next.Succeeded, next.Error?.ToString());
            Assert.False(File.Exists(Path.Combine(next.Directory!, "scan-session.json")));
            using Bitmap latest = new(Path.Combine(next.Directory!, "capture.png"));
            Assert.Equal(Color.Green.ToArgb(), latest.GetPixel(0, 0).ToArgb());
        });
    }

    [Theory]
    [InlineData(2, 1024)]
    [InlineData(50, 128)]
    public void Session_limits_drop_old_frames_and_report_the_number_omitted(int capacity, long bytes)
    {
        WithDiagnosticDirectory(_ =>
        {
            using ScanDiagnosticStore store = new(capacity, bytes);
            Assert.True(store.StartSession());
            RecordScan(store, 1, Color.Gray);
            RecordScan(store, 2, Color.Blue);
            RecordScan(store, 3, Color.Green);

            ScanDiagnosticExportResult export = store.Export();
            JObject session = ReadSessionIndex(export);
            Assert.Equal(1, export.DroppedCaptures);
            Assert.Equal(1, session.Value<int>("droppedCaptures"));
            Assert.Collection(
                Assert.IsType<JArray>(session["captures"]),
                first => AssertCapture(export.Directory!, first, 2, Color.Blue, "fixture-item"),
                second => AssertCapture(export.Directory!, second, 3, Color.Green, "fixture-item")
            );
        });
    }

    [Fact]
    public void An_empty_session_does_not_export_a_scan_from_before_it_started()
    {
        using ScanDiagnosticStore store = new();
        RecordScan(store, 1, Color.Gray);
        Assert.True(store.StartSession());

        ScanDiagnosticExportResult result = store.Export();

        Assert.False(result.Succeeded);
        Assert.Null(result.Directory);
        Assert.False(store.IsRecordingSession);
    }

    [Fact]
    public void A_failed_session_export_can_be_retried_with_the_same_captures()
    {
        WithDiagnosticDirectory(root =>
        {
            using ScanDiagnosticStore store = new();
            Assert.True(store.StartSession());
            RecordScan(store, 5, Color.Blue);
            Directory.CreateDirectory(root);
            string blockedPath = Path.Combine(root, "blocked");
            File.WriteAllText(blockedPath, "not a directory");
            RatConfig.Paths.Debug = blockedPath;

            ScanDiagnosticExportResult failed = store.Export();
            Assert.False(failed.Succeeded);
            Assert.Equal(ScanDiagnosticExportError.WriteFailed, failed.Error);
            Assert.False(store.IsRecordingSession);
            Assert.False(store.StartSession());

            RatConfig.Paths.Debug = root;
            ScanDiagnosticExportResult retry = store.Export();
            JToken frame = Assert.Single(Assert.IsType<JArray>(ReadSessionIndex(retry)["captures"]));
            AssertCapture(retry.Directory!, frame, 5, Color.Blue, "fixture-item");
            Assert.True(store.StartSession());
        });
    }

    [Fact]
    public void Export_writes_replayable_png_and_versioned_manifest_to_unique_directories()
    {
        string previousDebugPath = RatConfig.Paths.Debug;
        string root = Path.Combine(Path.GetTempPath(), "RatScanner-diagnostics-" + Guid.NewGuid().ToString("N"));
        RatConfig.Paths.Debug = root;

        try
        {
            using ScanDiagnosticStore store = new();
            using Bitmap capture = new(32, 24);
            RatEye.Config config = new()
            {
                ProcessingConfig = new RatEye.Config.Processing
                {
                    Scale = 1.25f,
                    UseCache = false,
                    InventoryConfig = new RatEye.Config.Processing.Inventory { OptimizeHighlighted = true },
                },
            };
            GameDisplayConfiguration display = GameDisplayConfiguration.Empty with
            {
                CaptureBounds = new Rectangle(100, 200, 32, 24),
                DisplayScale = 1.5,
            };
            store.Record(
                "inventory",
                capture,
                new RatEye.Vector2(100, 200),
                new RatEye.Vector2(16, 12),
                [new("item-id", "Fixture item", 0.95f), new(null, null, 0.25f)],
                new Dictionary<string, double> { ["inventory.grid_parse"] = 4.5 },
                config,
                display,
                "v4-test"
            );

            ScanDiagnosticExportResult result = store.Export();
            ScanDiagnosticExportResult repeatedResult = store.Export();

            Assert.True(result.Succeeded, result.Error?.ToString());
            Assert.NotNull(result.Directory);
            Assert.True(repeatedResult.Succeeded, repeatedResult.Error?.ToString());
            Assert.NotNull(repeatedResult.Directory);
            Assert.NotEqual(result.Directory, repeatedResult.Directory);
            Assert.True(File.Exists(Path.Combine(result.Directory, "capture.png")));
            string manifestPath = Path.Combine(result.Directory, "scan.ratdiag.json");
            Assert.True(File.Exists(manifestPath));
            string manifest = File.ReadAllText(manifestPath);
            var exportedManifest = JsonConvert.DeserializeObject<ScanReplayManifest>(manifest);
            Assert.NotNull(exportedManifest);
            JObject manifestJson = JObject.Parse(manifest);
            var observedJson = manifestJson["observed"] as JObject;
            var stageMillisecondsJson = observedJson?["stageMilliseconds"] as JObject;
            var contextJson = manifestJson["context"] as JObject;
            Assert.NotNull(observedJson);
            Assert.NotNull(stageMillisecondsJson);
            Assert.NotNull(contextJson);
            Assert.Equal(1, manifestJson.Value<int>("schemaVersion"));
            Assert.Equal("item-id", observedJson["itemIds"]?[0]?.Value<string>());
            Assert.Equal(4.5, stageMillisecondsJson.Value<double>("inventory.grid_parse"));
            Assert.Equal(100, contextJson.Value<int>("displayX"));
            Assert.Equal(200, contextJson.Value<int>("displayY"));
            Assert.Equal(32, contextJson.Value<int>("displayWidth"));
            Assert.Equal(24, contextJson.Value<int>("displayHeight"));
            Assert.Equal(1.5, contextJson.Value<double>("dpiScale"));
            Assert.Equal(new[] { "item-id", string.Empty }, exportedManifest.Observed.ItemIds);
            Assert.Equal(new[] { "Fixture item", string.Empty }, exportedManifest.Observed.ItemNames);
            Assert.Collection(
                exportedManifest.Observed.Confidences,
                confidence => Assert.Equal(0.95f, confidence, precision: 4),
                confidence => Assert.Equal(0.25f, confidence, precision: 4)
            );
        }
        finally
        {
            RatConfig.Paths.Debug = previousDebugPath;
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void WithDiagnosticDirectory(Action<string> test)
    {
        string previousDebugPath = RatConfig.Paths.Debug;
        string root = Path.Combine(Path.GetTempPath(), "RatScanner-diagnostics-" + Guid.NewGuid().ToString("N"));
        RatConfig.Paths.Debug = root;
        try
        {
            test(root);
        }
        finally
        {
            RatConfig.Paths.Debug = previousDebugPath;
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void RecordScan(ScanDiagnosticStore store, int sequence, Color color, bool matched = true)
    {
        using Bitmap capture = new(4, 4);
        capture.SetPixel(0, 0, color);
        store.Record(
            "inventory",
            capture,
            RatEye.Vector2.Zero,
            RatEye.Vector2.Zero,
            matched ? [new("fixture-item", "Test item", 0.95f)] : [],
            new Dictionary<string, double>(),
            new RatEye.Config(),
            GameDisplayConfiguration.Empty,
            "v4-test",
            sequence
        );
    }

    private static JObject ReadSessionIndex(ScanDiagnosticExportResult export)
    {
        Assert.True(export.Succeeded, export.Error?.ToString());
        Assert.NotNull(export.Directory);
        return JObject.Parse(File.ReadAllText(Path.Combine(export.Directory, "scan-session.json")));
    }

    private static void AssertCapture(string exportDirectory, JToken frame, int sequence, Color pixel, string? itemId)
    {
        Assert.Equal(sequence, frame.Value<long>("performanceSequence"));
        string manifestPath = Path.Combine(exportDirectory, frame.Value<string>("manifest")!);
        var manifest = JsonConvert.DeserializeObject<ScanReplayManifest>(File.ReadAllText(manifestPath));
        Assert.NotNull(manifest);
        Assert.Equal(itemId, System.Linq.Enumerable.SingleOrDefault(manifest.Observed.ItemIds));
        using Bitmap capture = new(Path.Combine(Path.GetDirectoryName(manifestPath)!, manifest.ImageFile));
        Assert.Equal(pixel.ToArgb(), capture.GetPixel(0, 0).ToArgb());
    }
}
