using System.Text.Json.Nodes;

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
/// Extends pipeline control with the model/configuration operations, runtime queries, start-error classification, and local LLM startup state used by the UI.
/// Mở rộng pipeline control với các thao tác model/cấu hình, truy vấn runtime, phân loại lỗi start và trạng thái khởi động LLM local mà UI dùng.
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

    /// <summary>Starts a background OCR model download through the existing Core pipeline. Bắt đầu tải nền model OCR qua pipeline Core hiện có.</summary>
    /// <param name="name">Catalog model name. Tên model trong catalog.</param>
    /// <param name="ct">Token used to cancel the request. Token hủy request.</param>
    /// <returns>A task completing when Core accepts the download. Task hoàn tất khi Core chấp nhận lượt tải.</returns>
    Task DownloadOcrModelAsync(string name, CancellationToken ct);

    /// <summary>Applies an OCR pair only while idle, returning false when the change is deferred. Chỉ áp cặp OCR khi pipeline rảnh, trả false khi thay đổi bị hoãn.</summary>
    /// <param name="det">Detection model name. Tên model detection.</param>
    /// <param name="rec">Recognition model name. Tên model recognition.</param>
    /// <param name="ct">Token used to cancel the request. Token hủy request.</param>
    /// <returns>True when applied immediately; false when deferred to the next start. True khi áp ngay; false khi hoãn tới lần start tiếp theo.</returns>
    Task<bool> ApplyOcrPairIfIdleAsync(string det, string rec, CancellationToken ct);

    /// <summary>Reads the sidecar OCR configuration schema. Đọc schema cấu hình OCR từ sidecar.</summary>
    /// <param name="ct">Token used to cancel the request. Token hủy request.</param>
    /// <returns>The schema entries in sidecar order. Các mục schema theo thứ tự sidecar.</returns>
    Task<IReadOnlyList<OcrParamSpec>> GetOcrConfigSchemaAsync(CancellationToken ct);

    /// <summary>Replaces the sidecar OCR override map before Settings persists the accepted values. Thay map ghi đè OCR của sidecar trước khi Settings lưu các giá trị được chấp nhận.</summary>
    /// <param name="values">Complete desired override map; absent keys use defaults. Map ghi đè mong muốn đầy đủ; key vắng dùng mặc định.</param>
    /// <param name="ct">Token used to cancel the request. Token hủy request.</param>
    /// <returns>The live and deferred configuration outcome. Kết quả cấu hình áp ngay và bị hoãn.</returns>
    Task<OcrConfigSetResult> SetOcrConfigAsync(
        IReadOnlyDictionary<string, JsonNode?> values, CancellationToken ct);

    /// <summary>Starts a background GGUF download through the existing Core pipeline. Bắt đầu tải nền GGUF qua pipeline Core hiện có.</summary>
    /// <param name="name">Catalog model name. Tên model trong catalog.</param>
    /// <param name="ct">Token used to cancel the request. Token hủy request.</param>
    /// <returns>A task completing when Core accepts the download. Task hoàn tất khi Core chấp nhận lượt tải.</returns>
    Task DownloadLlmModelAsync(string name, CancellationToken ct);

    /// <summary>Marks an installed GGUF active for local translation. Đánh dấu GGUF đã cài làm model active cho dịch local.</summary>
    /// <param name="name">Installed catalog model name. Tên model đã cài trong catalog.</param>
    /// <param name="ct">Token used to cancel the request. Token hủy request.</param>
    /// <returns>A task completing after Core accepts the selection. Task hoàn tất sau khi Core chấp nhận lựa chọn.</returns>
    Task SetLlmModelAsync(string name, CancellationToken ct);

    /// <summary>Checks the selected llama.cpp flavor against the newest runtime release. Kiểm tra flavor llama.cpp đã chọn với release runtime mới nhất.</summary>
    /// <param name="flavor">Runtime flavor: <c>cuda</c> or <c>cpu</c>. Flavor runtime: <c>cuda</c> hoặc <c>cpu</c>.</param>
    /// <param name="ct">Token used to cancel the request. Token hủy request.</param>
    /// <returns>The installed and latest tags. Tag đã cài và mới nhất.</returns>
    Task<LlmRuntimeCheckInfo> CheckLlmRuntimeAsync(string flavor, CancellationToken ct);

    /// <summary>Starts a background llama.cpp runtime install, repair, or update. Bắt đầu cài, sửa hoặc cập nhật nền runtime llama.cpp.</summary>
    /// <param name="flavor">Runtime flavor: <c>cuda</c> or <c>cpu</c>. Flavor runtime: <c>cuda</c> hoặc <c>cpu</c>.</param>
    /// <param name="ct">Token used to cancel the request. Token hủy request.</param>
    /// <returns>The accepted download attempt ID, or zero for an older Core. ID lượt tải được chấp nhận, hoặc 0 với Core cũ.</returns>
    Task<long> DownloadLlmRuntimeAsync(string flavor, CancellationToken ct);

    /// <summary>Reads the lazy local llama.cpp server state. Đọc trạng thái server llama.cpp local khởi động lười.</summary>
    /// <param name="ct">Token used to cancel the request. Token hủy request.</param>
    /// <returns>The current server lifecycle state. Trạng thái vòng đời server hiện tại.</returns>
    Task<LlmServerStatusInfo> GetLlmServerStatusAsync(CancellationToken ct);
}
