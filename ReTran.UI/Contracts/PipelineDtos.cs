namespace ReTran_App.Core;

/// <summary>
/// Capture source chosen by the user for one pipeline session.
/// Nguồn capture do người dùng chọn cho một phiên pipeline.
/// </summary>
/// <param name="UseWindow">True to capture a window, false to capture a monitor. True để capture cửa sổ, false để capture màn hình.</param>
/// <param name="Monitor">Zero-based monitor index used when <paramref name="UseWindow"/> is false. Chỉ số màn hình (bắt đầu từ 0) dùng khi <paramref name="UseWindow"/> là false.</param>
/// <param name="HwndHex">Window handle as a hex string (<c>0x…</c>) used when <paramref name="UseWindow"/> is true. Handle cửa sổ dạng chuỗi hex (<c>0x…</c>) dùng khi <paramref name="UseWindow"/> là true.</param>
/// <param name="UseHook">True to capture through the game hook while retaining HWND anchoring. True để capture qua game hook trong khi vẫn neo theo HWND.</param>
/// <param name="ProcessId">Inspected game process ID, or zero before inspection. PID của game đã inspect, hoặc zero trước khi inspect.</param>
public sealed record SourceSelection(
    bool UseWindow,
    int Monitor,
    string? HwndHex,
    bool UseHook = false,
    int ProcessId = 0);

/// <summary>
/// One display monitor offered as a capture source. Một màn hình được liệt kê làm nguồn capture.
/// </summary>
/// <param name="Id">Zero-based monitor index. Chỉ số màn hình (bắt đầu từ 0).</param>
/// <param name="Name">Human-readable monitor name. Tên hiển thị của màn hình.</param>
public sealed record MonitorInfo(int Id, string Name);

/// <summary>
/// One capturable top-level window. Một cửa sổ cấp cao có thể capture.
/// </summary>
/// <param name="Hwnd">Window handle as a hex string (<c>0x…</c>). Handle cửa sổ dạng chuỗi hex (<c>0x…</c>).</param>
/// <param name="Title">Window title. Tiêu đề cửa sổ.</param>
/// <param name="Process">Owning process file name. Tên tệp tiến trình sở hữu.</param>
public sealed record WindowInfo(string Hwnd, string Title, string Process);

/// <summary>
/// One OCR model from the sidecar catalog (<c>ocr.models.list</c>): its name, slot, language
/// coverage, download size and current state.
/// Một model OCR trong catalog sidecar (<c>ocr.models.list</c>): tên, vị trí det/rec, phạm vi
/// ngôn ngữ, dung lượng tải và trạng thái hiện tại.
/// </summary>
/// <param name="Name">Catalog model name, e.g. <c>PP-OCRv6_small_det</c>. Tên model trong catalog, ví dụ <c>PP-OCRv6_small_det</c>.</param>
/// <param name="Kind">Model slot: <c>"det"</c> or <c>"rec"</c>. Vị trí model: <c>"det"</c> hoặc <c>"rec"</c>.</param>
/// <param name="Langs">Language codes the model covers (display hint). Các mã ngôn ngữ model hỗ trợ (gợi ý hiển thị).</param>
/// <param name="SizeMb">Published model size in megabytes. Dung lượng model công bố (MB).</param>
/// <param name="Installed">Whether the model files are present in the cache. File model có sẵn trong cache hay không.</param>
/// <param name="InUse">Whether the model is part of the sidecar's active pair. Model có nằm trong cặp đang dùng của sidecar hay không.</param>
/// <param name="SourceUrl">Canonical model page URL, or <see langword="null"/> when the catalog entry
/// does not carry one (sidecar entries lack this key). URL trang model chính thống, hoặc
/// <see langword="null"/> khi mục catalog không có (entry sidecar không có key này).</param>
/// <param name="License">Model license identifier, or <see langword="null"/> when the catalog entry
/// does not carry one. Mã giấy phép model, hoặc <see langword="null"/> khi mục catalog không có.</param>
public sealed record OcrModelInfo(
    string Name, string Kind, IReadOnlyList<string> Langs, double SizeMb, bool Installed, bool InUse,
    string? SourceUrl = null, string? License = null)
{
    /// <summary>
    /// In-flight download progress; <see langword="null"/> unless a download is running and
    /// reporting. Tiến độ tải đang chạy; <see langword="null"/> trừ khi có lượt tải đang báo tiến độ.
    /// </summary>
    public ReTran_App.Services.Setup.DownloadProgress? Progress { get; init; }

    /// <summary>A background model download is running. Có lượt tải model nền đang chạy.</summary>
    public bool Downloading { get; init; }

    /// <summary>Latest background download error, or <see langword="null"/>. Lỗi tải nền gần nhất, hoặc <see langword="null"/>.</summary>
    public string? DownloadError { get; init; }
}

/// <summary>
/// One GGUF model of the LLM catalog (<c>llm.models.list</c>): catalog name, quantization label,
/// size class, approximate size and current state.
/// Một model GGUF trong catalog LLM (<c>llm.models.list</c>): tên catalog, nhãn lượng tử hoá, lớp
/// kích thước, dung lượng xấp xỉ và trạng thái hiện tại.
/// </summary>
/// <param name="Name">Catalog name, e.g. <c>Hy-MT2-1.8B-UD-Q4_K_XL</c>. Tên catalog.</param>
/// <param name="Quant">Quantization label, e.g. <c>UD-Q4_K_XL</c>. Nhãn lượng tử hoá.</param>
/// <param name="SizeClass"><c>1.8B</c> or <c>7B</c>. Lớp kích thước.</param>
/// <param name="SizeBytes">Approximate file size in bytes. Dung lượng file xấp xỉ theo byte.</param>
/// <param name="Installed">Final GGUF file present, not downloading. File GGUF hoàn chỉnh có mặt, không đang tải.</param>
/// <param name="InUse">The active model for local mode. Model đang dùng cho chế độ local.</param>
/// <param name="Downloading">A background download is running. Có lượt tải nền đang chạy.</param>
public sealed record LlmModelInfo(
    string Name, string Quant, string SizeClass, long SizeBytes, bool Installed, bool InUse, bool Downloading)
{
    /// <summary>
    /// In-flight download progress; <see langword="null"/> unless a download is running and
    /// reporting. Tiến độ tải đang chạy; <see langword="null"/> trừ khi có lượt tải đang báo tiến độ.
    /// </summary>
    public ReTran_App.Services.Setup.DownloadProgress? Progress { get; init; }

    /// <summary>Error from the latest failed download, or <see langword="null"/>. Lỗi tải gần nhất, hoặc <see langword="null"/>.</summary>
    public string? DownloadError { get; init; }
}

/// <summary>
/// App-side mirror of Core's latest runtime download attempt state.
/// Bản mirror phía App của trạng thái lượt tải runtime mới nhất từ Core.
/// </summary>
public enum LlmRuntimeAttemptState
{
    /// <summary>No download attempt has been registered. Chưa có lượt tải nào được đăng ký.</summary>
    None,

    /// <summary>The attempt is queued or running. Lượt tải đang xếp hàng hoặc đang chạy.</summary>
    Running,

    /// <summary>The attempt committed a verified server binary. Lượt tải đã commit một server binary được xác minh.</summary>
    Succeeded,

    /// <summary>The attempt ended with an error. Lượt tải kết thúc với lỗi.</summary>
    Failed,

    /// <summary>The caller cancelled the attempt. Caller đã hủy lượt tải.</summary>
    Cancelled,
}

/// <summary>
/// Installed state of the llama.cpp runtime (<c>llm.runtime.status</c>).
/// Trạng thái runtime llama.cpp (<c>llm.runtime.status</c>).
/// </summary>
/// <param name="Tag">Extracted build tag, or <see langword="null"/>. Tag bản build đã giải nén, hoặc <see langword="null"/>.</param>
/// <param name="Installed">The server binary exists. Binary server tồn tại.</param>
/// <param name="ServerPath">Path of <c>llama-server.exe</c>, or <see langword="null"/> when no tag. Đường dẫn <c>llama-server.exe</c>, hoặc <see langword="null"/> khi chưa có tag.</param>
public sealed record LlmRuntimeStatusInfo(string? Tag, bool Installed, string? ServerPath)
{
    /// <summary>In-flight zip download progress, or <see langword="null"/>. Tiến độ zip đang tải, hoặc <see langword="null"/>.</summary>
    public ReTran_App.Services.Setup.DownloadProgress? Progress { get; init; }

    /// <summary>The latest download/update attempt failed. Lượt tải/cập nhật gần nhất thất bại.</summary>
    public bool DownloadFailed { get; init; }

    /// <summary>Detailed error of the current failed attempt, or <see langword="null"/>. Lỗi chi tiết của attempt đang fail, hoặc <see langword="null"/>.</summary>
    public string? DownloadError { get; init; }

    /// <summary>A download/update is in flight. Một lượt tải/cập nhật đang chạy.</summary>
    public bool Downloading { get; init; }

    /// <summary>Latest registered attempt ID; 0 for an older Core. ID attempt mới nhất; 0 với Core cũ.</summary>
    public long Attempt { get; init; }

    /// <summary>Active runtime flavor, or <see langword="null"/> for a legacy/unknown state. Flavor runtime active, hoặc <see langword="null"/> khi state cũ/không rõ.</summary>
    public string? Flavor { get; init; }

    /// <summary>State of <see cref="Attempt"/>; <see cref="LlmRuntimeAttemptState.None"/> for an older Core. Trạng thái của <see cref="Attempt"/>; <see cref="LlmRuntimeAttemptState.None"/> với Core cũ.</summary>
    public LlmRuntimeAttemptState AttemptState { get; init; }
}
