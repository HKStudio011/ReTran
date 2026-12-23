using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ReTran.Core.Capture;
using ReTran.Core.Serve;
using CaptureFrame = ReTran.Core.Capture.Frame;
using Color = System.Drawing.Color;
using Point = System.Drawing.Point;
using ImageFormat = System.Drawing.Imaging.ImageFormat;
using ReTran_App.Core;
using ReTran_App.Services.OverlayWindow;
using CoreAppearance = ReTran.Core.Serve.OverlayAppearance;
using AppAppearance = ReTran_App.Services.Appearance.OverlayAppearanceSnapshot;
using CoreStyle = ReTran.Core.Serve.BoxAnnotationStyle;
using AppStyle = ReTran_App.Services.OverlayWindow.BoxAnnotationStyle;

namespace ReTran.Tests.Perf;

public static partial class AppearanceVerificationHarness
{
    /// <summary>
    /// Emits cross-surface golden images and full-cover exact-box geometry, alpha and fallback evidence for all US3 material modes.
    /// Xuất golden cross-surface và bằng chứng full-cover exact-box geometry, alpha và fallback cho mọi material mode US3.
    /// </summary>
    public static async Task<int> RunCrossSurfaceFixturesAsync(string evidenceRoot)
    {
        Directory.CreateDirectory(evidenceRoot);
        var results = new List<object>();
        bool allPassed = true;
        foreach (string mode in new[] { "off-nowall", "off-wall", "transparent", "frosted" })
        {
            string modeRoot = Path.Combine(evidenceRoot, mode);
            Directory.CreateDirectory(modeRoot);
            using var appearance = await CreateAppearanceAsync(modeRoot, mode, 8);
            IReadOnlyList<AnnotBox> boxes = CreateCoreBoxes();
            var snapshot = new AnnotSnapshot(FrameWidth, FrameHeight, boxes, true, appearance.Core);
            var frame = new OverlayFrame(
                FrameWidth, FrameHeight, DateTime.UtcNow, ToAppBoxes(boxes), true, appearance.App);
            using var coreCache = new CoreWallpaperCache();
            using var coreSurface = coreCache.Acquire(appearance.Core, 1280, 720);
            using var coreBitmap = new Bitmap(1280, 720, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(coreBitmap))
            {
                graphics.Clear(Color.Transparent);
                FrameAnnotator.DrawBoxes(graphics, snapshot, 1280f / FrameWidth, 1280, 720, coreSurface?.Bitmap);
            }
            string corePath = Path.Combine(modeRoot, "core-60-transparent.png");
            coreBitmap.Save(corePath, ImageFormat.Png);

            using var nativeBitmap = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(nativeBitmap))
                await DrawNativeFrame(appearance, frame, graphics);
            string nativePath = Path.Combine(modeRoot, "native-60-transparent.png");
            nativeBitmap.Save(nativePath, ImageFormat.Png);

            using var nativeGoldenSurface = appearance.App.HasWallpaper
                ? await appearance.Cache.GetOrCreateAsync(appearance.App, 1280, 720, CancellationToken.None)
                : null;
            using var nativeGolden = new Bitmap(1280, 720, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(nativeGolden))
            {
                graphics.Clear(Color.Transparent);
                Win32OverlayHost.DrawFrame(graphics, frame, 1280, 720, nativeGoldenSurface?.Bitmap);
            }
            string nativeGoldenPath = Path.Combine(modeRoot, "native-60-1280-transparent.png");
            nativeGolden.Save(nativeGoldenPath, ImageFormat.Png);

            using var coreLegacy = new Bitmap(1280, 720, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(coreLegacy))
            {
                graphics.Clear(Color.Transparent);
                FrameAnnotator.DrawBoxes(graphics, snapshot with { Appearance = null },
                    1280f / FrameWidth, 1280, 720, wallpaper: null);
            }
            using var nativeLegacy = new Bitmap(1280, 720, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(nativeLegacy))
            {
                graphics.Clear(Color.Transparent);
                Win32OverlayHost.DrawFrame(graphics, frame with { Appearance = null }, 1280, 720, null);
            }

            using var capture = CaptureFrame.FromBgra(FrameWidth, FrameHeight, CreateScenePixels());
            AnnotatedFrame jpeg = new FrameAnnotator().Annotate(capture, snapshot);
            string jpegPath = Path.Combine(modeRoot, "core-60-preview.jpg");
            await File.WriteAllBytesAsync(jpegPath, jpeg.Jpeg);

            PixelDifference coreNativeDifference = ComparePixels(coreBitmap, nativeGolden);
            AlphaMaskDifference coreAlpha = CompareAlphaMask(coreLegacy, coreBitmap);
            AlphaMaskDifference nativeAlpha = CompareAlphaMask(nativeLegacy, nativeGolden);
            long coreChangedFromLegacy = CountDifferentPixels(coreLegacy, coreBitmap);
            long nativeChangedFromLegacy = CountDifferentPixels(nativeLegacy, nativeGolden);
            bool fullOutsidePillAlphaPassed = coreAlpha.Passed && nativeAlpha.Passed;
            bool coreNativePixelParityPassed = coreNativeDifference.DifferentPixels == 0;
            bool legacyGeometryTextTickPassed = fullOutsidePillAlphaPassed
                && TextLayoutAndTicksMatch(snapshot, frame, coreBitmap, nativeGolden);
            bool styleSpecificOutputPassed = mode == "off-nowall"
                ? coreChangedFromLegacy == 0 && nativeChangedFromLegacy == 0 && coreNativePixelParityPassed
                : coreChangedFromLegacy > 0 && nativeChangedFromLegacy > 0 && coreNativePixelParityPassed;
            bool alphaOutside = fullOutsidePillAlphaPassed; // Retained as a compatibility summary field.
            int nativeLayoutCount = OverlayLayout.Render(frame, FrameWidth, FrameHeight).Count;
            bool mainPassed = appearance.Core.Revision == appearance.App.Revision
                && appearance.Core.Revision == FixtureRevision
                && boxes.Count == 60 && nativeLayoutCount == 60
                && fullOutsidePillAlphaPassed && coreNativePixelParityPassed
                && legacyGeometryTextTickPassed && styleSpecificOutputPassed
                && jpeg.Width == 1280 && jpeg.Height == 720;

            var edgeBoxes = new[]
            {
                new AnnotBox(0.10, 0.10, 0.15, 0.04, string.Empty, string.Empty),
                new AnnotBox(0.40, 0.40, 0.003, 0.008, "T", "T"),
            };
            var edgeSnapshot = new AnnotSnapshot(FrameWidth, FrameHeight, edgeBoxes, true, appearance.Core);
            using var coreEdge = new Bitmap(1280, 720, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(coreEdge))
            {
                graphics.Clear(Color.Transparent);
                FrameAnnotator.DrawBoxes(graphics, edgeSnapshot, 1280f / FrameWidth, 1280, 720, coreSurface?.Bitmap);
            }
            string coreEdgePath = Path.Combine(modeRoot, "core-empty-tiny.png");
            coreEdge.Save(coreEdgePath, ImageFormat.Png);

            var nativeEdgeBoxes = edgeBoxes.Select(box => new DrawBox(
                box.X * FrameWidth, box.Y * FrameHeight, box.W * FrameWidth, box.H * FrameHeight,
                box.Translated ?? box.Text, box.IsParagraph, true)).ToArray();
            using var nativeEdge = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format32bppArgb);
            using var nativeSurface = appearance.App.HasWallpaper
                ? await appearance.Cache.GetOrCreateAsync(
                    appearance.App, FrameWidth, FrameHeight, CancellationToken.None)
                : null;
            using (Graphics graphics = Graphics.FromImage(nativeEdge))
            {
                graphics.Clear(Color.Transparent);
                Win32OverlayHost.DrawBoxes(
                    graphics, nativeEdgeBoxes, FrameWidth, FrameHeight, appearance.App,
                    new RectangleF(0, 0, FrameWidth, FrameHeight), nativeSurface?.Bitmap);
            }
            string nativeEdgePath = Path.Combine(modeRoot, "native-empty-tiny.png");
            nativeEdge.Save(nativeEdgePath, ImageFormat.Png);

            var squareFrame = frame with { FrameWidth = 1080, FrameHeight = 1080 };
            (double squareX, double squareY, double squareW, double squareH) =
                OverlayLayout.ContentRect(squareFrame, FrameWidth, FrameHeight);
            using var squareNative = new Bitmap(FrameWidth, FrameHeight, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(squareNative))
            {
                graphics.Clear(Color.Transparent);
                Win32OverlayHost.DrawFrame(graphics, squareFrame, FrameWidth, FrameHeight, nativeSurface?.Bitmap);
            }
            string squarePath = Path.Combine(modeRoot, "native-square-in-16x9.png");
            squareNative.Save(squarePath, ImageFormat.Png);
            bool squarePassed = Math.Abs(squareX - 420) < 0.001 && Math.Abs(squareY) < 0.001
                && Math.Abs(squareW - 1080) < 0.001 && Math.Abs(squareH - 1080) < 0.001;

            var resizedContent = OverlayLayout.ContentRect(frame, 1080, 1080);
            bool resizePassed = Math.Abs(resizedContent.Y - 236.25) < 0.001
                && Math.Abs(resizedContent.W - 1080) < 0.001
                && Math.Abs(resizedContent.H - 607.5) < 0.001;

            string missingPath = Path.Combine(modeRoot, "missing.png");
            string corruptPath = Path.Combine(modeRoot, "corrupt.png");
            await File.WriteAllBytesAsync(corruptPath, [1, 2, 3, 4, 5]);
            var requested = new CoreAppearance(
                appearance.Core.Glass, 60, "fill", 25, 8, true, FixtureRevision, false);
            CoreAppearance missing = requested.ValidateWallpaper(missingPath, TextWriter.Null);
            CoreAppearance corrupt = requested.ValidateWallpaper(corruptPath, TextWriter.Null);
            bool fallbackPassed = !missing.HasWallpaper && !corrupt.HasWallpaper
                && missing.ToWire().ToJsonString() == corrupt.ToWire().ToJsonString();
            using var missingCapture = CaptureFrame.FromBgra(FrameWidth, FrameHeight, CreateScenePixels());
            using var corruptCapture = CaptureFrame.FromBgra(FrameWidth, FrameHeight, CreateScenePixels());
            byte[] missingJpeg = new FrameAnnotator().Annotate(
                missingCapture, snapshot with { Appearance = missing }).Jpeg;
            byte[] corruptJpeg = new FrameAnnotator().Annotate(
                corruptCapture, snapshot with { Appearance = corrupt }).Jpeg;
            fallbackPassed &= missingJpeg.AsSpan().SequenceEqual(corruptJpeg);
            string fallbackPath = Path.Combine(modeRoot, "core-missing-fallback.jpg");
            await File.WriteAllBytesAsync(fallbackPath, missingJpeg);

            bool passed = mainPassed && squarePassed && resizePassed && fallbackPassed;
            allPassed &= passed;
            results.Add(new
            {
                mode,
                revision = appearance.Core.Revision,
                glass = appearance.Core.Glass,
                blur = appearance.Core.Blur,
                hasWallpaper = appearance.Core.HasWallpaper,
                boxes = boxes.Count,
                nativeLayoutCount,
                alphaOutside,
                fullOutsidePillAlphaPassed,
                coreNativePixelParityPassed,
                legacyGeometryTextTickPassed,
                styleSpecificOutputPassed,
                coreNativeDifferentPixels = coreNativeDifference.DifferentPixels,
                coreNativeFirstDifference = coreNativeDifference.FirstDifference,
                coreAlphaMask = coreAlpha,
                nativeAlphaMask = nativeAlpha,
                coreChangedFromLegacyPixels = coreChangedFromLegacy,
                nativeChangedFromLegacyPixels = nativeChangedFromLegacy,
                mainPassed,
                squareContent = new { x = squareX, y = squareY, width = squareW, height = squareH },
                squarePassed,
                resizeContent = new { x = resizedContent.X, y = resizedContent.Y, width = resizedContent.W, height = resizedContent.H },
                resizePassed,
                missingCorruptFallbackPassed = fallbackPassed,
                previewJpegSha256 = Convert.ToHexString(SHA256.HashData(jpeg.Jpeg)),
                files = new[]
                {
                    corePath, nativePath, nativeGoldenPath, jpegPath, coreEdgePath, nativeEdgePath, squarePath, fallbackPath,
                },
                paragraphFixture = "box 58; long paragraph exercises exact-box font-fit and floor-size truncation",
                tinyFixture = "box 59 plus dedicated empty/tiny fixture; corner ticks retained by renderer golden",
                continuousCropFixture = "shared content-sized surface clipped by final full-cover boxes; exact pixel regressions run in focused C#/Node suites",
                passed,
            });
        }

        string output = Path.Combine(evidenceRoot, "cross-surface.json");
        await WriteJsonAsync(output, new
        {
            kind = "real Core/native GDI+ golden fixtures; browser/OBS evidence is recorded separately",
            environment = EnvironmentEvidence(),
            revision = FixtureRevision,
            frame = new { width = FrameWidth, height = FrameHeight, boxes = 60 },
            results,
            allPassed,
        });
        Console.WriteLine(output);
        return allPassed ? 0 : 2;
    }

    private static bool TextLayoutAndTicksMatch(
        AnnotSnapshot snapshot,
        OverlayFrame frame,
        Bitmap coreBitmap,
        Bitmap nativeBitmap)
    {
        IReadOnlyList<DrawBox> nativeBoxes = OverlayLayout.Render(frame, 1280, 720);
        if (nativeBoxes.Count != snapshot.Boxes.Count) return false;
        using Graphics coreGraphics = Graphics.FromImage(coreBitmap);
        using Graphics nativeGraphics = Graphics.FromImage(nativeBitmap);
        using var coreFormat = CoreStyle.CreateTextFormat();
        using var nativeFormat = AppStyle.CreateTextFormat();
        float scale = 1280f / FrameWidth;
        for (int index = 0; index < snapshot.Boxes.Count; index++)
        {
            AnnotBox coreBox = snapshot.Boxes[index];
            DrawBox nativeBox = nativeBoxes[index];
            string label = string.IsNullOrEmpty(coreBox.Translated) ? coreBox.Text : coreBox.Translated;
            var coreRect = new RectangleF(
                (float)(coreBox.X * snapshot.FrameWidth) * scale,
                (float)(coreBox.Y * snapshot.FrameHeight) * scale,
                (float)(coreBox.W * snapshot.FrameWidth) * scale,
                (float)(coreBox.H * snapshot.FrameHeight) * scale);
            if (nativeBox.Text != label || nativeBox.CornerTicks != snapshot.CornerTicks
                || !Near(nativeBox.X, coreRect.X) || !Near(nativeBox.Y, coreRect.Y)
                || !Near(nativeBox.W, coreRect.Width) || !Near(nativeBox.H, coreRect.Height))
            {
                return false;
            }

            // The approved contract fills the exact OCR rectangle; only text drawing is inset
            // by the shared font padding inside that rectangle.
            CoreStyle.TextFit coreFit = CoreStyle.Fit(
                coreGraphics, label, coreRect.Width, coreRect.Height, coreRect.Height, coreFormat);
            AppStyle.TextFit appFit = AppStyle.Fit(
                nativeGraphics, label, coreRect.Width, coreRect.Height, coreRect.Height, nativeFormat,
                maxFontSize: AppStyle.MaxFontSize * AppStyle.DecorationScale(1280));
            if (coreFit.Size != appFit.Size
                || !Near(coreFit.Block.Width, appFit.Block.Width, 0.01)
                || !Near(coreFit.Block.Height, appFit.Block.Height, 0.01))
            {
                return false;
            }
        }
        return true;
    }

    private static bool Near(double left, double right, double tolerance = 0.001) =>
        Math.Abs(left - right) <= tolerance;

    private static PixelDifference ComparePixels(Bitmap expected, Bitmap actual)
    {
        if (expected.Width != actual.Width || expected.Height != actual.Height)
            return new PixelDifference(-1, null);
        byte[] expectedPixels = ReadPixels(expected);
        byte[] actualPixels = ReadPixels(actual);
        long differences = 0;
        Point? first = null;
        for (int index = 0; index < expectedPixels.Length; index += 4)
        {
            if (expectedPixels.AsSpan(index, 4).SequenceEqual(actualPixels.AsSpan(index, 4))) continue;
            differences++;
            if (first is null)
            {
                int pixel = index / 4;
                first = new Point(pixel % expected.Width, pixel / expected.Width);
            }
        }
        return new PixelDifference(differences, first);
    }

    private static long CountDifferentPixels(Bitmap expected, Bitmap actual) =>
        ComparePixels(expected, actual).DifferentPixels;

    private static AlphaMaskDifference CompareAlphaMask(Bitmap legacy, Bitmap actual)
    {
        if (legacy.Width != actual.Width || legacy.Height != actual.Height)
            return new AlphaMaskDifference(-1, -1, 0);
        byte[] legacyPixels = ReadPixels(legacy);
        byte[] actualPixels = ReadPixels(actual);
        long outside = 0;
        long missing = 0;
        long transparent = 0;
        for (int index = 3; index < legacyPixels.Length; index += 4)
        {
            bool legacyOpaque = legacyPixels[index] != 0;
            bool actualOpaque = actualPixels[index] != 0;
            if (!legacyOpaque) transparent++;
            if (!legacyOpaque && actualOpaque) outside++;
            if (legacyOpaque && !actualOpaque) missing++;
        }
        return new AlphaMaskDifference(outside, missing, transparent);
    }

    private static byte[] ReadPixels(Bitmap bitmap)
    {
        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, bitmap.Width, bitmap.Height),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            int length = checked(Math.Abs(data.Stride) * bitmap.Height);
            byte[] pixels = new byte[length];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            return pixels;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private sealed record PixelDifference(long DifferentPixels, Point? FirstDifference);

    private sealed record AlphaMaskDifference(
        long ActualOutsideLegacyPixels,
        long MissingActualPixels,
        long LegacyTransparentPixels)
    {
        internal bool Passed => ActualOutsideLegacyPixels == 0
            && MissingActualPixels == 0 && LegacyTransparentPixels > 0;
    }
}
