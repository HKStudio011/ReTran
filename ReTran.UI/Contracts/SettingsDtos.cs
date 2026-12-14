using System.Text.Json.Nodes;

namespace ReTran_App.Core;

/// <summary>
/// One OCR engine parameter from the sidecar schema (<c>ocr.config.schema</c>): its key, UI
/// group, wire type, schema default and the constraints the settings UI renders.
/// Một tham số engine OCR từ schema sidecar (<c>ocr.config.schema</c>): khóa, nhóm UI, kiểu
/// trên wire, giá trị mặc định theo schema và các ràng buộc mà UI cài đặt dựng.
/// </summary>
/// <param name="Key">PaddleOCR keyword, also the <c>ocr.config.set</c> key. Từ khóa PaddleOCR, cũng là khóa <c>ocr.config.set</c>.</param>
/// <param name="Group">UI group: <c>device</c>, <c>models</c>, <c>preprocess</c>, <c>det</c> or <c>rec</c>. Nhóm UI: <c>device</c>, <c>models</c>, <c>preprocess</c>, <c>det</c> hoặc <c>rec</c>.</param>
/// <param name="Type">Validation/rendering type: <c>bool</c>, <c>int</c>, <c>float</c>, <c>string</c>, <c>enum</c>, <c>json</c> or <c>shape</c>. Kiểu kiểm tra/hiển thị: <c>bool</c>, <c>int</c>, <c>float</c>, <c>string</c>, <c>enum</c>, <c>json</c> hoặc <c>shape</c>.</param>
/// <param name="Default">Schema default; <see langword="null"/> means the engine decides. Mặc định theo schema; <see langword="null"/> nghĩa là engine tự quyết.</param>
/// <param name="ReloadRequired">True for constructor options — changing them needs a model reload. True với tùy chọn constructor — đổi chúng cần nạp lại model.</param>
/// <param name="Values">Allowed strings for <c>enum</c>; empty for every other type. Chuỗi hợp lệ cho <c>enum</c>; rỗng với mọi kiểu khác.</param>
/// <param name="Min">Inclusive lower bound for numeric params, or <see langword="null"/>. Biên dưới (bao gồm) cho tham số số, hoặc <see langword="null"/>.</param>
/// <param name="Max">Inclusive upper bound for numeric params, or <see langword="null"/>. Biên trên (bao gồm) cho tham số số, hoặc <see langword="null"/>.</param>
/// <param name="Step">UI input step for numeric params, or <see langword="null"/>. Bước nhập liệu UI cho tham số số, hoặc <see langword="null"/>.</param>
/// <param name="Placeholder">UI hint shown while the field is empty, or <see langword="null"/>. Gợi ý hiển thị khi ô nhập trống, hoặc <see langword="null"/>.</param>
public sealed record OcrParamSpec(
    string Key, string Group, string Type, JsonNode? Default, bool ReloadRequired,
    IReadOnlyList<string> Values, double? Min, double? Max, double? Step, string? Placeholder);

/// <summary>
/// Outcome of one <c>ocr.config.set</c>: which changed keys took effect immediately, which wait
/// for the next model reload, and whether at least one changed key is a constructor option.
/// Kết quả một lần <c>ocr.config.set</c>: các khóa đổi được áp dụng ngay, các khóa chờ lần nạp
/// model kế tiếp, và liệu có ít nhất một khóa đổi là tùy chọn constructor hay không.
/// </summary>
/// <param name="Live">Changed keys applied immediately, in schema order. Các khóa đổi được áp ngay, theo thứ tự schema.</param>
/// <param name="Deferred">Changed constructor keys that wait for the next reload. Các khóa constructor đổi, chờ lần nạp kế tiếp.</param>
/// <param name="ReloadRequired">True when at least one changed key is a constructor option. True khi có ít nhất một khóa đổi là tùy chọn constructor.</param>
public sealed record OcrConfigSetResult(
    IReadOnlyList<string> Live, IReadOnlyList<string> Deferred, bool ReloadRequired);

/// <summary>
/// Result of <c>llm.runtime.check</c>: the installed tag and the newest downloadable one.
/// Kết quả <c>llm.runtime.check</c>: tag đã cài và tag mới nhất có thể tải.
/// </summary>
/// <param name="Current">Installed tag, or <see langword="null"/>. Tag đã cài, hoặc <see langword="null"/>.</param>
/// <param name="Latest">Newest matching release tag, or <see langword="null"/> when none matches. Tag release khớp mới nhất, hoặc <see langword="null"/> khi không có.</param>
public sealed record LlmRuntimeCheckInfo(string? Current, string? Latest);

/// <summary>
/// Lazy local llama.cpp server state (<c>llm.server.status</c>).
/// Trạng thái server llama.cpp local khởi động lười (<c>llm.server.status</c>).
/// </summary>
/// <param name="State"><c>stopped</c>, <c>loading</c>, <c>ready</c> or <c>error</c>. Trạng thái vòng đời server.</param>
/// <param name="Model">Active local model, or <see langword="null"/> when stopped. Model local đang dùng, hoặc <see langword="null"/> khi đã dừng.</param>
/// <param name="Error">Startup/health error, or <see langword="null"/>. Lỗi khởi động/health, hoặc <see langword="null"/>.</param>
/// <param name="Attempt">Monotonic server-start attempt. Attempt start server đơn điệu.</param>
/// <param name="Phase">Loading, finalizing, ready, error, or stopped. Giai đoạn loading, finalizing, ready, error hoặc stopped.</param>
/// <param name="BytesLoaded">High-water IO bytes read, or null. Mức cao nhất của byte IO đã đọc, hoặc null.</param>
/// <param name="BytesTotal">GGUF byte size, or null. Kích thước GGUF bằng byte, hoặc null.</param>
/// <param name="BytesPerSec">Measured IO speed, or null. Tốc độ IO đo được, hoặc null.</param>
/// <param name="ProgressAvailable">Whether determinate progress is available. Có tiến trình xác định khả dụng hay không.</param>
public sealed record LlmServerStatusInfo(
    string State, string? Model, string? Error, long Attempt, string Phase,
    long? BytesLoaded, long? BytesTotal, double? BytesPerSec, bool ProgressAvailable);
