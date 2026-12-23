using System.Drawing;
using System.Drawing.Imaging;
using ReTran.Core.Capture;
using ReTran.Core.Serve;
using Color = System.Drawing.Color;
using Frame = ReTran.Core.Capture.Frame;
using Image = System.Drawing.Image;
using ImageFormat = System.Drawing.Imaging.ImageFormat;

namespace RetranCore.Tests;

public class FrameAnnotatorTests
{
    private static Frame SolidFrame(int width, int height, byte b, byte g, byte r)
    {
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 255;
        }
        return Frame.FromBgra(width, height, pixels);
    }

    private static Bitmap Decode(byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg);
        using Image image = Image.FromStream(stream);
        return new Bitmap(image);
    }

    private static OverlayAppearance Appearance(
        string glass = "off",
        int strength = 60,
        string fit = "fill",
        int opacity = 25,
        int blur = 8,
        bool fade = true,
        int revision = 1,
        bool hasWallpaper = false) =>
        new(glass, strength, fit, opacity, blur, fade, revision, hasWallpaper);

    private static Bitmap SolidBitmap(int width, int height, Color color)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        g.Clear(color);
        return bitmap;
    }

    private static void AssertColor(Color expected, Color actual, int tolerance = 2)
    {
        Assert.True(Math.Abs(expected.A - actual.A) <= tolerance
            && Math.Abs(expected.R - actual.R) <= tolerance
            && Math.Abs(expected.G - actual.G) <= tolerance
            && Math.Abs(expected.B - actual.B) <= tolerance,
            $"expected ARGB {expected.A},{expected.R},{expected.G},{expected.B}; "
            + $"actual ARGB {actual.A},{actual.R},{actual.G},{actual.B} (±{tolerance})");
    }

    private static AnnotBox Box(int frameWidth, int frameHeight,
        double x, double y, double width, double height, string text) =>
        new(x / frameWidth, y / frameHeight, width / frameWidth, height / frameHeight, text, text);

    private static Bitmap ColumnFixture()
    {
        var bitmap = new Bitmap(40, 20, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        g.Clear(Color.Red);
        g.FillRectangle(Brushes.Lime, 10, 0, 10, 20);
        g.FillRectangle(Brushes.Blue, 20, 0, 10, 20);
        g.FillRectangle(Brushes.Yellow, 30, 0, 10, 20);
        return bitmap;
    }

    private static Bitmap SplitSurface(int width, int height, int split, Color left, Color right)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        g.Clear(left);
        using var rightBrush = new SolidBrush(right);
        g.FillRectangle(rightBrush, split, 0, width - split, height);
        return bitmap;
    }

    private static OverlayAppearance LoadAppearance(
        Bitmap source,
        string glass = "off",
        int strength = 60,
        string fit = "fill",
        int opacity = 100,
        int blur = 8,
        bool fade = false,
        int revision = 1)
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-core-annotate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "wallpaper.png");
        try
        {
            source.Save(path, ImageFormat.Png);
            var stderr = new StringWriter();
            OverlayAppearance appearance = Appearance(glass, strength, fit, opacity, blur, fade,
                revision).ValidateWallpaper(path, stderr);
            Assert.True(appearance.HasWallpaper, stderr.ToString());
            Assert.Equal(string.Empty, stderr.ToString());
            File.Delete(path);
            Directory.Delete(root);
            return appearance;
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static Bitmap RenderBoxes(
        OverlayAppearance? appearance,
        Bitmap? wallpaper,
        int width,
        int height,
        bool cornerTicks,
        params AnnotBox[] boxes)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        var snapshot = new AnnotSnapshot(width, height, boxes, cornerTicks, appearance);
        FrameAnnotator.DrawBoxes(g, snapshot, 1f, width, height, wallpaper);
        return bitmap;
    }

    private static CoreWallpaperSurfaceLease Required(CoreWallpaperSurfaceLease? lease) =>
        lease ?? throw new InvalidOperationException("A prepared wallpaper surface was expected.");

    private static void AssertBitmapsEqual(Bitmap expected, Bitmap actual,
        IReadOnlyList<(int X, int Y)>? excludedTickCorners = null)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                if (excludedTickCorners is not null && IsTickMask(x, y, excludedTickCorners)) continue;
                int expectedArgb = expected.GetPixel(x, y).ToArgb();
                int actualArgb = actual.GetPixel(x, y).ToArgb();
                if (expectedArgb == actualArgb) continue;
                Color e = expected.GetPixel(x, y);
                Color a = actual.GetPixel(x, y);
                Assert.Fail($"first difference at ({x},{y}): expected ARGB {e.A},{e.R},{e.G},{e.B}; "
                    + $"actual ARGB {a.A},{a.R},{a.G},{a.B}");
            }
        }
    }

    private static bool IsTickMask(int x, int y, IReadOnlyList<(int X, int Y)> corners) =>
        corners.Any(corner => Math.Abs(x - corner.X) <= 10 && Math.Abs(y - corner.Y) <= 10);

    private static void AssertAlphaMaskEqual(Bitmap expected, Bitmap actual)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        for (int y = 0; y < expected.Height; y++)
            for (int x = 0; x < expected.Width; x++)
                Assert.Equal(expected.GetPixel(x, y).A > 0, actual.GetPixel(x, y).A > 0);
    }

    private static int CountTeal(Bitmap bitmap)
    {
        int count = 0;
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
                if (IsTeal(bitmap.GetPixel(x, y))) count++;
        return count;
    }

    /// <summary>Vertical extent of the dark pill inside a y-band (x 30..226). Khoảng dọc của pill tối trong dải y (x 30..226).</summary>
    private static int PillHeight(Bitmap bitmap, int top, int bottom)
    {
        int min = int.MaxValue, max = -1;
        for (int y = Math.Max(0, top); y <= Math.Min(bitmap.Height - 1, bottom); y++)
        {
            for (int x = 30; x <= Math.Min(226, bitmap.Width - 1); x++)
            {
                if (!IsDark(bitmap.GetPixel(x, y))) continue;
                min = Math.Min(min, y);
                max = Math.Max(max, y);
            }
        }
        return max < 0 ? 0 : max - min + 1;
    }

    // JPEG 4:2:0 chroma subsampling washes the 1.6 px teal line toward grey, so match the
    // green-blue bias rather than the exact #4FD8C4 value.
    // JPEG 4:2:0 làm nét teal 1,6 px nhạt dần về xám, nên so độ lệch xanh lá/xanh dương thay vì
    // đúng giá trị #4FD8C4.
    private static bool IsTeal(Color c) => c.G > 140 && c.B > 110 && c.G > c.R + 12 && c.B > c.R + 4;

    private static bool IsDark(Color c) => c.R < DarkCap && c.G < DarkCap && c.B < DarkCap;

    private static bool IsWhite(Color c) => c.R > 230 && c.G > 230 && c.B > 230;

    /// <summary>Dark-pixel cap for the pill fill: alpha 180 blends to ≈75 over a white frame (a 60 cap would miss the pill and its JPEG noise). M cap pixel tối của nền pill: alpha 180 hoà thành ≈75 trên nền trắng (cap 60 sẽ bỏ sót pill và nhiễu JPEG).</summary>
    private const int DarkCap = 100;

    [Fact]
    public void Annotate_WithoutSnapshot_ReturnsJpegCappedAt1280()
    {
        using Frame frame = SolidFrame(2560, 1440, 10, 20, 30);
        byte[] jpeg = new FrameAnnotator().Annotate(frame, null).Jpeg;

        using Bitmap decoded = Decode(jpeg);
        Assert.Equal(1280, decoded.Width);
        Assert.Equal(720, decoded.Height);
    }

    [Fact]
    public void Annotate_ReturnsAnnotatedSize_NotSourceSize()
    {
        using Frame frame = SolidFrame(2560, 1440, 10, 20, 30);

        AnnotatedFrame annotated = new FrameAnnotator().Annotate(frame, null);

        // The record must report the annotated output size (bug fix: notify used to send the
        // source size 2560×1440 while the JPEG was only 1280×720).
        // Record phải trả kích thước annotated (fix bug: notify dùng gửi kích thước nguồn
        // 2560×1440 trong khi JPEG chỉ 1280×720).
        Assert.Equal(1280, annotated.Width);
        Assert.Equal(720, annotated.Height);
        using Bitmap decoded = Decode(annotated.Jpeg);
        Assert.Equal(1280, decoded.Width);
        Assert.Equal(720, decoded.Height);
    }

    [Fact]
    public void Annotate_WithSnapshot_DrawsTealCornerTicks()
    {
        using Frame frame = SolidFrame(1280, 720, 0, 0, 0);
        var snapshot = new AnnotSnapshot(1280, 720,
            [new AnnotBox(0.1, 0.1, 0.3, 0.1, "Hello", "Xin chào")]);

        byte[] jpeg = new FrameAnnotator().Annotate(frame, snapshot).Jpeg;

        using Bitmap decoded = Decode(jpeg);
        // Source box is (128,72)-(512,144); ticks sit on its four corners (#4FD8C4, 1.6 px pen).
        // Box gốc là (128,72)-(512,144); tick nằm ở bốn góc (màu #4FD8C4, pen 1,6 px).
        (int X, int Y)[] corners = [(128, 72), (512, 72), (512, 144), (128, 144)];
        int teal = 0;
        foreach ((int cx, int cy) in corners)
        {
            for (int y = Math.Max(0, cy - 10); y <= Math.Min(719, cy + 10); y++)
                for (int x = Math.Max(0, cx - 10); x <= Math.Min(1279, cx + 10); x++)
                    if (IsTeal(decoded.GetPixel(x, y))) teal++;
        }

        Assert.True(teal > 10, $"expected teal (#4FD8C4) tick pixels near the box corners, got {teal}");
    }

    [Fact]
    public void Annotate_DrawsPillBehindTextInsideBox()
    {
        using Frame frame = SolidFrame(640, 360, 255, 255, 255); // white so only the pill is dark
        var snapshot = new AnnotSnapshot(640, 360,
            [new AnnotBox(0.1, 0.1, 0.3, 0.1, "Hello", "Xin chào")]);

        AnnotatedFrame annotated = new FrameAnnotator().Annotate(frame, snapshot);
        using Bitmap decoded = Decode(annotated.Jpeg);

        // The pill now sits INSIDE the source box (64,36)-(256,72), inset 4 px: roughly
        // x 68..160, y 40..68 for the 18 px text. A solid dark run ≥ 30 distinguishes the
        // pill fill from the removed rectangular outline.
        // Pill giờ nằm TRONG box gốc (64,36)-(256,72), inset 4 px: khoảng x 68..160, y 40..68
        // với chữ 18 px. Chuỗi tối liền ≥ 30 phân biệt nền pill với viền chữ nhật đã bỏ.
        int dark = 0, maxRun = 0;
        int pxMin = int.MaxValue, pxMax = 0, pyMin = int.MaxValue, pyMax = 0;
        for (int y = 36; y <= 72; y++)
        {
            int run = 0;
            for (int x = 60; x <= 260; x++)
            {
                if (IsDark(decoded.GetPixel(x, y)))
                {
                    dark++;
                    run++;
                    if (run > maxRun) maxRun = run;
                    pxMin = Math.Min(pxMin, x); pxMax = Math.Max(pxMax, x);
                    pyMin = Math.Min(pyMin, y); pyMax = Math.Max(pyMax, y);
                }
                else run = 0;
            }
        }

        Assert.True(dark > 300, $"pill: expected >300 dark pixels in the box interior, got {dark}");
        Assert.True(maxRun >= 30, $"pill: expected a solid dark rectangle (run >= 30), got run {maxRun}");
        Assert.InRange(pyMin, 36, 50);
        Assert.InRange(pyMax, 55, 72);

        // White pixels strictly inside the pill bounding box can only be the text itself
        // (the pill fill is dark). Vùng trắng nằm trong pill chỉ có thể là chữ (nền pill là tối).
        int textWhite = 0;
        for (int y = pyMin + 1; y < pyMax; y++)
            for (int x = pxMin + 1; x < pxMax; x++)
                if (IsWhite(decoded.GetPixel(x, y))) textWhite++;
        Assert.True(textWhite > 10, $"text: expected >10 white pixels inside the pill, got {textWhite}");
    }

    [Fact]
    public void Annotate_CornerTicksFalse_SkipsOnlyTicks()
    {
        using Frame frame = SolidFrame(640, 360, 255, 255, 255);
        var snapshot = new AnnotSnapshot(640, 360,
            [new AnnotBox(0.1, 0.1, 0.3, 0.1, "Hello", "Xin chào")], CornerTicks: false);

        AnnotatedFrame annotated = new FrameAnnotator().Annotate(frame, snapshot);
        using Bitmap decoded = Decode(annotated.Jpeg);

        Assert.Equal(640, decoded.Width);
        Assert.Equal(360, decoded.Height);
        int dark = 0, maxRun = 0;
        int pxMin = int.MaxValue, pxMax = 0, pyMin = int.MaxValue, pyMax = 0;
        for (int y = 36; y <= 72; y++)
        {
            int run = 0;
            for (int x = 60; x <= 260; x++)
            {
                if (IsDark(decoded.GetPixel(x, y)))
                {
                    dark++;
                    run++;
                    if (run > maxRun) maxRun = run;
                    pxMin = Math.Min(pxMin, x); pxMax = Math.Max(pxMax, x);
                    pyMin = Math.Min(pyMin, y); pyMax = Math.Max(pyMax, y);
                }
                else run = 0;
            }
        }

        Assert.True(dark > 300, $"pill: expected >300 dark pixels with ticks off, got {dark}");
        Assert.True(maxRun >= 30, $"pill: expected a solid rectangle with ticks off, got run {maxRun}");
        int textWhite = 0;
        for (int y = pyMin + 1; y < pyMax; y++)
            for (int x = pxMin + 1; x < pxMax; x++)
                if (IsWhite(decoded.GetPixel(x, y))) textWhite++;
        Assert.True(textWhite > 10, $"text: expected >10 white pixels with ticks off, got {textWhite}");

        // System text rasterization can create teal-like glyph fringes unrelated to box decoration,
        // so inspect all four tick regions without asserting on the pill/text pixels.
        (int X, int Y)[] corners = [(64, 36), (256, 36), (256, 72), (64, 72)];
        int teal = 0;
        foreach ((int cx, int cy) in corners)
        {
            for (int y = Math.Max(0, cy - 10); y <= Math.Min(decoded.Height - 1, cy + 10); y++)
                for (int x = Math.Max(0, cx - 10); x <= Math.Min(decoded.Width - 1, cx + 10); x++)
                    if (IsTeal(decoded.GetPixel(x, y))) teal++;
        }
        Assert.Equal(0, teal);
    }

    [Fact]
    public void Annotate_PillHeightGrowsWithBoxHeight()
    {
        using Frame frame = SolidFrame(640, 360, 255, 255, 255);
        var snapshot = new AnnotSnapshot(640, 360,
        [
            new AnnotBox(0.05, 0.10, 0.30, 0.083, "Chào", "Chào"),
            new AnnotBox(0.05, 0.55, 0.30, 0.250, "Chào", "Chào"),
        ]);

        using Bitmap decoded = Decode(new FrameAnnotator().Annotate(frame, snapshot).Jpeg);

        // Short box (30 px) vs tall box (90 px): the pill height must grow with the box instead
        // of staying at one fixed size for every box.
        // Box thấp (30 px) so với box cao (90 px): chiều cao pill phải tăng theo box thay vì
        // giữ một cỡ cố định cho mọi box.
        int shortPill = PillHeight(decoded, 30, 68);
        int tallPill = PillHeight(decoded, 196, 290);

        Assert.True(shortPill > 8, $"short box: expected a visible pill, got height {shortPill}");
        Assert.True(tallPill > shortPill + 20,
            $"tall box pill ({tallPill} px) should be at least 20 px taller than the short one ({shortPill} px)");
    }

    [Fact]
    public void Annotate_RendersVietnameseAndSymbol_WithoutThrowing()
    {
        using Frame frame = SolidFrame(640, 360, 0, 0, 0);
        var snapshot = new AnnotSnapshot(640, 360,
            [new AnnotBox(0.1, 0.4, 0.5, 0.1, "Xin chào ∑ ẻ", "∑ ẻ chào")]);

        byte[] jpeg = new FrameAnnotator().Annotate(frame, snapshot).Jpeg;

        Assert.NotNull(jpeg);
        Assert.NotEmpty(jpeg);
        using Bitmap decoded = Decode(jpeg);
        Assert.Equal(640, decoded.Width);
    }

    [Fact]
    public void Annotate_ParagraphBox_RendersValidJpeg()
    {
        using Frame frame = SolidFrame(1920, 1080, 0, 0, 0);
        // text ~60 ký tự; box cao ~3 dòng (144 px ở 720p sau scale) — pill wrap tự do theo lòng box (spec 2026-11-13)
        string text = "Đây là một đoạn văn bản dài được dịch và hiển thị trong khung ghi chú";
        var snapshot = new AnnotSnapshot(1920, 1080,
            [new AnnotBox(0.1, 0.1, 0.5, 0.2, text, text, IsParagraph: true)]);

        AnnotatedFrame annotated = new FrameAnnotator().Annotate(frame, snapshot);

        Assert.NotEmpty(annotated.Jpeg);
        using Bitmap decoded = Decode(annotated.Jpeg);
        Assert.Equal(1280, decoded.Width);  // 1920×1080 → 1280×720 (giữ tỉ lệ)
        Assert.Equal(720, decoded.Height);
    }

    /// <summary>
    /// Long text in a tiny box stays inside the stable OCR box after shrinking to the floor size.
    /// Chữ dài trong box nhỏ co về cỡ sàn và nằm trong box OCR ổn định.
    /// </summary>
    [Fact]
    public void Annotate_TinyBox_LongText_TruncatesInsideStableBox()
    {
        using Frame frame = SolidFrame(640, 360, 255, 255, 255);
        const string longText =
            "Đây là bản dịch tiếng Việt khá dài cho một đoạn hội thoại trong game, cần xuống dòng nhiều lần để hiển thị đầy đủ nội dung bên trong chiếc hộp này";
        var snapshot = new AnnotSnapshot(640, 360,
            [new AnnotBox(0.1, 0.1, 0.35, 0.06, longText, longText)]);

        using Bitmap decoded = Decode(new FrameAnnotator().Annotate(frame, snapshot).Jpeg);

        // Box is (64,36)-(288,57.6). Allow the rounded edge's antialiased pixel, but no result
        // surface may grow below the stable OCR rectangle.
        // Box là (64,36)-(288,57,6). Cho phép pixel khử răng cưa ở mép bo, nhưng không bề mặt kết
        // quả nào được nở xuống dưới hình chữ nhật OCR ổn định.
        int maxDarkY = -1;
        for (int y = 36; y <= 140; y++)
            for (int x = 60; x <= 300; x++)
                if (IsDark(decoded.GetPixel(x, y))) maxDarkY = Math.Max(maxDarkY, y);

        Assert.InRange(maxDarkY, 36, 60);
    }

    [Fact]
    public void DrawBoxes_FullBoxCoversSourceAndUsesSampledColorPair()
    {
        AnnotBox box = new(64d / 640d, 36d / 360d, 192d / 640d, 36d / 360d,
            "HELLO", "Xin chào", BackgroundColor: "#123456", TextColor: "#FEDCBA");

        using Bitmap bitmap = new(640, 360, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.White);
            FrameAnnotator.DrawBoxes(g, new AnnotSnapshot(640, 360, [box], CornerTicks: false),
                1f, 640, 360, null);
        }

        // The old inset pill started at x=68; x=66 proves the full stable box is covered while
        // x=63 remains the untouched source frame.
        // Pill inset cũ bắt đầu tại x=68; x=66 chứng minh toàn bộ box ổn định được phủ còn x=63
        // vẫn là khung nguồn chưa chạm tới.
        AssertColor(Color.FromArgb(255, 18, 52, 86), bitmap.GetPixel(66, 54));
        AssertColor(Color.White, bitmap.GetPixel(63, 54));
        bool sampledText = false;
        for (int y = 36; y < 72; y++)
            for (int x = 64; x < 256; x++)
            {
                Color pixel = bitmap.GetPixel(x, y);
                if (Math.Abs(pixel.R - 254) <= 2 && Math.Abs(pixel.G - 220) <= 2
                    && Math.Abs(pixel.B - 186) <= 2) sampledText = true;
            }
        Assert.True(sampledText, "expected the sampled text colour inside the full box");
    }

    [Fact]
    public void OffWithoutWallpaper_SkipsCacheAndPreservesLegacyPixels()
    {
        OverlayAppearance appearance = Appearance(hasWallpaper: false, revision: 99);
        using var cache = new CoreWallpaperCache();
        Assert.Null(cache.Acquire(appearance, 200, 200));

        AnnotBox box = Box(200, 200, 20, 20, 104, 48, "X");
        using Bitmap legacy = RenderBoxes(null, null, 200, 200, false, box);
        using Bitmap actual = RenderBoxes(appearance, null, 200, 200, false, box);
        AssertBitmapsEqual(legacy, actual);
    }

    [Fact]
    public void OffWithWallpaper_KeepsSolidBaseAndHandDerivedOpacityBlend()
    {
        using Bitmap source = SolidBitmap(40, 20, Color.FromArgb(255, 255, 0, 0));
        OverlayAppearance appearance = LoadAppearance(source, strength: 0, fit: "stretch",
            opacity: 50, blur: 24);
        using var cache = new CoreWallpaperCache();
        using CoreWallpaperSurfaceLease wallpaper = Required(cache.Acquire(appearance, 200, 200));
        Assert.Equal(128, wallpaper.Bitmap.GetPixel(100, 100).A);

        AnnotBox box = Box(200, 200, 20, 20, 104, 48, "X");
        using Bitmap strengthZero = RenderBoxes(appearance with { Strength = 0 }, wallpaper.Bitmap,
            200, 200, false, box);
        using Bitmap strengthHundred = RenderBoxes(appearance with { Strength = 100 }, wallpaper.Bitmap,
            200, 200, false, box);

        AssertBitmapsEqual(strengthZero, strengthHundred);
        // Native Task 12 hand derivation: SourceOver A=128+222*(1-128/255)≈239;
        // R=(128*255+(1-128/255)*222*5)/239≈139, with base G/B below eight.
        AssertColor(Color.FromArgb(239, 139, 6, 6), strengthZero.GetPixel(110, 30), tolerance: 4);
    }

    [Theory]
    [InlineData("transparent")]
    [InlineData("frosted")]
    public void GlassWithoutWallpaper_AdjustsOnlyBaseSurfaceAlpha(string glass)
    {
        OverlayAppearance appearance = Appearance(glass, strength: 100, hasWallpaper: false);
        AnnotBox box = Box(200, 200, 20, 20, 104, 48, "X");

        using Bitmap bitmap = RenderBoxes(appearance, null, 200, 200, false, box);

        AssertColor(Color.FromArgb(111, 5, 12, 14), bitmap.GetPixel(110, 30), tolerance: 2);
        Assert.Equal(0, bitmap.GetPixel(0, 0).A);
    }

    [Fact]
    public void SampledColorPair_GlassReducesOnlyFillAlpha()
    {
        OverlayAppearance appearance = Appearance("transparent", strength: 60, hasWallpaper: false);
        AnnotBox box = new(20d / 200d, 20d / 200d, 104d / 200d, 48d / 200d,
            "X", "X", BackgroundColor: "#123456", TextColor: "#FEDCBA");

        using Bitmap bitmap = RenderBoxes(appearance, null, 200, 200, false, box);

        AssertColor(Color.FromArgb(178, 18, 52, 86), bitmap.GetPixel(110, 30));
    }

    [Fact]
    public void FrostedAndTransparent_UseSamePreparedPixelsWithoutAdditionalCoreBlur()
    {
        OverlayAppearance transparent = Appearance("transparent", strength: 80,
            hasWallpaper: true);
        OverlayAppearance frosted = transparent with { Glass = "frosted", Blur = 8 };
        using Bitmap wallpaper = SplitSurface(200, 200, 100,
            Color.FromArgb(255, 255, 0, 0), Color.FromArgb(255, 0, 0, 255));
        AnnotBox box = Box(200, 200, 20, 20, 104, 48, "X");

        using Bitmap transparentFrame = RenderBoxes(transparent, wallpaper, 200, 200, false, box);
        using Bitmap frostedFrame = RenderBoxes(frosted, wallpaper, 200, 200, false, box);

        AssertBitmapsEqual(transparentFrame, frostedFrame);
    }

    [Theory]
    [InlineData("fill", 255, 0, 255, 0, 0, 0, 255)]
    [InlineData("fit", 0, 255, 0, 0, 255, 255, 0)]
    [InlineData("stretch", 255, 255, 0, 0, 255, 255, 0)]
    public void CoreCache_SpatialFitAndPillCropMatchNativeHandDerivedMapping(
        string fit, int topAlpha, int leftR, int leftG, int leftB, int rightR, int rightG, int rightB)
    {
        using Bitmap source = ColumnFixture();
        OverlayAppearance appearance = LoadAppearance(source, fit: fit);
        using var cache = new CoreWallpaperCache();
        using CoreWallpaperSurfaceLease wallpaper = Required(cache.Acquire(appearance, 100, 100));

        // The real 40×20 PNG has red/lime/blue/yellow columns. Fill covers at 200×100 and
        // center-crops to lime/blue; Fit contains at 100×50 from y=25; Stretch is exact.
        Assert.Equal(topAlpha, wallpaper.Bitmap.GetPixel(50, 0).A);
        AssertColor(Color.FromArgb(255, leftR, leftG, leftB), wallpaper.Bitmap.GetPixel(10, 50));
        AssertColor(Color.FromArgb(255, rightR, rightG, rightB), wallpaper.Bitmap.GetPixel(90, 50));

        AnnotBox box = Box(100, 100, 0, 0, 104, 108, "X");
        using Bitmap rendered = RenderBoxes(appearance, wallpaper.Bitmap, 100, 100, false, box);
        AssertColor(Color.FromArgb(255, leftR, leftG, leftB), rendered.GetPixel(14, 54));
        AssertColor(Color.FromArgb(255, rightR, rightG, rightB), rendered.GetPixel(94, 54));
        if (fit == "fit")
        {
            using Bitmap legacy = RenderBoxes(null, null, 100, 100, false, box);
            AssertColor(legacy.GetPixel(54, 6), rendered.GetPixel(54, 6));
        }
    }

    [Fact]
    public void CoreCache_OpacityAndFadeMatchNativeHandDerivedAlphaStops()
    {
        using Bitmap source = SolidBitmap(40, 20, Color.White);
        OverlayAppearance appearance = LoadAppearance(source, opacity: 50, fade: true);
        using var cache = new CoreWallpaperCache();

        using CoreWallpaperSurfaceLease wallpaper = Required(cache.Acquire(appearance, 100, 20));

        Assert.Equal(5, wallpaper.Bitmap.GetPixel(0, 10).A);
        Assert.Equal(122, wallpaper.Bitmap.GetPixel(11, 10).A);
        Assert.Equal(128, wallpaper.Bitmap.GetPixel(12, 10).A);
        Assert.Equal(128, wallpaper.Bitmap.GetPixel(50, 10).A);
        Assert.Equal(128, wallpaper.Bitmap.GetPixel(87, 10).A);
        Assert.Equal(122, wallpaper.Bitmap.GetPixel(88, 10).A);
        Assert.Equal(5, wallpaper.Bitmap.GetPixel(99, 10).A);
    }

    [Theory]
    [InlineData(200, 200, 0, 100)]
    [InlineData(320, 180, 70, 160)]
    public void MaterialCrop_IsContinuousAcrossAdjacentPillsAndTransparentOutside(
        int viewportWidth, int viewportHeight, int contentX, int split)
    {
        using Bitmap wallpaper = SplitSurface(viewportWidth, viewportHeight, split,
            Color.FromArgb(255, 255, 0, 0), Color.FromArgb(255, 0, 0, 255));
        OverlayAppearance appearance = Appearance(hasWallpaper: true);
        AnnotBox first = Box(viewportWidth, viewportHeight, contentX, 20, 84, 48, "X");
        AnnotBox second = Box(viewportWidth, viewportHeight, contentX + 80, 20, 84, 48, "X");

        using Bitmap bitmap = RenderBoxes(appearance, wallpaper, viewportWidth, viewportHeight,
            false, first, second);

        // The second pill starts at content x=84. It must continue the shared content crop across
        // the split instead of restarting a wallpaper at its own left edge, on square and 16:9.
        AssertColor(Color.FromArgb(255, 255, 0, 0), bitmap.GetPixel(contentX + 86, 30));
        AssertColor(Color.FromArgb(255, 0, 0, 255), bitmap.GetPixel(split + 5, 30));
        Assert.Equal(0, bitmap.GetPixel(contentX + 3, 19).A);
        Assert.Equal(0, bitmap.GetPixel(contentX + 40, 19).A);
        Assert.Equal(0, bitmap.GetPixel(0, 0).A);
    }

    [Fact]
    public void MaterialParagraph_TruncatesInsideStableBoxAndUsesExactBoxCrop()
    {
        const string longText =
            "Đây là bản dịch tiếng Việt khá dài cho một đoạn hội thoại trong game, cần xuống dòng nhiều lần để hiển thị đầy đủ nội dung bên trong chiếc hộp này";
        using Bitmap wallpaper = SplitSurface(640, 360, 320,
            Color.FromArgb(255, 255, 0, 0), Color.FromArgb(255, 0, 0, 255));
        OverlayAppearance appearance = Appearance(hasWallpaper: true);
        AnnotBox box = Box(640, 360, 64, 36, 224, 21.6, longText);

        using Bitmap legacy = RenderBoxes(null, null, 640, 360, false, box);
        using Bitmap material = RenderBoxes(appearance, wallpaper, 640, 360, false, box);

        AssertAlphaMaskEqual(legacy, material);
        int maxMaterialY = -1;
        for (int y = 36; y <= 140; y++)
            for (int x = 60; x <= 300; x++)
                if (material.GetPixel(x, y).A > 0) maxMaterialY = Math.Max(maxMaterialY, y);

        Assert.InRange(maxMaterialY, 36, 60);
        AssertColor(Color.FromArgb(255, 255, 0, 0), material.GetPixel(66, 45));
    }

    [Fact]
    public void MaterialCornerTicks_CanBeDisabledWithoutChangingOtherPixels()
    {
        using Bitmap wallpaper = SplitSurface(640, 360, 320, Color.Red, Color.Blue);
        OverlayAppearance appearance = Appearance(hasWallpaper: true);
        AnnotBox box = Box(640, 360, 64, 36, 192, 36, "X");

        using Bitmap ticksOn = RenderBoxes(appearance, wallpaper, 640, 360, true, box);
        using Bitmap ticksOff = RenderBoxes(appearance, wallpaper, 640, 360, false, box);

        Assert.True(CountTeal(ticksOn) > 20, "material rendering must retain visible corner ticks");
        Assert.Equal(0, CountTeal(ticksOff));
        (int X, int Y)[] corners = [(64, 36), (256, 36), (256, 72), (64, 72)];
        AssertBitmapsEqual(ticksOn, ticksOff, corners);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("transparent")]
    [InlineData("frosted")]
    public void MaterialCornerTicks_EmptyText_MatchesLegacyWithoutPill(string glass)
    {
        using Bitmap wallpaper = SplitSurface(200, 200, 100, Color.Red, Color.Blue);
        OverlayAppearance appearance = Appearance(glass, hasWallpaper: true);
        AnnotBox box = Box(200, 200, 20, 20, 104, 48, " ");

        using Bitmap legacy = RenderBoxes(null, null, 200, 200, true, box);
        using Bitmap material = RenderBoxes(appearance, wallpaper, 200, 200, true, box);

        AssertBitmapsEqual(legacy, material);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("pending-delete")]
    public void MissingCorruptOrPendingDelete_FallsBackOnceAndAnnotationContinues(string kind)
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-core-annotate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "wallpaper.png");
        FileStream? pendingDelete = null;
        try
        {
            if (kind == "corrupt") File.WriteAllBytes(path, [1, 2, 3, 4]);
            if (kind == "pending-delete")
            {
                using (Bitmap source = SolidBitmap(40, 20, Color.Red)) source.Save(path, ImageFormat.Png);
                pendingDelete = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
                File.Delete(path);
            }

            var stderr = new StringWriter();
            OverlayAppearance appearance = Appearance(revision: 3).ValidateWallpaper(path, stderr);
            Assert.False(appearance.HasWallpaper);
            string warning = Assert.Single(stderr.ToString().Split(
                Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
            Assert.Contains("wallpaper", warning, StringComparison.OrdinalIgnoreCase);

            AnnotBox box = Box(200, 200, 20, 20, 104, 48, "X");
            using Bitmap legacy = RenderBoxes(null, null, 200, 200, false, box);
            using Bitmap fallback = RenderBoxes(appearance, null, 200, 200, false, box);
            AssertBitmapsEqual(legacy, fallback);

            using Frame frame = SolidFrame(200, 200, 255, 255, 255);
            var snapshot = new AnnotSnapshot(200, 200, [box], false, appearance);
            AnnotatedFrame first = new FrameAnnotator().Annotate(frame, snapshot);
            AnnotatedFrame second = new FrameAnnotator().Annotate(frame, snapshot);
            Assert.NotEmpty(first.Jpeg);
            Assert.NotEmpty(second.Jpeg);
            Assert.Equal(1, stderr.ToString().Split(
                Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length);
        }
        finally
        {
            pendingDelete?.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CoreCache_ChangedIntentDuringGatedPreparation_CannotPublishOrLeaseStaleSurface()
    {
        using Bitmap red = SolidBitmap(40, 20, Color.Red);
        using Bitmap blue = SolidBitmap(40, 20, Color.Blue);
        OverlayAppearance first = LoadAppearance(red, revision: 1);
        OverlayAppearance second = LoadAppearance(blue, revision: 2);
        CoreWallpaperCache? cache = null;
        CoreWallpaperSurfaceLease? secondDuringFirst = null;
        CoreWallpaperSurfaceLease? staleFirst = null;
        CoreWallpaperSurfaceLease? currentSecond = null;
        bool issueSecond = true;
        cache = new CoreWallpaperCache((asset, fit, opacity, fade, width, height) =>
        {
            // Gate A at its real preparation boundary and issue B synchronously before A can
            // complete. This is deterministic even on a single-threaded test scheduler.
            if (ReferenceEquals(asset, first.PreparedWallpaper) && issueSecond)
            {
                issueSecond = false;
                secondDuringFirst = cache.Acquire(second, 100, 100);
            }
            return CoreWallpaperCache.PrepareSurface(asset, fit, opacity, fade, width, height);
        });
        try
        {
            staleFirst = cache.Acquire(first, 100, 100);

            Assert.True(secondDuringFirst is null && staleFirst is null,
                $"changed-key B must supersede gated A: early B lease={secondDuringFirst is not null}, "
                + $"stale A lease={staleFirst is not null}");
            currentSecond = Required(cache.Acquire(second, 100, 100));
            AssertColor(Color.FromArgb(255, 0, 0, 255), currentSecond.Bitmap.GetPixel(50, 50));
            using CoreWallpaperSurfaceLease sameSecond = Required(cache.Acquire(second, 100, 100));
            Assert.Same(currentSecond.Bitmap, sameSecond.Bitmap);
        }
        finally
        {
            secondDuringFirst?.Dispose();
            staleFirst?.Dispose();
            currentSecond?.Dispose();
            cache.Dispose();
        }
    }

    [Fact]
    public void CoreCache_FailedReplacement_RetiresOldReadyWithoutRevokingItsDrawLease()
    {
        using Bitmap red = SolidBitmap(40, 20, Color.Red);
        using Bitmap blue = SolidBitmap(40, 20, Color.Blue);
        OverlayAppearance first = LoadAppearance(red, revision: 1);
        OverlayAppearance second = LoadAppearance(blue, revision: 2);
        bool failFirst = false, failSecond = false;
        int firstPreparations = 0, secondPreparations = 0;
        using var cache = new CoreWallpaperCache((asset, fit, opacity, fade, width, height) =>
        {
            if (ReferenceEquals(asset, first.PreparedWallpaper))
            {
                firstPreparations++;
                if (failFirst) throw new ArgumentException("gated A preparation failure");
            }
            if (ReferenceEquals(asset, second.PreparedWallpaper))
            {
                secondPreparations++;
                if (failSecond) throw new ArgumentException("gated B preparation failure");
            }
            return CoreWallpaperCache.PrepareSurface(asset, fit, opacity, fade, width, height);
        });
        using CoreWallpaperSurfaceLease oldFirst = Required(cache.Acquire(first, 100, 100));

        failSecond = true;
        Assert.Null(cache.Acquire(second, 100, 100));
        failFirst = true;
        Assert.Null(cache.Acquire(first, 100, 100));

        // A subsequent A intent may prepare fresh pixels, but must never hit the retired old ready
        // surface after B failed. Its existing draw lease remains valid until released.
        Assert.Equal(2, firstPreparations);
        Assert.Equal(1, secondPreparations);
        AssertColor(Color.FromArgb(255, 255, 0, 0), oldFirst.Bitmap.GetPixel(50, 50));
    }

    [Fact]
    public async Task CoreCache_SameKeyIntentsShareTheReadySurface()
    {
        using Bitmap source = SolidBitmap(40, 20, Color.Red);
        OverlayAppearance appearance = LoadAppearance(source);
        using var cache = new CoreWallpaperCache();

        Task<CoreWallpaperSurfaceLease>[] tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => Required(cache.Acquire(appearance, 200, 200))))
            .ToArray();
        CoreWallpaperSurfaceLease[] leases = await Task.WhenAll(tasks);
        try
        {
            Assert.All(leases, lease => Assert.Same(leases[0].Bitmap, lease.Bitmap));
        }
        finally
        {
            foreach (CoreWallpaperSurfaceLease lease in leases) lease.Dispose();
        }
    }

    [Fact]
    public async Task CoreCache_ChangedKeysInvalidateWithoutExceedingTwoLiveSurfaces()
    {
        using Bitmap red = SolidBitmap(40, 20, Color.Red);
        using Bitmap blue = SolidBitmap(40, 20, Color.Blue);
        using Bitmap green = SolidBitmap(40, 20, Color.Lime);
        OverlayAppearance first = LoadAppearance(red, revision: 1);
        OverlayAppearance second = LoadAppearance(blue, revision: 2);
        OverlayAppearance third = LoadAppearance(green, revision: 3);
        using var cache = new CoreWallpaperCache();
        CoreWallpaperSurfaceLease firstLease = Required(cache.Acquire(first, 100, 100));
        using CoreWallpaperSurfaceLease secondLease = Required(cache.Acquire(second, 100, 100));
        using var started = new ManualResetEventSlim();
        Task<CoreWallpaperSurfaceLease> thirdTask = Task.Run(() =>
        {
            started.Set();
            return Required(cache.Acquire(third, 100, 100));
        });

        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        await Task.Delay(150);
        bool blockedAtTwoSurfaces = !thirdTask.IsCompleted;
        firstLease.Dispose();
        using CoreWallpaperSurfaceLease thirdLease = await thirdTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(blockedAtTwoSurfaces,
            "the third content-sized allocation must wait for the retired first lease");
        AssertColor(Color.FromArgb(255, 0, 0, 255), secondLease.Bitmap.GetPixel(50, 50));
        AssertColor(Color.FromArgb(255, 0, 255, 0), thirdLease.Bitmap.GetPixel(50, 50));
        Assert.NotSame(secondLease.Bitmap, thirdLease.Bitmap);
    }

    [Fact]
    public void Annotate_WallpaperSteadyState_ManagedAllocationStaysBounded()
    {
        using Bitmap source = SolidBitmap(64, 64, Color.Red);
        OverlayAppearance appearance = LoadAppearance(source);
        using Frame frame = SolidFrame(1920, 1080, 10, 20, 30);
        AnnotBox[] boxes = Enumerable.Range(0, 60).Select(i => new AnnotBox(
            (i % 10) * 0.095, (i / 10) * 0.15, 0.085, 0.08, "A", "X")).ToArray();
        var snapshot = new AnnotSnapshot(1920, 1080, boxes, false, appearance);
        var annotator = new FrameAnnotator();
        _ = annotator.Annotate(frame, snapshot);
        _ = annotator.Annotate(frame, snapshot); // warm cache/JIT/GDI+ before measuring

        long before = GC.GetAllocatedBytesForCurrentThread();
        AnnotatedFrame annotated = annotator.Annotate(frame, snapshot);
        long delta = GC.GetAllocatedBytesForCurrentThread() - before;

        // A new 1280×720 RGBA scratch surface would cost about 3.7 MB by itself. After warm-up,
        // neither another content-sized surface nor a full-frame blur/copy may occur per frame.
        Assert.True(delta < 4_000_000,
            $"allocated {delta} bytes for a steady-state wallpaper annotate pass (limit 4 MB)");
        Assert.Equal(1280, annotated.Width);
        Assert.Equal(720, annotated.Height);
    }

    [Fact]
    public void Annotate_OffWithoutWallpaper_MatchesLegacyJpeg()
    {
        using Frame frame = SolidFrame(200, 200, 255, 255, 255);
        var boxes = new[] { new AnnotBox(0.1, 0.1, 0.52, 0.24, "A", "X") };
        var annotator = new FrameAnnotator();

        byte[] legacy = annotator.Annotate(frame,
            new AnnotSnapshot(200, 200, boxes, CornerTicks: false)).Jpeg;
        byte[] off = annotator.Annotate(frame,
            new AnnotSnapshot(200, 200, boxes, CornerTicks: false,
                Appearance(hasWallpaper: false) with { Revision = 99 })).Jpeg;

        Assert.Equal(legacy, off);
    }

    [Fact]
    public void Annotate_OffWithWallpaper_UsesPreparedPixelsAfterSourceFileIsDeleted()
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-core-annotate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "wallpaper.png");
        try
        {
            using (Bitmap source = SolidBitmap(40, 20, Color.FromArgb(255, 255, 0, 0)))
                source.Save(path, ImageFormat.Png);
            var stderr = new StringWriter();
            OverlayAppearance appearance = Appearance(strength: 0, fit: "stretch", opacity: 50,
                blur: 24, fade: false).ValidateWallpaper(path, stderr);
            Assert.True(appearance.HasWallpaper);
            Assert.Equal(string.Empty, stderr.ToString());

            // Validation must leave neither a file lock nor a stream-backed lazy bitmap. The first
            // annotate pass has to use the already decoded immutable session pixels.
            File.Delete(path);
            Directory.Delete(root);

            using Frame frame = SolidFrame(200, 200, 255, 255, 255);
            var snapshot = new AnnotSnapshot(200, 200,
                [new AnnotBox(0.1, 0.1, 0.52, 0.24, "A", "X")],
                CornerTicks: false, Appearance: appearance);
            using Bitmap decoded = Decode(new FrameAnnotator().Annotate(frame, snapshot).Jpeg);

            // Hand-derived over the white scene: base ARGB(222,5,12,14) gives RGB(37,43,45),
            // then 50% red gives RGB(147,22,23). Strength must not alter Off's solid base.
            AssertColor(Color.FromArgb(255, 147, 22, 23), decoded.GetPixel(110, 30), tolerance: 8);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Guards managed-allocation churn per annotate pass only. The removed `CopyPixels` cost
    /// lived in native GDI+ memory plus CPU time and is not observable through
    /// <c>GC.GetAllocatedBytesForCurrentThread</c>; the copy-elimination property is instead
    /// evidenced by the core CPU probe recorded in Docs/performance.md §M5-fix.
    /// Chỉ chặn churn cấp phát managed mỗi lượt ghi chú. Chi phí của `CopyPixels` cũ nằm ở bộ
    /// nhớ native GDI+ kèm thời gian CPU, không đo được qua
    /// <c>GC.GetAllocatedBytesForCurrentThread</c>; thuộc tính "không còn copy" được chứng minh
    /// bằng probe CPU core ghi trong Docs/performance.md §M5-fix.
    /// </summary>
    [Fact]
    public void Annotate_LargeFrame_ManagedAllocationStaysBounded()
    {
        using Frame frame = SolidFrame(1920, 1080, 10, 20, 30);
        var annotator = new FrameAnnotator();
        _ = annotator.Annotate(frame, null); // warm-up (JIT + GDI+). Khởi động (JIT + GDI+).

        long before = GC.GetAllocatedBytesForCurrentThread();
        AnnotatedFrame annotated = annotator.Annotate(frame, null);
        long delta = GC.GetAllocatedBytesForCurrentThread() - before;

        // The frame is 1920×1080×4 ≈ 8.3 MB; measured ~33 KB managed per pass pre-fix, so a
        // 4 MB ceiling catches any future full-frame managed copy without naming the pin.
        // Khung là 1920×1080×4 ≈ 8,3 MB; đo được ~33 KB managed mỗi lượt trước fix, nên trần
        // 4 MB bắt được mọi copy managed toàn khung về sau mà không phụ thuộc cài đặt pin.
        Assert.True(delta < 4_000_000,
            $"allocated {delta} bytes per annotate pass of 1920×1080 (limit 4 MB)");
        Assert.Equal(1280, annotated.Width);
        Assert.Equal(720, annotated.Height);
    }

    [Fact]
    public void AnnotatorFrameCopy_SurvivesSourceDispose()
    {
        using Frame source = SolidFrame(64, 36, 0, 0, 255);

        // The annotation handler clones the shared frame before OcrLoop disposes it
        // (see PipelineHost.StartAsync) — this lock-step contract must survive disposal.
        // Handler clone khung dùng chung trước khi OcrLoop dispose nó — hợp đồng này phải sống qua dispose.
        var copy = Frame.FromBgra(source.Width, source.Height, (byte[])source.Pixels.Clone());
        source.Dispose();

        byte[] jpeg = new FrameAnnotator().Annotate(copy, null).Jpeg;
        using Bitmap decoded = Decode(jpeg);
        Assert.Equal(64, decoded.Width);
        Assert.Equal(36, decoded.Height);
    }
}
