namespace ReTran_App.Core;

/// <summary>
/// App-visible state of one local LLM prewarm and pipeline-start attempt.
/// Trạng thái hiển thị phía App của một lượt prewarm LLM local và start pipeline.
/// </summary>
/// <param name="Attempt">Core server-start attempt. Attempt start server do Core cấp.</param>
/// <param name="Model">Catalog model being loaded. Model trong catalog đang được nạp.</param>
/// <param name="Phase">Current loading/finalizing/ready/cancelling/error phase. Giai đoạn loading/finalizing/ready/cancelling/error hiện tại.</param>
/// <param name="BytesLoaded">High-water IO bytes read, or null. Mức cao nhất của byte IO đã đọc, hoặc null.</param>
/// <param name="BytesTotal">GGUF byte size, or null. Kích thước GGUF bằng byte, hoặc null.</param>
/// <param name="BytesPerSec">Measured IO speed, or null. Tốc độ IO đo được, hoặc null.</param>
/// <param name="ProgressAvailable">Whether determinate progress is available. Có tiến trình xác định khả dụng hay không.</param>
/// <param name="Error">Startup error shown until the user closes the popup. Lỗi khởi động hiển thị tới khi đóng popup.</param>
public sealed record LlmStartupInfo(
    long Attempt, string Model, string Phase, long? BytesLoaded, long? BytesTotal,
    double? BytesPerSec, bool ProgressAvailable, string? Error)
{
    /// <summary>App-local startup identity, including the pre-accept phase when <see cref="Attempt"/> is zero. Định danh khởi động local của App, gồm cả giai đoạn trước accept khi <see cref="Attempt"/> bằng 0.</summary>
    public long Generation { get; init; }
}

/// <summary>
/// Generation-scoped visibility rules for the shared startup popup.
/// Quy tắc hiển thị popup khởi động dùng chung theo generation.
/// </summary>
internal static class LlmStartupModalState
{
    internal static bool IsVisible(LlmStartupInfo? info, long? dismissedGeneration) =>
        info is not null && !(info.Phase == "error" && info.Generation == dismissedGeneration);
}

/// <summary>
/// Extends pipeline control with the model/runtime queries, start-error classification, and local LLM startup state used by the UI.
/// Mở rộng pipeline control với các truy vấn model/runtime, phân loại lỗi start và trạng thái khởi động LLM local mà UI dùng.
/// </summary>
public interface IPipelineUi : IPipelineControl
{
    /// <summary>Stop reason relayed when the Core process ends on its own. Lý do dừng được chuyển tiếp khi tiến trình Core tự kết thúc.</summary>
    const string CoreExitedReason = "core-exited";

    /// <summary>Lists the OCR catalog with installed and active-state flags. Liệt kê catalog OCR kèm cờ đã cài và đang dùng.</summary>
    /// <param name="ct">Token used to cancel the call. Token hủy lời gọi.</param>
    /// <returns>The catalog entries in sidecar order. Các mục catalog theo thứ tự sidecar.</returns>
    Task<IReadOnlyList<OcrModelInfo>> ListOcrModelsAsync(CancellationToken ct);

    /// <summary>Lists the local GGUF catalog with installed and active-state flags. Liệt kê catalog GGUF local kèm cờ đã cài và đang dùng.</summary>
    /// <param name="ct">Token used to cancel the call. Token hủy lời gọi.</param>
    /// <returns>The catalog entries in declaration order. Các mục catalog theo thứ tự khai báo.</returns>
    Task<IReadOnlyList<LlmModelInfo>> ListLlmModelsAsync(CancellationToken ct);

    /// <summary>Reads the installed llama.cpp runtime state. Đọc trạng thái runtime llama.cpp đã cài.</summary>
    /// <param name="ct">Token used to cancel the call. Token hủy lời gọi.</param>
    /// <param name="flavor">Optional runtime flavor selection. Flavor runtime tùy chọn cần kiểm tra.</param>
    /// <returns>The runtime status. Trạng thái runtime.</returns>
    Task<LlmRuntimeStatusInfo> GetLlmRuntimeStatusAsync(CancellationToken ct, string? flavor = null);

    /// <summary>Classifies Core's missing OCR model-pair start error. Phân loại lỗi start thiếu cặp model OCR của Core.</summary>
    /// <param name="ex">The caught exception, or null. Exception vừa bắt, hoặc null.</param>
    /// <returns>True only for the OCR model-missing rejection. True chỉ với lỗi từ chối thiếu model OCR.</returns>
    bool IsOcrModelMissing(Exception? ex);

    /// <summary>Classifies Core's missing local LLM model or runtime start error. Phân loại lỗi start thiếu model hoặc runtime LLM local của Core.</summary>
    /// <param name="ex">The caught exception, or null. Exception vừa bắt, hoặc null.</param>
    /// <returns>True only for the LLM model/runtime-missing rejection. True chỉ với lỗi từ chối thiếu model/runtime LLM.</returns>
    bool IsLlmComponentMissing(Exception? ex);

    /// <summary>Gets the current startup snapshot, or null when the popup is closed. Lấy snapshot khởi động hiện tại, hoặc null khi popup đã đóng.</summary>
    LlmStartupInfo? LlmStartup { get; }

    /// <summary>Raised when the startup snapshot appears, changes, or closes. Bắn khi snapshot khởi động xuất hiện, thay đổi hoặc đóng.</summary>
    event Action? LlmStartupChanged;

    /// <summary>Cancels only the specified startup generation, leaving newer starts untouched. Chỉ hủy generation khởi động được chỉ định, không ảnh hưởng lượt start mới hơn.</summary>
    /// <param name="generation">Generation captured from the displayed snapshot. Generation đọc từ snapshot đang hiển thị.</param>
    /// <param name="ct">Token used to cancel waiting for cleanup, not the cleanup itself. Token hủy việc chờ cleanup, không hủy chính cleanup.</param>
    /// <returns>A task that completes after acknowledged rollback, or immediately for a stale generation. Task hoàn tất sau rollback được xác nhận, hoặc ngay nếu generation đã cũ.</returns>
    Task CancelLlmStartupAsync(long generation, CancellationToken ct);
}
