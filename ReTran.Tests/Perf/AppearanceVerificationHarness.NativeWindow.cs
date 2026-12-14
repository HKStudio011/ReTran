using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ReTran.Core.Serve;
using ReTran_App.Core;
using ReTran_App.Services.Appearance;
using ReTran_App.Services.OverlayWindow;
using Color = System.Drawing.Color;

namespace ReTran.Tests.Perf;

public static partial class AppearanceVerificationHarness
{
    private static readonly MethodInfo NativeEnqueue = typeof(Win32OverlayHost).GetMethod(
        "Enqueue", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Win32OverlayHost.Enqueue was not found.");
    private static readonly FieldInfo NativeHwnd = typeof(Win32OverlayHost).GetField(
        "_hwnd", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Win32OverlayHost._hwnd was not found.");
    private static readonly FieldInfo NativeWallpaperCache = typeof(Win32OverlayHost).GetField(
        "_wallpaperCache", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Win32OverlayHost._wallpaperCache was not found.");

    internal static (int Width, int Height) NativeBenchmarkViewport => (FrameWidth, FrameHeight);

    /// <summary>
    /// Validates a real layered native window over two controlled backgrounds and measures its worker presentation path.
    /// Kiểm tra cửa sổ native layered thật trên hai nền xác định và đo đường trình bày trên worker.
    /// </summary>
    public static async Task<int> RunNativeWindowBenchmarkAsync(string mode, int blur, string evidenceRoot)
    {
        (int width, int height) = NativeBenchmarkViewport;
        Directory.CreateDirectory(evidenceRoot);
        using var appearance = await CreateAppearanceAsync(evidenceRoot, mode, blur);
        IReadOnlyList<AnnotBox> coreBoxes = CreateCoreBoxes();
        var frame = new OverlayFrame(
            FrameWidth, FrameHeight, DateTime.UtcNow, ToAppBoxes(coreBoxes), true, appearance.App);
        var empty = frame with { Boxes = Array.Empty<OverlayBox>() };
        using var host = new Win32OverlayHost(appearance.Store);
        host.Create();
        host.CreateMenu();
        host.ShowMenu(0, 0, width, height);
        host.Show(0, 0, width, height);
        await DrainNativeWorker(host);
        await WaitForNativeWallpaperReady(host, frame, width, height);

        using var expected = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (Graphics graphics = Graphics.FromImage(expected))
        using (var wallpaper = appearance.App.HasWallpaper
            ? await appearance.Cache.GetOrCreateAsync(appearance.App, width, height, CancellationToken.None)
            : null)
        {
            ConfigureNativeGraphics(graphics);
            Win32OverlayHost.DrawFrame(graphics, frame, width, height, wallpaper?.Bitmap);
        }

        await DrawBackdrop(host, width, height, Color.Black);
        await DrawAndDrain(host, empty, width, height);
        byte[] emptyBlack = await CaptureNativeOverlay(host, width, height);
        await DrawAndDrain(host, frame, width, height);
        byte[] styleBlack = await CaptureNativeOverlay(host, width, height);
        await DrawAndDrain(host, frame with { Appearance = null }, width, height);
        byte[] legacyBlack = await CaptureNativeOverlay(host, width, height);

        await DrawAndDrain(host, empty, width, height);
        await DrawBackdrop(host, width, height, Color.White);
        byte[] emptyWhite = await CaptureNativeOverlay(host, width, height);
        await DrawAndDrain(host, frame, width, height);
        byte[] styleWhite = await CaptureNativeOverlay(host, width, height);
        await DrawAndDrain(host, frame with { Appearance = null }, width, height);
        byte[] legacyWhite = await CaptureNativeOverlay(host, width, height);
        await PositionNativeWindow(host, 0, 0, width, height);

        bool fullOutsidePillAlphaPassed = EvaluatePresentationAlphaMask(
            expected, emptyBlack, styleBlack, emptyWhite, styleWhite,
            out long outsideChanges, out long missingChanges);
        object missingEvidence = PresentationMissingEvidence(
            expected, emptyBlack, styleBlack, emptyWhite, styleWhite);
        long styleLegacyDifferentPixels = CountDifferentPixelBytes(styleBlack, legacyBlack)
            + CountDifferentPixelBytes(styleWhite, legacyWhite);
        bool styleSpecificOutputPassed = mode == "off-nowall"
            ? styleLegacyDifferentPixels == 0
            : styleLegacyDifferentPixels > 0;

        // No capture or image allocation participates in the timed presentation window.
        for (int index = 0; index < 12; index++) await DrawAndDrain(host, frame, width, height);
        await Task.Delay(500);
        await DrainNativeWorker(host);
        var workerPresentationMs = new List<double>(150);
        var presentationIntervalsMs = new List<double>(149);
        var cadence = Stopwatch.StartNew();
        TimeSpan interval = TimeSpan.FromMilliseconds(1000d / 15d);
        TimeSpan next = TimeSpan.Zero;
        long previousStarted = 0;
        for (int index = 0; index < 150; index++)
        {
            TimeSpan delay = next - cadence.Elapsed;
            if (delay > TimeSpan.Zero) await Task.Delay(delay);
            long started = Stopwatch.GetTimestamp();
            if (index > 0) presentationIntervalsMs.Add(Stopwatch.GetElapsedTime(previousStarted, started).TotalMilliseconds);
            previousStarted = started;
            host.Draw(frame, width, height);
            workerPresentationMs.Add(await DrainNativeWorker(host, started));
            next += interval;
        }

        Dictionary<string, object> workerStats = Stats(workerPresentationMs);
        bool nativeP95Passed = (double)workerStats["p95Ms"] <= 66.7;
        bool allPassed = fullOutsidePillAlphaPassed && styleSpecificOutputPassed && nativeP95Passed;
        string output = Path.Combine(evidenceRoot, $"native-window-{mode}-blur{blur}-{width}x{height}.json");
        await WriteJsonAsync(output, new
        {
            kind = "real Win32OverlayHost ReTranOverlay over controlled ReTranMenu black/white backgrounds; overlay bounds only; no capture images persisted",
            environment = EnvironmentEvidence(),
            mode,
            blur,
            revision = appearance.App.Revision,
            glass = appearance.App.Glass,
            hasWallpaper = appearance.App.HasWallpaper,
            viewport = new { width, height },
            captureOracle = new
            {
                method = "union of changed BGRA pixels against empty overlay on black and white backgrounds over four visible 960x540 capture tiles, compared with the full expected per-pixel alpha mask",
                captureTiles = new
                {
                    columns = 2,
                    rows = 2,
                    tileWidth = 960,
                    tileHeight = 540,
                    desktopWidth = NativeCaptureMethods.GetSystemMetrics(0),
                    desktopHeight = NativeCaptureMethods.GetSystemMetrics(1),
                },
                outsideChanges,
                missingChanges,
                missingEvidence,
                expectedTransparentPixels = CountTransparentPixels(expected),
                emptyBlackSha256 = Convert.ToHexString(SHA256.HashData(emptyBlack)),
                styleBlackSha256 = Convert.ToHexString(SHA256.HashData(styleBlack)),
                legacyBlackSha256 = Convert.ToHexString(SHA256.HashData(legacyBlack)),
                emptyWhiteSha256 = Convert.ToHexString(SHA256.HashData(emptyWhite)),
                styleWhiteSha256 = Convert.ToHexString(SHA256.HashData(styleWhite)),
                legacyWhiteSha256 = Convert.ToHexString(SHA256.HashData(legacyWhite)),
            },
            fullOutsidePillAlphaPassed,
            styleLegacyDifferentPixels,
            styleSpecificOutputPassed,
            targetFps = 15,
            workerPresentationMs,
            workerPresentationStats = workerStats,
            presentationIntervalsMs,
            presentationIntervalStats = Stats(presentationIntervalsMs),
            nativeP95Passed,
            allPassed,
        });
        Console.WriteLine(output);
        return allPassed ? 0 : 2;
    }

    internal static bool EvaluatePresentationAlphaMask(
        Bitmap expected,
        ReadOnlySpan<byte> emptyBlack,
        ReadOnlySpan<byte> styleBlack,
        ReadOnlySpan<byte> emptyWhite,
        ReadOnlySpan<byte> styleWhite,
        out long outsideChanges,
        out long missingChanges)
    {
        outsideChanges = 0;
        missingChanges = 0;
        byte[] expectedPixels = ReadPixels(expected);
        int length = expectedPixels.Length;
        if (emptyBlack.Length != length || styleBlack.Length != length
            || emptyWhite.Length != length || styleWhite.Length != length)
        {
            throw new ArgumentException("All native presentation buffers must match the expected bitmap size.");
        }
        for (int index = 0; index < length; index += 4)
        {
            bool changed = !emptyBlack.Slice(index, 4).SequenceEqual(styleBlack.Slice(index, 4))
                || !emptyWhite.Slice(index, 4).SequenceEqual(styleWhite.Slice(index, 4));
            bool expectedOpaque = expectedPixels[index + 3] != 0;
            if (expectedOpaque && !changed) missingChanges++;
            if (!expectedOpaque && changed) outsideChanges++;
        }
        return outsideChanges == 0 && missingChanges == 0;
    }

    private static object PresentationMissingEvidence(
        Bitmap expected,
        ReadOnlySpan<byte> emptyBlack,
        ReadOnlySpan<byte> styleBlack,
        ReadOnlySpan<byte> emptyWhite,
        ReadOnlySpan<byte> styleWhite)
    {
        byte[] expectedPixels = ReadPixels(expected);
        var byAlpha = new Dictionary<int, long>();
        var byRow = new Dictionary<int, long>();
        var samples = new List<object>();
        for (int index = 0; index < expectedPixels.Length; index += 4)
        {
            bool changed = !emptyBlack.Slice(index, 4).SequenceEqual(styleBlack.Slice(index, 4))
                || !emptyWhite.Slice(index, 4).SequenceEqual(styleWhite.Slice(index, 4));
            int alpha = expectedPixels[index + 3];
            if (alpha == 0 || changed) continue;
            byAlpha[alpha] = byAlpha.GetValueOrDefault(alpha) + 1;
            int pixel = index / 4;
            int x = pixel % expected.Width;
            int y = pixel / expected.Width;
            byRow[y] = byRow.GetValueOrDefault(y) + 1;
            if (samples.Count < 12)
            {
                samples.Add(new
                {
                    x, y,
                    expectedBgra = Convert.ToHexString(expectedPixels.AsSpan(index, 4)),
                    emptyBlackBgra = emptyBlack.Slice(index, 4).ToArray(),
                    styleBlackBgra = styleBlack.Slice(index, 4).ToArray(),
                    emptyWhiteBgra = emptyWhite.Slice(index, 4).ToArray(),
                    styleWhiteBgra = styleWhite.Slice(index, 4).ToArray(),
                });
            }
        }
        return new
        {
            byAlpha = byAlpha.OrderBy(pair => pair.Key).ToDictionary(pair => pair.Key, pair => pair.Value),
            byRow = byRow.OrderByDescending(pair => pair.Value).Take(12)
                .ToDictionary(pair => pair.Key, pair => pair.Value),
            samples,
        };
    }

    private static async Task WaitForNativeWallpaperReady(
        Win32OverlayHost host, OverlayFrame frame, int width, int height)
    {
        if (frame.Appearance is not { HasWallpaper: true } appearance) return;
        var cache = (WallpaperRenderCache?)NativeWallpaperCache.GetValue(host)
            ?? throw new InvalidOperationException("The wallpaper-capable host has no render cache.");
        for (int attempt = 0; attempt < 200; attempt++)
        {
            await DrawAndDrain(host, frame, width, height);
            if (cache.IsReady(appearance, width, height))
            {
                await DrainNativeWorker(host);
                return;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException($"Native wallpaper revision {appearance.Revision} was not ready within five seconds.");
    }

    private static async Task DrawBackdrop(Win32OverlayHost host, int width, int height, Color color)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap)) graphics.Clear(color);
        host.DrawMenu(bitmap);
        await DrainNativeWorker(host);
        host.Show(0, 0, width, height);
        await DrainNativeWorker(host);
        nint hwnd = (nint)(NativeHwnd.GetValue(host) ?? 0);
        if (!NativeCaptureMethods.SetWindowPos(hwnd, NativeCaptureMethods.HwndTopmost,
            0, 0, 0, 0, NativeCaptureMethods.SwpNoMove | NativeCaptureMethods.SwpNoSize
                | NativeCaptureMethods.SwpNoActivate)
            || !NativeCaptureMethods.SetWindowPos(host.MenuHwnd, hwnd,
                0, 0, 0, 0, NativeCaptureMethods.SwpNoMove | NativeCaptureMethods.SwpNoSize
                    | NativeCaptureMethods.SwpNoActivate))
        {
            throw new InvalidOperationException("Could not place ReTranOverlay directly above its controlled backdrop.");
        }
    }

    private static async Task DrawAndDrain(
        Win32OverlayHost host, OverlayFrame frame, int width, int height)
    {
        host.Draw(frame, width, height);
        await DrainNativeWorker(host);
    }

    private static async Task<double> DrainNativeWorker(Win32OverlayHost host, long? started = null)
    {
        using var done = new ManualResetEventSlim(false);
        double elapsed = 0;
        long start = started ?? Stopwatch.GetTimestamp();
        var sentinel = new Action(() =>
        {
            elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            done.Set();
        });
        NativeEnqueue.Invoke(host, [sentinel]);
        bool completed = await Task.Run(() => done.Wait(TimeSpan.FromSeconds(10)));
        if (!completed) throw new TimeoutException("The native overlay worker did not drain within 10 seconds.");
        return elapsed;
    }

    private static void ConfigureNativeGraphics(Graphics graphics)
    {
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        graphics.Clear(Color.Transparent);
    }

    private static async Task<byte[]> CaptureNativeOverlay(
        Win32OverlayHost host, int expectedWidth, int expectedHeight)
    {
        nint hwnd = (nint)(NativeHwnd.GetValue(host) ?? 0);
        if (hwnd == 0) throw new InvalidOperationException("The harness ReTranOverlay was not created.");
        int screenWidth = NativeCaptureMethods.GetSystemMetrics(0);
        int screenHeight = NativeCaptureMethods.GetSystemMetrics(1);
        IReadOnlyList<NativeCaptureTile> tiles = GetNativeCaptureTiles(
            expectedWidth, expectedHeight, screenWidth, screenHeight);
        var full = new byte[expectedWidth * expectedHeight * 4];
        foreach (NativeCaptureTile tile in tiles)
        {
            await PositionNativeWindow(host, tile.WindowX, tile.WindowY, expectedWidth, expectedHeight);
            if (!NativeCaptureMethods.GetWindowRect(hwnd, out NativeCaptureMethods.Rect rect))
                throw new InvalidOperationException("GetWindowRect failed for ReTranOverlay.");
            if (rect.Right - rect.Left != expectedWidth || rect.Bottom - rect.Top != expectedHeight
                || rect.Left != tile.WindowX || rect.Top != tile.WindowY)
            {
                throw new InvalidOperationException("ReTranOverlay did not reach its requested capture-tile position.");
            }
            using var bitmap = new Bitmap(tile.Width, tile.Height, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(0, 0, 0, 0, bitmap.Size);
            byte[] captured = ReadPixels(bitmap);
            for (int y = 0; y < tile.Height; y++)
            {
                Buffer.BlockCopy(
                    captured,
                    y * tile.Width * 4,
                    full,
                    ((tile.SourceY + y) * expectedWidth + tile.SourceX) * 4,
                    tile.Width * 4);
            }
        }
        return full;
    }

    internal static IReadOnlyList<NativeCaptureTile> GetNativeCaptureTiles(
        int width, int height, int screenWidth, int screenHeight)
    {
        int halfWidth = (width + 1) / 2;
        int halfHeight = (height + 1) / 2;
        var tiles = new List<NativeCaptureTile>(4);
        for (int sourceY = 0; sourceY < height; sourceY += halfHeight)
        for (int sourceX = 0; sourceX < width; sourceX += halfWidth)
        {
            int tileWidth = Math.Min(halfWidth, width - sourceX);
            int tileHeight = Math.Min(halfHeight, height - sourceY);
            if (tileWidth > screenWidth || tileHeight > screenHeight)
                throw new InvalidOperationException("The desktop is too small for a native capture tile.");
            tiles.Add(new NativeCaptureTile(
                sourceX, sourceY, -sourceX, -sourceY, tileWidth, tileHeight));
        }
        return tiles;
    }

    private static async Task PositionNativeWindow(
        Win32OverlayHost host, int x, int y, int width, int height)
    {
        host.ShowMenu(x, y, width, height);
        host.Show(x, y, width, height);
        await DrainNativeWorker(host);
        nint hwnd = (nint)(NativeHwnd.GetValue(host) ?? 0);
        if (!NativeCaptureMethods.SetWindowPos(hwnd, NativeCaptureMethods.HwndTopmost,
            0, 0, 0, 0, NativeCaptureMethods.SwpNoMove | NativeCaptureMethods.SwpNoSize
                | NativeCaptureMethods.SwpNoActivate)
            || !NativeCaptureMethods.SetWindowPos(host.MenuHwnd, hwnd,
                0, 0, 0, 0, NativeCaptureMethods.SwpNoMove | NativeCaptureMethods.SwpNoSize
                    | NativeCaptureMethods.SwpNoActivate))
        {
            throw new InvalidOperationException("Could not position ReTranOverlay above its controlled backdrop.");
        }
        int result = NativeCaptureMethods.DwmFlush();
        if (result < 0) throw new InvalidOperationException($"DwmFlush failed with HRESULT 0x{result:X8}.");
    }

    internal sealed record NativeCaptureTile(
        int SourceX,
        int SourceY,
        int WindowX,
        int WindowY,
        int Width,
        int Height);

    private static long CountDifferentPixelBytes(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length) return -1;
        long differences = 0;
        for (int index = 0; index < left.Length; index += 4)
            if (!left.Slice(index, 4).SequenceEqual(right.Slice(index, 4))) differences++;
        return differences;
    }

    private static long CountTransparentPixels(Bitmap bitmap)
    {
        byte[] pixels = ReadPixels(bitmap);
        long count = 0;
        for (int index = 3; index < pixels.Length; index += 4)
            if (pixels[index] == 0) count++;
        return count;
    }

    private static class NativeCaptureMethods
    {
        internal static readonly nint HwndTopmost = new(-1);
        internal const uint SwpNoSize = 0x0001;
        internal const uint SwpNoMove = 0x0002;
        internal const uint SwpNoActivate = 0x0010;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetWindowRect(nint hwnd, out Rect rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetWindowPos(
            nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        internal static extern int GetSystemMetrics(int index);

        [DllImport("dwmapi.dll")]
        internal static extern int DwmFlush();

        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect
        {
            internal int Left;
            internal int Top;
            internal int Right;
            internal int Bottom;
        }
    }
}
