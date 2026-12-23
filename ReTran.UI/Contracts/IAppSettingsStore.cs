using System.Text.Json.Nodes;

namespace ReTran_App.Services;

/// <summary>
/// Translation settings persisted in <c>settings.json</c>: provider, language pair and an
/// optional API key for providers that need one, plus game-overlay display options, the OCR
/// model pair and engine parameter overrides requested on start, the pipeline rhythm, the
/// merge-lines toggle and its thresholds, the floating desktop menu state, the last capture
/// source, glass/wallpaper preferences with their revision, the game-matched result color
/// toggle, and the last-seen What's New version.
/// Cài đặt dịch thuật lưu trong <c>settings.json</c>: nhà cung cấp, cặp ngôn ngữ và API key tùy
/// chọn cho các nhà cung cấp cần key, kèm tùy chọn hiển thị overlay trên game, cặp model OCR,
/// các tham số engine ghi đè yêu cầu khi start, nhịp pipeline, công tắc gộp dòng cùng các ngưỡng
/// gộp, trạng thái menu nổi trên desktop, nguồn capture đã dùng lần cuối, các tùy chọn
/// glass/wallpaper cùng revision của chúng, công tắc màu kết quả bám game, và phiên bản
/// What's New đã xem lần cuối.
/// </summary>
/// <param name="Provider">Provider name, e.g. <c>google</c>. Tên nhà cung cấp, ví dụ <c>google</c>.</param>
/// <param name="Src">Source language code, or <c>auto</c>. Mã ngôn ngữ nguồn, hoặc <c>auto</c>.</param>
/// <param name="Dst">Target language code. Mã ngôn ngữ đích.</param>
/// <param name="ApiKey">API key for providers that require one; <see langword="null"/> otherwise. API key cho nhà cung cấp yêu cầu; ngược lại <see langword="null"/>.</param>
/// <param name="OverlayOnGame">Whether the local overlay window over the capture source is enabled. Có bật cửa sổ overlay local đè lên nguồn capture hay không.</param>
/// <param name="OcrDet">OCR detection model name sent to Core on <c>core.start</c>. Tên model det OCR gửi cho Core khi <c>core.start</c>.</param>
/// <param name="OcrRec">OCR recognition model name sent to Core on <c>core.start</c>. Tên model rec OCR gửi cho Core khi <c>core.start</c>.</param>
/// <param name="OcrEngine">
/// OCR engine parameter overrides keyed by PaddleOCR keyword, forwarded verbatim on
/// <c>core.start</c>; Core drops keys outside the sidecar schema with a warning.
/// <see langword="null"/> means no overrides — the sidecar keeps its current configuration.
/// Các tham số engine OCR ghi đè, khóa theo từ khóa PaddleOCR, gửi nguyên trạng trong
/// <c>core.start</c>; Core bỏ các khóa ngoài schema sidecar kèm cảnh báo.
/// <see langword="null"/> nghĩa là không ghi đè — sidecar giữ cấu hình hiện tại.
/// </param>
/// <param name="OcrFps">OCR rhythm in frames per second (1..60) sent on <c>core.start</c>. Nhịp OCR (khung/giây, 1..60) gửi khi <c>core.start</c>.</param>
/// <param name="CaptureFps">Capture rhythm in frames per second (1..60) sent on <c>core.start</c>. Nhịp capture (khung/giây, 1..60) gửi khi <c>core.start</c>.</param>
/// <param name="OcrMergeLines">Merge nearby OCR lines into one block before translation; sent on core.start as ocr.mergeLines. Gộp các dòng OCR gần nhau thành một khối trước khi dịch; gửi trong core.start dưới dạng ocr.mergeLines.</param>
/// <param name="FloatingMenuOn">Whether the floating desktop menu is shown; it is on by default so a fresh install sees the menu. Có bật menu nổi trên desktop hay không; mặc định bật để bản cài mới đã thấy menu.</param>
/// <param name="FloatingMenuCollapsed">Whether the floating menu is drawn as the compact chip instead of the full panel. Menu nổi được vẽ dạng chip thu gọn thay vì bảng đầy đủ.</param>
/// <param name="FloatingMenuX">Left edge of the floating menu in desktop pixels; <see langword="null"/> means place it at the default spot (top-right of the work area) on first run. Tọa độ trái của menu nổi tính theo pixel desktop; <see langword="null"/> nghĩa là tự đặt ở vị trí mặc định (góc trên phải vùng làm việc) ở lần chạy đầu.</param>
/// <param name="FloatingMenuY">Top edge of the floating menu in desktop pixels; <see langword="null"/> means the default spot on first run. Tọa độ trên của menu nổi tính theo pixel desktop; <see langword="null"/> là vị trí mặc định ở lần chạy đầu.</param>
/// <param name="SourceUseWindow">Last capture source kind: <see langword="true"/> captures a window, <see langword="false"/> captures a monitor. Loại nguồn capture đã dùng lần cuối: <see langword="true"/> capture cửa sổ, <see langword="false"/> capture màn hình.</param>
/// <param name="SourceMonitor">Zero-based monitor index used when <paramref name="SourceUseWindow"/> is <see langword="false"/>; 0 is the primary monitor. Chỉ số màn hình (bắt đầu từ 0) dùng khi <paramref name="SourceUseWindow"/> là <see langword="false"/>; 0 là màn hình chính.</param>
/// <param name="SourceHwnd">Window handle of the last window source as a hex string (<c>0x…</c>); handles are only meaningful inside the run that reported them, so a stale value never starts a window capture on its own. Handle cửa sổ nguồn gần nhất dạng chuỗi hex (<c>0x…</c>); handle chỉ có nghĩa trong lần chạy đã báo nó, nên giá trị cũ không tự khởi động capture cửa sổ.</param>
/// <param name="OcrMergeGap">
/// Vertical gap between two lines, as a multiple of the shorter line's height, that still merges
/// them into one block; valid range <c>0.1..2.0</c>. Sent on <c>core.start</c> as <c>ocr.mergeGapRatio</c>.
/// Khoảng cách dọc giữa hai dòng, tính theo bội chiều cao của dòng ngắn hơn, mà vẫn gộp chúng
/// thành một khối; dải hợp lệ <c>0.1..2.0</c>. Gửi trong <c>core.start</c> dưới dạng <c>ocr.mergeGapRatio</c>.
/// </param>
/// <param name="OcrMergeHeight">
/// Maximum ratio of taller line height to shorter line height that still merges them into one
/// block; valid range <c>1.0..3.0</c>. Sent on <c>core.start</c> as <c>ocr.mergeHeightRatio</c>.
/// Tỷ lệ tối đa giữa chiều cao dòng cao hơn và dòng thấp hơn mà vẫn gộp chúng thành một khối;
/// dải hợp lệ <c>1.0..3.0</c>. Gửi trong <c>core.start</c> dưới dạng <c>ocr.mergeHeightRatio</c>.
/// </param>
/// <param name="OcrMergeOverlap">
/// Minimum horizontal overlap of two lines, as a fraction of the narrower line's width, required to
/// treat them as the same column; valid range <c>0.0..1.0</c>, where <c>0.0</c> only requires the
/// two boxes to touch. Sent on <c>core.start</c> as <c>ocr.mergeOverlapRatio</c>.
/// Mức chồng lấp ngang tối thiểu của hai dòng, tính theo phần chiều rộng của dòng hẹp hơn, cần để
/// coi chúng cùng một cột; dải hợp lệ <c>0.0..1.0</c>, trong đó <c>0.0</c> chỉ yêu cầu hai box chạm nhau.
/// Gửi trong <c>core.start</c> dưới dạng <c>ocr.mergeOverlapRatio</c>.
/// </param>
/// <param name="LlmMode">LLM mode: <c>local</c> (GGUF via llama.cpp) or <c>api</c> (OpenAI-compatible endpoint). Chế độ LLM: <c>local</c> (GGUF qua llama.cpp) hoặc <c>api</c> (endpoint OpenAI-compatible).</param>
/// <param name="LlmBaseUrl">Base URL for API mode. URL gốc cho chế độ API.</param>
/// <param name="LlmApiKey">Optional bearer key for API mode. Bearer key tuỳ chọn cho chế độ API.</param>
/// <param name="LlmApiModel">Model id sent to the API endpoint. ID model gửi tới endpoint API.</param>
/// <param name="LlmActiveModel">Catalog name of the installed GGUF used in local mode. Tên catalog của GGUF đã cài dùng ở chế độ local.</param>
/// <param name="LlmSystemPrompt">System prompt override; <see langword="null"/> keeps the Hy-MT2 default (empty). System prompt ghi đè; <see langword="null"/> giữ mặc định Hy-MT2 (trống).</param>
/// <param name="LlmUserPrompt">User prompt template override; <see langword="null"/> keeps the Hy-MT2 default. Template user prompt ghi đè; <see langword="null"/> giữ mặc định Hy-MT2.</param>
/// <param name="OverlayCornerTicks">Stored preference for four corner ticks around overlay text boxes; defaults to <see langword="true"/> when omitted. Tùy chọn đã lưu cho bốn tick góc quanh hộp văn bản overlay; mặc định <see langword="true"/> khi field bị bỏ qua.</param>
/// <param name="AppearanceGlass">Glass preference: <c>off</c>, <c>transparent</c> or <c>frosted</c>; omitted values default to <c>off</c>, and <see cref="AppearanceRules"/> maps invalid values to <c>off</c>. Tùy chọn glass: <c>off</c>, <c>transparent</c> hoặc <c>frosted</c>; giá trị bị bỏ qua mặc định là <c>off</c>, và <see cref="AppearanceRules"/> chuyển giá trị không hợp lệ thành <c>off</c>.</param>
/// <param name="AppearanceGlassStrength">Glass strength from 0 to 100, defaulting to 60; <see cref="AppearanceRules"/> clamps out-of-range values. Cường độ glass từ 0 đến 100, mặc định 60; <see cref="AppearanceRules"/> kẹp giá trị ngoài phạm vi.</param>
/// <param name="WallpaperAssetId">Wallpaper asset ID in GUID <c>N</c> format, or <see langword="null"/> for no wallpaper; invalid IDs become <see langword="null"/> when sanitized. ID asset wallpaper ở định dạng GUID <c>N</c>, hoặc <see langword="null"/> nếu không có wallpaper; ID không hợp lệ trở thành <see langword="null"/> khi chuẩn hóa.</param>
/// <param name="WallpaperFit">Wallpaper fit: <c>fill</c>, <c>fit</c> or <c>stretch</c>; omitted or invalid values use <c>fill</c> after sanitization. Kiểu hiển thị wallpaper: <c>fill</c>, <c>fit</c> hoặc <c>stretch</c>; giá trị bị bỏ qua hoặc không hợp lệ dùng <c>fill</c> sau chuẩn hóa.</param>
/// <param name="WallpaperOpacity">Wallpaper opacity percentage from 0 to 100, defaulting to 25; <see cref="AppearanceRules"/> clamps out-of-range values. Phần trăm độ mờ wallpaper từ 0 đến 100, mặc định 25; <see cref="AppearanceRules"/> kẹp giá trị ngoài phạm vi.</param>
/// <param name="WallpaperBlur">Wallpaper blur in pixels from 0 to 24, defaulting to the performance-gate candidate value 8; <see cref="AppearanceRules"/> clamps out-of-range values. Độ blur wallpaper tính bằng pixel từ 0 đến 24, mặc định giá trị candidate chờ performance gate là 8; <see cref="AppearanceRules"/> kẹp giá trị ngoài phạm vi.</param>
/// <param name="WallpaperFade">Whether wallpaper fades into the base surface at its edges; defaults to <see langword="true"/> when omitted. Có làm wallpaper nhạt dần vào nền ở các cạnh hay không; mặc định <see langword="true"/> khi bị bỏ qua.</param>
/// <param name="AppearanceRevision">Revision of effective appearance changes, defaulting to 0; negative values become 0 when sanitized. Revision của các thay đổi appearance hiệu lực, mặc định 0; giá trị âm trở thành 0 khi chuẩn hóa.</param>
/// <param name="LastSeenWhatsNewVersion">Full assembly version explicitly marked as seen in What's New, or <see langword="null"/> when unseen; loading legacy settings does not persist this default. Full assembly version được đánh dấu đã xem trong What's New, hoặc <see langword="null"/> khi chưa xem; load settings legacy không lưu giá trị mặc định này.</param>
/// <param name="ResultGameStyle">Whether result boxes sample game-matched background and text colors; defaults to <see langword="false"/> so legacy settings keep the fixed palette. Ô kết quả có lấy màu nền/chữ bám theo game hay không; mặc định <see langword="false"/> để settings cũ giữ bảng màu cố định.</param>
public sealed record AppSettings(
    string Provider, string Src, string Dst, string? ApiKey,
    bool OverlayOnGame = false,
    string OcrDet = "PP-OCRv6_small_det",
    string OcrRec = "PP-OCRv6_small_rec",
    Dictionary<string, JsonNode?>? OcrEngine = null,
    int OcrFps = 3,
    int CaptureFps = 10,
    bool OcrMergeLines = true,
    bool FloatingMenuOn = true,
    bool FloatingMenuCollapsed = false,
    int? FloatingMenuX = null,
    int? FloatingMenuY = null,
    bool SourceUseWindow = false,
    int SourceMonitor = 0,
    string? SourceHwnd = null,
    double OcrMergeGap = 0.6,
    double OcrMergeHeight = 1.35,
    double OcrMergeOverlap = 0.5,
    string LlmMode = "local",
    string LlmBaseUrl = "",
    string? LlmApiKey = null,
    string LlmApiModel = "Hy-MT2-1.8B",
    string LlmActiveModel = "Hy-MT2-1.8B-UD-Q4_K_XL",
    string? LlmSystemPrompt = null,
    string? LlmUserPrompt = null,
    bool OverlayCornerTicks = true,
    string AppearanceGlass = "off",
    int AppearanceGlassStrength = 60,
    string? WallpaperAssetId = null,
    string WallpaperFit = "fill",
    int WallpaperOpacity = 25,
    int WallpaperBlur = 8,
    bool WallpaperFade = true,
    int AppearanceRevision = 0,
    string? LastSeenWhatsNewVersion = null,
    bool ResultGameStyle = false)
{
    /// <summary>
    /// Factory default: Google Translate, auto source, Vietnamese target, no API key, glass Off and no wallpaper.
    /// Mặc định từ đầu: Google Translate, nguồn auto, đích tiếng Việt, không API key, glass Off và không wallpaper.
    /// </summary>
    public static AppSettings Default { get; } = new("google", "auto", "vi", null);
}

/// <summary>
/// Loads and atomically updates application settings without exposing persistence or serialization details.
/// Đọc và cập nhật nguyên tử cài đặt ứng dụng mà không expose chi tiết lưu trữ hay serialization.
/// </summary>
public interface IAppSettingsStore
{
    /// <summary>Raised after a successful settings update. Bắn sau khi cập nhật settings thành công.</summary>
    event Action? Changed;

    /// <summary>Reads the current settings. Đọc settings hiện tại.</summary>
    /// <returns>The current settings or the documented defaults when unavailable. Settings hiện tại hoặc mặc định đã quy định khi không đọc được.</returns>
    AppSettings Load();

    /// <summary>Atomically reads, transforms and saves settings. Đọc, biến đổi và lưu settings nguyên tử.</summary>
    /// <param name="update">Transformation applied to the latest settings. Phép biến đổi áp dụng trên settings mới nhất.</param>
    /// <returns>The transformed settings persisted by the implementation. Settings đã biến đổi và được implementation lưu.</returns>
    AppSettings Update(Func<AppSettings, AppSettings> update);
}
