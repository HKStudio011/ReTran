using System.Drawing;
using System.Drawing.Imaging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.Appearance;
using ReTran_App.Services.FloatingMenu;
using Color = System.Drawing.Color;
using ImageFormat = System.Drawing.Imaging.ImageFormat;

public class FloatingMenuRendererTests
{
    private static MenuState State(bool collapsed = false, bool running = true, bool statsOpen = false,
        string? errorLine = null, PipelineRuntimePhase phase = PipelineRuntimePhase.Stopped,
        SourceSelection? activeSource = null, bool isBusy = false)
    {
        PipelineRuntimePhase actualPhase = phase;
        SourceSelection? actualSource = activeSource;
        if (running && actualPhase == PipelineRuntimePhase.Stopped) actualPhase = PipelineRuntimePhase.Running;
        if (actualPhase != PipelineRuntimePhase.Stopped && actualSource is null)
            actualSource = new SourceSelection(false, 0, null);
        if (actualPhase == PipelineRuntimePhase.Stopped) actualSource = null;

        return new MenuState(
            Collapsed: collapsed,
            Runtime: new PipelineRuntimeSnapshot(actualPhase, isBusy, actualSource, actualSource, null),
            SourceLabel: "Màn hình 1",
            OverlayOn: true, Dst: "vi", Src: "auto", OcrFps: 3, CaptureFps: 10,
            MergeLines: true, StatsOpen: statsOpen, SourceListOpen: false,
            Sources: Array.Empty<SourceItem>(), ErrorLine: errorLine);
    }

    private static Bitmap Render(MenuState s, I18nService? l = null,
        AppSettings? appearance = null, Bitmap? wallpaper = null)
    {
        var (w, h) = FloatingMenuLayout.WindowSize(s);
        var bitmap = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using Graphics g = Graphics.FromImage(bitmap);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        // Match the production surface: grayscale antialiasing, not ClearType subpixel
        // fringes (which would trip the color detectors).
        // Khớp bề mặt production: khử răng cưa xám, không phải ClearType (vệt màu sẽ
        // đánh lừa các bộ dò màu).
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        g.Clear(Color.Transparent);
        FloatingMenuRenderer.DrawMenu(g, s, w, h, l, appearance, wallpaper);
        return bitmap;
    }

    [Fact]
    public void OverlaySwitch_DisabledWhenPipelineNotRunning()
    {
        // Spec §7.1: the overlay control is disabled — the switch draws at 40% alpha — while the
        // pipeline is not running (same rule as Home.razor's disabled switch). Pins the DrawSwitch
        // enabled parameter: an always-enabled regression would leave clicks silently ignored on a
        // live-looking switch (the review's false positive — make it impossible).
        // Spec §7.1: control Lớp phủ bị tắt — switch vẽ alpha 40% — khi pipeline chưa chạy (cùng
        // quy tắc switch disabled của Home.razor). Ghim tham số enabled của DrawSwitch: nếu hồi quy
        // thành always-enabled, click sẽ bị bỏ qua im lặng trên switch nhìn sống động.
        MenuState running = State(running: true);
        MenuState stopped = State(running: false, phase: PipelineRuntimePhase.Stopped);
        using Bitmap bright = Render(running);
        using Bitmap dim = Render(stopped);

        (int px, int py, _, _) = FloatingMenuLayout.PanelRect(running);
        // Overlay row is the third row (runtime, source, overlay); the switch is 40x22 centred on
        // the row, its right edge RowPadX=16 from the panel's right edge (renderer-private
        // constants, duplicated here — the layout class does not expose them).
        // Row Lớp phủ là row thứ ba (runtime, source, overlay); switch 40x22 giữa row, mép phải
        // cách mép panel RowPadX=16 (constants renderer-private, lặp lại ở đây — layout không expose).
        int cy = py + FloatingMenuLayout.HeaderHeight + 2 * FloatingMenuLayout.RowHeight
            + FloatingMenuLayout.RowHeight / 2;
        int x0 = px + FloatingMenuLayout.PanelWidth - 16 - 40 + 2;
        int x1 = px + FloatingMenuLayout.PanelWidth - 16 - 2;
        // The panel background is opaque, so the disabled switch stays alpha-255 — compare the
        // pixels' colours instead: the 40%-alpha track must differ visibly from the enabled one.
        // Nền panel opaque nên switch disabled vẫn alpha 255 — so sánh MÀU các pixel: track 40%
        // phải khác rõ bản enabled.
        int diffPixels = 0;
        long maxDiff = 0;
        for (int x = x0; x <= x1; x++)
        {
            for (int y = cy - 10; y <= cy + 10; y++)
            {
                Color a = bright.GetPixel(x, y);
                Color b = dim.GetPixel(x, y);
                int d = Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
                maxDiff = Math.Max(maxDiff, d);
                if (d > 25) diffPixels++;
            }
        }
        Assert.True(diffPixels > 50 && maxDiff > 40,
            $"disabled switch should differ from enabled in the box: maxDiff={maxDiff} diffPixels={diffPixels}");
    }

    [Fact]
    public void Resolve_Null_ReturnsPreI18nValuesVerbatim()
    {
        // The null seam must reproduce exactly what the renderer hardcoded before the i18n wiring —
        // including the English "Start"/"Stop" button words — so legacy 4-arg call sites render unchanged.
        // Seam null phải tái hiện đúng những gì renderer hardcode trước khi nối i18n — kể cả chữ
        // "Start"/"Stop" tiếng Anh của nút — để caller 4 tham số cũ vẽ không đổi.
        FloatingMenuRenderer.MenuStrings t = FloatingMenuRenderer.Resolve(null);

        Assert.Equal("Start", t.Start);
        Assert.Equal("Run", t.Run);
        Assert.Equal("Pause", t.Pause);
        Assert.Equal("Restart", t.Restart);
        Assert.Equal("Starting", t.Starting);
        Assert.Equal("Stopping", t.Stopping);
        Assert.Equal("Stop", t.Stop);
        Assert.Equal("Nguồn", t.Source);
        Assert.Equal("Lớp phủ", t.Overlay);
        Assert.Equal("Dịch sang", t.Dst);
        Assert.Equal("Ngôn ngữ nguồn", t.Src);
        Assert.Equal("Nhịp OCR", t.OcrFps);
        Assert.Equal("Nhịp chụp", t.CaptureFps);
        Assert.Equal("Gộp nhiều dòng", t.MergeLines);
        Assert.Equal("Thống kê", t.Stats);
        Assert.Equal("Tắt menu nổi", t.CloseMenu);
        Assert.Equal("Áp dụng ở lần Start kế tiếp", t.NextStartHint);
        Assert.Equal("FPS", t.StatFps);
        Assert.Equal("Box", t.StatBoxes);
        Assert.Equal("Dòng dịch", t.StatLines);
    }

    [Fact]
    public void Resolve_En_ReturnsExactTableValues()
    {
        var en = new I18nService();
        en.Set("en");
        FloatingMenuRenderer.MenuStrings t = FloatingMenuRenderer.Resolve(en);

        Assert.Equal("Start", t.Start);
        Assert.Equal("Run", t.Run);
        Assert.Equal("Pause", t.Pause);
        Assert.Equal("Restart", t.Restart);
        Assert.Equal("Starting", t.Starting);
        Assert.Equal("Stopping", t.Stopping);
        Assert.Equal("Stop", t.Stop);
        Assert.Equal("Source", t.Source);
        Assert.Equal("Overlay", t.Overlay);
        Assert.Equal("Translate to", t.Dst);
        Assert.Equal("Source language", t.Src);
        Assert.Equal("OCR rhythm", t.OcrFps);
        Assert.Equal("Capture rhythm", t.CaptureFps);
        Assert.Equal("Merge lines", t.MergeLines);
        Assert.Equal("Stats", t.Stats);
        Assert.Equal("Turn off floating menu", t.CloseMenu);
        Assert.Equal("Language / rhythm / source apply on the next start.", t.NextStartHint);
        Assert.Equal("FPS", t.StatFps);
        Assert.Equal("Boxes", t.StatBoxes);
        Assert.Equal("Translated lines", t.StatLines);
    }

    [Fact]
    public void Resolve_Vi_ReturnsExactRuntimeControlLabels()
    {
        var vi = new I18nService();
        vi.Set("vi");
        FloatingMenuRenderer.MenuStrings t = FloatingMenuRenderer.Resolve(vi);

        Assert.Equal("Bắt đầu", t.Start);
        Assert.Equal("Chạy", t.Run);
        Assert.Equal("Tạm dừng", t.Pause);
        Assert.Equal("Khởi động lại", t.Restart);
        Assert.Equal("Đang khởi động", t.Starting);
        Assert.Equal("Đang dừng", t.Stopping);
        Assert.Equal("Dừng", t.Stop);
    }

    [Theory]
    [InlineData(PipelineRuntimePhase.Stopped, "Bắt đầu", "Start")]
    [InlineData(PipelineRuntimePhase.Starting, "Đang khởi động", "Starting")]
    [InlineData(PipelineRuntimePhase.Ready, "Chạy", "Run")]
    [InlineData(PipelineRuntimePhase.Running, "Tạm dừng", "Pause")]
    [InlineData(PipelineRuntimePhase.Paused, "Chạy", "Run")]
    [InlineData(PipelineRuntimePhase.Stopping, "Đang dừng", "Stopping")]
    [InlineData(PipelineRuntimePhase.Error, "Bắt đầu", "Start")]
    public void PrimaryLabel_EveryPhase_UsesExactViEnLabel(
        PipelineRuntimePhase phase, string expectedVi, string expectedEn)
    {
        var vi = new I18nService();
        vi.Set("vi");
        var en = new I18nService();
        en.Set("en");

        Assert.Equal(expectedVi, FloatingMenuRenderer.PrimaryLabel(FloatingMenuRenderer.Resolve(vi), phase));
        Assert.Equal(expectedEn, FloatingMenuRenderer.PrimaryLabel(FloatingMenuRenderer.Resolve(en), phase));
    }

    [Theory]
    [InlineData(PipelineRuntimePhase.Stopped)]
    [InlineData(PipelineRuntimePhase.Starting)]
    [InlineData(PipelineRuntimePhase.Ready)]
    [InlineData(PipelineRuntimePhase.Running)]
    [InlineData(PipelineRuntimePhase.Paused)]
    [InlineData(PipelineRuntimePhase.Stopping)]
    [InlineData(PipelineRuntimePhase.Error)]
    public void DrawMenu_EveryRuntimePhase_RendersWithoutThrowing(PipelineRuntimePhase phase)
    {
        bool hasSession = phase is PipelineRuntimePhase.Ready
            or PipelineRuntimePhase.Running or PipelineRuntimePhase.Paused;
        MenuState state = State(
            phase: phase,
            activeSource: hasSession ? new SourceSelection(false, 0, null) : null,
            isBusy: phase is PipelineRuntimePhase.Starting or PipelineRuntimePhase.Stopping);

        using Bitmap bitmap = Render(state);
        Assert.Equal(FloatingMenuLayout.WindowSize(state), (bitmap.Width, bitmap.Height));
    }

    [Fact]
    public void DrawMenu_WithEnService_RendersWithoutThrowing()
    {
        // Smoke: the full expanded menu (stats block open + error line) through the i18n path must
        // paint a real frame — same dark-panel coverage guarantee as the default path.
        // Smoke: menu mở rộng đầy đủ (vùng thống kê mở + dòng lỗi) qua đường i18n phải vẽ được khung
        // thật — cùng bảo đảm phủ panel tối như đường mặc định.
        var en = new I18nService();
        en.Set("en");
        MenuState s = State(statsOpen: true, errorLine: "Could not start: test");
        using Bitmap bitmap = Render(s, en);

        var (px, py, pw, ph) = FloatingMenuLayout.PanelRect(s);
        int dark = 0, total = 0;
        for (int y = py; y < py + ph; y++)
            for (int x = px; x < px + pw; x++)
            {
                total++;
                if (IsDark(bitmap.GetPixel(x, y))) dark++;
            }

        Assert.True(dark > total * 0.6f,
            $"expected the dark panel to cover > 60% of its rect, got {dark}/{total}");
    }

    // A > 0 matters: fully transparent pixels are (0,0,0), which would otherwise count as "dark" and let a
    // blank bitmap pass the coverage tests.
    // A > 0 quan trọng: pixel trong suốt hoàn toàn là (0,0,0), nếu không đếm sẽ để bitmap trống lọt qua test phủ.
    private static bool IsDark(Color c) => c.A > 0 && c.R < 100 && c.G < 100 && c.B < 100;

    private static bool IsAmber(Color c) => c.R > 200 && c.G > 120 && c.G < 210 && c.B < 80;

    private static bool IsIvory(Color c) => c.R > 200 && c.G > 200 && c.B > 180;

    /// <summary>
    /// Counts pixels matching <paramref name="isInk"/> inside a band and returns the count, the horizontal
    /// span (min..max x) and the longest contiguous run. Đếm pixel khớp isInk trong một dải, trả về số lượng,
    /// khoảng trải ngang (min..max x) và chuỗi liên tiếp dài nhất.
    /// </summary>
    private static (int Count, int Span, int MaxRun) Ink(Bitmap bitmap, int y0, int y1, int x0, int x1,
        Func<Color, bool> isInk)
    {
        int count = 0, maxRun = 0, min = int.MaxValue, max = -1;
        for (int y = y0; y < y1; y++)
        {
            int run = 0;
            for (int x = x0; x < x1; x++)
            {
                if (!isInk(bitmap.GetPixel(x, y))) { run = 0; continue; }
                count++;
                run++;
                maxRun = Math.Max(maxRun, run);
                min = Math.Min(min, x);
                max = Math.Max(max, x);
            }
        }
        return (count, max < 0 ? 0 : max - min + 1, maxRun);
    }

    [Fact]
    public void Expanded_DarkPanelCoversMostOfWindow()
    {
        using Bitmap bitmap = Render(State());
        var (px, py, pw, ph) = FloatingMenuLayout.PanelRect(State());

        int dark = 0, total = 0;
        for (int y = py; y < py + ph; y++)
            for (int x = px; x < px + pw; x++)
            {
                total++;
                if (IsDark(bitmap.GetPixel(x, y))) dark++;
            }

        Assert.True(dark > total * 0.6f,
            $"expected the dark panel to cover > 60% of its rect, got {dark}/{total}");
    }

    [Fact]
    public void Expanded_MarginIsTransparent()
    {
        using Bitmap bitmap = Render(State());

        // Top-left corner of the shadow margin: outside the panel and clear of the offset
        // shadow (which sits down-right of it), so every pixel there must be fully transparent.
        // Góc trái trên của viền shadow: ngoài panel và không chạm shadow lệch, mọi pixel phải trong suốt hẳn.
        for (int y = 0; y < FloatingMenuLayout.ShadowMargin - 1; y++)
            for (int x = 0; x < FloatingMenuLayout.ShadowMargin - 1; x++)
                Assert.True(bitmap.GetPixel(x, y).A == 0,
                    $"shadow-margin pixel ({x},{y}) must be transparent");
    }

    [Fact]
    public void Expanded_HintAndErrorRowsRenderRealText()
    {
        // Regression: TruncateToFit's height rule used to reject every candidate in the 18-px rows, so the
        // hint line and EVERY error message rendered as a lone "…". A blank or ellipsis-only row must fail here.
        // Hồi quy: luật chiều cao của TruncateToFit từng từ chối mọi ứng viên trong row 18 px, khiến dòng hint
        // và MỌI thông báo lỗi chỉ còn dấu "…" đơn lẻ. Row trống hoặc chỉ có ellipsis phải fail ở đây.
        using Bitmap bitmap = Render(State(errorLine:
            "Không kết nối được với core — kiểm tra lại model OCR và khởi động lại pipeline"));

        var (px, py, pw, _) = FloatingMenuLayout.PanelRect(State());
        int rowsBeforeClose = FloatingMenuLayout.Rows(State()).Count - 1; // the close row is last
        int hintTop = py + FloatingMenuLayout.HeaderHeight + rowsBeforeClose * FloatingMenuLayout.RowHeight;
        int errTop = hintTop + FloatingMenuLayout.HintRowHeight;

        // Hint line: dimmed text — count pixels that are painted and not panel-dark.
        // Dòng hint: chữ mờ — đếm pixel đã vẽ và không tối như nền panel.
        var (hintCount, hintSpan, _) = Ink(bitmap, hintTop, hintTop + FloatingMenuLayout.HintRowHeight,
            px, px + pw, c => c.A > 0 && !IsDark(c));
        Assert.True(hintCount > 60 && hintSpan >= 60,
            $"hint line should hold real text, got {hintCount} inked pixels spanning {hintSpan} px (a lone '…' spans ~15)");

        // Error line: the error colour (240,90,90) must cover a wide stretch of the row.
        // Dòng lỗi: màu lỗi (240,90,90) phải phủ một khoảng rộng của row.
        var (errCount, errSpan, _) = Ink(bitmap, errTop, errTop + FloatingMenuLayout.ErrorRowHeight,
            px, px + pw, c => c.A > 0 && c.R > 180 && c.G < 140 && c.B < 140);
        Assert.True(errCount > 150 && errSpan >= 100,
            $"error line should hold the (truncated) message, got {errCount} red pixels spanning {errSpan} px (a lone '…' spans ~15)");
    }

    [Fact]
    public void Collapsed_ChipDrawn_WithBrandMark()
    {
        using Bitmap bitmap = Render(State(collapsed: true));
        var (px, py, pw, ph) = FloatingMenuLayout.PanelRect(State(collapsed: true));
        int cx = px + pw / 2, cy = py + ph / 2;

        int amber = 0, ivory = 0;
        for (int y = cy - 14; y < cy + 14; y++)
            for (int x = cx - 14; x < cx + 14; x++)
            {
                Color pixel = bitmap.GetPixel(x, y);
                if (IsAmber(pixel)) amber++;
                if (IsIvory(pixel)) ivory++;
            }

        Assert.True(amber > 20, $"expected the folded-A brand mark around the chip centre, got {amber} amber pixels");
        Assert.True(ivory > 20, $"expected the folded-A brand mark around the chip centre, got {ivory} ivory pixels");
    }

    [Fact]
    public void Collapsed_MarginIsTransparent()
    {
        using Bitmap bitmap = Render(State(collapsed: true));

        (int X, int Y)[] origins =
        [
            (0, 0),
            (bitmap.Width - FloatingMenuLayout.ShadowMargin, 0),
            (0, bitmap.Height - FloatingMenuLayout.ShadowMargin),
            (bitmap.Width - FloatingMenuLayout.ShadowMargin, bitmap.Height - FloatingMenuLayout.ShadowMargin),
        ];

        foreach ((int originX, int originY) in origins)
            for (int offsetY = 0; offsetY < FloatingMenuLayout.ShadowMargin; offsetY++)
                for (int offsetX = 0; offsetX < FloatingMenuLayout.ShadowMargin; offsetX++)
                    Assert.True(bitmap.GetPixel(originX + offsetX, originY + offsetY).A == 0,
                        $"shadow-margin origin ({originX},{originY}), offset ({offsetX},{offsetY}) must be transparent");
    }

    [Fact]
    public void StatsOpen_DrawsStatsBlock()
    {
        var closed = FloatingMenuLayout.WindowSize(State());
        var open = FloatingMenuLayout.WindowSize(State(statsOpen: true));
        Assert.Equal(closed.Item2 + FloatingMenuLayout.StatsBlockHeight, open.Item2);

        MenuState s = State(statsOpen: true);
        using Bitmap bitmap = Render(s);
        Assert.Equal(open.Item2, bitmap.Height); // the taller state rendered without crashing

        // The stats block must actually contain drawn text, not just add height.
        // Vùng thống kê phải thật sự chứa chữ đã vẽ, không chỉ làm bitmap cao hơn.
        var (px, py, pw, _) = FloatingMenuLayout.PanelRect(s);
        var rows = FloatingMenuLayout.Rows(s);
        int statsIndex = -1;
        for (int i = 0; i < rows.Count; i++)
            if (rows[i].Id == FloatingMenuLayout.RowStats) { statsIndex = i; break; }
        Assert.True(statsIndex >= 0, "stats row must be present in an expanded menu");
        int statsTop = py + FloatingMenuLayout.HeaderHeight + statsIndex * FloatingMenuLayout.RowHeight;
        var (inkCount, _, _) = Ink(bitmap, statsTop, statsTop + FloatingMenuLayout.StatsBlockHeight,
            px, px + pw, c => c.A > 0 && !IsDark(c));
        Assert.True(inkCount > 150, $"stats block should hold five lines of text, got {inkCount} inked pixels");
    }

    [Fact]
    public async Task OffWithoutWallpaper_SkipsStoreAndPreservesLegacyPixels()
    {
        var store = new TestWallpaperStore(_ => SolidPng(Color.Red));
        using var cache = new WallpaperRenderCache(store, NullLogger<WallpaperRenderCache>.Instance);
        AppSettings appearance = AppSettings.Default with
        {
            AppearanceGlassStrength = 100,
            WallpaperBlur = 24,
            AppearanceRevision = 9,
        };

        WallpaperRenderLease? surface = await cache.GetOrCreateAsync(appearance, 320, 494,
            TestContext.Current.CancellationToken);

        Assert.Null(surface);
        Assert.Equal(0, store.OpenCalls);
        using Bitmap legacy = Render(State(collapsed: true));
        using Bitmap actual = Render(State(collapsed: true), appearance: appearance);
        AssertBitmapEqual(legacy, actual);
    }

    [Fact]
    public async Task OffWithWallpaper_StrengthDoesNotChangeSolidBaseBlend()
    {
        using var fx = await WallpaperFixture.CreateAsync();
        using var cache = fx.CreateCache();
        MenuState state = State(collapsed: true);
        var (px, py, _, _) = FloatingMenuLayout.PanelRect(state);
        AppSettings weak = fx.Settings(strength: 0, opacity: 50, revision: 1);
        AppSettings strong = fx.Settings(strength: 100, opacity: 50, revision: 2);

        using WallpaperRenderLease weakSurface = Required(await cache.GetOrCreateAsync(weak, 44, 44,
            TestContext.Current.CancellationToken));
        using Bitmap weakFrame = Render(state, appearance: weak, wallpaper: weakSurface.Bitmap);
        using WallpaperRenderLease strongSurface = Required(await cache.GetOrCreateAsync(strong, 44, 44,
            TestContext.Current.CancellationToken));
        using Bitmap strongFrame = Render(state, appearance: strong, wallpaper: strongSurface.Bitmap);
        Color weakPixel = weakFrame.GetPixel(px + 5, py + 22);
        Color strongPixel = strongFrame.GetPixel(px + 5, py + 22);

        // A 50% red layer over rgba(5,12,14,.86) must be visibly red; Off must ignore strength.
        Assert.True(weakPixel.R > 100 && weakPixel.G < 30 && weakPixel.B < 30,
            $"unexpected Off+wallpaper blend: {weakPixel}");
        Assert.Equal(weakPixel, strongPixel);
    }

    [Theory]
    [InlineData("transparent")]
    [InlineData("frosted")]
    public void GlassWithoutWallpaper_StrengthAdjustsOnlySurfaceAlpha(string glass)
    {
        AppSettings appearance = AppSettings.Default with
        {
            AppearanceGlass = glass,
            AppearanceGlassStrength = 100,
            AppearanceRevision = 3,
        };
        MenuState state = State(collapsed: true);
        var (px, py, _, _) = FloatingMenuLayout.PanelRect(state);
        using Bitmap legacy = Render(state);
        using Bitmap actual = Render(state, appearance: appearance);
        Color before = legacy.GetPixel(px + 2, py + 22);
        Color after = actual.GetPixel(px + 2, py + 22);

        Assert.Equal(222, before.A);
        AssertChannel(111, after.A, 2);
        AssertChannel(before.R, after.R, 2);
        AssertChannel(before.G, after.G, 2);
        AssertChannel(before.B, after.B, 2);
    }

    [Theory]
    [InlineData("off", 8)]
    [InlineData("transparent", 8)]
    [InlineData("frosted", 8)]
    public async Task PreparedBlur_AllGlassModesRequestTheSameConfiguredVariant(string glass, int expectedBlur)
    {
        var store = new TestWallpaperStore(_ => SolidPng(Color.Red));
        using var cache = new WallpaperRenderCache(store, NullLogger<WallpaperRenderCache>.Instance);
        AppSettings appearance = AppSettings.Default with
        {
            AppearanceGlass = glass,
            WallpaperAssetId = Guid.NewGuid().ToString("N"),
            WallpaperBlur = 8,
            WallpaperFit = "stretch",
            WallpaperOpacity = 100,
            WallpaperFade = false,
            AppearanceRevision = 4,
        };

        using WallpaperRenderLease surface = Required(await cache.GetOrCreateAsync(appearance, 20, 20,
            TestContext.Current.CancellationToken));

        Assert.Equal(1, store.OpenCalls);
        Assert.Equal(expectedBlur, store.RequestedBlurs.Single());
    }

    [Theory]
    [InlineData("fill", 0, 255, 0, 0, 0, 255)]
    [InlineData("fit", 255, 0, 0, 255, 255, 0)]
    [InlineData("stretch", 255, 0, 0, 255, 255, 0)]
    public async Task WallpaperFit_MapsCoverContainAndStretchOnChip(
        string fit, int leftR, int leftG, int leftB, int rightR, int rightG, int rightB)
    {
        using var fx = await WallpaperFixture.CreateAsync();
        using var cache = fx.CreateCache();
        MenuState state = State(collapsed: true);
        var (px, py, _, _) = FloatingMenuLayout.PanelRect(state);
        AppSettings appearance = fx.Settings(fit: fit);

        using WallpaperRenderLease surface = Required(await cache.GetOrCreateAsync(appearance, 44, 44,
            TestContext.Current.CancellationToken));
        using Bitmap frame = Render(state, appearance: appearance, wallpaper: surface.Bitmap);

        // Fixture columns are red/lime/blue/yellow at 40:20. Cover on a square scales to 88×44,
        // centre-crops to columns lime/blue; contain is 44×22 with base above/below; stretch is 44×44.
        AssertColor(Color.FromArgb(255, leftR, leftG, leftB), frame.GetPixel(px + 5, py + 22));
        AssertColor(Color.FromArgb(255, rightR, rightG, rightB), frame.GetPixel(px + 38, py + 22));
        if (fit == "fit")
        {
            using Bitmap legacy = Render(state);
            AssertColor(legacy.GetPixel(px + 22, py + 2), frame.GetPixel(px + 22, py + 2));
        }
        if (fit == "stretch")
            AssertColor(Color.FromArgb(255, 255, 0, 0), frame.GetPixel(px + 5, py + 5));
    }

    [Fact]
    public async Task ExpandedFill_UsesPanelContentCropRatherThanWindowBitmap()
    {
        using var fx = await WallpaperFixture.CreateAsync();
        using var cache = fx.CreateCache();
        MenuState state = State();
        var (px, py, pw, ph) = FloatingMenuLayout.PanelRect(state);
        AppSettings appearance = fx.Settings(fit: "fill");

        using WallpaperRenderLease surface = Required(await cache.GetOrCreateAsync(appearance, pw, ph,
            TestContext.Current.CancellationToken));
        using Bitmap frame = Render(state, appearance: appearance, wallpaper: surface.Bitmap);

        // The 320×494 panel covers by height: 988×494 at x=-334, exposing lime then blue.
        AssertColor(Color.FromArgb(255, 0, 255, 0), frame.GetPixel(px + 100, py + 20));
        AssertColor(Color.FromArgb(255, 0, 0, 255), frame.GetPixel(px + 220, py + 20));
    }

    [Fact]
    public async Task WallpaperOpacityAndFade_AreBakedIntoPreparedSurface()
    {
        using var fx = await WallpaperFixture.CreateAsync();
        using var cache = fx.CreateCache();
        AppSettings appearance = fx.Settings(fit: "stretch", opacity: 50, fade: true);

        using WallpaperRenderLease surface = Required(await cache.GetOrCreateAsync(appearance, 100, 20,
            TestContext.Current.CancellationToken));

        // At 100 px, the horizontal fade reaches full opacity at 12% and starts falling at 88%.
        // Pixel centres give fade=.5/12 at x=0/99 and 11.5/12 at x=11/88.
        Assert.Equal(5, surface.Bitmap.GetPixel(0, 10).A);
        Assert.Equal(122, surface.Bitmap.GetPixel(11, 10).A);
        Assert.Equal(128, surface.Bitmap.GetPixel(12, 10).A);
        Assert.Equal(128, surface.Bitmap.GetPixel(50, 10).A);
        Assert.Equal(128, surface.Bitmap.GetPixel(87, 10).A);
        Assert.Equal(122, surface.Bitmap.GetPixel(88, 10).A);
        Assert.Equal(5, surface.Bitmap.GetPixel(99, 10).A);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wallpaper_NeverEscapesRoundedPanelOrChip(bool collapsed)
    {
        using var fx = await WallpaperFixture.CreateAsync();
        using var cache = fx.CreateCache();
        MenuState state = State(collapsed: collapsed);
        var (px, py, pw, ph) = FloatingMenuLayout.PanelRect(state);
        AppSettings appearance = fx.Settings(fit: "stretch");
        using WallpaperRenderLease surface = Required(await cache.GetOrCreateAsync(appearance, pw, ph,
            TestContext.Current.CancellationToken));
        using Bitmap frame = Render(state, appearance: appearance, wallpaper: surface.Bitmap);

        Assert.Equal(0, frame.GetPixel(0, 0).A);
        Assert.Equal(0, frame.GetPixel(px, py).A); // rounded top-left arc, outside the clip
        Assert.Equal(0, frame.GetPixel(0, py + ph / 2).A); // shadow/window margin
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrightWallpaper_KeepsNativeDarkPaletteAndLightControls(bool collapsed)
    {
        using var fx = await WallpaperFixture.CreateAsync();
        using var cache = fx.CreateCache();
        MenuState state = State(collapsed: collapsed);
        var (_, _, pw, ph) = FloatingMenuLayout.PanelRect(state);
        AppSettings appearance = fx.Settings(fit: "stretch", opacity: 25);
        using WallpaperRenderLease surface = Required(await cache.GetOrCreateAsync(appearance, pw, ph,
            TestContext.Current.CancellationToken));
        using Bitmap frame = Render(state, appearance: appearance, wallpaper: surface.Bitmap);

        // WebView Light/Dark/System is deliberately absent from AppSettings/native input. A bright
        // wallpaper must not recolour the native ivory result/menu text or amber/ivory brand mark.
        int ivory = 0;
        foreach (Color pixel in Pixels(frame))
            if (IsIvory(pixel)) ivory++;
        Assert.True(ivory > 20, $"native high-contrast ivory controls disappeared: {ivory}");
    }

    [Fact]
    public async Task MissingWallpaper_FallsBackToLegacyAndLogsOncePerRevision()
    {
        using var fx = await WallpaperFixture.CreateAsync(importFixture: false);
        var log = new RecordingLogger<WallpaperRenderCache>();
        using var cache = new WallpaperRenderCache(fx.Store, log);
        AppSettings appearance = fx.Settings(revision: 7);

        WallpaperRenderLease? first = await cache.GetOrCreateAsync(appearance, 44, 44,
            TestContext.Current.CancellationToken);
        WallpaperRenderLease? second = await cache.GetOrCreateAsync(appearance, 320, 494,
            TestContext.Current.CancellationToken);

        Assert.Null(first);
        Assert.Null(second);
        Assert.Single(log.Warnings);
        using Bitmap legacy = Render(State(collapsed: true));
        using Bitmap fallback = Render(State(collapsed: true), appearance: appearance);
        AssertBitmapEqual(legacy, fallback);
    }

    [Fact]
    public async Task CorruptWallpaper_FallsBackDisposesStreamAndLogsOnce()
    {
        var stream = new TrackedMemoryStream([1, 2, 3, 4]);
        var store = new TestWallpaperStore(_ => stream);
        var log = new RecordingLogger<WallpaperRenderCache>();
        using var cache = new WallpaperRenderCache(store, log);
        AppSettings appearance = AppSettings.Default with
        {
            WallpaperAssetId = Guid.NewGuid().ToString("N"),
            WallpaperFit = "stretch",
            WallpaperOpacity = 100,
            WallpaperFade = false,
            AppearanceRevision = 8,
        };

        Assert.Null(await cache.GetOrCreateAsync(appearance, 44, 44,
            TestContext.Current.CancellationToken));
        Assert.Null(await cache.GetOrCreateAsync(appearance, 44, 44,
            TestContext.Current.CancellationToken));
        Assert.True(stream.Disposed);
        Assert.Equal(1, store.OpenCalls);
        Assert.Single(log.Warnings);
    }

    [Fact]
    public async Task Cache_RevisionResizeFailureAndDispose_ReleaseOwnedSurfacesAndStreams()
    {
        var store = new TestWallpaperStore(_ => SolidPng(Color.Red));
        using var cache = new WallpaperRenderCache(store, NullLogger<WallpaperRenderCache>.Instance);
        AppSettings first = AppSettings.Default with
        {
            WallpaperAssetId = Guid.NewGuid().ToString("N"),
            WallpaperFit = "stretch",
            WallpaperOpacity = 100,
            WallpaperFade = false,
            AppearanceRevision = 1,
        };

        WallpaperRenderLease one = Required(await cache.GetOrCreateAsync(first, 44, 44,
            TestContext.Current.CancellationToken));
        Bitmap oneImage = one.Bitmap;
        using (WallpaperRenderLease? same = await cache.GetOrCreateAsync(first, 44, 44,
            TestContext.Current.CancellationToken))
        {
            Assert.Same(oneImage, same!.Bitmap);
        }
        Assert.Equal(1, store.OpenCalls);

        WallpaperRenderLease two = Required(await cache.GetOrCreateAsync(first with { AppearanceRevision = 2 }, 44, 44,
            TestContext.Current.CancellationToken));
        Bitmap twoImage = two.Bitmap;
        Assert.Equal(255, oneImage.GetPixel(0, 0).A); // retired, but the draw lease is still open
        Assert.Equal(2, store.OpenCalls);
        one.Dispose();
        AssertDisposed(oneImage);

        WallpaperRenderLease three = Required(await cache.GetOrCreateAsync(first with { AppearanceRevision = 2 }, 320, 100,
            TestContext.Current.CancellationToken));
        Bitmap threeImage = three.Bitmap;
        Assert.Equal(255, twoImage.GetPixel(0, 0).A);
        Assert.Equal(3, store.OpenCalls);
        two.Dispose();
        AssertDisposed(twoImage);

        store.Failure = new FileNotFoundException("missing");
        Assert.Null(await cache.GetOrCreateAsync(first with { AppearanceRevision = 3 }, 320, 100,
            TestContext.Current.CancellationToken));
        Assert.Equal(255, threeImage.GetPixel(0, 0).A);
        three.Dispose();
        AssertDisposed(threeImage);

        store.Failure = null;
        WallpaperRenderLease four = Required(await cache.GetOrCreateAsync(first with { AppearanceRevision = 4 }, 20, 20,
            TestContext.Current.CancellationToken));
        Bitmap fourImage = four.Bitmap;
        cache.Dispose();
        Assert.Equal(255, fourImage.GetPixel(0, 0).A);
        four.Dispose();
        AssertDisposed(fourImage);
        cache.Dispose(); // idempotent
        Assert.All(store.Streams, stream => Assert.True(stream.Disposed));
    }

    [Fact]
    public async Task ReadyHitDuringSizeReplacement_InvalidatesOlderInflightWork()
    {
        var store = new SizeSequenceWallpaperStore();
        using var cache = new WallpaperRenderCache(store, NullLogger<WallpaperRenderCache>.Instance);
        AppSettings appearance = AppSettings.Default with
        {
            WallpaperAssetId = Guid.NewGuid().ToString("N"),
            WallpaperFit = "stretch",
            WallpaperOpacity = 100,
            WallpaperFade = false,
            AppearanceRevision = 1,
        };

        using WallpaperRenderLease firstA = Required(await cache.GetOrCreateAsync(appearance, 20, 20,
            TestContext.Current.CancellationToken));
        Task<WallpaperRenderLease?> pendingB = cache.GetOrCreateAsync(appearance, 40, 40,
            TestContext.Current.CancellationToken);
        await store.SecondOpened.WaitAsync(TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);

        // A→B→A: the ready A intent is newer than B and must invalidate B without reopening A.
        using WallpaperRenderLease readyA = Required(await cache.GetOrCreateAsync(appearance, 20, 20,
            TestContext.Current.CancellationToken));
        Assert.Same(firstA.Bitmap, readyA.Bitmap);
        store.ReleaseSecond();
        Assert.Null(await pendingB.WaitAsync(TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken));

        Assert.True(cache.IsReady(appearance, 20, 20));
        using WallpaperRenderLease redrawA = Required(await cache.GetOrCreateAsync(appearance, 20, 20,
            TestContext.Current.CancellationToken));
        Assert.Equal(255, redrawA.Bitmap.GetPixel(0, 0).R);
        Assert.Equal(0, redrawA.Bitmap.GetPixel(0, 0).B);
        Assert.Equal(2, store.OpenCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrawSurface_RemainsValidUntilDrawLeaseReleased(bool failReplacement)
    {
        var store = new TestWallpaperStore(_ => SolidPng(Color.Blue));
        using var cache = new WallpaperRenderCache(store, NullLogger<WallpaperRenderCache>.Instance);
        AppSettings appearance = AppSettings.Default with
        {
            WallpaperAssetId = Guid.NewGuid().ToString("N"),
            WallpaperFit = "stretch",
            WallpaperOpacity = 100,
            WallpaperFade = false,
            AppearanceRevision = 1,
        };
        using WallpaperRenderLease drawing = Required(await cache.GetOrCreateAsync(appearance, 20, 20,
            TestContext.Current.CancellationToken));
        Bitmap drawingImage = drawing.Bitmap;
        if (failReplacement) store.Failure = new InvalidDataException("corrupt replacement");

        WallpaperRenderLease? replacement = await cache.GetOrCreateAsync(
            appearance with { AppearanceRevision = 2 }, 20, 20, TestContext.Current.CancellationToken);
        replacement?.Dispose();

        // Replacement/failure retires the entry, but GDI disposal waits for this draw lease.
        Assert.Equal(255, drawingImage.GetPixel(0, 0).A);
        drawing.Dispose();
        AssertDisposed(drawingImage);
    }

    [Fact]
    public void AppearanceMaterial_PreservesLayoutAndHitTestGeometry()
    {
        MenuState state = State();
        AppSettings appearance = AppSettings.Default with
        {
            AppearanceGlass = "transparent",
            AppearanceGlassStrength = 60,
            AppearanceRevision = 11,
        };
        var expectedSize = FloatingMenuLayout.WindowSize(state);
        var expectedRect = FloatingMenuLayout.PanelRect(state);
        var expectedHit = FloatingMenuLayout.HitTest(168, 66, state);

        using Bitmap frame = Render(state, appearance: appearance);

        Assert.Equal(expectedSize, (frame.Width, frame.Height));
        Assert.Equal(expectedRect, FloatingMenuLayout.PanelRect(state));
        Assert.Equal(new MenuHit(FloatingMenuLayout.RowRuntime, MenuZone.Primary), expectedHit);
        Assert.Equal(expectedHit, FloatingMenuLayout.HitTest(168, 66, state));
        Assert.Null(FloatingMenuLayout.HitTest(0, 0, state));
    }

    private static WallpaperRenderLease Required(WallpaperRenderLease? surface) =>
        surface ?? throw new InvalidOperationException("Expected a decoded native wallpaper surface lease.");

    private static void AssertColor(Color expected, Color actual, int tolerance = 3)
    {
        Assert.True(Math.Abs(expected.A - actual.A) <= tolerance, $"alpha: expected {expected}, got {actual}");
        Assert.True(Math.Abs(expected.R - actual.R) <= tolerance, $"red: expected {expected}, got {actual}");
        Assert.True(Math.Abs(expected.G - actual.G) <= tolerance, $"green: expected {expected}, got {actual}");
        Assert.True(Math.Abs(expected.B - actual.B) <= tolerance, $"blue: expected {expected}, got {actual}");
    }

    private static void AssertChannel(int expected, int actual, int tolerance) =>
        Assert.True(Math.Abs(expected - actual) <= tolerance,
            $"expected channel {expected} ±{tolerance}, got {actual}");

    private static void AssertBitmapEqual(Bitmap expected, Bitmap actual)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        for (int y = 0; y < expected.Height; y++)
            for (int x = 0; x < expected.Width; x++)
                Assert.Equal(expected.GetPixel(x, y), actual.GetPixel(x, y));
    }

    private static void AssertDisposed(Bitmap bitmap)
    {
        Exception? error = Record.Exception(() => bitmap.GetPixel(0, 0));
        Assert.True(error is ObjectDisposedException or ArgumentException,
            $"expected an inaccessible disposed GDI+ bitmap, got {error}");
    }

    private static IEnumerable<Color> Pixels(Bitmap bitmap)
    {
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
                yield return bitmap.GetPixel(x, y);
    }

    private static TrackedMemoryStream SolidPng(Color color)
    {
        using var bitmap = new Bitmap(8, 4, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bitmap)) g.Clear(color);
        var stream = new TrackedMemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        stream.Position = 0;
        return stream;
    }

    private sealed class TestWallpaperStore : IWallpaperStore
    {
        private readonly Func<int, Stream> _open;

        public TestWallpaperStore(Func<int, Stream> open) => _open = open;

        public Exception? Failure { get; set; }
        public int OpenCalls { get; private set; }
        public List<int> RequestedBlurs { get; } = [];
        public List<TrackedMemoryStream> Streams { get; } = [];

        public Task<Stream> OpenReadAsync(string assetId, int blur, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OpenCalls++;
            RequestedBlurs.Add(blur);
            if (Failure is not null) throw Failure;
            Stream stream = _open(blur);
            if (stream is TrackedMemoryStream tracked) Streams.Add(tracked);
            return Task.FromResult(stream);
        }

        public Task<WallpaperAssetInfo> ImportAsync(Stream input, string fileName,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(string assetId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class SizeSequenceWallpaperStore : IWallpaperStore
    {
        private readonly TaskCompletionSource<Stream> _secondRelease =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondOpened =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _openCalls;

        public Task SecondOpened => _secondOpened.Task;
        public int OpenCalls => _openCalls;

        public Task<Stream> OpenReadAsync(string assetId, int blur, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref _openCalls);
            if (call == 1) return Task.FromResult<Stream>(SolidPng(Color.Red));
            if (call == 2)
            {
                _secondOpened.TrySetResult();
                return _secondRelease.Task;
            }
            return Task.FromResult<Stream>(SolidPng(Color.Red));
        }

        public void ReleaseSecond() => _secondRelease.TrySetResult(SolidPng(Color.Blue));

        public Task<WallpaperAssetInfo> ImportAsync(Stream input, string fileName,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(string assetId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class TrackedMemoryStream : MemoryStream
    {
        public TrackedMemoryStream() { }
        public TrackedMemoryStream(byte[] bytes) : base(bytes) { }
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class WallpaperFixture : IDisposable
    {
        private readonly string _dir;

        private WallpaperFixture(string dir, AppWallpaperStore store, string assetId)
        {
            _dir = dir;
            Store = store;
            AssetId = assetId;
        }

        public AppWallpaperStore Store { get; }
        public string AssetId { get; }

        public static async Task<WallpaperFixture> CreateAsync(bool importFixture = true)
        {
            string dir = Path.Combine(Path.GetTempPath(), "retran-native-menu-material",
                Guid.NewGuid().ToString("N"));
            var store = new AppWallpaperStore(dir);
            string assetId = Guid.NewGuid().ToString("N");
            if (importFixture)
            {
                using var bitmap = new Bitmap(40, 20, PixelFormat.Format32bppArgb);
                Color[] columns =
                [
                    Color.FromArgb(255, 255, 0, 0),
                    Color.FromArgb(255, 0, 255, 0),
                    Color.FromArgb(255, 0, 0, 255),
                    Color.FromArgb(255, 255, 255, 0),
                ];
                for (int y = 0; y < 20; y++)
                    for (int x = 0; x < 40; x++) bitmap.SetPixel(x, y, columns[x / 10]);
                using var png = new MemoryStream();
                bitmap.Save(png, ImageFormat.Png);
                png.Position = 0;
                WallpaperAssetInfo asset = await store.ImportAsync(png, "columns.png",
                    TestContext.Current.CancellationToken);
                assetId = asset.Id;
            }
            return new WallpaperFixture(dir, store, assetId);
        }

        public WallpaperRenderCache CreateCache() =>
            new(Store, NullLogger<WallpaperRenderCache>.Instance);

        public AppSettings Settings(string glass = "off", int strength = 60,
            string fit = "stretch", int opacity = 100, int blur = 0,
            bool fade = false, int revision = 1) => AppSettings.Default with
        {
            AppearanceGlass = glass,
            AppearanceGlassStrength = strength,
            WallpaperAssetId = AssetId,
            WallpaperFit = fit,
            WallpaperOpacity = opacity,
            WallpaperBlur = blur,
            WallpaperFade = fade,
            AppearanceRevision = revision,
        };

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort temp cleanup */ }
        }
    }
}
