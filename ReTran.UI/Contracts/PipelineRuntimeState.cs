namespace ReTran_App.Core;

/// <summary>
/// Shared App-side lifecycle phase for the Core process and its current capture session.
/// Giai đoạn vòng đời dùng chung phía App cho tiến trình Core và phiên capture hiện tại.
/// </summary>
public enum PipelineRuntimePhase
{
    /// <summary>No Core session is active. Không có phiên Core nào đang hoạt động.</summary>
    Stopped,

    /// <summary>Core, models and the first session are being prepared. Core, model và phiên đầu đang được chuẩn bị.</summary>
    Starting,

    /// <summary>Core and models are ready; the preview session is running with OCR idle. Core và model đã sẵn sàng; phiên preview chạy với OCR rảnh.</summary>
    Ready,

    /// <summary>A full capture, OCR and translation session is running. Phiên capture, OCR và dịch đầy đủ đang chạy.</summary>
    Running,

    /// <summary>The preview session is running with OCR idle. Phiên preview đang chạy với OCR rảnh.</summary>
    Paused,

    /// <summary>The current session and Core are being stopped. Phiên hiện tại và Core đang được dừng.</summary>
    Stopping,

    /// <summary>The runtime cannot continue safely and user action is required. Runtime không thể tiếp tục an toàn và cần thao tác của người dùng.</summary>
    Error,
}

/// <summary>
/// Immutable snapshot of the single App-owned pipeline runtime state.
/// Ảnh chụp bất biến của trạng thái pipeline duy nhất do App sở hữu.
/// </summary>
/// <param name="Phase">Current lifecycle phase. Giai đoạn vòng đời hiện tại.</param>
/// <param name="IsBusy">Whether a lifecycle action is in flight. Có thao tác vòng đời nào đang chạy hay không.</param>
/// <param name="ActiveSource">Source of the committed session, or null when none is active. Nguồn của phiên đã commit, hoặc null khi không có phiên.</param>
/// <param name="PendingSource">Most recently requested source retained for the next start. Nguồn được yêu cầu gần nhất dùng cho lần start kế tiếp.</param>
/// <param name="Error">Recoverable-or-terminal runtime error, or null. Lỗi runtime có thể hoặc không thể khôi phục, hoặc null.</param>
public sealed record PipelineRuntimeSnapshot(
    PipelineRuntimePhase Phase,
    bool IsBusy,
    SourceSelection? ActiveSource,
    SourceSelection? PendingSource,
    string? Error);
