using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using RatEye;
using RatScanner.Diagnostics;
using RatScanner.Display;
using RatScanner.Runtime;
using RatScanner.Scan;
using RatStash;
using GameMode = RatScanner.TarkovDev.GameMode;
using MessageBox = System.Windows.MessageBox;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Size = System.Drawing.Size;
using TarkovItem = RatScanner.TarkovDev.Item;
using Timer = System.Threading.Timer;

namespace RatScanner;

internal readonly record struct TrackerConfigurationHandle(long Generation);

public sealed class RatScannerMain
    : INotifyPropertyChanged,
        IDisposable,
        IScanOrchestrator,
        ITrackerService,
        IHotkeyRegistrar
{
    private static readonly object InstanceLock = new();
    private static RatScannerMain _instance = null!;
    private static bool _shutdownStarted;

    internal static RatScannerMain Instance
    {
        get
        {
            lock (InstanceLock)
            {
                ObjectDisposedException.ThrowIf(_shutdownStarted, typeof(RatScannerMain));
                return _instance ??= new RatScannerMain();
            }
        }
    }

    internal static void DisposeInstance()
    {
        RatScannerMain? instance;
        lock (InstanceLock)
        {
            _shutdownStarted = true;
            instance = _instance;
            _instance = null!;
        }
        instance?.Dispose();
    }

    internal readonly HotkeyManager HotkeyManager;

    private Timer? _tarkovTrackerDBRefreshTimer;
    private Timer? _scanRefreshTimer;
    private readonly object _scanRefreshTimerLock = new();
    private readonly object _tarkovTrackerTimerLock = new();
    private readonly object _disposeLock = new();
    private readonly object _trackerConfigurationLock = new();
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private readonly ScanDiagnosticStore _scanDiagnostics = new();
    private readonly ScanWarmupGate _scanWarmupGate = new();
    private int _trackerRefreshInProgress;
    private bool _ratEyeReady;
    private bool _runtimeInitialized;
    private bool _disposed;

    /// <summary>
    /// Lock for name scanning
    /// </summary>
    /// <remarks>
    /// Lock order: 0
    /// </remarks>
    internal static object NameScanLock = new();

    /// <summary>
    /// Lock for icon scanning
    /// </summary>
    /// <remarks>
    /// Lock order: 1
    /// </remarks>
    internal static object IconScanLock = new();

    /// <summary>
    /// Cap the scan rate per scan kind, so hotkey spam cannot drive the OCR pipeline
    /// and the overlay compositor at unbounded rate. Name and icon scans are throttled
    /// separately: name scans run on every left click, and a shared window let any
    /// click silently swallow the Shift+click icon scan that followed it.
    /// NameScanScreen is exempt: it is opt-in and already debounced by the 500 ms
    /// auto-scan click window.
    /// </summary>
    private readonly ScanThrottle _nameScanThrottle = new(RatConfig.NameScan.CooldownMs);

    private readonly LatestIconScanScheduler _iconScans;

    private readonly RebuildCoordinator _rebuildCoordinator;
    private readonly EngineLifecycleGate<RatEyeEngine> _engineLifecycle = new();

    public TarkovTrackerDB TarkovTrackerDB { get; set; } = null!;

    internal RatEyeEngine RatEyeEngine = null!;

    /// <summary>
    /// <see cref="ItemDatabaseSignature"/> of the items the published engine was built
    /// from; null while it was built without items. Guarded by the scan locks.
    /// </summary>
    private long? _publishedItemSignature;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal ItemQueue ItemScans = new();

    ItemQueue IScanOrchestrator.ItemScans => ItemScans;

    TrackerStateSnapshot ITrackerService.State => TarkovTrackerDB.GetSnapshot();

    private RatScannerMain()
    {
        // This constructor is resolved after the main window's first paint, when the
        // deferred passive overlay asks for MenuVM. Cache parsing remains synchronous
        // but is no longer part of time-to-first-frame; RatEye setup then runs on a
        // worker thread so the dispatcher stays responsive.
        PerfTrace startup = PerfTraceStore.Startup;
        using PerfTrace.PerfScope constructorScope = startup.Measure("startup.ratscanner_main_ctor");

        _instance = this;
        _iconScans = new(
            RatConfig.NameScan.CooldownMs,
            IconScan,
            () => PerfTraceStore.Increment("scan.icon_pending_replaced"),
            requestChanged: ItemScans.InvalidateIconTooltips
        );
        _rebuildCoordinator = new RebuildCoordinator(RebuildEngineCoreAsync);
        _scanRefreshTimer = new Timer(RefreshOverlay, null, Timeout.Infinite, Timeout.Infinite);
        ItemScans.Changed += OnItemScansChanged;

        Logger.LogInfo("----- " + RatConfig.FullVersionLabel + " -----");
        _ = CheckForUpdatesAsync();

        Logger.LogInfo(
            $"Screen Info: {RatConfig.ScreenWidth}x{RatConfig.ScreenHeight} at {RatConfig.ScreenScale * 100}%"
        );

        Logger.LogInfo("Initializing TarkovDev API...");

        // Try to load from offline cache first for faster startup. Start the network
        // refresh only after RatEye is listening for cache updates below.
        bool cacheRefreshNeeded;
        using (startup.Measure("startup.offline_cache_load"))
        {
            if (TarkovDevAPI.TryInitializeCacheFromOffline())
            {
                if (TarkovDevAPI.AnyCacheExpired())
                {
                    Logger.LogInfo("Offline cache loaded but stale, refreshing in background...");
                    cacheRefreshNeeded = true;
                }
                else
                {
                    Logger.LogInfo("Offline cache loaded and fresh, skipping background refresh.");
                    cacheRefreshNeeded = false;
                }
            }
            else
            {
                // No offline cache available, wait for network requests
                Logger.LogWarning("No complete offline cache available, fetching from network...");
                cacheRefreshNeeded = true;
            }
        }

        using (startup.Measure("startup.seed_initial_item"))
            SeedInitialItem();

        Logger.LogInfo("Initializing tarkov tracker database");
        using (startup.Measure("startup.tracker_db"))
        {
            TarkovTrackerDB = new TarkovTrackerDB();
            // Configure synchronously so the UI's first render sees Untested (token
            // present) or NotConfigured (no token) instead of the constructor default
            // NotConfigured — preventing a false "not connected" banner flash before
            // InitializeRuntimeAsync validates the key ~1s later.
            ConfigureActiveTracker(RatConfig.GameMode);
        }

        Logger.LogInfo("Initializing hotkey manager...");
        using (startup.Measure("startup.hotkey_manager"))
        {
            HotkeyManager = new HotkeyManager(this);
            HotkeyManager.UnregisterHotkeys();
        }

        Logger.LogInfo("UI Ready!");

        TarkovDevAPI.ItemsCacheUpdated += OnItemsCacheUpdated;
        _ = InitializeRatEyeAsync(cacheRefreshNeeded, _lifetimeCancellation.Token);
    }

    private async Task InitializeRatEyeAsync(bool cacheRefreshNeeded, CancellationToken cancellationToken)
    {
        try
        {
            // Give WPF/WebView2 one frame to present the shell before loading OCR
            // native libraries and building the item database. The engine remains
            // unavailable until the replacement is published atomically by SetupRatEye.
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(
                static () => { },
                System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                cancellationToken
            );

            cancellationToken.ThrowIfCancellationRequested();
            Logger.LogInfo("Initializing RatEye...");
            await Task.Run(SetupRatEye, cancellationToken).ConfigureAwait(false);

            if (cacheRefreshNeeded)
                _ = RefreshApiCacheAsync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_disposed) { }
        catch (Exception exception)
        {
            Logger.LogWarning("RatEye initialization failed; scanning will remain unavailable.", exception);
            if (cacheRefreshNeeded)
                _ = RefreshApiCacheAsync();
        }
        finally
        {
            // Tracker progress and timers are independent of OCR. HotkeyManager gates
            // its live registrations until SetupRatEye publishes engine readiness.
            _ = InitializeRuntimeAsync(cancellationToken);
        }
    }

    private static async Task RefreshApiCacheAsync()
    {
        try
        {
            await TarkovDevAPI.InitializeCache().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // API initialization is a degraded mode: cached data can still be used and
            // later requests will retry after their backoff period.
            Logger.LogWarning("Unable to initialize the tarkov.dev cache.", e);
        }
    }

    private async Task InitializeRuntimeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(1000, cancellationToken);

            // Install periodic refresh independently of the initial activation.
            // A settings change can supersede/cancel that request, but must not leave
            // the session without future tracker refreshes.
            cancellationToken.ThrowIfCancellationRequested();
            Logger.LogInfo("Setting up timer routines...");
            lock (_tarkovTrackerTimerLock)
            {
                if (!_disposed && !_runtimeInitialized)
                {
                    _tarkovTrackerDBRefreshTimer = new Timer(
                        RefreshTarkovTrackerDB,
                        null,
                        RatConfig.Tracking.TarkovTracker.RefreshTime,
                        Timeout.Infinite
                    );
                }
            }

            Logger.LogInfo("Loading TarkovTracker data...");
            await ActivateTrackerModeAsync(RatConfig.GameMode, cancellationToken);
            Logger.LogInfo("Runtime services initialized.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception e)
        {
            Logger.LogWarning("Runtime initialization failed; RatScanner will continue in degraded mode.", e);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested && !_disposed)
            {
                // Tracker/network failures must not gate local scanning.
                _runtimeInitialized = true;
                UpdateHotkeyReadiness();
                Logger.LogInfo(_ratEyeReady ? "Ready!" : "Runtime ready; scanner engine unavailable.");
            }
        }
    }

    private static async Task CheckForUpdatesAsync()
    {
        Logger.LogInfo("Checking the maintained fork for updates...");
        GitHubUpdateService.LatestRelease? release = await GitHubUpdateService
            .TryGetLatestReleaseAsync()
            .ConfigureAwait(false);
        if (release == null || !GitHubUpdateService.IsNewerVersion(RatConfig.Version, release.Version))
            return;
        Logger.LogInfo("A new version is available: " + release.Version);

        string message = "Version " + release.Version + " is available!\n";
        message += "You are using: " + RatConfig.FullVersionLabel + "\n\n";
        message += "Do you want to install it now?";
        MessageBoxResult result = await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            MessageBox.Show(
                message,
                Constants.Branding.Name + " update",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information
            )
        );
        if (result != MessageBoxResult.Yes)
            return;

        bool started = await Task.Run(() => GitHubUpdateService.TryApplyUpdate(release)).ConfigureAwait(false);
        if (started)
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                System.Windows.Application.Current.Shutdown()
            );
    }

    internal TrackerConfigurationHandle ConfigureActiveTracker(GameMode mode)
    {
        lock (_trackerConfigurationLock)
        {
            (string token, string endpoint) = GetActiveTrackerConfiguration(mode);
            long generation = TarkovTrackerDB.Configure(token, endpoint, mode);
            return new TrackerConfigurationHandle(generation);
        }
    }

    internal async Task ActivateTrackerModeAsync(GameMode mode, CancellationToken cancellationToken = default)
    {
        ConfigureActiveTracker(mode);
        if (string.IsNullOrWhiteSpace(TarkovTrackerDB.Token))
        {
            OnPropertyChanged(nameof(TarkovTrackerDB));
            return;
        }

        await TarkovTrackerDB.InitAsync(cancellationToken).ConfigureAwait(false);
        OnPropertyChanged(nameof(TarkovTrackerDB));
    }

    internal Task<TrackerValidationResult> ValidateTarkovTrackerOrgKeyAsync(
        GameMode mode,
        string token,
        CancellationToken cancellationToken = default
    ) =>
        TarkovTrackerDB.ValidateCandidateAsync(
            token,
            RatConfig.Tracking.TarkovTracker.OrgEndpoint,
            mode,
            cancellationToken
        );

    Task ITrackerService.ActivateModeAsync(GameMode mode, CancellationToken cancellationToken) =>
        ActivateTrackerModeAsync(mode, cancellationToken);

    Task<TrackerValidationResult> ITrackerService.ValidateOrgKeyAsync(
        GameMode mode,
        string token,
        CancellationToken cancellationToken
    ) => ValidateTarkovTrackerOrgKeyAsync(mode, token, cancellationToken);

    private static (string Token, string Endpoint) GetActiveTrackerConfiguration(GameMode mode) =>
        (RatConfig.Tracking.TarkovTracker.TokenForMode(mode), RatConfig.Tracking.TarkovTracker.OrgEndpoint);

    internal void SetupRatEye()
    {
        double startedAtMs = PerfTrace.MonotonicMs();
        bool hasItems = false;
        long? itemSignature = null;
        RatEyeEngine? published = null;
        bool wasPublished = _engineLifecycle.BuildAndPublish(
            () =>
            {
                Config.LogDebug = RatConfig.LogDebug;
                // Live scans export their captures on demand. Intermediate PNGs would write to disk
                // during the scan even when the debug setting is only needed for text and timings.
                Config.LogDebugImages = false;
                Config.Path.LogFile = "RatEyeLog.txt";
                Config.Path.TesseractLibSearchPath = AppDomain.CurrentDomain.BaseDirectory;
                Database database = RatStashDatabaseFromTarkovDev(out hasItems, out itemSignature);
                return new RatEyeEngine(GetRatEyeConfig(), database);
            },
            replacement =>
            {
                RatEyeEngine? previous = null;
                lock (NameScanLock)
                {
                    lock (IconScanLock)
                    {
                        if (RatEyeEngine is not null)
                            previous = RatEyeEngine;
                        RatEyeEngine = replacement;
                        _ratEyeReady = hasItems;
                        _publishedItemSignature = itemSignature;
                        published = replacement;
                    }
                }

                return previous;
            }
        );

        if (!wasPublished)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return;
        }

        double elapsedMs = PerfTrace.MonotonicMs() - startedAtMs;
        PerfTraceStore.Increment("engine.rebuild_total");
        PerfTraceStore.SetGauge("engine.last_rebuild_ms", (long)elapsedMs);
        // Attributed to whichever trace is open: the startup timeline during boot, or
        // the in-flight scan when a viewport change forces a mid-scan rebuild.
        PerfTraceStore.RecordScanStage(PerfTraceStore.CurrentScanSequence, "engine.rebuild", elapsedMs);
        UpdateHotkeyReadiness();
        Logger.LogDebug($"SetupRatEye: completed in {elapsedMs:F1} ms");

        if (hasItems && published is not null && TarkovDevAPI.TryGetCachedItems(out TarkovItem[] items))
        {
            IReadOnlyList<RatEye.Vector2> sizes = IconWarmUpSlotSizes(items);
            _ = Task.Run(() => WarmUpIconTemplates(published, sizes));
        }
    }

    /// <summary>
    /// Most common item slot sizes, most frequent first, until they cover
    /// <paramref name="coverage"/> of all items. Warming every size would load every
    /// template up front; these few cover most scans (~80% of items are 1x1, 2x1,
    /// 2x2 or 1x2) while rarer sizes still load lazily on their first scan.
    /// </summary>
    internal static IReadOnlyList<RatEye.Vector2> IconWarmUpSlotSizes(
        IReadOnlyCollection<TarkovItem> items,
        double coverage = 0.8
    )
    {
        List<RatEye.Vector2> sizes = [];
        if (items.Count == 0)
            return sizes;

        int covered = 0;
        foreach (
            var group in items
                .GroupBy(item => (Width: Math.Max(1, item.Width), Height: Math.Max(1, item.Height)))
                .OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key.Width * group.Key.Height)
        )
        {
            if ((double)covered / items.Count >= coverage)
                break;
            sizes.Add(new RatEye.Vector2(group.Key.Width, group.Key.Height));
            covered += group.Count();
        }
        return sizes;
    }

    /// <summary>
    /// Loads icon templates for <paramref name="sizes"/> off the scan path. Each size is
    /// loaded under <see cref="IconScanLock"/> and only while <paramref name="engine"/> is
    /// still the published engine, so a rebuild can never dispose it mid-load (publishing
    /// a replacement needs the same lock). Pending foreground scans stop admission of
    /// remaining sizes; an in-progress engine load must still finish before scanning.
    /// </summary>
    private void WarmUpIconTemplates(RatEyeEngine engine, IReadOnlyList<RatEye.Vector2> sizes)
    {
        double startedAtMs = PerfTrace.MonotonicMs();
        try
        {
            foreach (RatEye.Vector2 size in sizes)
            {
                if (
                    !_scanWarmupGate.TryRunBackgroundStep(
                        IconScanLock,
                        () =>
                        {
                            if (_disposed || !ReferenceEquals(RatEyeEngine, engine))
                                return false;
                            engine.WarmUpIconTemplates(size);
                            return true;
                        }
                    )
                )
                    return;
            }

            double elapsedMs = PerfTrace.MonotonicMs() - startedAtMs;
            PerfTraceStore.SetGauge("engine.icon_warmup_ms", (long)elapsedMs);
            Logger.LogDebug($"Icon template warm-up for {sizes.Count} slot size(s) took {elapsedMs:F1} ms");
        }
        catch (Exception exception)
        {
            // Warm-up is an optimization; scans still load templates lazily.
            Logger.LogWarning("Icon template warm-up failed; templates will load on first scan.", exception);
        }
    }

    Task IScanOrchestrator.RebuildEngineAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
            return Task.CompletedTask;
        return _rebuildCoordinator.RequestAsync(cancellationToken);
    }

    private async Task RebuildEngineCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(SetupRatEye, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancellation (shutdown) is expected; nothing to do.
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            // Shutdown raced the rebuild; the engine is already being torn down.
        }
        catch (Exception exception)
        {
            Logger.LogWarning("Failed to rebuild the RatEye engine after a settings change.", exception);
        }
    }

    private void UpdateHotkeyReadiness()
    {
        if (_disposed)
            return;
        HotkeyManager.SetEngineReady(_runtimeInitialized && _ratEyeReady);
    }

    private static RatEye.Config GetRatEyeConfig(bool highlighted = true)
    {
        return new Config()
        {
            PathConfig = new Config.Path()
            {
                TrainedData = RatConfig.Paths.TrainedData,
                StaticIcons = RatConfig.Paths.StaticIcon,
            },
            ProcessingConfig = new Config.Processing()
            {
                UseCache = RatConfig.IconScan.UseCachedIcons,
                Scale = Config.Processing.Resolution2Scale(RatConfig.ScreenWidth, RatConfig.ScreenHeight),
                Language = RatConfig.NameScan.Language,
                IconConfig = new Config.Processing.Icon()
                {
                    UseStaticIcons = true,
                    ScanMode = Config.Processing.Icon.ScanModes.TemplateMatching,
                    ScanRotatedIcons = RatConfig.IconScan.ScanRotatedIcons,
                },
                InventoryConfig = new Config.Processing.Inventory() { OptimizeHighlighted = highlighted },
            },
        };
    }

    private static Database RatStashDatabaseFromTarkovDev(out bool hasItems, out long? itemSignature)
    {
        List<RatStash.Item> rsItems = [];
        if (!TarkovDevAPI.TryGetCachedItems(out TarkovItem[] items) || items.Length == 0)
        {
            hasItems = false;
            itemSignature = null;
            Logger.LogWarning("Items cache not ready; initializing RatEye with empty item database.");
            return RatStash.Database.FromItems(rsItems);
        }

        hasItems = true;
        itemSignature = ItemDatabaseSignature(items);
        foreach (TarkovItem i in items)
            rsItems.Add(ToRatStashItem(i));
        return RatStash.Database.FromItems(rsItems);
    }

    /// <summary>
    /// Order-independent hash of exactly the item fields <see cref="ToRatStashItem"/>
    /// copies into the engine. Price refreshes leave it unchanged, so they do not need
    /// an engine rebuild (which also discards the warm icon-template cache).
    /// </summary>
    internal static long ItemDatabaseSignature(IReadOnlyCollection<TarkovItem> items)
    {
        long signature = items.Count;
        foreach (TarkovItem item in items)
        {
            signature += HashCode.Combine(
                item.Id,
                item.Name,
                item.ShortName,
                Math.Max(1, item.Width),
                Math.Max(1, item.Height),
                item.BackgroundColor?.ToLowerInvariant()
            );
        }
        return signature;
    }

    internal static RatStash.Item ToRatStashItem(TarkovItem item)
    {
        _ = Enum.TryParse(item.BackgroundColor, ignoreCase: true, out TaxonomyColor backgroundColor);
        return new RatStash.Item
        {
            Id = item.Id,
            Name = item.Name,
            ShortName = item.ShortName,
            Width = Math.Max(1, item.Width),
            Height = Math.Max(1, item.Height),
            BackgroundColor = backgroundColor,
        };
    }

    private void SeedInitialItem()
    {
        if (TarkovDevAPI.TryGetCachedItems(out TarkovItem[] items) && items.Length > 0)
        {
            ItemScans.Enqueue(new DefaultItemScan(items[Random.Shared.Next(items.Length)], isSeed: true));
            return;
        }

        ItemScans.Enqueue(new DefaultItemScan(CreatePlaceholderItem(), isSeed: true));
    }

    private void OnItemsCacheUpdated(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        try
        {
            long? publishedSignature;
            lock (IconScanLock)
                publishedSignature = _ratEyeReady ? _publishedItemSignature : null;
            if (
                publishedSignature is not null
                && TarkovDevAPI.TryGetCachedItems(out TarkovItem[] refreshed)
                && refreshed.Length > 0
                && ItemDatabaseSignature(refreshed) == publishedSignature
            )
            {
                // Hourly price refreshes do not change anything the engine uses.
                PerfTraceStore.Increment("engine.rebuild_skipped_unchanged_items");
                Logger.LogInfo("Items cache updated; scan-relevant item data unchanged, keeping RatEye.");
                return;
            }

            Logger.LogInfo("Items cache updated; reinitializing RatEye...");
            SetupRatEye();

            if (
                TarkovDevAPI.TryGetCachedItems(out TarkovItem[] items)
                && items.Length > 0
                && ItemScans.LastOrDefault()?.Item.Id == "loading"
            )
            {
                ItemScans.Enqueue(new DefaultItemScan(items[Random.Shared.Next(items.Length)], isSeed: true));
            }
        }
        catch (ObjectDisposedException) when (_disposed) { }
        catch (Exception exception)
        {
            Logger.LogWarning("Unable to apply the updated item cache to RatEye.", exception);
        }
    }

    internal void RefreshItemsForGameMode()
    {
        if (!TarkovDevAPI.TryGetCachedItems(out TarkovItem[] items) || items.Length == 0)
            return;

        Dictionary<string, TarkovItem> byId = items.ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (ItemScan scan in ItemScans)
        {
            if (byId.TryGetValue(scan.Item.Id, out TarkovItem? currentItem))
                scan.Item = currentItem;
        }
        OnPropertyChanged(nameof(ItemScans));
    }

    private static TarkovItem CreatePlaceholderItem()
    {
        return new TarkovItem
        {
            Id = "loading",
            Name = "Loading...",
            ShortName = "Loading...",
            Avg24HPrice = 0,
            Width = 1,
            Height = 1,
            Updated = DateTime.UtcNow.ToString("O"),
            IconLink = "https://assets.tarkov.dev/unknown-item-grid-image.jpg",
            BaseImageLink = "https://assets.tarkov.dev/unknown-item-grid-image.jpg",
            Link = "https://tarkov.dev/",
            WikiLink = "",
        };
    }

    /// <summary>
    /// Perform a name scan at the give position
    /// </summary>
    /// <param name="position">Position on the screen at which to perform the scan</param>
    /// <param name="hookObservedAtMs">
    /// Monotonic timestamp captured in the input hook, used to measure how long the
    /// click waited before scan work began. Zero when the caller is not a hotkey.
    /// </param>
    /// <param name="inputOrder">The input hook's ordering token, captured before dispatch.</param>
    internal void NameScan(Vector2 position, double hookObservedAtMs, long inputOrder)
    {
        if (ShouldSkipNameScanForHiddenCursor())
            return;
        if (!_nameScanThrottle.TryAcquire(Environment.TickCount64))
        {
            PerfTraceStore.Increment("scan.throttled");
            Logger.LogDebug("NameScan: skipped (scan cooldown active)");
            return;
        }

        using IDisposable foregroundScan = _scanWarmupGate.EnterForeground();
        PerfTrace trace = PerfTraceStore.BeginScan("name-scan");
        if (hookObservedAtMs > 0)
            trace.RecordAt("hook.dispatch", 0, PerfTrace.MonotonicMs() - hookObservedAtMs);

        Logger.LogDebug($"NameScan: ENTER pos={position} _ratEyeReady={_ratEyeReady} _disposed={_disposed}");
        // Set once a tooltip is on its way: from then on the overlay and main window
        // own closing the trace. Without a tooltip nothing downstream will report, so
        // the trace must be closed here or its total would just be the finalize delay.
        bool awaitingUiReport = false;
        bool lockTaken = false;
        try
        {
            using (trace.Measure("scan.display_refresh"))
                RefreshGameDisplayForScan();
            Logger.LogDebug("NameScan: acquiring NameScanLock...");
            using (trace.Measure("scan.lock_wait"))
                Monitor.Enter(NameScanLock, ref lockTaken);

            Logger.LogDebug("NameScan: NameScanLock acquired");
            if (_disposed || !_ratEyeReady)
            {
                trace.Note("outcome", _disposed ? "disposed" : "engine-not-ready");
                Logger.LogDebug($"NameScan: early return (_disposed={_disposed} _ratEyeReady={_ratEyeReady})");
                return;
            }

            Logger.LogDebug("Name scanning at: " + position);
            // Wait for game ui to update the click
            using (trace.Measure("scan.settle_sleep"))
                Thread.Sleep(50);

            // Get raw screenshot which includes the icon and text
            int markerScanSize = RatConfig.NameScan.MarkerScanSize;
            int sizeWidth = markerScanSize + RatConfig.NameScan.TextWidth;
            int sizeHeight = markerScanSize;

            position -= new Vector2(markerScanSize / 2, markerScanSize / 2);

            using Bitmap screenshot = ScreenshotFor(trace, position, new Size(sizeWidth, sizeHeight));

            // Scan the item
            RatEye.Processing.Inspection inspection;
            Item? detectedItem;
            using (trace.Measure("scan.inspect"))
            {
                inspection = RatEyeEngine.NewInspection(screenshot);
                detectedItem = inspection.Item;
            }
            trace.Merge("ratEye.", inspection.Timings.Snapshot());
            trace.Note("item", detectedItem?.Name);
            trace.Note("confidence", inspection.ItemConfidence.ToString("F2", CultureInfo.InvariantCulture));

            using (trace.Measure("scan.diagnostics_record"))
                _scanDiagnostics.Record(
                    "inspection",
                    screenshot,
                    position,
                    new Vector2(markerScanSize / 2, markerScanSize / 2),
                    [new(detectedItem?.Id, detectedItem?.Name, inspection.ItemConfidence)],
                    inspection.Timings.Snapshot(),
                    RatEyeEngine.Config,
                    RatConfig.GameDisplayConfiguration,
                    RatConfig.VersionDisplay,
                    trace.Sequence
                );

            if (!inspection.ContainsMarker || detectedItem == null)
            {
                trace.Note("outcome", inspection.ContainsMarker ? "no-item" : "no-marker");
                Logger.LogDebug(
                    $"NameScan: no marker or item (ContainsMarker={inspection.ContainsMarker} Item={inspection.Item != null})"
                );
                return;
            }

            float scale = RatEyeEngine.Config.ProcessingConfig.Scale;
            Bitmap marker = RatEyeEngine.Config.ProcessingConfig.InspectionConfig.Marker;
            float markerItemScale = RatEyeEngine.Config.ProcessingConfig.InspectionConfig.MarkerItemScale;
            Vector2 toolTipPosition = inspection.MarkerPosition;
            toolTipPosition += new Vector2(
                -(int)(marker.Width * markerItemScale * scale),
                (int)(marker.Height * markerItemScale * scale)
            );
            toolTipPosition += position;

            ItemNameScan tempNameScan = new(inspection, toolTipPosition, RatConfig.ToolTip.Duration)
            {
                PerfSequence = trace.Sequence,
            };

            trace.Note("outcome", "ok");
            // Enqueue raises PropertyChanged synchronously, so this span covers the
            // whole notification fan-out to the overlay and the main window.
            using (trace.Measure("scan.enqueue_notify"))
                awaitingUiReport = ItemScans.TryEnqueueScans(inputOrder, [tempNameScan]);
            if (!awaitingUiReport)
            {
                trace.Note("outcome", "superseded");
                return;
            }
            Logger.LogDebug($"NameScan: enqueued scan for item={inspection.Item?.Name}");
        }
        finally
        {
            if (lockTaken)
            {
                Monitor.Exit(NameScanLock);
                trace.Mark("scan.lock_released");
            }
            if (!awaitingUiReport)
                PerfTraceStore.CompleteScan(trace.Sequence);
        }
        Logger.LogDebug("NameScan: EXIT (lock released)");
    }

    /// <summary>
    /// Perform a name scan over the entire active screen
    /// </summary>
    internal void NameScanScreen(long inputOrder)
    {
        if (ShouldSkipNameScanForHiddenCursor())
            return;
        using IDisposable foregroundScan = _scanWarmupGate.EnterForeground();
        RefreshGameDisplayForScan();
        lock (NameScanLock)
        {
            if (_disposed || !_ratEyeReady)
                return;

            Logger.LogDebug("Name scanning screen");
            Rectangle bounds = RatConfig.GameDisplayConfiguration.CaptureBounds;
            bool usedFallbackBounds = bounds.Width <= 0 || bounds.Height <= 0;
            if (usedFallbackBounds)
            {
                Vector2 mousePosition = UserActivityHelper.GetMousePosition();
                Screen? screen =
                    Screen.AllScreens.FirstOrDefault(candidate => candidate.Bounds.Contains(mousePosition))
                    ?? Screen.PrimaryScreen
                    ?? Screen.AllScreens.FirstOrDefault();
                if (screen is null)
                    return;
                bounds = screen.Bounds;
            }
            double displayScale = RatConfig.GameDisplayConfiguration.DisplayScale;
            if (usedFallbackBounds)
                displayScale = WindowsGameDisplayService.GetDpiScale(bounds).Scale;
            GameDisplayConfiguration diagnosticDisplay = RatConfig.GameDisplayConfiguration with
            {
                CaptureBounds = bounds,
                DisplayScale = displayScale,
            };

            Vector2 position = new(bounds.X, bounds.Y);
            using Bitmap screenshot =
                CaptureRegionHdrAware(position, bounds.Size) ?? GetScreenshot(position, bounds.Size);

            // Scan the item
            RatEye.Processing.MultiInspection multiInspection = RatEyeEngine.NewMultiInspection(screenshot);
            List<RatEye.Processing.Inspection> inspections = multiInspection.Inspections;
            List<ScanDiagnosticDetection> detections = [];
            Dictionary<string, double> stageMilliseconds = new(multiInspection.Timings.Snapshot());
            for (int index = 0; index < inspections.Count; index++)
            {
                RatEye.Processing.Inspection inspection = inspections[index];
                Item? detectedItem = inspection.Item;
                detections.Add(new(detectedItem?.Id, detectedItem?.Name, inspection.ItemConfidence));
                AddTimings(stageMilliseconds, inspection.Timings.Snapshot(), $"inspection[{index}].");
            }
            _scanDiagnostics.Record(
                "multi-inspection",
                screenshot,
                position,
                null,
                detections,
                stageMilliseconds,
                RatEyeEngine.Config,
                diagnosticDisplay,
                RatConfig.VersionDisplay
            );

            if (inspections.Count == 0)
                return;

            List<ItemNameScan> scans = [];
            foreach (RatEye.Processing.Inspection? inspection in inspections)
            {
                if (inspection.Item is null)
                    continue;

                float scale = RatEyeEngine.Config.ProcessingConfig.Scale;
                Vector2 toolTipPosition = inspection.MarkerPosition;
                toolTipPosition += position;
                Bitmap marker = RatEyeEngine.Config.ProcessingConfig.InspectionConfig.Marker;
                float markerItemScale = RatEyeEngine.Config.ProcessingConfig.InspectionConfig.MarkerItemScale;
                toolTipPosition += new Vector2(0, (int)(marker.Height * markerItemScale * scale));

                scans.Add(new ItemNameScan(inspection, toolTipPosition, RatConfig.ToolTip.Duration));
            }
            ItemScans.TryEnqueueScans(inputOrder, scans);
        }
    }

    internal void QueueIconScan(Vector2 position, double hookObservedAtMs, long inputOrder) =>
        _iconScans.Submit(position, hookObservedAtMs, inputOrder);

    private void IconScan(LatestIconScanScheduler.Request request)
    {
        Vector2 position = request.Position;
        using IDisposable foregroundScan = _scanWarmupGate.EnterForeground();
        PerfTrace trace = PerfTraceStore.BeginScan("icon-scan");
        if (request.HookObservedAtMs > 0)
            trace.RecordAt("hook.dispatch", 0, request.SubmittedAtMs - request.HookObservedAtMs);
        trace.RecordAt("scan.worker_wait", 0, PerfTrace.MonotonicMs() - request.SubmittedAtMs);

        Logger.LogDebug($"IconScan: ENTER pos={position} _ratEyeReady={_ratEyeReady} _disposed={_disposed}");
        // Set once a tooltip is on its way: from then on the overlay and main window
        // own closing the trace. Without a tooltip nothing downstream will report, so
        // the trace must be closed here or its total would just be the finalize delay.
        bool awaitingUiReport = false;
        bool lockTaken = false;
        try
        {
            using (trace.Measure("scan.display_refresh"))
                RefreshGameDisplayForScan();
            Logger.LogDebug("IconScan: acquiring IconScanLock...");
            using (trace.Measure("scan.lock_wait"))
                Monitor.Enter(IconScanLock, ref lockTaken);

            if (WasSuperseded())
                return;
            Logger.LogDebug("IconScan: IconScanLock acquired");
            if (_disposed || !_ratEyeReady)
            {
                trace.Note("outcome", _disposed ? "disposed" : "engine-not-ready");
                Logger.LogDebug($"IconScan: early return (_disposed={_disposed} _ratEyeReady={_ratEyeReady})");
                return;
            }

            Logger.LogDebug("Icon scanning at: " + position);
            int x = position.X - RatConfig.IconScan.ScanWidth / 2;
            int y = position.Y - RatConfig.IconScan.ScanHeight / 2;

            Vector2 screenshotPosition = new(x, y);
            Size size = new(RatConfig.IconScan.ScanWidth, RatConfig.IconScan.ScanHeight);
            using Bitmap screenshot = ScreenshotFor(trace, screenshotPosition, size);

            // Scan the item
            using RatEye.Processing.Inventory inventory = RatEyeEngine.NewInventory(screenshot);
            RatEye.Processing.Icon? icon;
            Item? detectedItem;
            using (trace.Measure("scan.locate_icon"))
            {
                icon = inventory.LocateIcon();
                detectedItem = icon?.Item;
            }
            Dictionary<string, double> stageMilliseconds = new(inventory.Timings.Snapshot());
            if (icon is not null)
                AddTimings(stageMilliseconds, icon.Timings.Snapshot());
            trace.Merge("ratEye.", stageMilliseconds);
            trace.Note("item", detectedItem?.Name);
            if (icon is not null)
                trace.Note("confidence", icon.DetectionConfidence.ToString("F2", CultureInfo.InvariantCulture));

            using (trace.Measure("scan.diagnostics_record"))
                _scanDiagnostics.Record(
                    "inventory",
                    screenshot,
                    screenshotPosition,
                    new Vector2(size.Width / 2, size.Height / 2),
                    icon is null ? [] : [new(detectedItem?.Id, detectedItem?.Name, icon.DetectionConfidence)],
                    stageMilliseconds,
                    RatEyeEngine.Config,
                    RatConfig.GameDisplayConfiguration,
                    RatConfig.VersionDisplay,
                    trace.Sequence
                );

            if (WasSuperseded())
                return;

            if (detectedItem == null || icon!.DetectionConfidence < RatConfig.IconScan.MinAcceptConfidence)
            {
                if (icon?.Item != null)
                {
                    trace.Note("outcome", "below-threshold");
                    Logger.LogDebug(
                        $"Icon scan rejected: best match {icon.Item.Name} at "
                            + $"{icon.DetectionConfidence:F3} is below the acceptance threshold. "
                            + "Equipment-slot panels render items scaled to fit fixed boxes and "
                            + "produce low-confidence garbage matches."
                    );
                }
                else
                {
                    trace.Note("outcome", "no-icon");
                    Logger.LogDebug(
                        $"IconScan: no icon found (icon={icon != null} confidence={icon?.DetectionConfidence:F3})"
                    );
                }
                return;
            }

            Vector2 toolTipPosition = position;
            toolTipPosition += icon.Position + icon.ItemPosition;
            toolTipPosition -= new Vector2(RatConfig.IconScan.ScanWidth, RatConfig.IconScan.ScanHeight) / 2;

            ItemIconScan tempIconScan = new(icon, toolTipPosition, RatConfig.ToolTip.Duration)
            {
                PerfSequence = trace.Sequence,
                Request = request,
            };

            if (WasSuperseded())
                return;
            trace.Note("outcome", "ok");
            // Enqueue raises PropertyChanged synchronously, so this span covers the
            // whole notification fan-out to the overlay and the main window.
            using (trace.Measure("scan.enqueue_notify"))
                awaitingUiReport = ItemScans.TryEnqueueScans(request.InputOrder, [tempIconScan]);
            if (!awaitingUiReport)
            {
                trace.Note("outcome", "superseded");
                return;
            }
            Logger.LogDebug(
                $"IconScan: enqueued scan for item={icon.Item?.Name} confidence={icon.DetectionConfidence:F3}"
            );
        }
        finally
        {
            if (lockTaken)
            {
                Monitor.Exit(IconScanLock);
                trace.Mark("scan.lock_released");
            }
            if (!awaitingUiReport)
                PerfTraceStore.CompleteScan(trace.Sequence);
        }
        Logger.LogDebug("IconScan: EXIT (lock released)");

        bool WasSuperseded()
        {
            if (request.IsCurrent)
                return false;

            trace.Note("outcome", "superseded");
            PerfTraceStore.Increment("scan.icon_result_superseded");
            return true;
        }
    }

    internal ScanDiagnosticExportResult ExportScanDiagnostics() => _scanDiagnostics.Export();

    bool IScanOrchestrator.IsRecordingScanDiagnosticSession => _scanDiagnostics.IsRecordingSession;

    bool IScanOrchestrator.StartScanDiagnosticSession() => _scanDiagnostics.StartSession();

    void IScanOrchestrator.StopScanDiagnosticSession() => _scanDiagnostics.StopSession();

    ScanDiagnosticExportResult IScanOrchestrator.ExportScanDiagnostics() => ExportScanDiagnostics();

    void IHotkeyRegistrar.RegisterHotkeys() => HotkeyManager.RegisterHotkeys();

    [SuppressMessage(
        "Performance",
        "CA1859:Use concrete types when possible",
        Justification = "The interface accepts any caller-provided mutable dictionary without exposing an implementation requirement."
    )]
    private static void AddTimings(
        IDictionary<string, double> destination,
        IReadOnlyDictionary<string, double> source,
        string prefix = ""
    )
    {
        foreach ((string stage, double milliseconds) in source)
            destination[prefix + stage] = milliseconds;
    }

    /// <summary>
    /// Returns the raw GDI (<c>Graphics.CopyFromScreen</c>) screenshot of the given
    /// virtual-desktop region. HDR routing is handled by <see cref="CaptureRegionHdrAware"/>
    /// and <see cref="ScreenshotFor"/>, which fall back to this method unchanged.
    /// </summary>
    private static Bitmap GetScreenshot(Vector2 vector2, Size size)
    {
        Bitmap bmp = new(size.Width, size.Height, PixelFormat.Format24bppRgb);

        try
        {
            using Graphics gfx = Graphics.FromImage(bmp);
            gfx.CopyFromScreen(vector2.X, vector2.Y, 0, 0, size, CopyPixelOperation.SourceCopy);
        }
        catch (Exception e)
        {
            Logger.LogWarning("Unable to capture screenshot", e);
        }

        return bmp;
    }

    /// <summary>
    /// HDR-aware capture for <see cref="GetScreenshot"/> callers. Returns a screenshot of the
    /// given virtual-desktop region using DXGI Desktop Duplication when the region overlaps an
    /// HDR display (tone-mapped back to SDR), or <see langword="null"/> so the caller keeps
    /// the legacy GDI path.
    /// </summary>
    private static Bitmap? CaptureRegionHdrAware(Vector2 vector2, Size size)
    {
        if (!RatConfig.HdrCapture.Enable)
            return null;

        Rectangle bounds = new(vector2.X, vector2.Y, size.Width, size.Height);
        if (!HdrScreenCapture.IsHdrCaptureRequired(bounds))
            return null;

        return HdrScreenCapture.CaptureRectangle(bounds);
    }

    /// <summary>Captures a screenshot, preferring the HDR-aware path when applicable.</summary>
    private static Bitmap ScreenshotFor(PerfTrace trace, Vector2 position, Size size)
    {
        trace.Note("capture", $"{size.Width}x{size.Height}");
        Bitmap? hdrScreenshot = null;
        using (trace.Measure("scan.capture_hdr"))
            hdrScreenshot = CaptureRegionHdrAware(position, size);
        if (hdrScreenshot is not null)
            return hdrScreenshot;

        using (trace.Measure("scan.screenshot"))
            return GetScreenshot(position, size);
    }

    private static bool ShouldSkipNameScanForHiddenCursor()
    {
        if (!NameScanGate.ShouldSkip(RatConfig.NameScan.SkipWhenCursorHidden, UserActivityHelper.IsCursorShowing()))
            return false;
        PerfTraceStore.Increment("scan.name_skipped_cursor_hidden");
        Logger.LogDebug("NameScan: skipped (system cursor hidden)");
        return true;
    }

    private void RefreshGameDisplayForScan()
    {
        bool viewportChanged = RatConfig.RefreshGameDisplayConfiguration();
        // Rebuild when the published engine's scale disagrees with the current viewport,
        // not only on the refresh that observed the change: RefreshGameDisplayConfiguration
        // commits the new viewport before any rebuild, so a rebuild that failed (or a
        // concurrent scan that missed the one-shot flag) would otherwise leave the engine
        // on the old scale until restart.
        RatEyeEngine? engine = RatEyeEngine;
        bool engineScaleStale =
            engine is not null
            && GameDisplayRefreshPolicy.EngineScaleIsStale(
                engine.Config.ProcessingConfig.Scale,
                new Size(RatConfig.ScreenWidth, RatConfig.ScreenHeight)
            );
        Logger.LogDebug(
            $"RefreshGameDisplayForScan: viewportChanged={viewportChanged} engineScaleStale={engineScaleStale}"
        );
        if (engineScaleStale)
        {
            // A rebuild here is on the scan critical path and reconstructs the whole
            // item database plus the OCR engine, so it must be visible in the trace.
            PerfTraceStore.Increment("engine.rebuild_on_scan_path");
            PerfTraceStore.NoteScan(PerfTraceStore.CurrentScanSequence, "engineRebuild", "yes");
            Logger.LogDebug("RefreshGameDisplayForScan: calling SetupRatEye (may block on locks)...");
            try
            {
                SetupRatEye();
            }
            catch (ObjectDisposedException) when (_disposed)
            {
                // Shutdown owns engine teardown now. The scan entrypoint still holds its
                // scan lock, so the currently published engine remains valid until that
                // scan returns and disposal can acquire the same lock.
                return;
            }
            Logger.LogDebug("RefreshGameDisplayForScan: SetupRatEye complete");
        }
    }

    private void RefreshTarkovTrackerDB(object? o = null) => _ = RefreshTarkovTrackerDBAsync();

    private async Task RefreshTarkovTrackerDBAsync()
    {
        if (_disposed || Interlocked.Exchange(ref _trackerRefreshInProgress, 1) != 0)
            return;

        try
        {
            if (string.IsNullOrWhiteSpace(TarkovTrackerDB.Token))
                return;

            Logger.LogInfo("Refreshing TarkovTracker DB...");
            await TarkovTrackerDB.RefreshProgressAsync(_lifetimeCancellation.Token).ConfigureAwait(false);
            OnPropertyChanged(nameof(TarkovTrackerDB));
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            Logger.LogWarning("Unable to refresh TarkovTracker data.", exception);
        }
        finally
        {
            Interlocked.Exchange(ref _trackerRefreshInProgress, 0);
            lock (_tarkovTrackerTimerLock)
            {
                if (!_disposed)
                    _tarkovTrackerDBRefreshTimer?.Change(
                        RatConfig.Tracking.TarkovTracker.RefreshTime,
                        Timeout.Infinite
                    );
            }
        }
    }

    private void OnItemScansChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(ItemScans));
        ScheduleNextOverlayRefresh();
    }

    private void ScheduleNextOverlayRefresh()
    {
        long now = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        long? nextExpiration = ItemScans.GetNextExpiration(now);
        int dueTime = nextExpiration is long expiration
            ? (int)Math.Clamp(expiration - now, 1, int.MaxValue)
            : Timeout.Infinite;

        lock (_scanRefreshTimerLock)
        {
            _scanRefreshTimer?.Change(dueTime, Timeout.Infinite);
        }
    }

    private void RefreshOverlay(object? o = null)
    {
        ItemScans.PruneExpired(DateTimeOffset.Now.ToUnixTimeMilliseconds());
        OnPropertyChanged(nameof(ItemScans));
        ScheduleNextOverlayRefresh();
    }

    private void OnPropertyChanged(string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public void Dispose()
    {
        lock (_disposeLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _iconScans.Dispose();
            _engineLifecycle.Stop(() =>
            {
                lock (NameScanLock)
                {
                    lock (IconScanLock)
                    {
                        RatEyeEngine?.Dispose();
                        RatEyeEngine = null!;
                        _ratEyeReady = false;
                    }
                }
            });
            TarkovDevAPI.ItemsCacheUpdated -= OnItemsCacheUpdated;
            _lifetimeCancellation.Cancel();

            lock (_scanRefreshTimerLock)
            {
                _scanRefreshTimer?.Dispose();
                _scanRefreshTimer = null;
            }
            lock (_tarkovTrackerTimerLock)
            {
                _tarkovTrackerDBRefreshTimer?.Dispose();
                _tarkovTrackerDBRefreshTimer = null;
            }

            ItemScans.Changed -= OnItemScansChanged;

            // Release the static per-output duplication sessions and their D3D11 resources
            // deterministically instead of at process teardown. No-op when HDR capture was
            // never used (empty session list).
            HdrScreenCapture.ResetSessions();

            HotkeyManager.Dispose();
            TarkovTrackerDB.Dispose();
            _scanDiagnostics.Dispose();
            _rebuildCoordinator.Dispose();
            _engineLifecycle.Dispose();
            _lifetimeCancellation.Dispose();
        }
    }
}
