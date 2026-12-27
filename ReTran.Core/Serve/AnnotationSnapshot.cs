namespace ReTran.Core.Serve;

using ReTran.Core.Capture;

/// <summary>
/// One text region to draw on the annotated frame, in coordinates normalized to 0–1 of the
/// captured frame and rounded to 1/1000 for the shared wire and annotation path.
/// Một vùng text cần vẽ lên khung đã ghi chú, toạ độ chuẩn hoá 0–1 theo khung chụp và làm tròn
/// 1/1000 cho đường wire và annotation dùng chung.
/// </summary>
/// <param name="X">Left edge (0–1, 1/1000). Cạnh trái (0–1, 1/1000).</param>
/// <param name="Y">Top edge (0–1, 1/1000). Cạnh trên (0–1, 1/1000).</param>
/// <param name="W">Width (0–1, 1/1000). Chiều rộng (0–1, 1/1000).</param>
/// <param name="H">Height (0–1, 1/1000). Chiều cao (0–1, 1/1000).</param>
/// <param name="Text">OCR text under the box. Text OCR dưới box.</param>
/// <param name="Translated">Translation, or <see langword="null"/> while none exists. Bản dịch, hoặc <see langword="null"/> khi chưa có.</param>
/// <param name="IsParagraph">True when the box is a merged multi-line paragraph block (spec 2026-11-01). Đúng khi box là block đoạn văn gộp nhiều dòng (spec 2026-11-01).</param>
/// <param name="BackgroundColor">Validated <c>#RRGGBB</c> background color, or <see langword="null"/> to use the renderer palette. Màu nền <c>#RRGGBB</c> đã kiểm tra, hoặc <see langword="null"/> để dùng bảng màu của renderer.</param>
/// <param name="TextColor">Validated <c>#RRGGBB</c> text color, or <see langword="null"/> to use the renderer palette. Màu chữ <c>#RRGGBB</c> đã kiểm tra, hoặc <see langword="null"/> để dùng bảng màu của renderer.</param>
public sealed record AnnotBox(
    double X, double Y, double W, double H, string Text, string? Translated, bool IsParagraph = false,
    string? BackgroundColor = null, string? TextColor = null);

/// <summary>
/// Immutable set of text regions for one captured frame, with the frame size the coordinates
/// refer to. Tập bất biến các vùng text cho một khung chụp, kèm kích thước khung mà toạ độ tham chiếu.
/// </summary>
/// <param name="FrameWidth">Captured frame width in pixels. Chiều rộng khung chụp (pixel).</param>
/// <param name="FrameHeight">Captured frame height in pixels. Chiều cao khung chụp (pixel).</param>
/// <param name="Boxes">All visible text regions (may be empty). Toàn bộ vùng text đang thấy (có thể rỗng).</param>
/// <param name="CornerTicks">Whether this snapshot requests four corner ticks around its text boxes. Snapshot này có yêu cầu bốn tick góc quanh các hộp văn bản hay không.</param>
/// <param name="Appearance">Optional immutable session appearance; <see langword="null"/> means Off for old snapshots. Appearance session bất biến tùy chọn; <see langword="null"/> nghĩa là Off cho snapshot cũ.</param>
public sealed record AnnotSnapshot(
    int FrameWidth,
    int FrameHeight,
    IReadOnlyList<AnnotBox> Boxes,
    bool CornerTicks = true,
    OverlayAppearance? Appearance = null);

/// <summary>
/// Thread-safe hand-off slot between the translation cycle (writer) and the annotation loop
/// (reader): each publish replaces the previous snapshot. Khe giao giữa luồng dịch (người ghi)
/// và vòng ghi chú khung (người đọc): mỗi lần publish ghi đè snapshot trước đó.
/// </summary>
public sealed class AnnotationSnapshot
{
    private readonly object _sync = new();
    private AnnotSnapshot? _latest;

    /// <summary>
    /// Publishes the current box list, replacing any previous snapshot. Đăng bố danh sách box
    /// hiện tại, thay snapshot trước đó.
    /// </summary>
    /// <param name="frameWidth">Captured frame width in pixels. Chiều rộng khung chụp (pixel).</param>
    /// <param name="frameHeight">Captured frame height in pixels. Chiều cao khung chụp (pixel).</param>
    /// <param name="boxes">Text regions (copied, so callers may reuse their list). Vùng text (được sao chép, người gọi dùng lại list cũng không sao).</param>
    /// <param name="cornerTicks">Whether this snapshot requests four corner ticks around its text boxes. Snapshot này có yêu cầu bốn tick góc quanh các hộp văn bản hay không.</param>
    /// <param name="appearance">Optional immutable appearance for this session. Appearance bất biến tùy chọn của phiên này.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="boxes"/> is null. Ném khi <paramref name="boxes"/> là null.</exception>
    public void Publish(int frameWidth, int frameHeight, IReadOnlyList<AnnotBox> boxes,
        bool cornerTicks = true, OverlayAppearance? appearance = null)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        var snapshot = new AnnotSnapshot(frameWidth, frameHeight, boxes.ToArray(), cornerTicks, appearance);
        lock (_sync) _latest = snapshot;
    }

    /// <summary>
    /// Returns the latest published snapshot, or <see langword="null"/> before the first publish.
    /// Trả snapshot mới nhất đăng bố, hoặc <see langword="null"/> trước lần đầu tiên.
    /// </summary>
    /// <returns>The latest snapshot, or <see langword="null"/> when nothing was published yet. Snapshot mới nhất, hoặc <see langword="null"/> khi chưa đăng gì.</returns>
    public AnnotSnapshot? TryGet()
    {
        lock (_sync) return _latest;
    }
}

/// <summary>
/// Annotated frame: JPEG bytes plus the output size. Khung đã ghi chú: byte JPEG kèm kích thước
/// đầu ra.
/// </summary>
/// <param name="Jpeg">JPEG-encoded frame (quality 70). Khung mã hoá JPEG (quality 70).</param>
/// <param name="Width">Output width in pixels (≤ 1280). Chiều rộng đầu ra (pixel, ≤ 1280).</param>
/// <param name="Height">Output height in pixels. Chiều cao đầu ra (pixel).</param>
public sealed record AnnotatedFrame(byte[] Jpeg, int Width, int Height);

/// <summary>
/// Renders a captured frame with its text boxes and translations as <see cref="AnnotatedFrame"/>
/// (single source of truth for the local preview). Vẽ khung chụp
/// kèm box text và bản dịch thành <see cref="AnnotatedFrame"/> (nguồn sự thật duy nhất cho
/// preview local).
/// </summary>
public interface IFrameAnnotator
{
    /// <summary>
    /// Annotates one frame: downscale to at most 1280 wide, draw boxes/translations when a
    /// snapshot is available, encode JPEG quality 70. Ghi chú một khung: thu nhỏ về tối đa 1280
    /// rộng, vẽ box/bản dịch khi có snapshot, mã hoá JPEG quality 70.
    /// </summary>
    /// <param name="frame">Captured BGRA frame (caller keeps ownership; it is not copied).
    /// Khung BGRA đã chụp (người gọi giữ quyền sở hữu; khung không được sao chép).</param>
    /// <param name="snapshot">Text regions to draw, or <see langword="null"/> for a plain frame. Vùng text cần vẽ, hoặc <see langword="null"/> cho khung thường.</param>
    /// <returns>The annotated frame (JPEG bytes + output size). Khung đã ghi chú (bytes JPEG + kích thước đầu ra).</returns>
    AnnotatedFrame Annotate(Frame frame, AnnotSnapshot? snapshot);
}
