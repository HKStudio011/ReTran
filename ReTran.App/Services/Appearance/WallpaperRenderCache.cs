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
/// A cache holds one published surface and at most one in-flight replacement. Replaced surfaces are
/// retired immediately but disposed only after every render lease is released; new preparation waits for
/// retired leases so the two-content-sized-surface bound still holds.
/// Cache giữ một surface đã publish và tối đa một surface thay thế đang chuẩn bị. Surface bị thay thế được
/// retire ngay nhưng chỉ dispose sau khi mọi render lease được release; preparation mới chờ các lease đã retire
/// để giới hạn hai content-sized surface vẫn được giữ.
/// </remarks>
public sealed class WallpaperRenderCache : IDisposable
{
    private const float FadeStartPercent = 12f;
    private const float FadeEndPercent = 88f;

    private readonly IWallpaperStore _store;
    private readonly AppWallpaperStore? _sessionStore;
    private readonly ILogger<WallpaperRenderCache> _log;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();

    private SurfaceKey? _readyKey;
    private WallpaperSurfaceEntry? _surface;
    private int? _failedRevision;
    private int? _loggedFailureRevision;
    private int _requestGeneration;
    private SurfaceKey? _intentKey;
    private int _retiredCount;
    private TaskCompletionSource? _retiredReleased;
    private bool _disposed;

    /// <summary>
    /// Creates a native wallpaper cache over prepared streams; rendering uses leases instead of raw bitmap ownership.
    /// Tạo cache wallpaper native trên prepared stream; render dùng lease thay vì ownership bitmap thô.
    /// </summary>
    /// <param name="store">Prepared wallpaper store. Store wallpaper đã chuẩn bị.</param>
    /// <param name="log">Logger used once per failed appearance revision. Logger dùng một lần cho mỗi revision appearance lỗi.</param>
    public WallpaperRenderCache(IWallpaperStore store, ILogger<WallpaperRenderCache> log)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _sessionStore = store as AppWallpaperStore;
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
    /// A lease for the cache-owned RGBA surface, or <see langword="null"/> for no wallpaper or a handled missing/corrupt asset.
    /// Dispose the lease after drawing. Lease cho surface RGBA do cache sở hữu, hoặc <see langword="null"/>
    /// khi không có wallpaper hoặc asset thiếu/hỏng đã được xử lý. Dispose lease sau khi vẽ.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="settings"/> is null. Ném khi <paramref name="settings"/> là null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when a content dimension is not positive. Ném khi một kích thước content không dương.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when preparation is requested after disposal. Ném khi yêu cầu chuẩn bị sau Dispose.</exception>
    public async Task<WallpaperRenderLease?> GetOrCreateAsync(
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

        return await GetOrCreateCoreAsync(
            KeyFor(appearance, contentWidth, contentHeight),
            appearance.WallpaperFit,
            appearance.WallpaperOpacity,
            appearance.WallpaperFade,
            token => _store.OpenReadAsync(
                appearance.WallpaperAssetId!,
                appearance.AppearanceGlass == "frosted" ? appearance.WallpaperBlur : 0,
                token),
            contentWidth,
            contentHeight,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets or asynchronously prepares a content-sized surface from the immutable session copy matching the snapshot revision.
    /// Lấy hoặc chuẩn bị bất đồng bộ surface content-sized từ session copy bất biến khớp revision của snapshot.
    /// </summary>
    /// <param name="appearance">Revision-validated session appearance without an asset ID or path. Appearance session đã validate revision, không chứa asset ID hay path.</param>
    /// <param name="contentWidth">Capture content width in pixels. Chiều rộng content capture theo pixel.</param>
    /// <param name="contentHeight">Capture content height in pixels. Chiều cao content capture theo pixel.</param>
    /// <param name="cancellationToken">Token used to cancel preparation. Token dùng để hủy chuẩn bị.</param>
    /// <returns>A render lease, or <see langword="null"/> for no wallpaper, a stale intent, or a handled missing/corrupt copy. Lease render, hoặc <see langword="null"/> khi không có wallpaper, intent đã cũ hoặc copy thiếu/hỏng đã được xử lý.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="appearance"/> is null. Ném khi <paramref name="appearance"/> là null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when a content dimension is not positive. Ném khi một kích thước content không dương.</exception>
    /// <exception cref="ObjectDisposedException">Thrown when preparation is requested after disposal. Ném khi yêu cầu chuẩn bị sau Dispose.</exception>
    public async Task<WallpaperRenderLease?> GetOrCreateAsync(
        OverlayAppearanceSnapshot appearance,
        int contentWidth,
        int contentHeight,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(appearance);
        if (contentWidth <= 0) throw new ArgumentOutOfRangeException(nameof(contentWidth));
        if (contentHeight <= 0) throw new ArgumentOutOfRangeException(nameof(contentHeight));
        appearance = OverlayAppearanceSnapshot.Sanitize(
            appearance.Glass, appearance.Strength, appearance.Fit, appearance.Opacity,
            appearance.Blur, appearance.Fade, appearance.Revision, appearance.HasWallpaper);
        if (!appearance.HasWallpaper)
        {
            Clear();
            return null;
        }

        AppWallpaperStore? sessionStore = _sessionStore;
        return await GetOrCreateCoreAsync(
            KeyFor(appearance, contentWidth, contentHeight),
            appearance.Fit,
            appearance.Opacity,
            appearance.Fade,
            sessionStore is null
                ? _ => throw new InvalidDataException("The App-owned session wallpaper resolver is unavailable.")
                : token => sessionStore.OpenSessionReadAsync(appearance.Revision, token),
            contentWidth,
            contentHeight,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<WallpaperRenderLease?> GetOrCreateCoreAsync(
        SurfaceKey key,
        string fit,
        int opacity,
        bool fade,
        Func<CancellationToken, Task<Stream>> open,
        int contentWidth,
        int contentHeight,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(open);
        if (contentWidth <= 0) throw new ArgumentOutOfRangeException(nameof(contentWidth));
        if (contentHeight <= 0) throw new ArgumentOutOfRangeException(nameof(contentHeight));
        int generation;
        lock (_sync)
        {
            ThrowIfDisposed();
            // Only a different intent key invalidates older work; same-key hits join the active load.
            // Chỉ intent key khác vô hiệu hóa công việc cũ; hit cùng key tham gia load đang chạy.
            generation = BeginIntentLocked(key);
            if (_readyKey == key) return LeaseCurrentLocked();
            if (_failedRevision == key.Revision)
            {
                _readyKey = key; // a failed immutable revision is also ready for this new content size
                return null;
            }
        }

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _lifetime.Token);
        await _loadGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                if (generation != _requestGeneration) return null;
                if (_readyKey == key) return LeaseCurrentLocked();
                if (_failedRevision == key.Revision)
                {
                    _readyKey = key;
                    return null;
                }
            }

            await WaitForRetiredSurfacesAsync(linked.Token).ConfigureAwait(false);

            // Never perform store preparation, decode or content-sized drawing on the redraw caller.
            // Không chạy prepare của store, decode hoặc vẽ content-sized trên caller redraw.
            await Task.Yield();
            Bitmap nextBitmap;
            await using (Stream input = await open(linked.Token).ConfigureAwait(false))
            {
                nextBitmap = await Task.Run(
                    () => DecodeAndPrepare(
                        input, fit, opacity, fade, contentWidth, contentHeight, linked.Token),
                    linked.Token).ConfigureAwait(false);
            }

            var next = new WallpaperSurfaceEntry(nextBitmap, OnRetiredSurfaceDisposed);
            WallpaperSurfaceEntry? previous = null;
            WallpaperRenderLease? result = null;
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
                    result = LeaseCurrentLocked();
                }
            }
            if (!publish)
            {
                RetireSurface(next);
                return null;
            }
            RetireSurface(previous);
            return result;
        }
        catch (Exception ex) when (IsWallpaperFailure(ex))
        {
            WallpaperSurfaceEntry? previous = null;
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
            RetireSurface(previous);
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
    /// Retires the published surface and invalidates in-flight replacements; outstanding draw leases remain valid.
    /// Retire surface đã publish và vô hiệu hóa replacement đang chạy; các draw lease còn mở vẫn hợp lệ.
    /// </summary>
    public void Dispose()
    {
        WallpaperSurfaceEntry? previous;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _intentKey = null;
            _requestGeneration++;
            previous = _surface;
            _surface = null;
            _readyKey = null;
        }
        _lifetime.Cancel();
        RetireSurface(previous);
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

    internal WallpaperRenderLease? Acquire(AppSettings settings, int contentWidth, int contentHeight)
    {
        AppSettings appearance = AppearanceRules.SanitizeAppearance(settings);
        if (!RequiresWallpaper(appearance)) return null;
        SurfaceKey key = KeyFor(appearance, contentWidth, contentHeight);
        lock (_sync)
        {
            if (_disposed) return null;
            // A different render key supersedes older work; repeated same-key misses do not self-cancel.
            // Render key khác thay thế công việc cũ; miss lặp cùng key không tự hủy load.
            BeginIntentLocked(key);
            return _readyKey == key ? LeaseCurrentLocked() : null;
        }
    }

    internal bool IsReady(OverlayAppearanceSnapshot appearance, int contentWidth, int contentHeight)
    {
        appearance = Sanitize(appearance);
        if (!appearance.HasWallpaper) return true;
        SurfaceKey key = KeyFor(appearance, contentWidth, contentHeight);
        lock (_sync) return !_disposed && _readyKey == key;
    }

    internal WallpaperRenderLease? Acquire(
        OverlayAppearanceSnapshot appearance, int contentWidth, int contentHeight)
    {
        appearance = Sanitize(appearance);
        if (!appearance.HasWallpaper) return null;
        SurfaceKey key = KeyFor(appearance, contentWidth, contentHeight);
        lock (_sync)
        {
            if (_disposed) return null;
            // Session and source snapshots share the same intent generation and lease ownership.
            // Snapshot session và source dùng chung intent generation cùng ownership lease.
            BeginIntentLocked(key);
            return _readyKey == key ? LeaseCurrentLocked() : null;
        }
    }

    internal void Clear()
    {
        WallpaperSurfaceEntry? previous;
        lock (_sync)
        {
            if (_disposed) return;
            _intentKey = null;
            _requestGeneration++;
            previous = _surface;
            _surface = null;
            _readyKey = null;
            _failedRevision = null;
        }
        RetireSurface(previous);
    }

    private int BeginIntentLocked(SurfaceKey key)
    {
        if (_intentKey == key) return _requestGeneration;
        _intentKey = key;
        return ++_requestGeneration;
    }

    private WallpaperRenderLease? LeaseCurrentLocked() =>
        _surface is null ? null : new WallpaperRenderLease(_surface);

    private async Task WaitForRetiredSurfacesAsync(CancellationToken cancellationToken)
    {
        Task? wait;
        lock (_sync)
        {
            if (_retiredCount == 0) return;
            _retiredReleased ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = _retiredReleased.Task;
        }
        // Only a new allocation waits. Ready/Acquire hits never block redraw, and no timing loop exists.
        // Chỉ allocation mới phải chờ. Ready/Acquire hit không block redraw và không có timing loop.
        await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void RetireSurface(WallpaperSurfaceEntry? entry)
    {
        if (entry is null) return;
        lock (_sync) _retiredCount++;
        entry.Retire();
    }

    private void OnRetiredSurfaceDisposed(WallpaperSurfaceEntry entry)
    {
        TaskCompletionSource? released = null;
        lock (_sync)
        {
            if (_retiredCount > 0) _retiredCount--;
            if (_retiredCount == 0 && _retiredReleased is not null)
            {
                released = _retiredReleased;
                _retiredReleased = null;
            }
        }
        released?.TrySetResult();
    }

    private static SurfaceKey KeyFor(AppSettings settings, int width, int height) => new(
        settings.AppearanceRevision,
        width,
        height,
        settings.AppearanceGlass,
        settings.AppearanceGlass == "frosted" ? settings.WallpaperBlur : 0);

    private static SurfaceKey KeyFor(OverlayAppearanceSnapshot appearance, int width, int height) => new(
        appearance.Revision,
        width,
        height,
        appearance.Glass,
        appearance.Glass == "frosted" ? appearance.Blur : 0);

    private static OverlayAppearanceSnapshot Sanitize(OverlayAppearanceSnapshot appearance) =>
        OverlayAppearanceSnapshot.Sanitize(
            appearance.Glass, appearance.Strength, appearance.Fit, appearance.Opacity,
            appearance.Blur, appearance.Fade, appearance.Revision, appearance.HasWallpaper);

    private static Bitmap DecodeAndPrepare(
        Stream input,
        string fit,
        int opacity,
        bool fade,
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
            return PrepareSurface(decoded, fit, opacity, fade, width, height, cancellationToken);
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException)
        {
            throw new InvalidDataException("The native wallpaper image cannot be decoded.", ex);
        }
    }

    private static Bitmap PrepareSurface(
        Image source,
        string fit,
        int opacity,
        bool fade,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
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
            cancellationToken.ThrowIfCancellationRequested();
            ApplyOpacityAndFade(surface, opacity, fade);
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

/// <summary>
/// Keeps one native wallpaper bitmap alive for a render operation without cloning its pixels.
/// Giữ một bitmap wallpaper native sống trong một thao tác render mà không clone pixel.
/// </summary>
/// <remarks>
/// Dispose the lease after drawing. The cache may retire the entry earlier, but GDI disposal is deferred
/// until this last lease is released. Dispose lease sau khi vẽ. Cache có thể retire entry sớm hơn nhưng
/// việc dispose GDI được trì hoãn tới khi lease cuối được release.
/// </remarks>
public sealed class WallpaperRenderLease : IDisposable
{
    private WallpaperSurfaceEntry? _entry;

    internal WallpaperRenderLease(WallpaperSurfaceEntry entry)
    {
        _entry = entry;
        entry.AddLease();
    }

    /// <summary>
    /// Gets the leased bitmap; it remains valid until this lease is disposed.
    /// Lấy bitmap được lease; bitmap vẫn hợp lệ tới khi lease này bị dispose.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown when accessed after lease disposal. Ném khi truy cập sau khi lease bị dispose.</exception>
    public Bitmap Bitmap => (_entry ?? throw new ObjectDisposedException(nameof(WallpaperRenderLease))).Image;

    /// <summary>
    /// Releases this render reference and allows actual bitmap disposal when it is the last lease.
    /// Giải phóng tham chiếu render này và cho phép dispose bitmap thật khi đây là lease cuối.
    /// </summary>
    public void Dispose() => Interlocked.Exchange(ref _entry, null)?.ReleaseLease();
}

// One cache-owned allocation with independent render leases. Retirement and release are serialized so
// the bitmap is disposed exactly once, only when retired and no lease remains.
// Một allocation do cache sở hữu với các render lease độc lập. Retirement và release được serialize để
// bitmap chỉ bị dispose đúng một lần, khi đã retire và không còn lease.
internal sealed class WallpaperSurfaceEntry(Bitmap image, Action<WallpaperSurfaceEntry> onDisposed)
{
    private readonly Action<WallpaperSurfaceEntry> _onDisposed = onDisposed;
    private readonly object _sync = new();
    private int _leases;
    private bool _retired;
    private bool _disposed;

    internal Bitmap Image { get; } = image;

    internal void AddLease()
    {
        lock (_sync)
        {
            if (_retired || _disposed) throw new ObjectDisposedException(nameof(WallpaperRenderLease));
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
            if (_leases <= 0) throw new ObjectDisposedException(nameof(WallpaperRenderLease));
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
