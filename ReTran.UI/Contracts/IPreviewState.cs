namespace ReTran_App.Core;

/// <summary>
/// One annotated frame ready for the preview pane: a base64 data-URL JPEG that the App assembled
/// from the preview shared memory after Core's <c>frame.annotated {seq,w,h}</c> notification told it
/// to read the section.
/// Một khung đã ghi chú sẵn cho ô preview: JPEG data-URL base64 do App dựng từ shared memory
/// preview sau khi thông báo <c>frame.annotated {seq,w,h}</c> của Core báo đọc vùng nhớ.
/// </summary>
/// <param name="Seq">Monotonic frame number from Core, restarts at 1 per session. Số khung tăng dần từ Core, bắt đầu lại từ 1 mỗi phiên.</param>
/// <param name="W">Frame width in pixels. / Chiều rộng khung hình theo pixel.</param>
/// <param name="H">Frame height in pixels. / Chiều cao khung hình theo pixel.</param>
/// <param name="JpegBase64">Base64-encoded JPEG payload. Payload JPEG mã hoá base64.</param>
public sealed record PreviewFrame(long Seq, int W, int H, string JpegBase64);

/// <summary>
/// Exposes the latest preview frame and its change notification without allowing UI consumers to publish frames.
/// Expose khung preview mới nhất và thông báo thay đổi mà không cho UI publish khung.
/// </summary>
public interface IPreviewState
{
    /// <summary>Gets the latest published frame, or null before the first frame. Lấy khung mới nhất, hoặc null trước khung đầu tiên.</summary>
    PreviewFrame? Latest { get; }

    /// <summary>Raised after a new frame replaces the latest one. Bắn sau khi khung mới thay thế khung mới nhất.</summary>
    event Action<PreviewFrame>? Changed;
}
