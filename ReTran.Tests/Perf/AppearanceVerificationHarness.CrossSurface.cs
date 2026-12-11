using System.Drawing;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using ReTran.Core.Capture;
using ReTran.Core.Serve;
using CaptureFrame = ReTran.Core.Capture.Frame;
using Color = System.Drawing.Color;
using ImageFormat = System.Drawing.Imaging.ImageFormat;
using ReTran_App.Core;
using ReTran_App.Services.OverlayWindow;
using CoreAppearance = ReTran.Core.Serve.OverlayAppearance;
using AppAppearance = ReTran_App.Services.Appearance.OverlayAppearanceSnapshot;

namespace ReTran.Tests.Perf;

public static partial class AppearanceVerificationHarness
{
    /// <summary>
    /// Emits cross-surface golden images and geometry/alpha/fallback evidence for all US3 material modes.
    /// Xuất golden cross-surface và bằng chứng geometry/alpha/fallback cho mọi material mode US3.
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

            using var capture = CaptureFrame.FromBgra(FrameWidth, FrameHeight, CreateScenePixels());
            AnnotatedFrame jpeg = new FrameAnnotator().Annotate(capture, snapshot);
            string jpegPath = Path.Combine(modeRoot, "core-60-preview.jpg");
            await File.WriteAllBytesAsync(jpegPath, jpeg.Jpeg);

            bool alphaOutside = coreBitmap.GetPixel(0, 0).A == 0
                && coreBitmap.GetPixel(coreBitmap.Width - 1, coreBitmap.Height - 1).A == 0
                && nativeBitmap.GetPixel(0, 0).A == 0
                && nativeBitmap.GetPixel(nativeBitmap.Width - 1, nativeBitmap.Height - 1).A == 0;
            int nativeLayoutCount = OverlayLayout.Render(frame, FrameWidth, FrameHeight).Count;
            bool mainPassed = appearance.Core.Revision == appearance.App.Revision
                && appearance.Core.Revision == FixtureRevision
                && boxes.Count == 60 && nativeLayoutCount == 60 && alphaOutside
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
                mainPassed,
                squareContent = new { x = squareX, y = squareY, width = squareW, height = squareH },
                squarePassed,
                resizeContent = new { x = resizedContent.X, y = resizedContent.Y, width = resizedContent.W, height = resizedContent.H },
                resizePassed,
                missingCorruptFallbackPassed = fallbackPassed,
                previewJpegSha256 = Convert.ToHexString(SHA256.HashData(jpeg.Jpeg)),
                files = new[]
                {
                    corePath, nativePath, jpegPath, coreEdgePath, nativeEdgePath, squarePath, fallbackPath,
                },
                paragraphFixture = "box 58; long paragraph exercises unchanged font-fit and pill-grow",
                tinyFixture = "box 59 plus dedicated empty/tiny fixture; corner ticks retained by renderer golden",
                continuousCropFixture = "shared content-sized surface clipped by final pills; exact pixel regressions run in focused C#/Node suites",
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
}
