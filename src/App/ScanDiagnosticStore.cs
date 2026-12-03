using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using RatEye.Diagnostics;
using RatScanner.Diagnostics;
using RatScanner.Display;

namespace RatScanner;

internal readonly record struct ScanDiagnosticDetection(string? ItemId, string? ItemName, float Confidence);

internal enum ScanDiagnosticExportError
{
    Unavailable,
    InProgress,
    WriteFailed,
}

internal readonly record struct ScanDiagnosticExportResult(
    bool Succeeded,
    string? Directory,
    ScanDiagnosticExportError? Error,
    int DroppedCaptures = 0
);

internal sealed class ScanDiagnosticStore : IDisposable
{
    internal const int SessionCapacity = 50;
    internal const long SessionByteLimit = 256L * 1024 * 1024;

    private readonly object _sync = new();
    private readonly Queue<CaptureEntry> _session = new();
    private readonly int _sessionCapacity;
    private readonly long _sessionByteLimit;
    private CaptureEntry? _latest;
    private DateTime? _sessionStartedAtUtc;
    private long _sessionBytes;
    private int _droppedCaptures;
    private bool _collecting;
    private bool _exporting;
    private bool _disposed;

    internal ScanDiagnosticStore(int sessionCapacity = SessionCapacity, long sessionByteLimit = SessionByteLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sessionCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sessionByteLimit);
        _sessionCapacity = sessionCapacity;
        _sessionByteLimit = sessionByteLimit;
    }

    internal bool IsRecordingSession
    {
        get
        {
            lock (_sync)
                return _collecting;
        }
    }

    internal bool StartSession()
    {
        lock (_sync)
        {
            if (_disposed || _collecting || _exporting || _session.Count != 0)
                return false;

            ClearSession();
            _sessionStartedAtUtc = DateTime.UtcNow;
            _collecting = true;
            return true;
        }
    }

    internal void StopSession()
    {
        lock (_sync)
            _collecting = false;
    }

    internal void Record(
        string scanType,
        Bitmap capture,
        RatEye.Vector2 capturePosition,
        RatEye.Vector2? cursorPosition,
        IReadOnlyCollection<ScanDiagnosticDetection> detections,
        IReadOnlyDictionary<string, double> stageMilliseconds,
        RatEye.Config ratEyeConfig,
        GameDisplayConfiguration display,
        string applicationVersion,
        long? performanceSequence = null
    )
    {
        ArgumentNullException.ThrowIfNull(capture);

        DateTime capturedAtUtc = DateTime.UtcNow;
        string captureId = $"ratscanner-{capturedAtUtc:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}";
        Rectangle displayBounds = display.CaptureBounds;
        ScanReplayManifest manifest = new()
        {
            Id = captureId,
            ScanType = scanType,
            ImageFile = "capture.png",
            Configuration = new ScanReplayConfiguration
            {
                Scale = ratEyeConfig.ProcessingConfig.Scale,
                Language = ratEyeConfig.ProcessingConfig.Language.ToString(),
                OptimizeHighlighted = ratEyeConfig.ProcessingConfig.InventoryConfig.OptimizeHighlighted,
                UseStaticIcons = ratEyeConfig.ProcessingConfig.IconConfig.UseStaticIcons,
                ScanRotatedIcons = ratEyeConfig.ProcessingConfig.IconConfig.ScanRotatedIcons,
                MarkerThreshold = ratEyeConfig.ProcessingConfig.InspectionConfig.MarkerThreshold,
                MinItemConfidence = ratEyeConfig.ProcessingConfig.InspectionConfig.MinItemConfidence,
            },
            Context = new ScanReplayContext
            {
                CapturedAtUtc = capturedAtUtc,
                ApplicationVersion = applicationVersion,
                CaptureX = capturePosition.X,
                CaptureY = capturePosition.Y,
                CaptureWidth = capture.Width,
                CaptureHeight = capture.Height,
                DisplayX = displayBounds.X,
                DisplayY = displayBounds.Y,
                DisplayWidth = displayBounds.Width,
                DisplayHeight = displayBounds.Height,
                DpiScale = (float)display.DisplayScale,
                CursorX = cursorPosition?.X,
                CursorY = cursorPosition?.Y,
            },
            Observed = new ScanReplayObservedResult
            {
                ItemIds = detections.Select(detection => detection.ItemId ?? string.Empty).ToList(),
                ItemNames = detections.Select(detection => detection.ItemName ?? string.Empty).ToList(),
                Confidences = detections.Select(detection => detection.Confidence).ToList(),
                StageMilliseconds = new Dictionary<string, double>(stageMilliseconds),
            },
        };
        CaptureEntry entry = new(new Bitmap(capture), manifest, performanceSequence);
        lock (_sync)
        {
            if (_disposed)
                entry.Release();
            ObjectDisposedException.ThrowIf(_disposed, this);
            _latest?.Release();
            _latest = entry;
            if (_collecting)
                Remember(entry);
        }
    }

    private void Remember(CaptureEntry entry)
    {
        if (entry.Bytes > _sessionByteLimit)
        {
            _droppedCaptures++;
            return;
        }

        _session.Enqueue(entry);
        entry.Retain();
        _sessionBytes += entry.Bytes;
        while (_session.Count > _sessionCapacity || _sessionBytes > _sessionByteLimit)
        {
            CaptureEntry oldest = _session.Dequeue();
            _sessionBytes -= oldest.Bytes;
            oldest.Release();
            _droppedCaptures++;
        }
    }

    internal ScanDiagnosticExportResult Export()
    {
        CaptureEntry[] captures;
        DateTime? startedAtUtc;
        int droppedCaptures;
        lock (_sync)
        {
            if (_disposed)
                return new(false, null, ScanDiagnosticExportError.Unavailable);
            if (_exporting)
                return new(false, null, ScanDiagnosticExportError.InProgress);

            startedAtUtc = _sessionStartedAtUtc;
            droppedCaptures = _droppedCaptures;
            _collecting = false;
            if (startedAtUtc.HasValue)
                captures = _session.ToArray();
            else
                captures = _latest is null ? [] : [_latest];
            if (captures.Length == 0)
            {
                ClearSession();
                return new(false, null, null);
            }

            _exporting = true;
            foreach (CaptureEntry entry in captures)
                entry.Retain();
        }

        bool succeeded = false;
        string? stagingDirectory = null;
        try
        {
            string directory = Path.Combine(
                RatConfig.Paths.Debug,
                "ScanDiagnostics",
                $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}"
            );
            stagingDirectory = directory + ".partial";
            Directory.CreateDirectory(stagingDirectory);
            // Snapshot the timings before encoding any capture files.
            try
            {
                PerfReportBuilder.WriteTo(stagingDirectory, PerfReportBuilder.Build());
            }
            catch (Exception exception)
            {
                // The capture is the primary artifact; never fail an export because
                // the performance report could not be produced.
                Logger.LogWarning(
                    "Unable to write the performance report into the scan diagnostics export.",
                    exception
                );
            }

            JsonSerializerSettings serializerSettings = new()
            {
                ContractResolver = new CamelCasePropertyNamesContractResolver(),
                Formatting = Formatting.Indented,
            };
            var index = new List<ExportedCapture>(captures.Length);
            for (int i = 0; i < captures.Length; i++)
            {
                CaptureEntry entry = captures[i];
                // Keep the latest scan available at the original location for existing replays.
                string relativePath =
                    i == captures.Length - 1 ? "scan.ratdiag.json" : $"scans/{i + 1:000}/scan.ratdiag.json";
                string manifestPath = Path.Combine(stagingDirectory, relativePath);
                string captureDirectory = Path.GetDirectoryName(manifestPath)!;
                Directory.CreateDirectory(captureDirectory);
                entry.Image.Save(Path.Combine(captureDirectory, entry.Manifest.ImageFile), ImageFormat.Png);
                File.WriteAllText(manifestPath, JsonConvert.SerializeObject(entry.Manifest, serializerSettings));
                index.Add(new(entry.Manifest.Id, relativePath, entry.PerformanceSequence));
            }
            if (startedAtUtc.HasValue)
                File.WriteAllText(
                    Path.Combine(stagingDirectory, "scan-session.json"),
                    JsonConvert.SerializeObject(
                        new
                        {
                            schemaVersion = 1,
                            startedAtUtc,
                            droppedCaptures,
                            captures = index,
                        },
                        serializerSettings
                    )
                );

            Directory.Move(stagingDirectory, directory);
            succeeded = true;
            return new(true, directory, null, droppedCaptures);
        }
        catch (Exception exception)
        {
            Logger.LogWarning("Unable to export scan diagnostics.", exception);
            if (stagingDirectory is not null)
            {
                try
                {
                    if (Directory.Exists(stagingDirectory))
                        Directory.Delete(stagingDirectory, recursive: true);
                }
                catch (Exception cleanupException)
                {
                    Logger.LogWarning("Unable to remove an incomplete scan diagnostics export.", cleanupException);
                }
            }
            return new(false, null, ScanDiagnosticExportError.WriteFailed);
        }
        finally
        {
            lock (_sync)
            {
                if (succeeded && startedAtUtc.HasValue)
                    ClearSession();
                foreach (CaptureEntry entry in captures)
                    entry.Release();
                _exporting = false;
            }
        }
    }

    private void ClearSession()
    {
        while (_session.TryDequeue(out CaptureEntry? entry))
            entry.Release();
        _sessionBytes = 0;
        _sessionStartedAtUtc = null;
        _droppedCaptures = 0;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            ClearSession();
            _latest?.Release();
            _latest = null;
            _collecting = false;
            _disposed = true;
        }
    }

    private sealed record ExportedCapture(string Id, string Manifest, long? PerformanceSequence);

    // Queue, latest scan, and an in-flight export can share one bitmap. References are owned
    // under the store lock so exporting does not block scans while PNG files are written.
    private sealed class CaptureEntry(Bitmap image, ScanReplayManifest manifest, long? performanceSequence)
    {
        private int _references = 1;

        internal Bitmap Image { get; } = image;
        internal ScanReplayManifest Manifest { get; } = manifest;
        internal long? PerformanceSequence { get; } = performanceSequence;
        internal long Bytes { get; } = (long)image.Width * image.Height * 4;

        internal void Retain() => _references++;

        internal void Release()
        {
            if (--_references == 0)
                Image.Dispose();
        }
    }
}
