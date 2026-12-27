using System.Drawing;
using System.Drawing.Imaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReTran.Core.Serve;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.Appearance;
using ReTran_App.Services.OverlayWindow;
using Color = System.Drawing.Color;
using ImageFormat = System.Drawing.Imaging.ImageFormat;

namespace ReTran.Tests;

public class Win32OverlayHostRenderTests
{
    internal static Bitmap Render(params DrawBox[] boxes)
    {
        var bitmap = new Bitmap(1280, 720, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        // Match the production surface: grayscale antialiasing, not ClearType subpixel
        // fringes (which would trip the teal-tick detector).
        // Khớp bề mặt production: khử răng cưa xám, không phải ClearType (vệt màu sẽ
        // đánh lừa bộ dò tick teal).
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        g.Clear(Color.White);
        Win32OverlayHost.DrawBoxes(g, boxes, 1280, 720);
        return bitmap;
    }

    private static bool IsTeal(Color c) => c.G > 140 && c.B > 110 && c.G > c.R + 12 && c.B > c.R + 4;

    private static bool IsDark(Color c) => c.R < 100 && c.G < 100 && c.B < 100;

    private static int CountTeal(Bitmap bitmap)
    {
        int count = 0;
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
                if (IsTeal(bitmap.GetPixel(x, y))) count++;
        return count;
    }

    private static bool IsTickMask(int x, int y, IReadOnlyList<(int X, int Y)> corners)
    {
        const int radius = 12;
        foreach ((int cx, int cy) in corners)
        {
            if (Math.Abs(x - cx) <= radius && Math.Abs(y - cy) <= radius) return true;
        }
        return false;
    }

    internal static void AssertBitmapsEqual(
        Bitmap expected,
        Bitmap actual,
        IReadOnlyList<(int X, int Y)>? excludedTickCorners = null)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        int differences = 0;
        string? first = null;
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                if (excludedTickCorners is not null && IsTickMask(x, y, excludedTickCorners)) continue;
                int expectedArgb = expected.GetPixel(x, y).ToArgb();
                int actualArgb = actual.GetPixel(x, y).ToArgb();
                if (expectedArgb == actualArgb) continue;
                differences++;
                first ??= $"({x},{y}): expected ARGB {expectedArgb:X8}, actual {actualArgb:X8}";
            }
        }
        Assert.True(differences == 0,
            $"Expected identical native bitmap pixels; {differences} differed. First difference: {first}");
    }

    /// <summary>Vertical extent of dark pill pixels inside a y-band (x 100..340). Khoảng dọc của pixel pill tối trong dải y (x 100..340).</summary>
    private static int PillHeight(Bitmap bitmap, int top, int bottom)
    {
        int min = int.MaxValue, max = -1;
        for (int y = Math.Max(0, top); y <= Math.Min(bitmap.Height - 1, bottom); y++)
        {
            for (int x = 100; x <= Math.Min(340, bitmap.Width - 1); x++)
            {
                if (!IsDark(bitmap.GetPixel(x, y))) continue;
                min = Math.Min(min, y);
                max = Math.Max(max, y);
            }
        }
        return max < 0 ? 0 : max - min + 1;
    }

    [Fact]
    public void DrawBoxes_DrawsTealTicksAndPillInsideBox()
    {
        using Bitmap bitmap = Render(new DrawBox(100, 100, 240, 48, "Xin chào"));

        int teal = 0;
        (int X, int Y)[] corners = [(100, 100), (340, 100), (340, 148), (100, 148)];
        foreach ((int cx, int cy) in corners)
        {
            for (int y = cy - 9; y <= cy + 9; y++)
                for (int x = cx - 9; x <= cx + 9; x++)
                    if (x >= 0 && y >= 0 && x < 1280 && y < 720 && IsTeal(bitmap.GetPixel(x, y))) teal++;
        }
        Assert.True(teal > 20, $"expected teal (#4FD8C4) ticks near the box corners, got {teal}");

        int dark = 0, maxRun = 0;
        for (int y = 102; y <= 146; y++)
        {
            int run = 0;
            for (int x = 98; x <= 342; x++)
            {
                if (IsDark(bitmap.GetPixel(x, y)))
                {
                    dark++;
                    run++;
                    maxRun = Math.Max(maxRun, run);
                }
                else run = 0;
            }
        }
        Assert.True(dark > 400, $"expected a dark pill inside the box, got {dark} dark pixels");
        Assert.True(maxRun >= 30, $"expected a solid dark pill (run >= 30), got run {maxRun}");
    }

    [Fact]
    public void DrawBoxes_CornerTicksFalse_SkipsOnlyTicksAndKeepsPillAndText()
    {
        var frame = new OverlayFrame(1280, 720, DateTime.UtcNow,
            [new OverlayBox(0.1, 0.1, 0.3, 0.1, "HELLO", "Xin chào")], CornerTicks: true);
        DrawBox ticksOnBox = Assert.Single(OverlayLayout.Render(frame, 1280, 720));
        DrawBox ticksOffBox = Assert.Single(OverlayLayout.Render(
            frame with { CornerTicks = false }, 1280, 720));

        using Bitmap ticksOn = Render(ticksOnBox);
        using Bitmap ticksOff = Render(ticksOffBox);

        Assert.True(CountTeal(ticksOn) > 20, "The baseline frame must contain visible corner ticks.");
        Assert.Equal(0, CountTeal(ticksOff));

        // Every pill border/fill/text pixel outside the four tick masks must remain byte-identical.
        (int X, int Y)[] corners = [(128, 72), (512, 72), (512, 144), (128, 144)];
        AssertBitmapsEqual(ticksOn, ticksOff, corners);
    }

    [Fact]
    public void DrawBoxes_FontScalesWithBoxHeight()
    {
        using Bitmap bitmap = Render(
            new DrawBox(100, 40, 240, 30, "Chào"),
            new DrawBox(100, 300, 240, 96, "Chào"));

        int shortPill = PillHeight(bitmap, 36, 74);
        int tallPill = PillHeight(bitmap, 296, 400);

        Assert.True(shortPill > 8, $"short box: expected a visible pill, got height {shortPill}");
        Assert.True(tallPill > shortPill + 20,
            $"tall box pill ({tallPill} px) should be at least 20 px taller than the short one ({shortPill} px)");
    }

    /// <summary>
    /// Long text in a tiny box stays inside the stable OCR box after shrinking to the floor size.
    /// Chữ dài trong box nhỏ co về cỡ sàn và nằm trong box OCR ổn định.
    /// </summary>
    [Fact]
    public void DrawBoxes_TinyBox_LongText_TruncatesInsideStableBox()
    {
        const string longText =
            "Đây là bản dịch tiếng Việt khá dài cho một đoạn hội thoại trong game, cần xuống dòng nhiều lần để hiển thị đầy đủ nội dung bên trong chiếc hộp này";
        using Bitmap bitmap = Render(new DrawBox(100, 40, 240, 24, longText));

        int maxDarkY = -1;
        for (int y = 36; y <= 170; y++)
            for (int x = 100; x <= 340; x++)
                if (IsDark(bitmap.GetPixel(x, y))) maxDarkY = Math.Max(maxDarkY, y);

        Assert.InRange(maxDarkY, 36, 66);
    }

    [Fact]
    public void DrawBoxes_FullBoxCoversSourceAndUsesSampledColorPair()
    {
        using Bitmap bitmap = Render(
            new DrawBox(100, 100, 240, 48, "Xin chào",
                BackgroundColor: "#123456", TextColor: "#FEDCBA"));

        AssertColor(Color.FromArgb(255, 18, 52, 86), bitmap.GetPixel(102, 124));
        AssertColor(Color.White, bitmap.GetPixel(99, 124));
        bool sampledText = false;
        for (int y = 100; y < 148; y++)
            for (int x = 100; x < 340; x++)
            {
                Color pixel = bitmap.GetPixel(x, y);
                if (Math.Abs(pixel.R - 254) <= 2 && Math.Abs(pixel.G - 220) <= 2
                    && Math.Abs(pixel.B - 186) <= 2) sampledText = true;
            }
        Assert.True(sampledText, "expected the sampled text colour inside the full box");
    }

    [Fact]
    public void DrawBoxes_CorePreviewAndNativeShareRectAndColorForOneFixture()
    {
        const string text = "Xin chào";
        AnnotBox coreBox = new(64d / 640d, 36d / 360d, 192d / 640d, 36d / 360d,
            "HELLO", text, BackgroundColor: "#123456", TextColor: "#FEDCBA");
        var snapshot = new AnnotSnapshot(640, 360, [coreBox], CornerTicks: false);
        using Bitmap core = new(640, 360, PixelFormat.Format32bppArgb);
        using (Graphics coreGraphics = Graphics.FromImage(core))
        {
            ConfigureGraphics(coreGraphics);
            coreGraphics.Clear(Color.White);
            FrameAnnotator.DrawBoxes(coreGraphics, snapshot, 1f, 640, 360, null);
        }
        using Bitmap native = Render(new DrawBox(64, 36, 192, 36, text,
            BackgroundColor: "#123456", TextColor: "#FEDCBA", CornerTicks: false));

        AssertColor(Color.FromArgb(255, 18, 52, 86), core.GetPixel(66, 54));
        AssertColor(core.GetPixel(66, 54), native.GetPixel(66, 54));
        AssertColor(Color.White, core.GetPixel(63, 54));
        AssertColor(Color.White, native.GetPixel(63, 54));
        Assert.True(HasSampledText(core), "Core preview must draw the sampled text colour.");
        Assert.True(HasSampledText(native), "Native overlay must draw the sampled text colour.");
    }

    [Fact]
    public async Task OffWithoutWallpaper_PreservesFastPathAndDoesNotResolveSessionCopy()
    {
        using var fx = new SessionWallpaperFixture();
        var log = new RecordingLogger<WallpaperRenderCache>();
        using var cache = fx.CreateCache(log);
        OverlayAppearanceSnapshot appearance = Appearance(hasWallpaper: false, revision: 99);

        Assert.Null(await cache.GetOrCreateAsync(appearance, 200, 200,
            TestContext.Current.CancellationToken));
        Assert.Empty(log.Warnings);

        DrawBox box = new(20, 20, 104, 48, "X", CornerTicks: false);
        using Bitmap legacy = RenderLegacyTransparent(200, 200, box);
        using Bitmap actual = RenderMaterial(appearance, null, new RectangleF(0, 0, 200, 200),
            200, 200, box);
        AssertBitmapsEqual(legacy, actual);
    }

    [Fact]
    public async Task OffWithWallpaper_KeepsSolidBaseAndHandDerivedOpacityBlend()
    {
        using var fx = new SessionWallpaperFixture();
        using Bitmap source = SolidBitmap(40, 20, Color.FromArgb(255, 255, 0, 0));
        OverlayAppearanceSnapshot appearance = await fx.AddSessionAsync(source, revision: 1,
            opacity: 50, blur: 24);
        await fx.DeleteSourcesAsync();
        using var cache = fx.CreateCache();
        using WallpaperRenderLease wallpaper = Required(await cache.GetOrCreateAsync(
            appearance, 200, 200, TestContext.Current.CancellationToken));
        Assert.Equal(128, wallpaper.Bitmap.GetPixel(100, 100).A);

        DrawBox box = new(20, 20, 104, 48, "X", CornerTicks: false);
        using Bitmap strengthZero = RenderMaterial(appearance with { Strength = 0 }, wallpaper.Bitmap,
            new RectangleF(0, 0, 200, 200), 200, 200, box);
        using Bitmap strengthHundred = RenderMaterial(appearance with { Strength = 100 }, wallpaper.Bitmap,
            new RectangleF(0, 0, 200, 200), 200, 200, box);

        AssertBitmapsEqual(strengthZero, strengthHundred);
        // SourceOver: A=128+222*(1-128/255)≈239; R=(128*255+(1-128/255)*222*5)/239≈139.
        // G/B use the same hand-derived base contribution and remain below eight.
        AssertColor(Color.FromArgb(239, 139, 6, 6), strengthZero.GetPixel(110, 30), tolerance: 4);
    }

    [Theory]
    [InlineData("transparent")]
    [InlineData("frosted")]
    public void GlassWithoutWallpaper_AdjustsOnlyBaseSurfaceAlpha(string glass)
    {
        OverlayAppearanceSnapshot appearance = Appearance(glass, strength: 100, hasWallpaper: false);
        DrawBox box = new(20, 20, 104, 48, "X", CornerTicks: false);

        using Bitmap bitmap = RenderMaterial(appearance, null, new RectangleF(0, 0, 200, 200),
            200, 200, box);

        AssertColor(Color.FromArgb(111, 5, 12, 14), bitmap.GetPixel(110, 30), tolerance: 2);
        Assert.Equal(0, bitmap.GetPixel(0, 0).A);
    }

    [Fact]
    public void SampledColorPair_GlassReducesOnlyFillAlpha()
    {
        OverlayAppearanceSnapshot appearance = Appearance("transparent", strength: 60,
            hasWallpaper: false);
        DrawBox box = new(20, 20, 104, 48, "X",
            BackgroundColor: "#123456", TextColor: "#FEDCBA", CornerTicks: false);

        using Bitmap bitmap = RenderMaterial(appearance, null,
            new RectangleF(0, 0, 200, 200), 200, 200, box);

        AssertColor(Color.FromArgb(178, 18, 52, 86), bitmap.GetPixel(110, 30));
    }

    [Fact]
    public void FrostedAndTransparent_UseSamePreparedPixelsWithoutAdditionalNativeBlur()
    {
        OverlayAppearanceSnapshot transparent = Appearance("transparent", strength: 80,
            hasWallpaper: true);
        OverlayAppearanceSnapshot frosted = transparent with { Glass = "frosted", Blur = 8 };
        using Bitmap wallpaper = SplitSurface(200, 200, 100,
            Color.FromArgb(255, 255, 0, 0), Color.FromArgb(255, 0, 0, 255));
        DrawBox box = new(20, 20, 104, 48, "X", CornerTicks: false);

        using Bitmap transparentFrame = RenderMaterial(transparent, wallpaper,
            new RectangleF(0, 0, 200, 200), 200, 200, box);
        using Bitmap frostedFrame = RenderMaterial(frosted, wallpaper,
            new RectangleF(0, 0, 200, 200), 200, 200, box);

        AssertBitmapsEqual(transparentFrame, frostedFrame);
    }

    [Theory]
    [InlineData("fill", 255, 0, 255, 0, 0, 0, 255)]
    [InlineData("fit", 0, 255, 0, 0, 255, 255, 0)]
    [InlineData("stretch", 255, 255, 0, 0, 255, 255, 0)]
    public async Task SessionCache_SpatialFitAndPillCropMatchHandDerivedMapping(
        string fit, int topAlpha, int leftR, int leftG, int leftB, int rightR, int rightG, int rightB)
    {
        using var fx = new SessionWallpaperFixture();
        using Bitmap source = ColumnFixture();
        OverlayAppearanceSnapshot appearance = await fx.AddSessionAsync(source, revision: 1, fit: fit);
        using var cache = fx.CreateCache();
        using WallpaperRenderLease wallpaper = Required(await cache.GetOrCreateAsync(
            appearance, 100, 100, TestContext.Current.CancellationToken));

        // The 40×20 source has red/lime/blue/yellow columns. Cover on 100×100 scales to
        // 200×100 and center-crops to lime/blue; contain is 100×50 at y=25; stretch is exact.
        Assert.Equal(topAlpha, wallpaper.Bitmap.GetPixel(50, 0).A);
        AssertColor(Color.FromArgb(255, leftR, leftG, leftB), wallpaper.Bitmap.GetPixel(10, 50));
        AssertColor(Color.FromArgb(255, rightR, rightG, rightB), wallpaper.Bitmap.GetPixel(90, 50));

        DrawBox box = new(0, 0, 104, 108, "X", CornerTicks: false);
        using Bitmap rendered = RenderMaterial(appearance, wallpaper.Bitmap,
            new RectangleF(0, 0, 100, 100), 120, 120, box);
        AssertColor(Color.FromArgb(255, leftR, leftG, leftB), rendered.GetPixel(14, 54));
        AssertColor(Color.FromArgb(255, rightR, rightG, rightB), rendered.GetPixel(94, 54));
        if (fit == "fit")
        {
            using Bitmap legacy = RenderLegacyTransparent(120, 120, box);
            AssertColor(legacy.GetPixel(54, 6), rendered.GetPixel(54, 6));
        }
    }

    [Fact]
    public async Task SessionCache_OpacityAndFadeMatchHandDerivedAlphaStops()
    {
        using var fx = new SessionWallpaperFixture();
        using Bitmap source = SolidBitmap(40, 20, Color.White);
        OverlayAppearanceSnapshot appearance = await fx.AddSessionAsync(source, revision: 1,
            opacity: 50, fade: true);
        using var cache = fx.CreateCache();

        using WallpaperRenderLease wallpaper = Required(await cache.GetOrCreateAsync(
            appearance, 100, 20, TestContext.Current.CancellationToken));

        Assert.Equal(5, wallpaper.Bitmap.GetPixel(0, 10).A);
        Assert.Equal(122, wallpaper.Bitmap.GetPixel(11, 10).A);
        Assert.Equal(128, wallpaper.Bitmap.GetPixel(12, 10).A);
        Assert.Equal(128, wallpaper.Bitmap.GetPixel(50, 10).A);
        Assert.Equal(128, wallpaper.Bitmap.GetPixel(87, 10).A);
        Assert.Equal(122, wallpaper.Bitmap.GetPixel(88, 10).A);
        Assert.Equal(5, wallpaper.Bitmap.GetPixel(99, 10).A);
    }

    [Theory]
    [InlineData(200, 200, 0, 200, 100)]
    [InlineData(320, 180, 70, 180, 90)]
    public void MaterialCrop_IsContinuousAcrossAdjacentPillsAndTransparentOutside(
        int viewportWidth, int viewportHeight, int contentX, int contentSize, int split)
    {
        using Bitmap wallpaper = SplitSurface(contentSize, contentSize, split,
            Color.FromArgb(255, 255, 0, 0), Color.FromArgb(255, 0, 0, 255));
        OverlayAppearanceSnapshot appearance = Appearance(hasWallpaper: true);
        DrawBox first = new(contentX, 20, 84, 48, "X", CornerTicks: false);
        DrawBox second = new(contentX + 80, 20, 84, 48, "X", CornerTicks: false);

        using Bitmap bitmap = RenderMaterial(appearance, wallpaper,
            new RectangleF(contentX, 0, contentSize, contentSize), viewportWidth, viewportHeight,
            first, second);

        // The second pill starts at content x=84. It must continue the same content crop across
        // the split instead of restarting a wallpaper at its own left edge.
        AssertColor(Color.FromArgb(255, 255, 0, 0), bitmap.GetPixel(contentX + 86, 30));
        AssertColor(Color.FromArgb(255, 0, 0, 255), bitmap.GetPixel(contentX + split + 5, 30));
        Assert.Equal(0, bitmap.GetPixel(contentX + 3, 19).A);
        Assert.Equal(0, bitmap.GetPixel(contentX + 40, 19).A);
        Assert.Equal(0, bitmap.GetPixel(0, 0).A);
    }

    [Fact]
    public void FrameDraw_UsesSessionAppearanceAndHandDerivedLetterboxedContentRect()
    {
        OverlayAppearanceSnapshot appearance = Appearance(hasWallpaper: true);
        var frame = new OverlayFrame(100, 100, DateTime.UtcNow,
            new OverlayBox[]
            {
                new(0, 20d / 180d, 84d / 180d, 48d / 180d, "A", "X"),
                new(80d / 180d, 20d / 180d, 84d / 180d, 48d / 180d, "B", "X"),
            }, CornerTicks: false, Appearance: appearance);
        using Bitmap wallpaper = SplitSurface(180, 180, 90,
            Color.FromArgb(255, 255, 0, 0), Color.FromArgb(255, 0, 0, 255));

        using Bitmap bitmap = RenderFrameMaterial(frame, wallpaper, 320, 180);

        // A square frame in a 16:9 viewport has content rect (70,0,180,180).
        AssertColor(Color.FromArgb(255, 255, 0, 0), bitmap.GetPixel(156, 30));
        AssertColor(Color.FromArgb(255, 0, 0, 255), bitmap.GetPixel(165, 30));
        Assert.Equal(0, bitmap.GetPixel(0, 0).A);
    }

    [Fact]
    public void ParagraphTruncatesInsideStableBoxAndUsesExactBoxCrop()
    {
        const string longText =
            "Đây là một đoạn hội thoại đủ dài để nội dung bị cắt trong OCR box, nhưng wallpaper vẫn phải lấy đúng crop của box này";
        DrawBox box = new(20, 20, 140, 24, longText, IsParagraph: true, CornerTicks: false);
        OverlayAppearanceSnapshot appearance = Appearance(hasWallpaper: true);
        using Bitmap wallpaper = SolidBitmap(320, 240, Color.FromArgb(255, 0, 255, 0));

        using Bitmap legacy = RenderLegacyTransparent(320, 240, box);
        using Bitmap material = RenderMaterial(appearance, wallpaper,
            new RectangleF(0, 0, 320, 240), 320, 240, box);

        Assert.InRange(MaxAlphaY(legacy), 20, 46);
        AssertColor(Color.FromArgb(255, 0, 255, 0), material.GetPixel(22, 30));
        AssertNonzeroAlphaMaskEqual(legacy, material);
    }

    [Theory]
    [InlineData("off", "")]
    [InlineData("off", "   ")]
    [InlineData("transparent", "")]
    [InlineData("transparent", "   ")]
    [InlineData("frosted", "")]
    [InlineData("frosted", "   ")]
    public void MaterialCornerTicks_EmptyOrWhitespaceText_MatchesLegacyWithoutPill(
        string glass, string text)
    {
        AssertNoPillTicksMatchLegacy(glass,
            new DrawBox(20, 20, 104, 48, text, CornerTicks: true));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("transparent")]
    [InlineData("frosted")]
    public void MaterialCornerTicks_SubpixelBox_MatchesLegacyWithoutPill(string glass)
    {
        // A one-pixel box keeps its ticks but has no drawable two-pixel result surface.
        AssertNoPillTicksMatchLegacy(glass,
            new DrawBox(20, 20, 1, 1, "X", CornerTicks: true));
    }

    private static void AssertNoPillTicksMatchLegacy(string glass, DrawBox box)
    {
        OverlayAppearanceSnapshot appearance = Appearance(glass,
            hasWallpaper: glass == "off");
        using Bitmap? wallpaper = glass == "off"
            ? SolidBitmap(200, 200, Color.FromArgb(255, 0, 255, 0))
            : null;

        using Bitmap legacy = RenderLegacyTransparent(200, 200, box);
        using Bitmap material = RenderMaterial(appearance, wallpaper,
            new RectangleF(0, 0, 200, 200), 200, 200, box);

        Assert.True(CountTeal(legacy) > 0, "The legacy fixture must prove visible ticks without a pill.");
        AssertBitmapsEqual(legacy, material);
    }

    [Fact]
    public void MaterialCornerTicks_CanBeDisabledWithoutChangingOtherPixels()
    {
        OverlayAppearanceSnapshot appearance = Appearance(hasWallpaper: true);
        using Bitmap wallpaper = SolidBitmap(200, 200, Color.FromArgb(255, 0, 255, 0));
        DrawBox ticksOnBox = new(20, 20, 104, 48, "X", CornerTicks: true);
        DrawBox ticksOffBox = ticksOnBox with { CornerTicks = false };

        using Bitmap ticksOn = RenderMaterial(appearance, wallpaper,
            new RectangleF(0, 0, 200, 200), 200, 200, ticksOnBox);
        using Bitmap ticksOff = RenderMaterial(appearance, wallpaper,
            new RectangleF(0, 0, 200, 200), 200, 200, ticksOffBox);

        Assert.True(CountTeal(ticksOn) > 20);
        Assert.Equal(0, CountTeal(ticksOff));
        AssertBitmapsEqual(ticksOn, ticksOff,
            new (int X, int Y)[] { (20, 20), (124, 20), (124, 68), (20, 68) });
    }

    [Fact]
    public async Task MissingSessionCopy_FallsBackToLegacyBaseAndLogsOncePerRevision()
    {
        using var fx = new SessionWallpaperFixture();
        var log = new RecordingLogger<WallpaperRenderCache>();
        using var cache = fx.CreateCache(log);
        OverlayAppearanceSnapshot appearance = Appearance(hasWallpaper: true, revision: 77);

        Assert.Null(await cache.GetOrCreateAsync(appearance, 200, 200,
            TestContext.Current.CancellationToken));
        Assert.Null(await cache.GetOrCreateAsync(appearance, 200, 200,
            TestContext.Current.CancellationToken));

        Assert.Single(log.Warnings);
        AssertOffFallbackMatchesLegacy(appearance);
    }

    [Fact]
    public async Task CorruptSessionCopy_FallsBackToLegacyBaseAndLogsOncePerRevision()
    {
        using var fx = new SessionWallpaperFixture();
        using Bitmap source = SolidBitmap(40, 20, Color.Blue);
        OverlayAppearanceSnapshot appearance = await fx.AddSessionAsync(source, revision: 5);
        fx.Corrupt(5);
        var log = new RecordingLogger<WallpaperRenderCache>();
        using var cache = fx.CreateCache(log);

        Assert.Null(await cache.GetOrCreateAsync(appearance, 200, 200,
            TestContext.Current.CancellationToken));
        Assert.Null(await cache.GetOrCreateAsync(appearance, 200, 200,
            TestContext.Current.CancellationToken));

        Assert.Single(log.Warnings);
        AssertOffFallbackMatchesLegacy(appearance);
    }

    [Fact]
    public async Task PendingDeleteRevision_FallsBackWithoutCaptureFailureOrSecondWarning()
    {
        using var fx = new SessionWallpaperFixture();
        using Bitmap firstSource = SolidBitmap(40, 20, Color.Red);
        OverlayAppearanceSnapshot pendingDelete = await fx.AddSessionAsync(firstSource, revision: 1);
        using Bitmap secondSource = SolidBitmap(40, 20, Color.Blue);
        await fx.AddSessionAsync(secondSource, revision: 2);
        using Bitmap thirdSource = SolidBitmap(40, 20, Color.Lime);
        await fx.AddSessionAsync(thirdSource, revision: 3);
        Assert.True(fx.SessionPathExists(1)); // the held session lease defers physical deletion
        var log = new RecordingLogger<WallpaperRenderCache>();
        using var cache = fx.CreateCache(log);

        Assert.Null(await cache.GetOrCreateAsync(pendingDelete, 200, 200,
            TestContext.Current.CancellationToken));
        Assert.Null(await cache.GetOrCreateAsync(pendingDelete, 200, 200,
            TestContext.Current.CancellationToken));

        Assert.Single(log.Warnings);
        AssertOffFallbackMatchesLegacy(pendingDelete);
    }

    [Fact]
    public async Task SessionCache_TwoSurfaceBoundWaitsForRetiredDrawLease()
    {
        using var fx = new SessionWallpaperFixture();
        using Bitmap red = SolidBitmap(40, 20, Color.Red);
        OverlayAppearanceSnapshot firstAppearance = await fx.AddSessionAsync(red, revision: 1);
        using var cache = fx.CreateCache();
        WallpaperRenderLease first = Required(await cache.GetOrCreateAsync(
            firstAppearance, 20, 20, TestContext.Current.CancellationToken));
        Bitmap firstImage = first.Bitmap;

        using Bitmap blue = SolidBitmap(40, 20, Color.Blue);
        OverlayAppearanceSnapshot secondAppearance = await fx.AddSessionAsync(blue, revision: 2);
        WallpaperRenderLease second = Required(await cache.GetOrCreateAsync(
            secondAppearance, 20, 20, TestContext.Current.CancellationToken));
        Bitmap secondImage = second.Bitmap;

        using Bitmap green = SolidBitmap(40, 20, Color.Lime);
        OverlayAppearanceSnapshot thirdAppearance = await fx.AddSessionAsync(green, revision: 3);
        Task<WallpaperRenderLease?> thirdLoad = cache.GetOrCreateAsync(
            thirdAppearance, 20, 20, TestContext.Current.CancellationToken);
        Task completed = await Task.WhenAny(thirdLoad,
            Task.Delay(150, TestContext.Current.CancellationToken));
        Assert.NotSame(thirdLoad, completed);

        first.Dispose();
        WallpaperRenderLease third = Required(await thirdLoad.WaitAsync(TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken));
        AssertDisposed(firstImage);
        AssertColor(Color.FromArgb(255, 0, 0, 255), secondImage.GetPixel(10, 10));

        second.Dispose();
        AssertDisposed(secondImage);
        AssertColor(Color.FromArgb(255, 0, 255, 0), third.Bitmap.GetPixel(10, 10));
        third.Dispose();
    }

    private static OverlayAppearanceSnapshot Appearance(
        string glass = "off", int strength = 60, string fit = "stretch", int opacity = 100,
        int blur = 0, bool fade = false, int revision = 1, bool hasWallpaper = false) =>
        new(glass, strength, fit, opacity, blur, fade, revision, hasWallpaper);

    private static Bitmap RenderLegacyTransparent(int width, int height, params DrawBox[] boxes)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        ConfigureGraphics(g);
        g.Clear(Color.Transparent);
        Win32OverlayHost.DrawBoxes(g, boxes, width, height);
        return bitmap;
    }

    private static Bitmap RenderMaterial(
        OverlayAppearanceSnapshot appearance, Bitmap? wallpaper, RectangleF contentRect,
        int viewportWidth, int viewportHeight, params DrawBox[] boxes)
    {
        var bitmap = new Bitmap(viewportWidth, viewportHeight, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        ConfigureGraphics(g);
        g.Clear(Color.Transparent);
        Win32OverlayHost.DrawBoxes(g, boxes, viewportWidth, viewportHeight,
            appearance, contentRect, wallpaper);
        return bitmap;
    }

    private static Bitmap RenderFrameMaterial(
        OverlayFrame frame, Bitmap? wallpaper, int viewportWidth, int viewportHeight)
    {
        var bitmap = new Bitmap(viewportWidth, viewportHeight, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        ConfigureGraphics(g);
        g.Clear(Color.Transparent);
        Win32OverlayHost.DrawFrame(g, frame, viewportWidth, viewportHeight, wallpaper);
        return bitmap;
    }

    private static void ConfigureGraphics(Graphics g)
    {
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
    }

    private static bool HasSampledText(Bitmap bitmap)
    {
        for (int y = 36; y < 72; y++)
            for (int x = 64; x < 256; x++)
            {
                Color pixel = bitmap.GetPixel(x, y);
                if (Math.Abs(pixel.R - 254) <= 2 && Math.Abs(pixel.G - 220) <= 2
                    && Math.Abs(pixel.B - 186) <= 2) return true;
            }
        return false;
    }

    private static Bitmap SolidBitmap(int width, int height, Color color)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        g.Clear(color);
        return bitmap;
    }

    private static Bitmap SplitSurface(int width, int height, int split, Color left, Color right)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            bitmap.SetPixel(x, y, x < split ? left : right);
        return bitmap;
    }

    private static Bitmap ColumnFixture()
    {
        var bitmap = new Bitmap(40, 20, PixelFormat.Format32bppArgb);
        Color[] columns =
        [
            Color.FromArgb(255, 255, 0, 0), Color.FromArgb(255, 0, 255, 0),
            Color.FromArgb(255, 0, 0, 255), Color.FromArgb(255, 255, 255, 0),
        ];
        for (int y = 0; y < bitmap.Height; y++)
        for (int x = 0; x < bitmap.Width; x++)
            bitmap.SetPixel(x, y, columns[x / 10]);
        return bitmap;
    }

    private static WallpaperRenderLease Required(WallpaperRenderLease? lease) =>
        lease ?? throw new InvalidOperationException("Expected a native session wallpaper lease.");

    private static void AssertColor(Color expected, Color actual, int tolerance = 2)
    {
        Assert.True(Math.Abs(expected.A - actual.A) <= tolerance,
            $"alpha: expected {expected.A}, got {actual.A}");
        Assert.True(Math.Abs(expected.R - actual.R) <= tolerance,
            $"red: expected {expected.R}, got {actual.R}");
        Assert.True(Math.Abs(expected.G - actual.G) <= tolerance,
            $"green: expected {expected.G}, got {actual.G}");
        Assert.True(Math.Abs(expected.B - actual.B) <= tolerance,
            $"blue: expected {expected.B}, got {actual.B}");
    }

    private static int MaxAlphaY(Bitmap bitmap)
    {
        int max = -1;
        for (int y = 0; y < bitmap.Height; y++)
        for (int x = 0; x < bitmap.Width; x++)
            if (bitmap.GetPixel(x, y).A != 0) max = Math.Max(max, y);
        return max;
    }

    private static void AssertNonzeroAlphaMaskEqual(Bitmap expected, Bitmap actual)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        for (int y = 0; y < expected.Height; y++)
        for (int x = 0; x < expected.Width; x++)
            Assert.Equal(expected.GetPixel(x, y).A != 0, actual.GetPixel(x, y).A != 0);
    }

    private static void AssertOffFallbackMatchesLegacy(OverlayAppearanceSnapshot appearance)
    {
        DrawBox box = new(20, 20, 104, 48, "X", CornerTicks: false);
        using Bitmap legacy = RenderLegacyTransparent(200, 200, box);
        using Bitmap fallback = RenderMaterial(appearance, null, new RectangleF(0, 0, 200, 200),
            200, 200, box);
        AssertBitmapsEqual(legacy, fallback);
    }

    private static void AssertDisposed(Bitmap bitmap) =>
        Assert.Throws<ArgumentException>(() => bitmap.GetPixel(0, 0));

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class SessionWallpaperFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(),
            $"retran-native-pill-{Guid.NewGuid():N}");
        private readonly Dictionary<int, SessionWallpaperCopy> _copies = [];
        private readonly List<string> _assetIds = [];

        public SessionWallpaperFixture()
        {
            Store = new AppWallpaperStore(_root);
        }

        public AppWallpaperStore Store { get; }

        public WallpaperRenderCache CreateCache(ILogger<WallpaperRenderCache>? logger = null) =>
            new(Store, logger ?? NullLogger<WallpaperRenderCache>.Instance);

        public async Task<OverlayAppearanceSnapshot> AddSessionAsync(
            Bitmap source, int revision, string glass = "off", int strength = 60,
            string fit = "stretch", int opacity = 100, int blur = 0, bool fade = false)
        {
            using var png = new MemoryStream();
            source.Save(png, ImageFormat.Png);
            png.Position = 0;
            WallpaperAssetInfo asset = await Store.ImportAsync(png, "fixture.png",
                TestContext.Current.CancellationToken);
            _assetIds.Add(asset.Id);
            SessionWallpaperCopy copy = await Store.PrepareSessionCopyAsync(asset.Id, blur, revision,
                TestContext.Current.CancellationToken);
            copy.CompleteStart();
            _copies.Add(revision, copy);
            return Appearance(glass, strength, fit, opacity, blur, fade, revision, hasWallpaper: true);
        }

        public async Task DeleteSourcesAsync()
        {
            foreach (string assetId in _assetIds)
                await Store.DeleteAsync(assetId, TestContext.Current.CancellationToken);
        }

        public void Corrupt(int revision) =>
            File.WriteAllBytes(_copies[revision].Path, [1, 2, 3, 4]);

        public bool SessionPathExists(int revision) => File.Exists(_copies[revision].Path);

        public void Dispose()
        {
            foreach (SessionWallpaperCopy copy in _copies.Values) copy.Dispose();
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
