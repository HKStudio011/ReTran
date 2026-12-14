namespace ReTran_App.Services.Appearance;

public sealed partial class AppWallpaperStore
{
    private readonly string _sessionRoot;
    private readonly object _sessionSync = new();
    private readonly Dictionary<int, SessionWallpaperEntry> _sessionEntries = new();
    private SessionWallpaperEntry? _currentSession;
    private SessionWallpaperEntry? _previousSession;
    private int _retiredRevisionWatermark = -1;

    /// <summary>
    /// Copies a prepared source variant into an immutable revision-keyed PNG before a capture session starts.
    /// Sao chép prepared source variant thành PNG bất biến theo revision trước khi phiên capture bắt đầu.
    /// </summary>
    /// <param name="assetId">App-generated source asset ID in GUID <c>N</c> format. Asset ID nguồn do App sinh ở định dạng GUID <c>N</c>.</param>
    /// <param name="blur">Prepared blur radius from 0 through 24 pixels. Bán kính blur đã chuẩn bị từ 0 đến 24 pixel.</param>
    /// <param name="revision">Non-negative appearance revision that permanently identifies these bytes in this store instance. Revision appearance không âm, định danh vĩnh viễn bytes này trong store instance.</param>
    /// <param name="cancellationToken">Token used to cancel preparation and copying. Token dùng để hủy chuẩn bị và sao chép.</param>
    /// <returns>An App-only copy lease; call <see cref="SessionWallpaperCopy.CompleteStart"/> after Core accepts Start. Lease copy chỉ dành cho App; gọi <see cref="SessionWallpaperCopy.CompleteStart"/> sau khi Core chấp nhận Start.</returns>
    /// <exception cref="ArgumentException">Thrown when the asset ID or blur is invalid. Ném khi asset ID hoặc blur không hợp lệ.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="revision"/> is negative. Ném khi <paramref name="revision"/> âm.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the source or an existing revision copy is missing. Ném khi source hoặc copy của revision hiện có bị thiếu.</exception>
    /// <exception cref="InvalidDataException">Thrown when the source, prepared variant or copied PNG is corrupt or exceeds 64 MiB. Ném khi source, prepared variant hoặc PNG sao chép hỏng hay vượt 64 MiB.</exception>
    /// <exception cref="InvalidOperationException">Thrown when an evicted revision would be rediscovered or reused. Ném khi revision đã eviction có nguy cơ bị rediscovery hoặc tái sử dụng.</exception>
    internal async Task<SessionWallpaperCopy> PrepareSessionCopyAsync(
        string assetId,
        int blur,
        int revision,
        CancellationToken cancellationToken)
    {
        string id = ValidateAssetId(assetId);
        ValidateBlur(blur);
        if (revision < 0) throw new ArgumentOutOfRangeException(nameof(revision));

        await _gate.WaitAsync(cancellationToken);
        string outputTemporary = TemporaryPath();
        string? publishedNewPath = null;
        bool registered = false;
        try
        {
            lock (_sessionSync)
            {
                if (_sessionEntries.TryGetValue(revision, out SessionWallpaperEntry? existing))
                {
                    if (existing.Retired || existing.Deleted)
                    {
                        throw new InvalidOperationException(
                            $"Appearance revision {revision} is no longer eligible for a new session.");
                    }
                    if (!existing.Eligible && existing.References == 0)
                    {
                        // Only a proven stale/uncommitted marker may be cleaned and replaced. Eligible
                        // and retired entries never enter this branch and are never overwritten.
                        // Chỉ marker stale/chưa-commit đã xác định mới được dọn và thay. Entry eligible
                        // và retired không vào nhánh này và không bao giờ bị ghi đè.
                        if (!TryDelete(existing.Path))
                            throw new IOException($"The stale uncommitted session wallpaper for revision {revision} could not be deleted.");
                        existing.Deleted = true;
                        _sessionEntries.Remove(revision);
                    }
                    else
                    {
                        if (!File.Exists(existing.Path))
                            throw new FileNotFoundException("The immutable session wallpaper copy was not found.", existing.Path);
                        existing.References++;
                        return new SessionWallpaperCopy(this, existing);
                    }
                }
                else if (revision <= _retiredRevisionWatermark)
                {
                    throw new InvalidOperationException(
                        $"Appearance revision {revision} is no longer eligible for a new session.");
                }
            }

            PreparedWallpaperAsset prepared = await PrepareCoreAsync(id, blur, cancellationToken);
            WallpaperImageInfo copied = await Task.Run(() =>
            {
                File.Copy(prepared.Path, outputTemporary, overwrite: false);
                return WallpaperImage.ValidatePng(outputTemporary, cancellationToken);
            }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            string sessionPath = SessionPath(revision);
            File.Move(outputTemporary, sessionPath);
            publishedNewPath = sessionPath;
            var entry = new SessionWallpaperEntry(revision, copied.LengthBytes, sessionPath)
            {
                References = 1,
                ValidationCount = 1,
                ValidatedFileLength = copied.LengthBytes,
                ValidatedWriteTimeUtc = File.GetLastWriteTimeUtc(sessionPath),
            };
            lock (_sessionSync)
            {
                _sessionEntries.Add(revision, entry);
                registered = true;
            }
            return new SessionWallpaperCopy(this, entry);
        }
        catch
        {
            if (!registered && publishedNewPath is not null) TryDelete(publishedNewPath);
            throw;
        }
        finally
        {
            TryDelete(outputTemporary);
            _gate.Release();
        }
    }

    /// <summary>
    /// Opens a caller-owned read-only stream for a current or previous immutable session copy.
    /// Mở stream read-only do caller sở hữu cho session copy bất biến current hoặc previous.
    /// </summary>
    /// <param name="revision">Revision of the current or previous session copy. Revision của session copy current hoặc previous.</param>
    /// <param name="cancellationToken">Token used to cancel validation and opening. Token dùng để hủy validation và mở stream.</param>
    /// <returns>A validated PNG stream whose disposal releases the OBS/read lease. Stream PNG đã kiểm tra; dispose stream giải phóng lease OBS/read.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="revision"/> is negative. Ném khi <paramref name="revision"/> âm.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the revision is unknown, missing or outside the retention window. Ném khi revision không tồn tại, bị thiếu hoặc đã ra khỏi retention window.</exception>
    /// <exception cref="InvalidDataException">Thrown when the session PNG is corrupt or exceeds 64 MiB. Ném khi PNG session hỏng hoặc vượt 64 MiB.</exception>
    internal async Task<Stream> OpenSessionReadAsync(int revision, CancellationToken cancellationToken)
    {
        if (revision < 0) throw new ArgumentOutOfRangeException(nameof(revision));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            SessionWallpaperEntry entry;
            bool validate;
            lock (_sessionSync)
            {
                if (!_sessionEntries.TryGetValue(revision, out entry!)
                    || !entry.Eligible || entry.Retired || entry.Deleted || !File.Exists(entry.Path))
                {
                    throw new FileNotFoundException(
                        $"No readable session wallpaper exists for appearance revision {revision}.");
                }
                var file = new FileInfo(entry.Path);
                validate = entry.ValidatedFileLength != file.Length
                    || entry.ValidatedWriteTimeUtc != file.LastWriteTimeUtc;
                entry.References++;
                entry.OpenCount++;
            }

            try
            {
                if (validate)
                {
                    WallpaperImageInfo validated = await Task.Run(
                        () => WallpaperImage.ValidatePng(entry.Path, cancellationToken), cancellationToken);
                    lock (_sessionSync)
                    {
                        entry.ValidatedFileLength = validated.LengthBytes;
                        entry.ValidatedWriteTimeUtc = File.GetLastWriteTimeUtc(entry.Path);
                        entry.ValidationCount++;
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                var stream = new FileStream(
                    entry.Path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete,
                    81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                return new SessionReadStream(stream, () => ReleaseSessionEntry(entry));
            }
            catch
            {
                ReleaseSessionEntry(entry);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Acquires a synchronous scene reference for a current or previous session copy.
    /// Acquire một scene reference đồng bộ cho session copy current hoặc previous.
    /// </summary>
    /// <param name="revision">Appearance revision to retain. Revision appearance cần giữ.</param>
    /// <returns>A lease that defers physical deletion until disposed, or <see langword="null"/> when no eligible copy exists. Lease trì hoãn xóa vật lý tới khi dispose, hoặc <see langword="null"/> khi không có copy eligible.</returns>
    internal IDisposable? AcquireSessionReference(int revision)
    {
        lock (_sessionSync)
        {
            if (!_sessionEntries.TryGetValue(revision, out SessionWallpaperEntry? entry)
                || !entry.Eligible || entry.Retired || entry.Deleted || !File.Exists(entry.Path))
            {
                return null;
            }
            entry.References++;
            return new SessionReferenceLease(() => ReleaseSessionEntry(entry));
        }
    }

    private string SessionPath(int revision) => Path.Combine(_sessionRoot, $"{revision}.png");

    private void TrackStaleSession(string path)
    {
        if (!int.TryParse(Path.GetFileNameWithoutExtension(path), out int revision)
            || revision < 0
            || !string.Equals(Path.GetFileName(path), $"{revision}.png", StringComparison.Ordinal))
        {
            return;
        }

        // Startup deletion failures remain non-readable stale markers so a later Prepare can retry
        // cleanup without treating the old bytes as a committed session or tombstone.
        // File xóa hỏng lúc startup vẫn là marker stale không đọc được để Prepare sau retry cleanup,
        // không xem bytes cũ là session đã commit hoặc tombstone.
        _sessionEntries[revision] = new SessionWallpaperEntry(revision, 0, path);
    }

    internal void CompleteSessionStart(SessionWallpaperEntry entry)
    {
        lock (_sessionSync)
        {
            if (entry.Deleted || entry.Retired)
                throw new InvalidOperationException($"Appearance revision {entry.Revision} cannot start a new session.");

            SessionWallpaperEntry? oldCurrent = _currentSession;
            SessionWallpaperEntry? oldPrevious = _previousSession;
            _currentSession = entry;
            if (!ReferenceEquals(oldCurrent, entry)) _previousSession = oldCurrent;
            entry.Eligible = true;

            // Only the entry leaving current+previous retention needs retirement and cleanup.
            // Chỉ entry rồi retention current+previous cần retire và cleanup.
            if (oldPrevious is not null
                && !ReferenceEquals(oldPrevious, _currentSession)
                && !ReferenceEquals(oldPrevious, _previousSession)
                && oldPrevious.Eligible)
            {
                oldPrevious.Eligible = false;
                oldPrevious.Retired = true;
                _retiredRevisionWatermark = Math.Max(_retiredRevisionWatermark, oldPrevious.Revision);
                CleanupSessionDeleteLocked(oldPrevious);
            }
        }
    }

    internal bool IsSessionCopyValid(SessionWallpaperEntry entry)
    {
        lock (_sessionSync)
        {
            return entry.Eligible && !entry.Retired && !entry.Deleted
                && entry.References > 0 && File.Exists(entry.Path);
        }
    }

    internal void ReleaseSessionEntry(SessionWallpaperEntry entry)
    {
        lock (_sessionSync)
        {
            if (entry.References <= 0) return;
            entry.References--;
            if (entry.References == 0 && !entry.Eligible && !entry.Retired
                && TryDelete(entry.Path))
            {
                // Remove the index only after physical deletion succeeds; a denied delete leaves a
                // non-readable stale marker that Prepare can retry without rediscovering its bytes.
                // Chỉ xóa index sau khi xóa vật lý thành công; delete bị chặn giữ marker stale không
                // đọc được để Prepare retry mà không rediscover bytes cũ.
                _sessionEntries.Remove(entry.Revision);
                entry.Deleted = true;
            }
            CleanupSessionDeleteLocked(entry);
        }
    }

    private void CleanupSessionDeleteLocked(SessionWallpaperEntry entry)
    {
        // Only evicted committed entries use pending-delete cleanup. Stale/uncommitted markers
        // are removed exclusively by their successful release/prepare deletion path.
        // Chỉ entry committed bị evicted dùng pending-delete cleanup. Marker stale/chưa-commit
        // chỉ bị xóa bởi đường release/prepare khi delete thật sự thành công.
        if (entry.Eligible || !entry.Retired || entry.References > 0 || entry.Deleted) return;
        try
        {
            File.Delete(entry.Path);
            entry.Deleted = true;
            if (ReferenceEquals(_sessionEntries.GetValueOrDefault(entry.Revision), entry))
                _sessionEntries.Remove(entry.Revision);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the pending entry for a later release/cleanup retry; it never regains read eligibility.
            // Giữ entry pending để retry ở lần release/cleanup sau; entry không bao giờ eligible đọc lại.
        }
    }
}

/// <summary>
/// App-owned immutable session PNG metadata and its start/session lease.
/// Metadata PNG session bất biến do App sở hữu cùng lease start/session của nó.
/// </summary>
/// <param name="Revision">Appearance revision key. Khóa revision appearance.</param>
/// <param name="LengthBytes">Validated PNG length from 1 through 67,108,864 bytes. Độ dài PNG đã kiểm tra từ 1 đến 67.108.864 byte.</param>
/// <param name="Path">App-only read-only input path for Core; never serialized to frames, SSE, browser URLs or UI DTOs. Path input read-only chỉ dành cho App gửi Core; không bao giờ serialize vào frame, SSE, browser URL hoặc UI DTO.</param>
internal sealed record SessionWallpaperCopy(int Revision, long LengthBytes, string Path) : IDisposable
{
    private readonly AppWallpaperStore? _owner;
    private readonly SessionWallpaperEntry? _entry;
    private int _disposed;

    internal SessionWallpaperCopy(AppWallpaperStore owner, SessionWallpaperEntry entry)
        : this(entry.Revision, entry.LengthBytes, entry.Path)
    {
        _owner = owner;
        _entry = entry;
    }

    internal bool IsValid => _owner is not null && _entry is not null
        && Volatile.Read(ref _disposed) == 0 && _owner.IsSessionCopyValid(_entry);

    /// <summary>
    /// Transfers this prepared copy into current-session retention after a successful Core Start.
    /// Chuyển copy đã chuẩn bị vào retention current-session sau khi Core Start thành công.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown when this lease was already released. Ném khi lease đã được giải phóng.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the revision is no longer eligible. Ném khi revision không còn eligible.</exception>
    internal void CompleteStart()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_owner is null || _entry is null)
            throw new InvalidOperationException("The session copy is not attached to an App wallpaper store.");
        _owner.CompleteSessionStart(_entry);
    }

    /// <summary>
    /// Releases this start/session lease; an unowned new copy is deleted without touching current or previous copies.
    /// Giải phóng lease start/session; copy mới chưa được sở hữu bị xóa mà không chạm current hay previous.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_owner is not null && _entry is not null) _owner.ReleaseSessionEntry(_entry);
    }
}

internal sealed class SessionWallpaperEntry(int revision, long lengthBytes, string path)
{
    internal int Revision { get; } = revision;
    internal long LengthBytes { get; } = lengthBytes;
    internal string Path { get; } = path;
    internal int References;
    internal int ValidationCount;
    internal int OpenCount;
    internal long ValidatedFileLength;
    internal DateTime ValidatedWriteTimeUtc;
    internal bool Eligible;
    internal bool Retired;
    internal bool Deleted;
}

internal sealed class SessionReferenceLease(Action release) : IDisposable
{
    private Action? _release = release;
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

internal sealed class SessionReadStream(Stream inner, Action release) : Stream
{
    private Stream? _inner = inner;
    private Action? _release = release;

    public override bool CanRead => _inner?.CanRead ?? false;
    public override bool CanSeek => _inner?.CanSeek ?? false;
    public override bool CanWrite => false;
    public override long Length => (_inner ?? throw new ObjectDisposedException(nameof(SessionReadStream))).Length;
    public override long Position
    {
        get => (_inner ?? throw new ObjectDisposedException(nameof(SessionReadStream))).Position;
        set => (_inner ?? throw new ObjectDisposedException(nameof(SessionReadStream))).Position = value;
    }
    public override void Flush() => (_inner ?? throw new ObjectDisposedException(nameof(SessionReadStream))).Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) =>
        (_inner ?? throw new ObjectDisposedException(nameof(SessionReadStream))).FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) =>
        (_inner ?? throw new ObjectDisposedException(nameof(SessionReadStream))).Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) =>
        (_inner ?? throw new ObjectDisposedException(nameof(SessionReadStream))).Read(buffer);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        (_inner ?? throw new ObjectDisposedException(nameof(SessionReadStream))).ReadAsync(buffer, cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        (_inner ?? throw new ObjectDisposedException(nameof(SessionReadStream))).ReadAsync(buffer, offset, count, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) =>
        (_inner ?? throw new ObjectDisposedException(nameof(SessionReadStream))).Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Exchange(ref _inner, null)?.Dispose();
            Interlocked.Exchange(ref _release, null)?.Invoke();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _inner, null) is Stream stream) await stream.DisposeAsync();
        Interlocked.Exchange(ref _release, null)?.Invoke();
        GC.SuppressFinalize(this);
    }
}
