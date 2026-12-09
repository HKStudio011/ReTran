using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Color = System.Drawing.Color;
using Image = System.Drawing.Image;
using PointF = System.Drawing.PointF;

namespace ReTran_App.Services.Appearance;

/// <summary>
/// Prepares and owns bounded content-sized native wallpaper surfaces from App-owned prepared streams.
/// Chuẩn bị và sở hữu các surface wallpaper native content-sized có giới hạn từ prepared stream do App quản lý.
/// </summary>
/// <remarks>
/// A cache holds one published surface and at most one in-flight replacement. A replacement is published
/// only after decoding and spatial preparation succeed; the replaced surface is then disposed deterministically.
/// Cache giữ một surface đã publish và tối đa một surface thay thế đang chuẩn bị. Surface thay thế chỉ được
/// publish sau khi decode và chuẩn bị không gian thành công; surface cũ sau đó được dispose deterministic.
/// </remarks>
public sealed class WallpaperRenderCache : IDisposable
{
    private const float FadeStartPercent = 12f;
    private const float FadeEndPercent = 88f;

    private readonly IWallpaperStore _store;
    private readonly ILogger<WallpaperRenderCache> _log;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    private SurfaceKey? _readyKey;
    private Bitmap? _surface;
    private int? _failedRevision;
    private int? _loggedFailureRevision;
    private int _requestGeneration;
    private bool _disposed;

    /// <summary>
    /// Creates a native wallpaper cache over prepared streams; returned bitmaps remain cache-owned.
    /// Tạo cache wallpaper native trên prepared stream; các bitmap trả về vẫn do cache sở hữu.
    /// </summary>
    /// <param name="store">Prepared wallpaper store. Store wallpaper đã chuẩn bị.</param>
    /// <param name="log">Logger used once per failed appearance revision. Logger dùng một lần cho mỗi revision appearance lỗi.</param>
    public WallpaperRenderCache(IWallpaperStore store, ILogger<WallpaperRenderCache> log)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Gets an already prepared surface or asynchronously decodes and spatially prepares a replacement.
    /// Lấy surface đã chuẩn bị hoặc decode và chuẩn bị không gian cho surface thay thế bất đồng bộ.
    /// </summary>
    /// <param name="settings">Current appearance snapshot; revision identifies immutable appearance content. Snapshot appearance hiện tại; revision định danh nội dung appearance bất biến.</param>
    /// <param name="contentWidth">Target content width in physical pixels. Chiều rộng content đích theo pixel vật lý.</param>
    /// <param name="contentHeight">Target content height in physical pixels. Chiều cao content đích theo pixel vật lý.</param>
    /// <param name="cancellationToken">Token used to cancel opening and preparation. Token để hủy mở và chuẩn bị ảnh.</param>
    /// <returns>
    /// A cache-owned RGBA surface, or <see langword="null"/> for no wallpaper or a handled missing/corrupt asset.
    /// The caller must not dispose a returned bitmap. Surface RGBA do cache sở hữu, hoặc <see langword="null"/>
    /// khi không có wallpaper hoặc asset thiếu/hỏng đã được xử lý. Caller không được dispose bitmap trả về.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="settings"/> is null. Ném khi <paramref name="settings"/> là null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when a content dimension is not positive. Ném khi một kích thước content không dương.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when preparation is requested after disposal. Ném khi yêu cầu chuẩn bị sau Dispose.</exception>
    public async Task<Bitmap?> GetOrCreateAsync(
        AppSettings settings,
        int contentWidth,
        int contentHeight,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (contentWidth <= 0) throw new ArgumentOutOfRangeException(nameof(contentWidth));
        if (contentHeight <= 0) throw new ArgumentOutOfRangeException(nameof(contentHeight));

        AppSettings appearance = AppearanceRules.SanitizeAppearance(settings);
        if (!RequiresWallpaper(appearance))
        {
            Clear();
            return null;
        }

        SurfaceKey key = KeyFor(appearance, contentWidth, contentHeight);
        int generation;
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_readyKey == key) return _surface;
            if (_failedRevision == key.Revision)
            {
                _readyKey = key; // a failed immutable revision is also ready for this new content size
                return null;
            }
            generation = ++_requestGeneration;
        }

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _lifetime.Token);
        await _loadGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                if (_readyKey == key) return _surface;
                if (generation != _requestGeneration) return null;
                if (_failedRevision == key.Revision)
                {
                    _readyKey = key;
                    return null;
                }
            }

            // Never perform store preparation, decode or content-sized drawing on the redraw caller.
            // Không chạy prepare của store, decode hoặc vẽ content-sized trên caller redraw.
            await Task.Yield();
            Bitmap next;
            await using (Stream input = await _store.OpenReadAsync(
                appearance.WallpaperAssetId!, key.Blur, linked.Token).ConfigureAwait(false))
            {
                next = await Task.Run(
                    () => DecodeAndPrepare(input, appearance, contentWidth, contentHeight, linked.Token),
                    linked.Token).ConfigureAwait(false);
            }

            Bitmap? previous = null;
            bool publish;
            lock (_sync)
            {
                publish = !_disposed && generation == _requestGeneration;
                if (publish)
                {
                    previous = _surface;
                    _surface = next;
                    _readyKey = key;
                    _failedRevision = null;
                }
            }
            if (!publish)
            {
                next.Dispose();
                return null;
            }
            previous?.Dispose();
            return next;
        }
        catch (Exception ex) when (IsWallpaperFailure(ex))
        {
            Bitmap? previous = null;
            bool current = false;
            bool logFailure = false;
            lock (_sync)
            {
                current = !_disposed && generation == _requestGeneration;
                if (current)
                {
                    previous = _surface;
                    _surface = null;
                    _readyKey = key;
                    _failedRevision = key.Revision;
                    logFailure = _loggedFailureRevision != key.Revision;
                    _loggedFailureRevision = key.Revision;
                }
            }
            previous?.Dispose();
            if (logFailure)
            {
                _log.LogWarning(ex,
                    "Native wallpaper revision {Revision} is unavailable; using the existing base fill.",
                    key.Revision);
            }
            return null;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// Releases the published surface and invalidates in-flight replacements; repeated calls are safe.
    /// Giải phóng surface đã publish và vô hiệu hóa replacement đang chạy; gọi lặp vẫn an toàn.
    /// </summary>
    public void Dispose()
    {
        Bitmap? previous;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _requestGeneration++;
            previous = _surface;
            _surface = null;
            _readyKey = null;
        }
        _lifetime.Cancel();
        previous?.Dispose();
    }

    internal static bool RequiresWallpaper(AppSettings settings) =>
        settings.WallpaperAssetId is not null;

    internal bool IsReady(AppSettings settings, int contentWidth, int contentHeight)
    {
        AppSettings appearance = AppearanceRules.SanitizeAppearance(settings);
        if (!RequiresWallpaper(appearance)) return true;
        SurfaceKey key = KeyFor(appearance, contentWidth, contentHeight);
        lock (_sync) return !_disposed && _readyKey == key;
    }

    internal Bitmap? GetCached(AppSettings settings, int contentWidth, int contentHeight)
    {
        AppSettings appearance = AppearanceRules.SanitizeAppearance(settings);
        if (!RequiresWallpaper(appearance)) return null;
        SurfaceKey key = KeyFor(appearance, contentWidth, contentHeight);
        lock (_sync) return !_disposed && _readyKey == key ? _surface : null;
    }

    internal void Clear()
    {
        Bitmap? previous;
        lock (_sync)
        {
            if (_disposed) return;
            _requestGeneration++;
            previous = _surface;
            _surface = null;
            _readyKey = null;
            _failedRevision = null;
        }
        previous?.Dispose();
    }

    private static SurfaceKey KeyFor(AppSettings settings, int width, int height) => new(
        settings.AppearanceRevision,
        width,
        height,
        settings.AppearanceGlass,
        settings.AppearanceGlass == "frosted" ? settings.WallpaperBlur : 0);

    private static Bitmap DecodeAndPrepare(
        Stream input,
        AppSettings appearance,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        try
        {
            using Image decoded = Image.FromStream(
                input, useEmbeddedColorManagement: false, validateImageData: true);
            if (decoded.Width is < 1 or > 4096 || decoded.Height is < 1 or > 4096)
                throw new InvalidDataException("The wallpaper dimensions must be between 1 and 4096 pixels.");
            cancellationToken.ThrowIfCancellationRequested();
            // The caller-owned stream stays open until preparation returns, so no full-size clone is needed.
            // Stream do caller sở hữu vẫn mở tới khi preparation xong, nên không cần clone full-size.
            return PrepareSurface(decoded, appearance, width, height, cancellationToken);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException)
        {
            throw new InvalidDataException("The native wallpaper image cannot be decoded.", ex);
        }
    }

    private static Bitmap PrepareSurface(
        Image source,
        AppSettings appearance,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        var surface = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        try
        {
            RectangleF destination = WallpaperDestination(
                source.Width, source.Height, width, height, appearance.WallpaperFit);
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
            cancellationToken.ThrowIfCancellationRequested();
            ApplyOpacityAndFade(surface, appearance.WallpaperOpacity, appearance.WallpaperFade);
            return surface;
        }
        catch
        {
            surface.Dispose();
            throw;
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

    private static bool IsWallpaperFailure(Exception ex) =>
        ex is IOException or InvalidDataException or ArgumentException or ExternalException
            or UnauthorizedAccessException;

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(WallpaperRenderCache));
    }

    private readonly record struct SurfaceKey(
        int Revision,
        int ContentWidth,
        int ContentHeight,
        string Glass,
        int Blur);
}
