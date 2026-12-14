namespace ReTran_App.Services.Appearance;

/// <summary>
/// Owns normalized source wallpapers and a bounded prepared-blur cache beneath one App-only root.
/// Sở hữu source wallpaper đã chuẩn hóa và prepared-blur cache có giới hạn dưới một root chỉ dành cho App.
/// </summary>
/// <remarks>
/// All destination paths are derived from validated GUID <c>N</c> IDs. Source deletion and cache
/// eviction only touch the source/prepared namespaces, never immutable capture-session copies.
/// Mọi destination path đều được tạo từ ID GUID <c>N</c> đã kiểm tra. Xóa source và evict cache chỉ
/// chạm vào namespace source/prepared, không bao giờ chạm vào immutable capture-session copies.
/// </remarks>
public sealed partial class AppWallpaperStore : IWallpaperStore
{
    private const int MaxBlur = 24;
    private const int MaxPreparedVariants = 2;

    private readonly string _sourceRoot;
    private readonly string _preparedRoot;
    private readonly string _temporaryRoot;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<(string AssetId, int Blur), long> _preparedAccess = new();
    private long _accessClock;

    /// <summary>
    /// Creates the store at <c>%LOCALAPPDATA%\ReTran\appearance</c>.
    /// Tạo store tại <c>%LOCALAPPDATA%\ReTran\appearance</c>.
    /// </summary>
    public AppWallpaperStore()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ReTran",
            "appearance"))
    {
    }

    /// <summary>
    /// Creates an isolated store rooted at the supplied App-owned path.
    /// Tạo store cô lập tại path do App sở hữu được cung cấp.
    /// </summary>
    internal AppWallpaperStore(string rootPath)
    {
        string root = Path.GetFullPath(rootPath ?? throw new ArgumentNullException(nameof(rootPath)));
        _sourceRoot = Path.Combine(root, "sources");
        _preparedRoot = Path.Combine(root, "prepared");
        _temporaryRoot = Path.Combine(root, "tmp");
        _sessionRoot = Path.Combine(root, "sessions");
        Directory.CreateDirectory(_sourceRoot);
        Directory.CreateDirectory(_preparedRoot);
        Directory.CreateDirectory(_temporaryRoot);
        Directory.CreateDirectory(_sessionRoot);

        // A new store instance owns no scene/session/OBS leases. Remove stale process-owned session
        // files without making them readable; normal Prepare never performs this cleanup on a live store.
        // Store instance mới không sở hữu lease scene/session/OBS nào. Chỉ dọn session file cũ của
        // process, không cho phép đọc chúng; Prepare thường không chạy cleanup này trên live store.
        foreach (string staleSession in Directory.EnumerateFiles(
            _sessionRoot, "*.png", SearchOption.TopDirectoryOnly))
        {
            if (!TryDelete(staleSession)) TrackStaleSession(staleSession);
        }
    }

    /// <inheritdoc/>
    public async Task<WallpaperAssetInfo> ImportAsync(
        Stream input,
        string fileName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.CanRead) throw new ArgumentException("The wallpaper input must be readable.", nameof(input));

        await _gate.WaitAsync(cancellationToken);
        string assetId = Guid.NewGuid().ToString("N");
        string inputTemporary = TemporaryPath();
        string outputTemporary = TemporaryPath();
        try
        {
            // fileName is metadata only: neither it nor the caller's stream path participates in
            // destination selection. The new GUID is not published until normalization succeeds.
            // fileName chỉ là metadata: nó và path của caller stream không tham gia chọn destination.
            // GUID mới không được công bố cho tới khi normalization thành công.
            await WallpaperImage.CopyInputAsync(input, inputTemporary, cancellationToken);
            WallpaperImageInfo normalized = await Task.Run(
                () => WallpaperImage.Normalize(inputTemporary, outputTemporary, cancellationToken),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            string sourcePath = SourcePath(assetId);
            File.Move(outputTemporary, sourcePath);
            return new WallpaperAssetInfo(
                assetId,
                normalized.Width,
                normalized.Height,
                normalized.LengthBytes,
                "image/png");
        }
        finally
        {
            TryDelete(inputTemporary);
            TryDelete(outputTemporary);
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<Stream> OpenReadAsync(
        string assetId,
        int blur,
        CancellationToken cancellationToken)
    {
        string id = ValidateAssetId(assetId);
        ValidateBlur(blur);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            PreparedWallpaperAsset prepared = await PrepareCoreAsync(id, blur, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return new FileStream(
                prepared.Path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(string assetId, CancellationToken cancellationToken)
    {
        string id = ValidateAssetId(assetId);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            for (int blur = 0; blur <= MaxBlur; blur++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Delete(PreparedPath(id, blur));
            }
            foreach ((string AssetId, int Blur) key in _preparedAccess.Keys
                .Where(key => key.AssetId == id)
                .ToArray())
            {
                _preparedAccess.Remove(key);
            }
            File.Delete(SourcePath(id));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Returns an existing prepared variant or preprocesses one atomically outside any frame loop.
    /// Trả prepared variant hiện có hoặc tiền xử lý một variant nguyên tử bên ngoài mọi frame loop.
    /// </summary>
    /// <param name="assetId">App-generated source ID in GUID <c>N</c> format. ID source do App sinh ở định dạng GUID <c>N</c>.</param>
    /// <param name="blur">Blur radius in pixels, from 0 through 24. Bán kính blur tính bằng pixel, từ 0 đến 24.</param>
    /// <param name="cancellationToken">Token used to cancel validation and preprocessing. Token dùng để hủy validation và tiền xử lý.</param>
    /// <returns>App-only metadata and path for the validated prepared PNG. Metadata và path chỉ dành cho App của prepared PNG đã kiểm tra.</returns>
    internal async Task<PreparedWallpaperAsset> PrepareAsync(
        string assetId,
        int blur,
        CancellationToken cancellationToken)
    {
        string id = ValidateAssetId(assetId);
        ValidateBlur(blur);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await PrepareCoreAsync(id, blur, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    // Caller must hold _gate and pass an already validated canonical ID/blur. Keeping stream
    // opening in OpenReadAsync inside this same critical section closes the validate/open race.
    // Caller phải giữ _gate và truyền ID/blur canonical đã validate. Giữ việc mở stream trong
    // OpenReadAsync ở cùng critical section này loại bỏ race giữa validation và open.
    private async Task<PreparedWallpaperAsset> PrepareCoreAsync(
        string id,
        int blur,
        CancellationToken cancellationToken)
    {
        string outputTemporary = TemporaryPath();
        try
        {
            string sourcePath = SourcePath(id);
            if (!File.Exists(sourcePath))
                throw new FileNotFoundException("The wallpaper source asset was not found.", sourcePath);

            // Validate the source before cache mutation: an oversized/corrupt replacement must not
            // evict a still-valid prepared variant. Existing prepared files are validated, never
            // silently regenerated, so corrupt or oversized bytes cannot be served as a cache hit.
            // Kiểm tra source trước khi đổi cache: replacement quá lớn/hỏng không được evict prepared
            // variant còn hợp lệ. Prepared file hiện có được kiểm tra, không tự regenerate, nên bytes
            // hỏng hoặc quá lớn không thể được phục vụ như một cache hit.
            WallpaperImageInfo source = await Task.Run(
                () => WallpaperImage.ValidatePng(sourcePath, cancellationToken),
                cancellationToken);
            SynchronizePrepared(id);
            string preparedPath = PreparedPath(id, blur);
            if (File.Exists(preparedPath))
            {
                WallpaperImageInfo existing = await Task.Run(
                    () => WallpaperImage.ValidatePng(preparedPath, cancellationToken),
                    cancellationToken);
                EnsureMatchingDimensions(source, existing);
                Touch(id, blur);
                while (PreparedCount(id) > MaxPreparedVariants) EvictOldest(id);
                return new PreparedWallpaperAsset(id, existing.Width, existing.Height, blur, preparedPath);
            }

            // Finish and validate the new temporary bytes before any eviction. Publishing happens
            // under the same gate before trimming, so a prepare/move failure leaves both old variants
            // untouched. If an eviction fails after publish, roll back only the new variant.
            // Hoàn tất và validate bytes tạm mới trước mọi eviction. Publish diễn ra dưới cùng gate
            // trước khi trim, nên lỗi prepare/move không làm mất hai variant cũ. Nếu eviction lỗi sau
            // publish, chỉ rollback variant mới.
            WallpaperImageInfo prepared = await Task.Run(
                () => WallpaperImage.Prepare(sourcePath, outputTemporary, blur, cancellationToken),
                cancellationToken);
            EnsureMatchingDimensions(source, prepared);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(outputTemporary, preparedPath);
            Touch(id, blur);
            try
            {
                while (PreparedCount(id) > MaxPreparedVariants) EvictOldest(id);
            }
            catch
            {
                TryDelete(preparedPath);
                _preparedAccess.Remove((id, blur));
                throw;
            }
            return new PreparedWallpaperAsset(id, prepared.Width, prepared.Height, blur, preparedPath);
        }
        finally
        {
            TryDelete(outputTemporary);
        }
    }

    private static string ValidateAssetId(string assetId)
    {
        if (assetId is null || !Guid.TryParseExact(assetId, "N", out Guid id))
            throw new ArgumentException("The wallpaper asset ID must be a GUID in N format.", nameof(assetId));
        return id.ToString("N");
    }

    private static void ValidateBlur(int blur)
    {
        if (blur is < 0 or > MaxBlur)
            throw new ArgumentException($"The wallpaper blur must be between 0 and {MaxBlur}.", nameof(blur));
    }

    private static void EnsureMatchingDimensions(WallpaperImageInfo source, WallpaperImageInfo prepared)
    {
        if (source.Width != prepared.Width || source.Height != prepared.Height)
            throw new InvalidDataException("The prepared wallpaper dimensions do not match its source.");
    }

    private string SourcePath(string assetId) => Path.Combine(_sourceRoot, $"{assetId}.png");

    private string PreparedPath(string assetId, int blur) =>
        Path.Combine(_preparedRoot, $"{assetId}.{blur}.png");

    private string TemporaryPath() => Path.Combine(_temporaryRoot, $"{Guid.NewGuid():N}.tmp");

    private void SynchronizePrepared(string assetId)
    {
        foreach ((string AssetId, int Blur) key in _preparedAccess.Keys
            .Where(key => key.AssetId == assetId && !File.Exists(PreparedPath(key.AssetId, key.Blur)))
            .ToArray())
        {
            _preparedAccess.Remove(key);
        }

        // Restart recovery is limited to the 25 legal blur names. Last-write order provides a
        // deterministic initial LRU; subsequent OpenRead/Prepare calls use the monotonic clock.
        // Khôi phục sau restart chỉ xét 25 tên blur hợp lệ. Thứ tự last-write tạo LRU ban đầu
        // deterministic; các lần OpenRead/Prepare sau đó dùng clock tăng đơn điệu.
        var discovered = Enumerable.Range(0, MaxBlur + 1)
            .Where(blur => !_preparedAccess.ContainsKey((assetId, blur)))
            .Select(blur => (Blur: blur, Path: PreparedPath(assetId, blur)))
            .Where(entry => File.Exists(entry.Path))
            .Select(entry => (entry.Blur, LastWrite: File.GetLastWriteTimeUtc(entry.Path)))
            .OrderBy(entry => entry.LastWrite)
            .ThenBy(entry => entry.Blur)
            .ToArray();
        foreach ((int blur, _) in discovered) Touch(assetId, blur);
    }

    private int PreparedCount(string assetId) => _preparedAccess.Keys.Count(key => key.AssetId == assetId);

    private void Touch(string assetId, int blur)
    {
        _preparedAccess[(assetId, blur)] = ++_accessClock;
    }

    private void EvictOldest(string assetId)
    {
        KeyValuePair<(string AssetId, int Blur), long> oldest = _preparedAccess
            .Where(entry => entry.Key.AssetId == assetId)
            .OrderBy(entry => entry.Value)
            .ThenBy(entry => entry.Key.Blur)
            .First();
        File.Delete(PreparedPath(oldest.Key.AssetId, oldest.Key.Blur));
        _preparedAccess.Remove(oldest.Key);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Preserve the original validation/persistence failure; a later operation uses a fresh
            // unique temporary path and never treats temporary bytes as an owned source asset.
            // Giữ lỗi validation/persistence ban đầu; thao tác sau dùng path tạm duy nhất mới và
            // không bao giờ xem bytes tạm là source asset do App sở hữu.
            return false;
        }
    }
}

/// <summary>
/// Describes a prepared wallpaper PNG whose path is restricted to the App process.
/// Mô tả một prepared wallpaper PNG có path bị giới hạn trong tiến trình App.
/// </summary>
/// <param name="AssetId">Source asset ID in GUID <c>N</c> format. ID source asset ở định dạng GUID <c>N</c>.</param>
/// <param name="Width">Prepared image width in pixels. Chiều rộng ảnh đã chuẩn bị tính bằng pixel.</param>
/// <param name="Height">Prepared image height in pixels. Chiều cao ảnh đã chuẩn bị tính bằng pixel.</param>
/// <param name="Blur">Prepared blur radius from 0 through 24 pixels. Bán kính blur đã chuẩn bị từ 0 đến 24 pixel.</param>
/// <param name="Path">App-owned absolute path; never exposed to UI, overlay payloads or OBS. Path tuyệt đối do App sở hữu; không bao giờ expose cho UI, overlay payload hoặc OBS.</param>
internal sealed record PreparedWallpaperAsset(
    string AssetId,
    int Width,
    int Height,
    int Blur,
    string Path);
