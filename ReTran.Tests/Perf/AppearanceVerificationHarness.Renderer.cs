using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using ReTran.Core.Capture;
using ReTran.Core.Serve;
using CaptureFrame = ReTran.Core.Capture.Frame;
using Color = System.Drawing.Color;
using ReTran_App.Core;
using ReTran_App.Services.OverlayWindow;

namespace ReTran.Tests.Perf;

public static partial class AppearanceVerificationHarness
{
    /// <summary>
    /// Measures real Core and native renderer paths at 1920×1080 with sixty deterministic boxes.
    /// Đo đường render Core và native thật ở 1920×1080 với sáu mươi box xác định.
    /// </summary>
    public static async Task<int> RunRendererBenchmarkAsync(string mode, int blur, string evidenceRoot)
    {
        if (blur is < 0 or > 24) throw new ArgumentOutOfRangeException(nameof(blur));
        Directory.CreateDirectory(evidenceRoot);
        Process process = Process.GetCurrentProcess();
        object environment = EnvironmentEvidence();
        MemorySample memoryStart = CaptureMemory(process, collect: true);
        IReadOnlyList<AnnotBox> boxes = CreateCoreBoxes();
        byte[] pixels = CreateScenePixels();

        // Match the legacy warm-up in this same process before measuring Appearance. The delta must
        // exclude baseline capture/JPEG/GDI allocations instead of counting them as wallpaper cost.
        MemorySample baselineWarm;
        using (var baselineAppearance = await CreateAppearanceAsync(evidenceRoot, "off-nowall", 0))
        using (var baselineCapture = CaptureFrame.FromBgra(FrameWidth, FrameHeight, pixels))
        using (var baselineBitmap = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format32bppArgb))
        using (var baselineGraphics = Graphics.FromImage(baselineBitmap))
        {
            var baselineSnapshot = new AnnotSnapshot(FrameWidth, FrameHeight, boxes, true, baselineAppearance.Core);
            var baselineFrame = new OverlayFrame(
                FrameWidth, FrameHeight, DateTime.UtcNow, ToAppBoxes(boxes), true, baselineAppearance.App);
            var baselineAnnotator = new FrameAnnotator();
            await WarmNativeFrame(baselineAppearance, baselineFrame, baselineGraphics);
            for (int index = 0; index < 3; index++)
                baselineAnnotator.Annotate(baselineCapture, baselineSnapshot);
            baselineWarm = CaptureMemory(process, collect: true);
        }

        using var appearance = await CreateAppearanceAsync(evidenceRoot, mode, blur);
        var snapshot = new AnnotSnapshot(FrameWidth, FrameHeight, boxes, true, appearance.Core);
        var frame = new OverlayFrame(
            FrameWidth, FrameHeight, DateTime.UtcNow, ToAppBoxes(boxes), true, appearance.App);
        using var capture = CaptureFrame.FromBgra(FrameWidth, FrameHeight, pixels);
        using var nativeBitmap = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format32bppArgb);
        using var nativeGraphics = Graphics.FromImage(nativeBitmap);
        var annotator = new FrameAnnotator();
        var coreTimes = new List<double>();
        var nativeTimes = new List<double>();
        var batches = new List<object>();
        int consecutiveCorePasses = 0;

        await WarmNativeFrame(appearance, frame, nativeGraphics);
        for (int index = 0; index < 3; index++)
            annotator.Annotate(capture, snapshot);
        MemorySample memoryWarm = CaptureMemory(process, collect: true);

        for (int batch = 1; batch <= 5; batch++)
        {
            for (int index = 0; index < 3; index++)
            {
                annotator.Annotate(capture, snapshot);
                await WarmNativeFrame(appearance, frame, nativeGraphics);
            }

            var coreBatch = new List<double>(20);
            for (int index = 0; index < 20; index++)
            {
                long started = Stopwatch.GetTimestamp();
                annotator.Annotate(capture, snapshot);
                coreBatch.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            coreTimes.AddRange(coreBatch);

            var nativeBatch = new List<double>(150);
            for (int index = 0; index < 150; index++)
            {
                long started = Stopwatch.GetTimestamp();
                await DrawNativeFrame(appearance, frame, nativeGraphics);
                nativeBatch.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            nativeTimes.AddRange(nativeBatch);

            Dictionary<string, object> coreStats = Stats(coreBatch);
            bool corePass = (double)coreStats["averageMs"] <= 40.0;
            consecutiveCorePasses = corePass ? consecutiveCorePasses + 1 : 0;
            batches.Add(new
            {
                batch,
                corePass,
                consecutiveCorePasses,
                coreMs = coreBatch,
                coreStats,
                nativeMs = nativeBatch,
                nativeStats = Stats(nativeBatch),
            });
            if (consecutiveCorePasses >= 3) break;
        }

        MemorySample memorySteady = CaptureMemory(process, collect: true);
        object cpu = await MeasureScriptedCpuAsync(appearance, capture, snapshot, frame, nativeGraphics);
        object? offDelta = mode == "off-nowall"
            ? await MeasureOffNoWallpaperDeltaAsync(appearance, capture, snapshot, frame, nativeGraphics)
            : null;
        MemorySample memoryFinal = CaptureMemory(process, collect: true);
        IReadOnlyList<object> matchedMemoryWindows = await MeasureMatchedMemoryWindowsAsync(
            mode, blur, evidenceRoot, process, pixels, boxes);

        string output = Path.Combine(evidenceRoot, $"renderer-{mode}-blur{blur}.json");
        await WriteJsonAsync(output, new
        {
            kind = "production Core FrameAnnotator + native Win32OverlayHost renderer fixture; no game/capture/OCR",
            environment,
            mode,
            blur,
            revision = appearance.Core.Revision,
            glass = appearance.Core.Glass,
            hasWallpaper = appearance.Core.HasWallpaper,
            boxes = boxes.Count,
            frame = new { width = FrameWidth, height = FrameHeight },
            sourceAssetId = appearance.AssetId,
            sessionPngBytes = appearance.Copy?.LengthBytes ?? 0,
            batches,
            allCoreMs = coreTimes,
            allNativeMs = nativeTimes,
            coreStats = Stats(coreTimes),
            nativeStats = Stats(nativeTimes),
            threeConsecutiveCoreBatchesPassed = consecutiveCorePasses >= 3,
            offscreenNativeDrawP95Passed = (double)Stats(nativeTimes)["p95Ms"] <= 66.7,
            nativePresentationEvidence = "Measured separately by real native-window worker + UpdateLayeredWindow batches, not by this off-screen fixture.",
            scriptedCpu = cpu,
            offNoWallpaperDelta = offDelta,
            memory = new
            {
                start = memoryStart,
                baselineWarm,
                warm = memoryWarm,
                steady = memorySteady,
                final = memoryFinal,
                appearanceWorkingSetDeltaBytes = ComputeBaselineAdjustedDelta(
                    baselineWarm.WorkingSet64, memoryWarm.WorkingSet64),
                appearancePrivateDeltaBytes = ComputeBaselineAdjustedDelta(
                    baselineWarm.PrivateBytes64, memoryWarm.PrivateBytes64),
                steadyWorkingSetGrowthBytes = memoryFinal.WorkingSet64 - memoryWarm.WorkingSet64,
                steadyWorkingSetGrowthIsDiagnostic = true,
                matchedWindows = matchedMemoryWindows,
                scope = "Same-process renderer microbenchmark only; actual App+Core lifecycle and cross-process post-GC retained memory require separate evidence.",
                actualAppCoreRetainedMemoryProven = false,
                noSteadyGrowthProven = false,
                cacheBounds = new
                {
                    appContentRgbaBytes = (long)FrameWidth * FrameHeight * 4,
                    appMaximumTwoSurfacesBytes = 2L * FrameWidth * FrameHeight * 4,
                    coreContentWidth = 1280,
                    coreContentHeight = 720,
                    coreMaximumTwoSurfacesBytes = 2L * 1280 * 720 * 4,
                    coreSourceRgbaBytes = appearance.Core.HasWallpaper ? (long)FrameWidth * FrameHeight * 4 : 0,
                    appPreparedVariantsMaximum = 2,
                    appSessionCopiesMaximum = 2,
                    sessionPngMaximumBytes = 64L * 1024 * 1024,
                },
            },
        });
        Console.WriteLine(output);
        return 0;
    }

    private static async Task WarmNativeFrame(
        FixtureAppearanceContext appearance, OverlayFrame frame, Graphics graphics)
    {
        await DrawNativeFrame(appearance, frame, graphics);
    }

    private static async Task DrawNativeFrame(
        FixtureAppearanceContext appearance, OverlayFrame frame, Graphics graphics)
    {
        if (appearance.App.HasWallpaper) appearance.WallpaperCacheRequests++;
        using var lease = appearance.App.HasWallpaper
            ? await appearance.Cache.GetOrCreateAsync(
                appearance.App, FrameWidth, FrameHeight, CancellationToken.None)
            : null;
        graphics.Clear(Color.Transparent);
        Win32OverlayHost.DrawFrame(graphics, frame, FrameWidth, FrameHeight, lease?.Bitmap);
    }

    private static async Task<object> MeasureScriptedCpuAsync(
        FixtureAppearanceContext appearance,
        CaptureFrame capture,
        AnnotSnapshot currentSnapshot,
        OverlayFrame currentFrame,
        Graphics nativeGraphics)
    {
        using var baselineBitmap = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format32bppArgb);
        using var baselineGraphics = Graphics.FromImage(baselineBitmap);
        var legacySnapshot = currentSnapshot with { Appearance = null };
        var legacyFrame = currentFrame with { Appearance = null };

        // Reuse one annotator per side, as the production long-lived Core does; this also preserves cache behavior.
        CpuWindow baseline = await RunSharedAnnotatorWindow(
            appearance, capture, legacySnapshot, legacyFrame, baselineGraphics, current: false);
        CpuWindow mode = await RunSharedAnnotatorWindow(
            appearance, capture, currentSnapshot, currentFrame, nativeGraphics, current: true);
        return new
        {
            kind = "scripted production App native + Core renderer paths in one benchmark process; 100 frames/side at 10 fps",
            targetFps = 10,
            baseline,
            mode,
            appearanceDeltaLogicalCores = mode.LogicalCores - baseline.LogicalCores,
            deltaPassed = mode.LogicalCores - baseline.LogicalCores <= 0.5,
        };
    }

    private static async Task<CpuWindow> RunSharedAnnotatorWindow(
        FixtureAppearanceContext appearance,
        CaptureFrame capture,
        AnnotSnapshot snapshot,
        OverlayFrame frame,
        Graphics graphics,
        bool current)
    {
        const int frames = 100;
        var annotator = new FrameAnnotator();
        for (int index = 0; index < 3; index++)
        {
            annotator.Annotate(capture, snapshot);
            if (current) await DrawNativeFrame(appearance, frame, graphics);
            else
            {
                graphics.Clear(Color.Transparent);
                Win32OverlayHost.DrawFrame(graphics, frame, FrameWidth, FrameHeight, null);
            }
        }

        Process process = Process.GetCurrentProcess();
        double cpuStart = process.TotalProcessorTime.TotalSeconds;
        long allocatedStart = GC.GetTotalAllocatedBytes(true);
        long wallStart = Stopwatch.GetTimestamp();
        TimeSpan interval = TimeSpan.FromMilliseconds(100);
        TimeSpan next = TimeSpan.Zero;
        var stopwatch = Stopwatch.StartNew();
        int deadlineMisses = 0;
        for (int index = 0; index < frames; index++)
        {
            if (stopwatch.Elapsed - next > interval) deadlineMisses++;
            annotator.Annotate(capture, snapshot);
            if (current) await DrawNativeFrame(appearance, frame, graphics);
            else
            {
                graphics.Clear(Color.Transparent);
                Win32OverlayHost.DrawFrame(graphics, frame, FrameWidth, FrameHeight, null);
            }
            next += interval;
            TimeSpan delay = next - stopwatch.Elapsed;
            if (delay > TimeSpan.Zero) await Task.Delay(delay);
            else if (delay < -interval) next = stopwatch.Elapsed;
        }
        double wallSeconds = Stopwatch.GetElapsedTime(wallStart).TotalSeconds;
        double cpuSeconds = process.TotalProcessorTime.TotalSeconds - cpuStart;
        return new CpuWindow(
            wallSeconds,
            cpuSeconds,
            cpuSeconds / wallSeconds,
            GC.GetTotalAllocatedBytes(true) - allocatedStart,
            deadlineMisses);
    }

    private static async Task<IReadOnlyList<object>> MeasureMatchedMemoryWindowsAsync(
        string mode,
        int blur,
        string evidenceRoot,
        Process process,
        byte[] pixels,
        IReadOnlyList<AnnotBox> boxes)
    {
        var windows = new List<object>(3);
        for (int index = 0; index < 3; index++)
        {
            MemoryLifecycleWindow baseline = await RunMemoryLifecycleWindowAsync(
                "off-nowall", 0, evidenceRoot, process, pixels, boxes);
            MemoryLifecycleWindow current = await RunMemoryLifecycleWindowAsync(
                mode, blur, evidenceRoot, process, pixels, boxes);
            long privateDelta = current.Memory.PrivateBytes64 - baseline.Memory.PrivateBytes64;
            windows.Add(new
            {
                window = index + 1,
                baseline,
                current,
                workingSetDeltaBytes = current.Memory.WorkingSet64 - baseline.Memory.WorkingSet64,
                privateDeltaBytes = privateDelta,
                managedDeltaBytes = current.Memory.ManagedBytes - baseline.Memory.ManagedBytes,
                matchedPrivateDeltaWithin64MiB = Math.Max(0, privateDelta) <= 64L * 1024 * 1024,
            });
        }
        return windows;
    }

    private static async Task<MemoryLifecycleWindow> RunMemoryLifecycleWindowAsync(
        string mode,
        int blur,
        string evidenceRoot,
        Process process,
        byte[] pixels,
        IReadOnlyList<AnnotBox> boxes)
    {
        using var appearance = await CreateAppearanceAsync(evidenceRoot, mode, blur);
        using var capture = CaptureFrame.FromBgra(FrameWidth, FrameHeight, pixels);
        using var bitmap = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        var snapshot = new AnnotSnapshot(FrameWidth, FrameHeight, boxes, true, appearance.Core);
        var frame = new OverlayFrame(
            FrameWidth, FrameHeight, DateTime.UtcNow, ToAppBoxes(boxes), true, appearance.App);
        var annotator = new FrameAnnotator();
        for (int index = 0; index < 30; index++)
        {
            annotator.Annotate(capture, snapshot);
            await DrawNativeFrame(appearance, frame, graphics);
            await Task.Delay(100);
        }
        MemorySample steady = CaptureMemory(process, collect: true);
        return new MemoryLifecycleWindow(
            steady,
            CountFiles(Path.Combine(appearance.RootPath, "sessions")),
            appearance.WallpaperCacheRequests);
    }

    private sealed record MemoryLifecycleWindow(
        MemorySample Memory,
        int SessionCopies,
        long WallpaperCacheRequests);

    private static async Task<object> MeasureOffNoWallpaperDeltaAsync(
        FixtureAppearanceContext appearance,
        CaptureFrame capture,
        AnnotSnapshot currentSnapshot,
        OverlayFrame currentFrame,
        Graphics nativeGraphics)
    {
        const int pairs = 200;
        string sessionRoot = Path.Combine(appearance.RootPath, "sessions");
        int sessionCopiesBefore = CountFiles(sessionRoot);
        long wallpaperRequestsBefore = appearance.WallpaperCacheRequests;
        var legacySnapshot = currentSnapshot with { Appearance = null };
        var legacyFrame = currentFrame with { Appearance = null };
        var legacyCore = new FrameAnnotator();
        var currentCore = new FrameAnnotator();
        var legacyCoreTimes = new List<double>(pairs);
        var currentCoreTimes = new List<double>(pairs);
        var legacyNativeTimes = new List<double>(pairs);
        var currentNativeTimes = new List<double>(pairs);
        using var legacyBitmap = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format32bppArgb);
        using var legacyGraphics = Graphics.FromImage(legacyBitmap);

        for (int index = 0; index < pairs; index++)
        {
            bool currentFirst = index % 2 == 1;
            if (currentFirst)
            {
                currentCoreTimes.Add(Time(() => currentCore.Annotate(capture, currentSnapshot)));
                currentNativeTimes.Add(await TimeAsync(() => DrawNativeFrame(appearance, currentFrame, nativeGraphics)));
                legacyCoreTimes.Add(Time(() => legacyCore.Annotate(capture, legacySnapshot)));
                legacyNativeTimes.Add(Time(() =>
                {
                    legacyGraphics.Clear(Color.Transparent);
                    Win32OverlayHost.DrawFrame(legacyGraphics, legacyFrame, FrameWidth, FrameHeight, null);
                }));
            }
            else
            {
                legacyCoreTimes.Add(Time(() => legacyCore.Annotate(capture, legacySnapshot)));
                legacyNativeTimes.Add(Time(() =>
                {
                    legacyGraphics.Clear(Color.Transparent);
                    Win32OverlayHost.DrawFrame(legacyGraphics, legacyFrame, FrameWidth, FrameHeight, null);
                }));
                currentCoreTimes.Add(Time(() => currentCore.Annotate(capture, currentSnapshot)));
                currentNativeTimes.Add(await TimeAsync(() => DrawNativeFrame(appearance, currentFrame, nativeGraphics)));
            }
        }

        double coreDelta = PercentDelta(legacyCoreTimes, currentCoreTimes);
        double nativeDelta = PercentDelta(legacyNativeTimes, currentNativeTimes);
        int sessionCopiesCreated = CountFiles(sessionRoot) - sessionCopiesBefore;
        long wallpaperCacheRequests = appearance.WallpaperCacheRequests - wallpaperRequestsBefore;
        return new
        {
            pairs,
            baseline = "Appearance=null legacy path interleaved with valid Off/no-wallpaper; alternate ordering",
            legacyCoreMs = legacyCoreTimes,
            currentCoreMs = currentCoreTimes,
            legacyNativeMs = legacyNativeTimes,
            currentNativeMs = currentNativeTimes,
            coreDeltaPercent = coreDelta,
            nativeDeltaPercent = nativeDelta,
            corePassed = coreDelta <= 5.0,
            nativePassed = nativeDelta <= 5.0,
            sessionCopiesCreated,
            wallpaperCacheRequests,
            assetAndCacheWorkPassed = sessionCopiesCreated == 0 && wallpaperCacheRequests == 0,
            cacheGrowthEvidence = "Session files and native cache calls are measured at their real boundaries; RSS remains diagnostic.",
        };
    }

    private static int CountFiles(string path) =>
        Directory.Exists(path) ? Directory.GetFiles(path, "*.png", SearchOption.TopDirectoryOnly).Length : 0;

    private static double Time(Action action)
    {
        long started = Stopwatch.GetTimestamp();
        action();
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private static async Task<double> TimeAsync(Func<Task> action)
    {
        long started = Stopwatch.GetTimestamp();
        await action();
        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private static double PercentDelta(IEnumerable<double> baseline, IEnumerable<double> current)
    {
        double baselineMean = baseline.Average();
        return baselineMean <= 0 ? 0 : (current.Average() / baselineMean - 1d) * 100d;
    }

    private static MemorySample CaptureMemory(Process process, bool collect)
    {
        if (collect)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        process.Refresh();
        return new MemorySample(
            DateTime.UtcNow,
            process.WorkingSet64,
            process.PrivateMemorySize64,
            GC.GetTotalMemory(false),
            GC.GetTotalAllocatedBytes(true));
    }

    private sealed record CpuWindow(
        double WallSeconds,
        double CpuSeconds,
        double LogicalCores,
        long AllocatedBytes,
        int DeadlineMisses);

    private sealed record MemorySample(
        DateTime TimestampUtc,
        long WorkingSet64,
        long PrivateBytes64,
        long ManagedBytes,
        long TotalAllocatedBytes);
}
