# Performance diagnostics

Read when investigating scan latency, overlay GPU/CPU load, startup time, or a
user report of "it feels slow" that you cannot reproduce.

## Why it exists

Scan and startup slowness is environment-dependent: display count, refresh rate,
DPI, virtual-screen size, and WebView2 version all change the outcome. Startup's
`total` ends at the first main-window paint; deferred overlay/catalog/engine work
continues in the same trace only while that snapshot remains open. Reproducing
a user's machine is usually impossible, so the scanner measures itself and puts the
result where the user already looks — the ordinary log.

Collection is **always on**. Only log verbosity is conditional. A stage is one
`Stopwatch` timestamp plus a list insert, so per-scan overhead is negligible; making
it opt-in would mean the data is never present when somebody actually hits the bug.

## Pieces

| Type | Role |
| --- | --- |
| `Diagnostics/PerfTrace.cs` | One operation's timeline: spans, instant marks, notes, engine-timing merge |
| `Diagnostics/PerfTraceStore.cs` | Owns the startup trace, a bounded ring of recent scan traces, and counters/gauges |
| `Diagnostics/PerfEnvironment.cs` | Machine snapshot: displays, refresh rates, DPI, adapters, virtual-screen area, WebView2 version, WPF render tier, memory |
| `Diagnostics/PerfReport.cs` | Serializable report plus text and compact renderings |
| `wwwroot/js/perf.js` | `RatScannerPerf.awaitFrame()` — resolves after the frame containing a change is composited |

`PerfTrace` is deliberately clock-injectable (`Func<double> nowMs`) so tests drive
it deterministically. Production always uses the monotonic `Stopwatch` clock; wall
clock can step backwards and produce negative durations.

## Where the data appears

| Sink | Contents |
| --- | --- |
| `Log.txt` | Full startup timeline, one `perf env` block, and one line per scan |
| `Log.txt` (expanded) | Full per-scan timeline when `LogDebug` is on **or** the scan exceeded its budget |
| `Debug/ScanDiagnostics/<id>/performance.json` | Machine-readable report, written alongside a scan diagnostics export |
| `Debug/ScanDiagnostics/<id>/performance.txt` | Same report as text, including per-stage median/max across recent scans |
| GitHub issue body | Compact report, added automatically by the crash reporter |

The report contains no screenshots, tokens, or item data — only timings, counters,
and machine description.

RatScanner's debug logging includes text and timings. Use a scan diagnostics
export to save images. RatEye's intermediate PNG output is disabled in the app
so those files stay off the live scan path.

In **Settings → Advanced**, select **Start scan session**, reproduce the issue,
and choose **Export scan diagnostics** once. Export stops recording and saves a
replay manifest and PNG for each retained capture. The session keeps the latest
50 captures within a 256 MiB image budget. PNGs are encoded during export.
`scan-session.json` records the omitted capture count and links each retained
capture to its scan sequence when available. Export the retained session before
starting another, even if an export attempt failed. The performance report keeps up to 64 recent traces,
including attempts that ended before a screenshot was taken. With no session
started, export still saves the last capture.

## Reading a scan line

```text
perf name-scan #12 total=812.4ms | hook.dispatch 2.6 | scan.settle_sleep 50.5 | scan.screenshot 7.7 | scan.inspect 341.5 | overlay.renderer_resume 180.2 | overlay.visible 278.0 | mainui.visible 400.0 item=Army Crackers outcome=ok
```

Stage names are dot-namespaced by owner:

| Prefix | Owner |
| --- | --- |
| `hook.` | Input hook to handler dispatch |
| `scan.` | App-side capture and orchestration |
| `ratEye.` | Engine-internal stages, merged from `RatEye.ProcessingTimings` |
| `engine.` | Scan-engine construction |
| `overlay.` | Tooltip overlay window, renderer resume, render, paint |
| `mainui.` | Main window result mapping, render, paint |
| `startup.` | Application startup phases |

`*.visible` stages measure time to a composited frame (via `awaitFrame`), not just
to a completed Blazor render. `*.blazor_render` is the render-only figure.

## Trace lifetime

A scan's timeline does not end when the scan method returns: the overlay resumes and
paints, and the main window re-renders, afterwards on other threads. So the trace
stays open and is closed by whichever happens first:

1. The main window reports its paint (`CompleteScan`) — the normal path.
2. The scan produced no tooltip, so the scan method closes it directly.
3. The next scan starts, or a report is requested.
4. The store's finalize timer expires.

Downstream reporters pass the sequence number they observed. A late render therefore
cannot be attributed to the following scan — see `PerfTraceStoreTests`.

## Counters and gauges

Counters answer "how often", which is what matters for sustained GPU cost. Notable
ones:

| Name | Meaning |
| --- | --- |
| `overlay.shown` / `overlay.hidden` | Overlay window show/hide cycles |
| `overlay.bootstrap_ms` | Deferred passive-overlay construction time after first paint |
| `overlay.surface_px` | Composited overlay area; the overlay spans the whole virtual screen |
| `webview.resume_from_suspended` | Renderer un-freezes, each one on a tooltip's critical path |
| `webview.suspend_succeeded` / `webview.suspend_failed` | Renderer suspend outcomes |
| `window.fit_resize` | Main-window height writes; each resizes the WebView2 surface (content-fit animation is intentionally capped near 30 Hz) |
| `window.fit_animation_started` | Content-fit animations begun |
| `engine.rebuild_on_scan_path` | Engine rebuilds that happened inside a scan |
| `engine.rebuild_skipped_unchanged_items` | Catalog refreshes that kept the engine because scan-relevant item fields were unchanged (price-only refresh) |
| `engine.icon_warmup_ms` | Last background icon-template warm-up duration after an engine publish |
| `scan.throttled` | Name scans dropped by the cooldown |
| `scan.icon_pending_replaced` | Pending icon requests replaced by a newer click before scanning |
| `scan.icon_result_superseded` | In-flight icon requests superseded before they could publish a result |
| `scan.name_skipped_cursor_hidden` | Name-scan clicks skipped because the system cursor was hidden (in raid); `NameScan.SkipWhenCursorHidden` in `config.cfg` turns this off |

For icon scans, add `hook.dispatch` and `scan.worker_wait` to the first
`overlay.visible` stage's end offset for click-to-overlay latency. The trace
starts when the worker is ready to scan. A pending click replaced before that
worker starts has no capture or scan trace.

## Adding a stage

1. Prefer `using (trace.Measure("owner.stage"))` around the work.
2. For work timed elsewhere, call `PerfTraceStore.RecordScanStage(sequence, name, ms)`
   with the sequence carried on `ItemScan.PerfSequence`.
3. Use `Increment`/`SetGauge` for repeated events rather than adding a stage per event.
4. Keep names stable — they are compared across releases in user reports.

## Validate

```bat
dotnet test RatScanner.sln
```

`PerfTraceTests` and `PerfTraceStoreTests` cover ordering, clamping, correlation,
retention, and report rendering. Timings themselves need a manual run: start via
`dev.bat`, scan an item, then read `Log.txt`.

## Benchmarks

Performance changes report before/after numbers from these local benchmarks. Raw
JSON goes to the gitignored `data/bench/`. Reports use one UTC timestamp and a
GUID filename and refuse to overwrite an existing file. Percentiles use nearest
rank (p50 selects the lower middle sample for an even count). Idle GPU utilization
uses each raw engine counter's `Timestamp_Sys100NS` interval and
`Frequency_Sys100NS`, converting its 100 ns busy time to the same seconds.
The GPU provider can leave its `PerfTime` clock fields at zero. It does
not use the process snapshot's wall-clock interval. CPU intervals use monotonic
Stopwatch timestamps captured immediately after CPU/memory reads, before GPU CIM
queries, so variable query durations do not distort CPU utilization.

`BenchmarkReportTests` and `scripts/bench/test-benchmark-helpers.ps1` exercise the
report and GPU calculations with synthetic inputs, without local scan fixtures.

| Benchmark | Command | Measures |
| --- | --- | --- |
| Idle cost | `scripts\bench\measure-idle.ps1 -Label <name>` | CPU ms/s, GPU 3D and all-engine percent (raw GPU engine counters), memory, for the app plus its WebView2 child processes |
| Cropped icon identification | `dotnet test tests\RatScanner.Tests -c Release --filter IconScan_latency_profile` (set `RATSCANNER_BENCH_OUT=data\bench` for JSON) | Engine build, cold cropped icon identification, warm p50/max, rebuild, first cropped identification after a rebuild, background warm-up, first cropped identification after warm-up |
| Accuracy | `RatEye.Benchmarks` replay of `*.ratdiag.json` manifests | Expected item ids per capture plus stage timings |

The latency harness needs the untracked repo-root screenshots and an offline
tarkov.dev cache (run the app once); it skips otherwise. Game screenshots stay
local fixtures, not CI inputs.

Icon timings cover `NewIcon` on a 104×104 crop. They exclude screen capture,
inventory detection with `NewInventory(...).LocateIcon()`, and UI presentation.

Baseline for cropped icon identification (Release, 2560x1440 fixtures, one dev machine, before the scan-path fixes):

| Metric | Value |
| --- | --- |
| Engine build | ~320-360 ms |
| First cropped icon identification (cold disk / warm disk) | ~2080 ms / ~620 ms |
| Warm cropped icon identification p50 / max | ~185 ms / ~210 ms |
| Engine rebuild | ~70 ms |
| First cropped icon identification after a rebuild | ~490 ms |
| Idle GPU 3D / CPU median | 0% / 0 ms/s (p95 CPU ~28 ms/s) |

Background icon-template warm-up admits one slot size at a time under the engine
lifetime lock. Name, screen-name, and icon scans register foreground intent before
display refresh and lock acquisition; pending or active scans stop remaining
warm-up steps. Hidden-cursor skips and throttled input do not register intent.
An engine template load already in progress cannot be preempted, so a foreground
scan can still wait for that current load. Remaining templates load lazily on demand.

After icon-template warm-up (same machine and fixtures):

| Metric | Value |
| --- | --- |
| Background warm-up of the four most common slot sizes | ~620 ms (~2.1 s on a cold disk cache) |
| First icon scan after an engine build + warm-up | ~195-230 ms (was ~490-550 ms) |
| Idle private bytes | ~715 MB (was ~692 MB) |
