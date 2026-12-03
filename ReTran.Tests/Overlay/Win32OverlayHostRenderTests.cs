using System.Drawing;
using System.Drawing.Imaging;
using ReTran_App.Core;
using ReTran_App.Services.OverlayWindow;
using Color = System.Drawing.Color;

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
    /// Long text in a tiny box grows the pill below the box instead of truncating at the floor size.
    /// Chữ dài trong box nhỏ làm pill nở xuống dưới đáy box thay vì bị cắt tại cỡ sàn.
    /// </summary>
    [Fact]
    public void DrawBoxes_TinyBox_LongText_PillGrowsBelowBox()
    {
        const string longText =
            "Đây là bản dịch tiếng Việt khá dài cho một đoạn hội thoại trong game, cần xuống dòng nhiều lần để hiển thị đầy đủ nội dung bên trong chiếc hộp này";
        using Bitmap bitmap = Render(new DrawBox(100, 40, 240, 24, longText));

        // Box bottom is y=64; the pill must grow below it (the viewport guard allows that).
        // Đáy box là y=64; pill phải nở xuống dưới đáy (guard viewport cho phép điều đó).
        int maxDarkY = -1;
        for (int y = 36; y <= 170; y++)
            for (int x = 100; x <= 340; x++)
                if (IsDark(bitmap.GetPixel(x, y))) maxDarkY = Math.Max(maxDarkY, y);

        Assert.True(maxDarkY > 66,
            $"expected pill pixels below the box bottom (64), got max dark y {maxDarkY}");
    }
}
