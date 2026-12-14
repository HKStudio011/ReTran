using ReTran_App.Core;

namespace ReTran_App.Services.Setup;

/// <summary>
/// Wizard step currently shown by setup.
/// Bước wizard mà màn hình setup đang hiển thị.
/// </summary>
public enum SetupStep
{
    /// <summary>Running the hard system gates. Đang chạy các cổng kiểm tra hệ thống cứng.</summary>
    Checking,
    /// <summary>Waiting for OCR detection/recognition selections. Đang chờ lựa chọn model det/rec OCR.</summary>
    ChoosingOcrModels,
    /// <summary>Waiting for optional legacy-language selections. Đang chờ lựa chọn ngôn ngữ legacy tuỳ chọn.</summary>
    ChoosingLanguages,
    /// <summary>Waiting for optional local LLM selections. Đang chờ lựa chọn LLM local tuỳ chọn.</summary>
    ChoosingLlmModels,
    /// <summary>Re-verifying bundled files. Đang xác minh lại các file đi kèm.</summary>
    VerifyingFiles,
    /// <summary>Syncing the OCR sidecar environment. Đang sync môi trường sidecar OCR.</summary>
    Syncing,
    /// <summary>Waiting for explicit confirmation before replacing the installed flavor. Đang chờ xác nhận rõ ràng trước khi thay flavor đã cài.</summary>
    ConfirmingFlavorSwitch,
    /// <summary>Restarting Core and verifying the OCR sidecar. Đang khởi động lại Core và xác minh sidecar OCR.</summary>
    VerifyingSidecar,
    /// <summary>Downloading the selected llama.cpp runtime. Đang tải runtime llama.cpp đã chọn.</summary>
    DownloadingLlmRuntime,
    /// <summary>Downloading selected OCR and GGUF models. Đang tải các model OCR và GGUF đã chọn.</summary>
    DownloadingModels,
    /// <summary>Applying selected models to app settings. Đang áp dụng các model đã chọn vào settings app.</summary>
    Applying,
    /// <summary>The wizard finished and persisted completion. Wizard đã hoàn tất và lưu trạng thái hoàn thành.</summary>
    Done,
    /// <summary>A wizard step failed. Một bước wizard đã thất bại.</summary>
    Failed,
}

/// <summary>
/// OCR wheel flavor selected for this machine.
/// Flavor wheel OCR được chọn cho máy này.
/// </summary>
public enum OcrFlavor
{
    /// <summary>CUDA paddlepaddle-gpu wheel. Wheel paddlepaddle-gpu dùng CUDA.</summary>
    Gpu,
    /// <summary>Portable paddlepaddle CPU wheel. Wheel paddlepaddle CPU portable.</summary>
    Cpu,
}

/// <summary>
/// Pending installed/target flavor pair that requires user confirmation.
/// Cặp flavor đã cài/đích đang chờ user xác nhận.
/// </summary>
/// <param name="Installed">Flavor currently installed in the venv. Flavor hiện đang cài trong venv.</param>
/// <param name="Target">Flavor selected by the current system check. Flavor do lượt kiểm tra hệ thống hiện tại chọn.</param>
public sealed record FlavorSwitchInfo(OcrFlavor Installed, OcrFlavor Target);

/// <summary>
/// Immutable progress snapshot for one wizard download row.
/// Snapshot tiến độ bất biến cho một dòng tải trong wizard.
/// </summary>
/// <param name="Name">Model or runtime display name. Tên hiển thị model hoặc runtime.</param>
/// <param name="ReceivedBytes">Bytes received so far. Số byte đã nhận.</param>
/// <param name="TotalBytes">Total bytes, or zero when unknown. Tổng byte, hoặc 0 khi chưa biết.</param>
/// <param name="BytesPerSec">Current bytes per second, or null when unavailable. Tốc độ byte/giây hiện tại, hoặc null khi chưa có.</param>
/// <param name="Index">One-based model index, or zero to hide the counter. Vị trí model bắt đầu từ 1, hoặc 0 để ẩn bộ đếm.</param>
/// <param name="Total">Total selected downloads, or zero to hide the counter. Tổng lượt tải đã chọn, hoặc 0 để ẩn bộ đếm.</param>
public sealed record SetupDownloadInfo(
    string Name, long ReceivedBytes, long TotalBytes, double? BytesPerSec,
    int Index = 0, int Total = 0);

/// <summary>
/// One legacy-language row and its selectable recognition-model variants.
/// Một dòng ngôn ngữ legacy và các biến thể model recognition có thể chọn.
/// </summary>
/// <param name="PrimaryLang">Primary language code for the row. Mã ngôn ngữ chính của dòng.</param>
/// <param name="Variants">Recognition model variants in catalog order. Các biến thể model recognition theo thứ tự catalog.</param>
public sealed record LanguageChoice(string PrimaryLang, IReadOnlyList<string> Variants);

/// <summary>
/// Preselection for a required OCR checkbox group.
/// Preselection cho một nhóm checkbox OCR bắt buộc.
/// </summary>
/// <param name="Ticked">Selected model names in candidate order. Tên model được chọn theo thứ tự ứng viên.</param>
/// <param name="Locked">Installed names whose checkboxes are disabled. Tên đã cài có checkbox bị vô hiệu hoá.</param>
/// <param name="Active">Active selected model. Model đang được chọn làm chính.</param>
public sealed record ModelPreselect(IReadOnlyList<string> Ticked, IReadOnlyList<string> Locked, string Active);

/// <summary>
/// Preselection for an optional language or LLM checkbox group.
/// Preselection cho nhóm checkbox ngôn ngữ hoặc LLM tuỳ chọn.
/// </summary>
/// <param name="Ticked">Selected model names in candidate order. Tên model được chọn theo thứ tự ứng viên.</param>
/// <param name="Locked">Installed names whose checkboxes are disabled. Tên đã cài có checkbox bị vô hiệu hoá.</param>
/// <param name="Active">Active selected model, or null for an empty selection. Model đang chọn làm chính, hoặc null khi không chọn.</param>
public sealed record SetupOptionalModelPreselection(
    IReadOnlyList<string> Ticked, IReadOnlyList<string> Locked, string? Active);

/// <summary>
/// Fresh App-computed data for the OCR and language questions, without exposing catalog or filesystem implementations.
/// Dữ liệu mới do App tính cho câu hỏi OCR và ngôn ngữ, không expose implementation catalog hay filesystem.
/// </summary>
/// <param name="DetModels">Detection candidates in catalog order. Ứng viên detection theo thứ tự catalog.</param>
/// <param name="RecModels">V6 recognition candidates in catalog order. Ứng viên recognition v6 theo thứ tự catalog.</param>
/// <param name="Languages">Legacy-language rows in catalog order. Các dòng ngôn ngữ legacy theo thứ tự catalog.</param>
/// <param name="ModelSizesMb">Published sizes keyed by model name. Dung lượng công bố theo tên model.</param>
/// <param name="InstalledModels">Strictly installed OCR model names from the latest disk scan. Tên model OCR đã cài chặt theo lượt quét đĩa mới nhất.</param>
/// <param name="DetSelection">Detection preselection. Preselection detection.</param>
/// <param name="RecSelection">Recognition preselection. Preselection recognition.</param>
/// <param name="LanguageSelection">Optional language preselection. Preselection ngôn ngữ tuỳ chọn.</param>
/// <param name="LanguageVariants">Default variant keyed by primary language. Biến thể mặc định theo ngôn ngữ chính.</param>
public sealed record SetupOcrQuestionSnapshot(
    IReadOnlyList<string> DetModels,
    IReadOnlyList<string> RecModels,
    IReadOnlyList<LanguageChoice> Languages,
    IReadOnlyDictionary<string, float> ModelSizesMb,
    IReadOnlyCollection<string> InstalledModels,
    ModelPreselect DetSelection,
    ModelPreselect RecSelection,
    SetupOptionalModelPreselection LanguageSelection,
    IReadOnlyDictionary<string, string> LanguageVariants);

/// <summary>
/// Fresh App-computed LLM catalog and preselection for one visit to the LLM question.
/// Catalog LLM và preselection mới do App tính cho một lần mở câu hỏi LLM.
/// </summary>
/// <param name="Models">Current catalog entries in declaration order. Các mục catalog hiện tại theo thứ tự khai báo.</param>
/// <param name="Selection">Selection derived from the same catalog and current settings. Lựa chọn suy từ cùng catalog và settings hiện tại.</param>
public sealed record SetupLlmQuestionSnapshot(
    IReadOnlyList<LlmModelInfo> Models, SetupOptionalModelPreselection Selection);
