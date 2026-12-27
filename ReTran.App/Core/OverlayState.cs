using ReTran_App.Services.Appearance;

namespace ReTran_App.Core;

/// <summary>
/// A single OCR text box with 0–1 relative coordinates and its translation.
/// Một hộp văn bản OCR với tọa độ tương đối 0–1 và bản dịch của nó.
/// </summary>
/// <param name="X">Left edge as a fraction of frame width. / Cạnh trái theo tỉ lệ chiều rộng khung hình.</param>
/// <param name="Y">Top edge as a fraction of frame height. / Cạnh trên theo tỉ lệ chiều cao khung hình.</param>
/// <param name="W">Width as a fraction of frame width. / Chiều rộng theo tỉ lệ chiều rộng khung hình.</param>
/// <param name="H">Height as a fraction of frame height. / Chiều cao theo tỉ lệ chiều cao khung hình.</param>
/// <param name="Text">Recognized source text. / Văn bản gốc được nhận dạng.</param>
/// <param name="Translated">Translated text for display. / Văn bản dịch để hiển thị.</param>
/// <param name="IsParagraph">True when the box is a merged multi-line block; false for a single line. Đúng khi hộp là khối nhiều dòng đã gộp; sai với một dòng đơn.</param>
/// <param name="BackgroundColor">Validated <c>#RRGGBB</c> background color, or <see langword="null"/> to use the renderer palette. Màu nền <c>#RRGGBB</c> đã kiểm tra, hoặc <see langword="null"/> để dùng bảng màu của renderer.</param>
/// <param name="TextColor">Validated <c>#RRGGBB</c> text color, or <see langword="null"/> to use the renderer palette. Màu chữ <c>#RRGGBB</c> đã kiểm tra, hoặc <see langword="null"/> để dùng bảng màu của renderer.</param>
public sealed record OverlayBox(
    double X, double Y, double W, double H, string Text, string Translated, bool IsParagraph = false,
    string? BackgroundColor = null, string? TextColor = null);

/// <summary>
/// One annotated frame: dimensions, capture timestamp and its text boxes.
/// Một khung hình đã chú thích: kích thước, thời điểm chụp và các hộp văn bản.
/// </summary>
/// <param name="FrameWidth">Frame width in pixels. / Chiều rộng khung hình theo pixel.</param>
/// <param name="FrameHeight">Frame height in pixels. / Chiều cao khung hình theo pixel.</param>
/// <param name="TimestampUtc">Capture time in UTC. / Thời điểm chụp theo giờ UTC.</param>
/// <param name="Boxes">Text boxes spotted on this frame. / Các hộp văn bản phát hiện trên khung hình này.</param>
/// <param name="CornerTicks">Whether this frame requests four corner ticks around its text boxes. / Khung hình này có yêu cầu bốn tick góc quanh các hộp văn bản hay không.</param>
/// <param name="Appearance">Optional immutable session appearance; <see langword="null"/> means Off for old frames. / Appearance session bất biến tùy chọn; <see langword="null"/> nghĩa là Off cho frame cũ.</param>
public sealed record OverlayFrame(
    int FrameWidth,
    int FrameHeight,
    DateTime TimestampUtc,
    IReadOnlyList<OverlayBox> Boxes,
    bool CornerTicks = true,
    OverlayAppearanceSnapshot? Appearance = null);

/// <summary>
/// Single source of truth every UI surface reads for the latest overlay frame.
/// Nguồn sự thật duy nhất mọi bề mặt UI đọc để lấy khung overlay mới nhất.
/// </summary>
public sealed class OverlayState
{
    private readonly object _gate = new();
    private readonly AppWallpaperStore? _wallpaperStore;
    private OverlayFrame? _latest;
    private IDisposable? _sceneWallpaperLease;

    // Internal resolver shared with the loopback feed; no source asset lookup crosses this boundary.
    // Resolver nội bộ dùng chung với feed loopback; không lookup source asset nào đi qua boundary này.
    internal AppWallpaperStore? WallpaperStore => _wallpaperStore;

    /// <summary>
    /// Creates an empty overlay state without a session-copy resolver.
    /// Tạo overlay state rỗng không có session-copy resolver.
    /// </summary>
    public OverlayState()
    {
    }

    /// <summary>
    /// Creates an empty overlay state that retains the latest frame's wallpaper until replacement or <see cref="Clear"/>.
    /// Tạo overlay state rỗng giữ wallpaper của frame mới nhất tới khi bị thay thế hoặc <see cref="Clear"/>.
    /// </summary>
    /// <param name="wallpaperStore">The same App-owned store used by the pipeline controller. Store do App sở hữu, dùng chung với pipeline controller.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="wallpaperStore"/> is null. Ném khi <paramref name="wallpaperStore"/> là null.</exception>
    public OverlayState(AppWallpaperStore wallpaperStore)
    {
        _wallpaperStore = wallpaperStore ?? throw new ArgumentNullException(nameof(wallpaperStore));
    }

    /// <summary>
    /// The latest published frame, or <see langword="null"/> when nothing was published yet or the
    /// feed was cleared by <see cref="Clear"/>. <see langword="null"/> means "empty snapshot".
    /// Khung hình mới nhất đã xuất bản, hoặc <see langword="null"/> khi chưa có gì được xuất bản hay
    /// feed vừa bị <see cref="Clear"/> xóa. <see langword="null"/> nghĩa là "snapshot rỗng".
    /// </summary>
    public OverlayFrame? Latest
    {
        get { lock (_gate) return _latest; }
    }

    /// <summary>
    /// Raised after each published frame replaces the latest one.
    /// Được kích hoạt sau mỗi khung hình xuất bản thay thế khung mới nhất.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Replaces the latest frame under a lock (drops the frame if the lock is busy) then invokes <see cref="Changed"/>.
    /// When wallpaper is present, acquires its scene lease before publishing, releases the replaced scene lease,
    /// and falls back to <c>HasWallpaper=false</c> when no eligible immutable session copy can be leased.
    /// Thay thế khung mới nhất dưới khóa (bỏ khung nếu khóa đang bận) rồi kích hoạt <see cref="Changed"/>.
    /// Khi có wallpaper, acquire scene lease trước khi publish, release lease của scene bị thay thế và fallback
    /// <c>HasWallpaper=false</c> nếu không lease được immutable session copy còn eligible.
    /// </summary>
    /// <param name="frame">The frame to publish. / Khung hình cần xuất bản.</param>
    public void Publish(OverlayFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        IDisposable? newSceneLease = null;
        if (_wallpaperStore is not null && frame.Appearance is { HasWallpaper: true } appearance)
        {
            newSceneLease = _wallpaperStore.AcquireSessionReference(appearance.Revision);
            if (newSceneLease is null)
                frame = frame with { Appearance = appearance with { HasWallpaper = false } };
        }

        if (!Monitor.TryEnter(_gate))
        {
            newSceneLease?.Dispose();
            return;
        }
        IDisposable? oldSceneLease;
        try
        {
            oldSceneLease = _sceneWallpaperLease;
            _sceneWallpaperLease = newSceneLease;
            _latest = frame;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
        oldSceneLease?.Dispose();
        Changed?.Invoke();
    }

    /// <summary>
    /// Drops the latest frame so the overlay feed reads as empty, then invokes <see cref="Changed"/>
    /// exactly once — and does nothing at all (no event) when nothing was stored. Unlike
    /// <see cref="Publish"/> this blocks on the lock instead of giving up: <c>Clear</c> is not a
    /// hot per-frame path, and <c>Publish</c> never invokes handlers while holding the lock, so a
    /// blocking wait can never be pinned by a frame publisher. <see cref="Latest"/> becoming
    /// <see langword="null"/> is the contract a late subscriber (e.g. an OBS Browser Source that
    /// connects after the pipeline stopped) relies on to get an empty snapshot instead of a finished
    /// session's text. Clearing a stored frame also releases its scene wallpaper lease so retired
    /// immutable copies can be deleted after their remaining session/OBS references finish.
    /// Bỏ khung mới nhất để feed overlay đọc như rỗng, rồi kích hoạt <see cref="Changed"/> đúng một
    /// lần — và hoàn toàn không làm gì (không nổ event) khi chưa có gì được lưu. Khác
    /// <see cref="Publish"/>, method này chặn trên khóa thay vì bỏ qua: <c>Clear</c> không phải
    /// đường nóng cho từng khung hình, và <c>Publish</c> không gọi handler khi đang giữ khóa nên
    /// việc chờ blocking không thể bị một bên publish khung giữ mãi. <see cref="Latest"/> thành
    /// <see langword="null"/> là hợp đồng mà một subscriber kết nối muộn (ví dụ OBS Browser Source
    /// kết nối sau khi pipeline đã dừng) dựa vào để nhận snapshot rỗng thay vì chữ của phiên cũ.
    /// Xóa frame đã lưu cũng release scene wallpaper lease để immutable copy đã retire có thể bị xóa
    /// sau khi các session/OBS reference còn lại kết thúc.
    /// </summary>
    public void Clear()
    {
        IDisposable? oldSceneLease;
        lock (_gate)
        {
            if (_latest is null) return;
            _latest = null;
            oldSceneLease = _sceneWallpaperLease;
            _sceneWallpaperLease = null;
        }
        oldSceneLease?.Dispose();
        Changed?.Invoke();
    }
}
