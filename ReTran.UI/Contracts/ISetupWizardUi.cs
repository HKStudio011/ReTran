using ReTran_App.Core;

namespace ReTran_App.Services.Setup;

/// <summary>
/// Extends the Home setup gate with the complete App-owned wizard state, actions, deletion lifecycle, and fresh question snapshots used by Setup and Settings.
/// Mở rộng cổng setup của Home với state, action, lifecycle xoá và snapshot câu hỏi mới do App sở hữu cho Setup và Settings.
/// </summary>
public interface ISetupWizardUi : ISetupUi
{
    /// <summary>Gets the current wizard step. Lấy bước wizard hiện tại.</summary>
    SetupStep Step { get; }
    /// <summary>Gets the current localizable failure, if any. Lấy lỗi bản địa hoá hiện tại nếu có.</summary>
    SetupMessage? Error { get; }
    /// <summary>Gets the current localizable advisory, if any. Lấy thông báo bản địa hoá hiện tại nếu có.</summary>
    SetupMessage? Notice { get; }
    /// <summary>Gets the latest system-check checklist snapshot. Lấy snapshot checklist kiểm tra hệ thống mới nhất.</summary>
    IReadOnlyList<SetupCheckItem> Checks { get; }
    /// <summary>Gets the latest download-progress snapshot. Lấy snapshot tiến độ tải mới nhất.</summary>
    IReadOnlyList<SetupDownloadInfo> Downloads { get; }
    /// <summary>Gets the selected OCR flavor. Lấy flavor OCR đã chọn.</summary>
    OcrFlavor Flavor { get; }
    /// <summary>Gets the active detection model answer. Lấy câu trả lời model detection chính.</summary>
    string? ActiveDet { get; }
    /// <summary>Gets the active v6 recognition model answer. Lấy câu trả lời model recognition v6 chính.</summary>
    string? ActiveRec { get; }
    /// <summary>Gets the active legacy-language model answer. Lấy câu trả lời model ngôn ngữ legacy chính.</summary>
    string? ActiveLang { get; }
    /// <summary>Gets the active local LLM answer. Lấy câu trả lời LLM local chính.</summary>
    string? ActiveLlm { get; }
    /// <summary>Gets the pending flavor switch, if confirmation is required. Lấy lượt đổi flavor đang chờ nếu cần xác nhận.</summary>
    FlavorSwitchInfo? PendingFlavorSwitch { get; }
    /// <summary>Gets whether the current failure offers a CPU-flavor recovery. Cho biết lỗi hiện tại có cho phép chuyển CPU để khôi phục không.</summary>
    bool CanSwitchToCpuFlavor { get; }

    /// <summary>Reloads persisted answers and repeats cheap artifact probes without starting Core, Python, or network work.</summary>
    /// <remarks>Đọc lại câu trả lời đã lưu và probe artifact rẻ mà không start Core, Python hoặc tác vụ mạng.</remarks>
    /// <returns>True when setup or artifact repair is required. True khi cần setup hoặc sửa artifact.</returns>
    bool NeedsSetup();

    /// <summary>Rescans installed OCR models and reloads settings to create a fresh OCR/language question snapshot.</summary>
    /// <remarks>Quét lại model OCR đã cài và đọc lại settings để tạo snapshot câu hỏi OCR/ngôn ngữ mới.</remarks>
    /// <returns>A snapshot computed for this question visit. Snapshot được tính cho lần mở câu hỏi này.</returns>
    SetupOcrQuestionSnapshot GetOcrQuestionSnapshot();

    /// <summary>Reloads the LLM catalog and current settings to create a fresh LLM question snapshot.</summary>
    /// <remarks>Đọc lại catalog LLM và settings hiện tại để tạo snapshot câu hỏi LLM mới.</remarks>
    /// <param name="ct">Token used to cancel the catalog request. Token hủy request catalog.</param>
    /// <returns>A catalog and selection computed for this question visit. Catalog và lựa chọn được tính cho lần mở câu hỏi này.</returns>
    Task<SetupLlmQuestionSnapshot> GetLlmQuestionSnapshotAsync(CancellationToken ct = default);

    /// <summary>Starts or resumes setup; a forced run performs deletion repair and fresh-rerun reset.</summary>
    /// <remarks>Start hoặc resume setup; lượt force thực hiện deletion repair và fresh-rerun reset.</remarks>
    /// <param name="force">Whether to reset wizard answers after deletion repair. Có reset câu trả lời wizard sau deletion repair không.</param>
    /// <param name="ct">Token used to cancel the run. Token hủy lượt chạy.</param>
    /// <returns>A task completing at Done, a question pause, or failure. Task hoàn tất ở Done, điểm dừng câu hỏi hoặc lỗi.</returns>
    Task StartAsync(bool force = false, CancellationToken ct = default);

    /// <summary>Persists OCR answers and advances the wizard. Lưu đáp án OCR và chuyển wizard tiếp.</summary>
    /// <param name="dets">Selected detection models. Các model detection đã chọn.</param>
    /// <param name="activeDet">Active detection model. Model detection chính.</param>
    /// <param name="recs">Selected recognition models. Các model recognition đã chọn.</param>
    /// <param name="activeRec">Active recognition model. Model recognition chính.</param>
    /// <param name="ct">Token used to cancel the continuation. Token hủy bước tiếp tục.</param>
    /// <returns>A task completing at the next pause, Done, or failure. Task hoàn tất ở điểm dừng tiếp, Done hoặc lỗi.</returns>
    Task ContinueWithOcrModelsAsync(IReadOnlyList<string> dets, string activeDet,
        IReadOnlyList<string> recs, string activeRec, CancellationToken ct = default);

    /// <summary>Persists legacy-language answers and advances the wizard. Lưu đáp án ngôn ngữ legacy và chuyển wizard tiếp.</summary>
    /// <param name="langs">Selected legacy recognition models. Các model recognition legacy đã chọn.</param>
    /// <param name="activeLang">Optional active legacy recognition model. Model recognition legacy chính tuỳ chọn.</param>
    /// <param name="ct">Token used to cancel the continuation. Token hủy bước tiếp tục.</param>
    /// <returns>A task completing at the next pause, Done, or failure. Task hoàn tất ở điểm dừng tiếp, Done hoặc lỗi.</returns>
    Task ContinueWithLanguagesAsync(IReadOnlyList<string> langs, string? activeLang, CancellationToken ct = default);

    /// <summary>Persists local LLM answers and advances the wizard. Lưu đáp án LLM local và chuyển wizard tiếp.</summary>
    /// <param name="llmModels">Selected local LLM names. Tên các LLM local đã chọn.</param>
    /// <param name="activeLlm">Optional active local LLM. LLM local chính tuỳ chọn.</param>
    /// <param name="ct">Token used to cancel the continuation. Token hủy bước tiếp tục.</param>
    /// <returns>A task completing at Done or failure. Task hoàn tất ở Done hoặc lỗi.</returns>
    Task ContinueWithLlmModelsAsync(IReadOnlyList<string> llmModels, string? activeLlm, CancellationToken ct = default);

    /// <summary>Confirms the pending flavor replacement and resumes the pipeline. Xác nhận thay flavor đang chờ và chạy tiếp pipeline.</summary>
    /// <param name="ct">Token used to cancel the continuation. Token hủy bước tiếp tục.</param>
    /// <returns>A task completing at the next pause, Done, or failure. Task hoàn tất ở điểm dừng tiếp, Done hoặc lỗi.</returns>
    Task ConfirmFlavorSwitchAsync(CancellationToken ct = default);

    /// <summary>Recovers an unsupported GPU failure by selecting the CPU flavor. Khôi phục lỗi GPU không hỗ trợ bằng cách chọn flavor CPU.</summary>
    /// <param name="ct">Token used to cancel the continuation. Token hủy bước tiếp tục.</param>
    /// <returns>A task completing at the next pause, Done, or failure. Task hoàn tất ở điểm dừng tiếp, Done hoặc lỗi.</returns>
    Task SwitchToCpuFlavorAsync(CancellationToken ct = default);

    /// <summary>Retries the failed wizard operation. Thử lại thao tác wizard bị lỗi.</summary>
    /// <param name="ct">Token used to cancel the retry. Token hủy lượt thử lại.</param>
    /// <returns>A task completing at the next pause, Done, or failure. Task hoàn tất ở điểm dừng tiếp, Done hoặc lỗi.</returns>
    Task RetryAsync(CancellationToken ct = default);

    /// <summary>Exits the app without writing setup state. Thoát app mà không ghi setup state.</summary>
    void Skip();

    /// <summary>Skips setup for this session only when deletion consistency permits it. Bỏ qua setup trong phiên này chỉ khi tính nhất quán deletion cho phép.</summary>
    void SkipForSession();

    /// <summary>Deletes an OCR model and repairs saved selections from the live catalog. Xoá model OCR và sửa lựa chọn đã lưu từ catalog thật.</summary>
    /// <param name="name">Catalog model name. Tên model trong catalog.</param>
    /// <param name="installed">Other installed model names. Tên các model khác còn cài.</param>
    /// <param name="engineActive">Engine-active model names. Tên các model engine đang dùng.</param>
    /// <param name="ct">Token used for the delete request. Token cho request xoá.</param>
    /// <returns>A task completing after deletion reconciliation. Task hoàn tất sau reconcile xoá.</returns>
    Task DeleteOcrModelAsync(string name, IReadOnlyCollection<string> installed,
        IReadOnlyCollection<string> engineActive, CancellationToken ct = default);

    /// <summary>Deletes a GGUF model and repairs saved selections from the live catalog. Xoá model GGUF và sửa lựa chọn đã lưu từ catalog thật.</summary>
    /// <param name="name">Catalog model name. Tên model trong catalog.</param>
    /// <param name="installed">Other installed model names. Tên các model khác còn cài.</param>
    /// <param name="engineActive">Engine-active model names. Tên các model engine đang dùng.</param>
    /// <param name="ct">Token used for the delete request. Token cho request xoá.</param>
    /// <returns>A task completing after deletion reconciliation. Task hoàn tất sau reconcile xoá.</returns>
    Task DeleteLlmModelAsync(string name, IReadOnlyCollection<string> installed,
        IReadOnlyCollection<string> engineActive, CancellationToken ct = default);

}
