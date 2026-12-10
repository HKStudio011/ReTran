namespace ReTran.Core.Serve;

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ReTran.Core.Capture;
using Frame = ReTran.Core.Capture.Frame;

/// <summary>
/// GDI+ implementation of <see cref="IFrameAnnotator"/>: downscales (max 1280 wide, never
/// upscale) by wrapping the captured BGRA buffer in place (pinned, no pixel copy), draws optional
/// teal corner ticks around each source box plus a dark pill holding the translated text (font size
/// scales with the box height), encodes JPEG quality 70.
/// Bản hiện GDI+ của <see cref="IFrameAnnotator"/>: thu nhỏ (tối đa 1280 rộng, không phóng to)
/// bằng cách quấn buffer BGRA đã chụp tại chỗ (pin trong chỗ, không sao chép pixel), vẽ tick
/// teal 4 góc tùy chọn quanh mỗi box gốc kèm nền pill tối chứa bản dịch (cỡ chữ scale theo chiều cao
/// box), mã hoá JPEG quality 70.
/// </summary>
/// <remarks>
/// Thread-safe; geometry is stateless and one bounded prepared-wallpaper cache is shared across
/// sequential sessions. An toàn luồng; geometry không trạng thái và một cache wallpaper đã chuẩn bị
/// có giới hạn được dùng qua các session tuần tự.
/// </remarks>
public sealed class FrameAnnotator : IFrameAnnotator
{
    /// <summary>Maximum output width; frames wider are downscaled keeping the aspect ratio. Chiều rộng tối đa; khung rộng hơn bị thu nhỏ giữ tỉ lệ.</summary>
    private const int MaxWidth = 1280;

    private readonly CoreWallpaperCache _wallpaperCache = new();

    /// <summary>JPEG quality (spec: 70). Chất lượng JPEG (spec: 70).</summary>
    private const long JpegQuality = 70;

    /// <inheritdoc/>
    /// <remarks>
    /// The caller keeps frame ownership and must not dispose it (mutate <c>Pixels</c>) before
    /// this returns: the source Bitmap reads the pinned array until the downscaled image and
    /// JPEG are done. Bytes of <paramref name="frame"/> are never copied.
    /// Người gọi giữ quyền sở hữu khung và không được dispose (thay <c>Pixels</c>) trước khi
    /// hàm trả về: Bitmap nguồn đọc mảng pin trực tiếp cho tới khi ảnh thu nhỏ và JPEG hoàn
    /// tất. Byte của <paramref name="frame"/> không bao giờ bị sao chép.
    /// </remarks>
    public AnnotatedFrame Annotate(Frame frame, AnnotSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(frame);

        float scale = Math.Min(1f, MaxWidth / (float)frame.Width);
        int outW = Math.Max(1, (int)Math.Round(frame.Width * scale));
        int outH = Math.Max(1, (int)Math.Round(frame.Height * scale));
        OverlayAppearance? appearance = snapshot?.Appearance;
        using CoreWallpaperSurfaceLease? wallpaper = appearance is null
            ? null
            : _wallpaperCache.Acquire(appearance, outW, outH);
        if (appearance is null) _wallpaperCache.Clear();

        // Pin the BGRA array and wrap it — GDI+ reads it in place while DrawImage downscales;
        // the pin must outlive the source Bitmap (freed before the pin in the using order).
        // Pin mảng BGRA và quấn lại — GDI+ đọc tại chỗ khi DrawImage thu nhỏ; pin phải sống
        // lâu hơn Bitmap nguồn (được giải phóng trước pin theo thứ tự using).
        GCHandle pin = GCHandle.Alloc(frame.Pixels, GCHandleType.Pinned);
        try
        {
            using var source = new Bitmap(frame.Width, frame.Height, frame.Stride,
                PixelFormat.Format32bppArgb, pin.AddrOfPinnedObject());
            using var dest = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(dest))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(source, 0, 0, outW, outH);
                g.CompositingMode = CompositingMode.SourceOver;
                if (snapshot is not null)
                    DrawBoxes(g, snapshot, scale, outW, outH, wallpaper?.Bitmap);
            }

            using var stream = new MemoryStream();
            dest.Save(stream, JpegEncoder(), JpegParameters());
            return new AnnotatedFrame(stream.ToArray(), outW, outH);
        }
        finally
        {
            pin.Free();
        }
    }

    /// <summary>
    /// Draws every box with unchanged font-fit/pill-grow geometry. Legacy Off draws ticks before the
    /// base pill; material mode renders base pill, spatial wallpaper, border/ticks, then text.
    /// Vẽ mọi box với geometry font-fit/pill-grow không đổi. Off legacy vẽ tick trước nền pill;
    /// material render nền pill, wallpaper theo không gian, viền/tick rồi text.
    /// </summary>
    internal static void DrawBoxes(Graphics g, AnnotSnapshot snapshot, float scale, int outW,
        int outH, Bitmap? wallpaper)
    {
        OverlayAppearance? appearance = snapshot.Appearance;
        bool material = wallpaper is not null || appearance?.Glass is ("transparent" or "frosted");
        float ui = BoxAnnotationStyle.DecorationScale(outW);
        using var tickPen = new Pen(BoxAnnotationStyle.TickColor, MathF.Max(1f, 1.6f * ui))
        {
            StartCap = LineCap.Square,
            EndCap = LineCap.Square,
        };
        using var pillBrush = new SolidBrush(ResultPillFill(appearance, material));
        using var pillPen = new Pen(BoxAnnotationStyle.PillBorder, MathF.Max(1f, ui));
        using var textBrush = new SolidBrush(BoxAnnotationStyle.TextColor);
        using var format = BoxAnnotationStyle.CreateTextFormat();
        using var pillPath = new GraphicsPath();
        var contentRect = new RectangleF(0f, 0f, outW, outH);

        foreach (AnnotBox box in snapshot.Boxes)
        {
            float x = (float)(box.X * snapshot.FrameWidth) * scale;
            float y = (float)(box.Y * snapshot.FrameHeight) * scale;
            float w = (float)(box.W * snapshot.FrameWidth) * scale;
            float h = (float)(box.H * snapshot.FrameHeight) * scale;
            if (w < 1f || h < 1f) continue;

            var rect = new RectangleF(x, y, w, h);
            string label = string.IsNullOrEmpty(box.Translated) ? box.Text : box.Translated;
            bool hasText = !string.IsNullOrWhiteSpace(label);
            RectangleF inner = BoxAnnotationStyle.InnerRect(rect);
            float innerW = inner.Width, innerH = inner.Height;
            bool canDrawPill = hasText && innerW >= 2f && innerH >= 2f;

            // No-pill material branches retain legacy decorations; normal material pills draw ticks
            // once after the border. Nhánh material không pill giữ decoration legacy; pill material
            // thường chỉ vẽ tick một lần sau viền.
            if (snapshot.CornerTicks && (!material || !canDrawPill))
                BoxAnnotationStyle.DrawTicks(g, tickPen, rect, MathF.Max(3f, 7f * ui));

            if (!hasText) continue;
            if (innerW < 2f || innerH < 2f) continue;

            BoxAnnotationStyle.TextFit fit = BoxAnnotationStyle.Fit(
                g, label, innerW, innerH, h, format);
            SizeF block = fit.Block;

            float padX = BoxAnnotationStyle.PadX(fit.Size);
            float padY = BoxAnnotationStyle.PadY(fit.Size);

            // Grow the pill below the box when the text cannot fit at the floor size; truncate only
            // when even a full-viewport pill would not fit (spec 2026-11-13).
            // Nở pill xuống dưới box khi chữ không vừa ở cỡ sàn; chỉ cắt khi pill tràn cả viewport
            // vẫn không đủ chỗ (spec 2026-11-13).
            float need = block.Height + 2f * padY;
            if (need > outH)
            {
                int maxLines = Math.Max(1, (int)MathF.Floor(
                    (outH - 2f * padY) / BoxAnnotationStyle.GetFont(fit.Size).GetHeight(g)));
                label = BoxAnnotationStyle.TruncateToFit(g, label, fit.Size, innerW, outH, format, maxLines);
                block = BoxAnnotationStyle.MeasureBlock(g, label, fit.Size, innerW, format);
            }
            float pillW = innerW;
            float pillH = MathF.Max(innerH, block.Height + 2f * padY); // tiny-box fallback may overflow
            float pillX = Math.Clamp(inner.X, 0f, MathF.Max(0f, outW - pillW));
            float pillY = Math.Clamp(inner.Y, 0f, MathF.Max(0f, outH - pillH));

            BoxAnnotationStyle.BuildRoundedRect(
                pillPath, new RectangleF(pillX, pillY, pillW, pillH), 3f * ui);
            g.FillPath(pillBrush, pillPath);
            if (material) DrawWallpaper(g, pillPath, wallpaper, contentRect);
            g.DrawPath(pillPen, pillPath);
            if (material && snapshot.CornerTicks)
                BoxAnnotationStyle.DrawTicks(g, tickPen, rect, MathF.Max(3f, 7f * ui));
            g.DrawString(label, BoxAnnotationStyle.GetFont(fit.Size), textBrush,
                new RectangleF(pillX + padX, pillY + padY,
                    MathF.Max(1f, pillW - 2f * padX + 1f),
                    MathF.Max(1f, pillH - 2f * padY + 1f)),
                format);
        }
    }

    // Off keeps the legacy solid fill; Transparent/Frosted only reduce base alpha by strength.
    // Off giữ nền solid legacy; Transparent/Frosted chỉ giảm alpha nền theo strength.
    private static Color ResultPillFill(OverlayAppearance? appearance, bool material)
    {
        if (!material || appearance?.Glass is not ("transparent" or "frosted"))
            return BoxAnnotationStyle.PillFill;
        float factor = 1f - appearance.Strength * 0.005f;
        Color baseFill = BoxAnnotationStyle.PillFill;
        return Color.FromArgb((byte)(baseFill.A * factor), baseFill.R, baseFill.G, baseFill.B);
    }

    // The prepared surface spans the full output content rect. Every final rounded pill clips this
    // same spatial layer, so there is no independent origin, per-pill bitmap or scene/text blur.
    // Surface đã chuẩn bị phủ content rect output. Mỗi pill bo góc cuối clip cùng layer không gian,
    // nên không có origin riêng, bitmap theo pill hay blur scene/text.
    private static void DrawWallpaper(
        Graphics g, GraphicsPath pillPath, Bitmap? wallpaper, RectangleF contentRect)
    {
        if (wallpaper is null) return;
        GraphicsState state = g.Save();
        try
        {
            g.SetClip(pillPath, CombineMode.Replace);
            g.CompositingMode = CompositingMode.SourceOver;
            g.DrawImage(wallpaper, contentRect,
                new RectangleF(0f, 0f, wallpaper.Width, wallpaper.Height), GraphicsUnit.Pixel);
        }
        finally
        {
            g.Restore(state);
        }
    }

    /// <summary>JPEG codec (first match). Codec JPEG (match đầu tiên).</summary>
    private static ImageCodecInfo JpegEncoder() =>
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    /// <summary>Encoder parameters carrying the quality. Tham số encoder chứa quality.</summary>
    private static EncoderParameters JpegParameters()
    {
        var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(Encoder.Quality, JpegQuality);
        return parameters;
    }
}

// Core owns one published surface plus at most one replacement/retired leased surface. Preparation is
// serialized: same-key callers wait for and reuse the ready entry, while a different key retires it.
// Core sở hữu một surface đã publish cùng tối đa một replacement/surface cũ còn lease. Preparation được
// tuần tự: caller cùng key chờ và dùng lại entry ready, còn key khác retire entry đó.
internal sealed class CoreWallpaperCache : IDisposable
{
    private const float FadeStartPercent = 12f;
    private const float FadeEndPercent = 88f;

    private readonly Func<CoreWallpaperAsset, string, int, bool, int, int, Bitmap> _prepareSurface;
    private readonly object _sync = new();
    private SurfaceKey? _readyKey;
    private SurfaceKey? _failedKey;
    private SurfaceKey? _intentKey;
    private InflightPreparation? _inflight;
    private CoreWallpaperSurfaceEntry? _surface;
    private int _requestGeneration;
    private int _surfaceCount;
    private bool _disposed;

    internal CoreWallpaperCache() : this(PrepareSurface) { }

    internal CoreWallpaperCache(
        Func<CoreWallpaperAsset, string, int, bool, int, int, Bitmap> prepareSurface)
    {
        _prepareSurface = prepareSurface ?? throw new ArgumentNullException(nameof(prepareSurface));
    }

    internal CoreWallpaperSurfaceLease? Acquire(
        OverlayAppearance appearance, int contentWidth, int contentHeight)
    {
        ArgumentNullException.ThrowIfNull(appearance);
        if (contentWidth <= 0) throw new ArgumentOutOfRangeException(nameof(contentWidth));
        if (contentHeight <= 0) throw new ArgumentOutOfRangeException(nameof(contentHeight));
        if (!appearance.HasWallpaper || appearance.PreparedWallpaper is not { } asset)
        {
            Clear();
            return null;
        }

        var key = new SurfaceKey(appearance.Revision, contentWidth, contentHeight,
            appearance.Glass, appearance.Glass == "frosted" ? appearance.Blur : 0);
        int generation;
        lock (_sync)
        {
            ThrowIfDisposed();
            generation = BeginIntentLocked(key);
            while (true)
            {
                if (generation != _requestGeneration) return null;
                if (_readyKey == key) return LeaseReadyLocked();
                if (_failedKey == key) return null;

                if (_inflight is not null)
                {
                    // A newer key supersedes the active preparation and takes a base-only frame
                    // instead of waiting behind stale work. Same-key callers join the active load.
                    // Key mới thay thế preparation đang chạy và nhận frame base-only thay vì chờ
                    // công việc cũ. Caller cùng key vẫn chờ để chia sẻ load đang chạy.
                    if (_inflight.Generation != generation) return null;
                    Monitor.Wait(_sync);
                    ThrowIfDisposed();
                    continue;
                }

                // A ready entry and a retired entry still leased by another annotate pass occupy both
                // slots. No new bitmap is prepared until a slot is released.
                // Entry ready và entry cũ còn lease chiếm cả hai slot. Không prepare bitmap mới tới
                // khi một slot được giải phóng.
                if (_surfaceCount >= 2)
                {
                    Monitor.Wait(_sync);
                    ThrowIfDisposed();
                    continue;
                }

                _inflight = new InflightPreparation(key, generation);
                break;
            }
        }

        // GDI preparation runs outside the intent lock so a newer key can invalidate it. Only the
        // generation captured above may publish; stale pixels are disposed before waiters resume.
        // Preparation GDI chạy ngoài intent lock để key mới có thể vô hiệu hóa. Chỉ generation đã
        // capture được publish; pixel cũ bị dispose trước khi waiter tiếp tục.
        Bitmap bitmap;
        try
        {
            bitmap = _prepareSurface(asset, appearance.Fit, appearance.Opacity,
                appearance.Fade, contentWidth, contentHeight);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or OutOfMemoryException)
        {
            FailPreparation(key, generation);
            return null;
        }
        catch
        {
            AbandonPreparation(generation);
            throw;
        }

        return PublishPreparation(key, generation, bitmap);
    }

    private int BeginIntentLocked(SurfaceKey key)
    {
        if (_intentKey == key) return _requestGeneration;
        _intentKey = key;
        _requestGeneration++;
        _readyKey = null;
        _failedKey = null;
        CoreWallpaperSurfaceEntry? previous = _surface;
        _surface = null;
        previous?.Retire();
        Monitor.PulseAll(_sync);
        return _requestGeneration;
    }

    private CoreWallpaperSurfaceLease? PublishPreparation(
        SurfaceKey key, int generation, Bitmap bitmap)
    {
        lock (_sync)
        {
            if (_disposed || generation != _requestGeneration)
            {
                bitmap.Dispose();
                if (_inflight?.Generation == generation) _inflight = null;
                Monitor.PulseAll(_sync);
                return null;
            }

            var replacement = new CoreWallpaperSurfaceEntry(bitmap, OnSurfaceDisposed);
            _surfaceCount++;
            CoreWallpaperSurfaceEntry? previous = _surface;
            _surface = replacement;
            _readyKey = key;
            _failedKey = null;
            if (_inflight?.Generation == generation) _inflight = null;
            var result = new CoreWallpaperSurfaceLease(replacement);
            previous?.Retire();
            Monitor.PulseAll(_sync);
            return result;
        }
    }

    private void FailPreparation(SurfaceKey key, int generation)
    {
        lock (_sync)
        {
            if (_inflight?.Generation == generation) _inflight = null;
            if (generation == _requestGeneration)
            {
                // Failure is a base-only ready state for this intent. The old key was retired when
                // the intent changed and can never be revived by a later failed completion.
                // Failure là trạng thái base-only ready của intent này. Key cũ đã bị retire khi intent
                // đổi và completion lỗi không thể khôi phục nó.
                _failedKey = key;
                _readyKey = null;
                CoreWallpaperSurfaceEntry? previous = _surface;
                _surface = null;
                previous?.Retire();
            }
            Monitor.PulseAll(_sync);
        }
    }

    private void AbandonPreparation(int generation)
    {
        lock (_sync)
        {
            if (_inflight?.Generation == generation) _inflight = null;
            Monitor.PulseAll(_sync);
        }
    }

    internal void Clear()
    {
        lock (_sync)
        {
            _intentKey = null;
            _requestGeneration++;
            _readyKey = null;
            _failedKey = null;
            CoreWallpaperSurfaceEntry? previous = _surface;
            _surface = null;
            previous?.Retire();
            Monitor.PulseAll(_sync);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            Clear();
            Monitor.PulseAll(_sync);
        }
    }

    private CoreWallpaperSurfaceLease? LeaseReadyLocked() =>
        _surface is null ? null : new CoreWallpaperSurfaceLease(_surface);

    private void OnSurfaceDisposed(CoreWallpaperSurfaceEntry entry)
    {
        lock (_sync)
        {
            _surfaceCount--;
            Monitor.PulseAll(_sync);
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(CoreWallpaperCache));
    }

    internal static Bitmap PrepareSurface(
        CoreWallpaperAsset asset, string fit, int opacity, bool fade, int width, int height)
    {
        GCHandle pin = GCHandle.Alloc(asset.Pixels, GCHandleType.Pinned);
        try
        {
            using var source = new Bitmap(asset.Width, asset.Height, asset.Width * 4,
                PixelFormat.Format32bppArgb, pin.AddrOfPinnedObject());
            var surface = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            try
            {
                RectangleF destination = WallpaperDestination(
                    source.Width, source.Height, width, height, fit);
                using (Graphics g = Graphics.FromImage(surface))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.Clear(Color.Transparent);
                    PointF[] destinationPoints =
                    [
                        new(destination.X, destination.Y),
                        new(destination.Right, destination.Y),
                        new(destination.X, destination.Bottom),
                    ];
                    using var attributes = new ImageAttributes();
                    attributes.SetWrapMode(WrapMode.TileFlipXY);
                    g.DrawImage(source, destinationPoints,
                        new RectangleF(0f, 0f, source.Width, source.Height), GraphicsUnit.Pixel, attributes);
                }
                ApplyOpacityAndFade(surface, opacity, fade);
                return surface;
            }
            catch
            {
                surface.Dispose();
                throw;
            }
        }
        finally
        {
            pin.Free();
        }
    }

    private static RectangleF WallpaperDestination(
        int sourceWidth, int sourceHeight, int width, int height, string fit)
    {
        if (fit == "stretch") return new RectangleF(0f, 0f, width, height);
        float scale = fit == "fit"
            ? MathF.Min(width / (float)sourceWidth, height / (float)sourceHeight)
            : MathF.Max(width / (float)sourceWidth, height / (float)sourceHeight);
        float scaledWidth = sourceWidth * scale;
        float scaledHeight = sourceHeight * scale;
        return new RectangleF(
            (width - scaledWidth) / 2f,
            (height - scaledHeight) / 2f,
            scaledWidth,
            scaledHeight);
    }

    private static void ApplyOpacityAndFade(Bitmap surface, int opacity, bool fade)
    {
        var rect = new Rectangle(0, 0, surface.Width, surface.Height);
        BitmapData data = surface.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            byte[] pixels = new byte[checked(stride * surface.Height)];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            float opacityFactor = opacity / 100f;
            for (int y = 0; y < surface.Height; y++)
            {
                int row = y * stride;
                for (int x = 0; x < surface.Width; x++)
                {
                    int alphaIndex = row + x * 4 + 3;
                    byte alpha = pixels[alphaIndex];
                    if (alpha == 0) continue;
                    float fadeFactor = fade ? EdgeFade(x, surface.Width) : 1f;
                    pixels[alphaIndex] = (byte)MathF.Round(alpha * opacityFactor * fadeFactor);
                }
            }
            Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
        }
        finally
        {
            surface.UnlockBits(data);
        }
    }

    private static float EdgeFade(int x, int width)
    {
        float position = (x + 0.5f) * 100f / width;
        float factor = position < FadeStartPercent
            ? position / FadeStartPercent
            : position > FadeEndPercent
                ? (100f - position) / (100f - FadeEndPercent)
                : 1f;
        return Math.Clamp(factor, 0f, 1f);
    }

    private sealed record InflightPreparation(SurfaceKey Key, int Generation);

    private readonly record struct SurfaceKey(
        int Revision,
        int ContentWidth,
        int ContentHeight,
        string Glass,
        int Blur);
}

// A lease keeps a retired bitmap valid until its in-flight GDI draw finishes. Disposal then returns
// the surface slot to the cache; the bitmap itself is never mutated during rendering.
// Lease giữ bitmap đã retire còn hiệu lực tới khi thao tác GDI đang bay kết thúc. Dispose trả slot cho
// cache; bản thân bitmap không bị mutate trong lúc render.
internal sealed class CoreWallpaperSurfaceLease : IDisposable
{
    private CoreWallpaperSurfaceEntry? _entry;

    internal CoreWallpaperSurfaceLease(CoreWallpaperSurfaceEntry entry)
    {
        _entry = entry;
        entry.AddLease();
    }

    internal Bitmap Bitmap => (_entry
        ?? throw new ObjectDisposedException(nameof(CoreWallpaperSurfaceLease))).Image;

    public void Dispose() => Interlocked.Exchange(ref _entry, null)?.ReleaseLease();
}

// Retirement and lease release are serialized per entry so native disposal happens exactly once.
// Retirement và lease release được serialize theo entry để native dispose xảy ra đúng một lần.
internal sealed class CoreWallpaperSurfaceEntry(
    Bitmap image, Action<CoreWallpaperSurfaceEntry> onDisposed)
{
    private readonly Action<CoreWallpaperSurfaceEntry> _onDisposed = onDisposed;
    private readonly object _sync = new();
    private int _leases;
    private bool _retired;
    private bool _disposed;

    internal Bitmap Image { get; } = image;

    internal void AddLease()
    {
        lock (_sync)
        {
            if (_retired || _disposed) throw new ObjectDisposedException(nameof(CoreWallpaperSurfaceLease));
            _leases++;
        }
    }

    internal void Retire()
    {
        bool dispose;
        lock (_sync)
        {
            _retired = true;
            dispose = _leases == 0 && !_disposed;
            if (dispose) _disposed = true;
        }
        if (dispose) DisposeImage();
    }

    internal void ReleaseLease()
    {
        bool dispose;
        lock (_sync)
        {
            if (_leases <= 0) throw new ObjectDisposedException(nameof(CoreWallpaperSurfaceLease));
            _leases--;
            dispose = _retired && _leases == 0 && !_disposed;
            if (dispose) _disposed = true;
        }
        if (dispose) DisposeImage();
    }

    private void DisposeImage()
    {
        try { Image.Dispose(); }
        finally { _onDisposed(this); }
    }
}
