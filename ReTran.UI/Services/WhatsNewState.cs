namespace ReTran_App.Services;

/// <summary>
/// Captures the shell inputs used to evaluate What's New visibility without side effects.
/// Ghi nhận các đầu vào của shell để đánh giá hiển thị What's New mà không có side effect.
/// </summary>
/// <param name="CurrentVersion">The current full assembly version. Full assembly version hiện tại.</param>
/// <param name="LastSeenVersion">The last dismissed full version, or null for a fresh install. Full version đã đóng gần nhất, hoặc null khi cài mới.</param>
/// <param name="SetupReady">Whether setup is complete or skipped and is not running. Setup đã hoàn tất hoặc được bỏ qua và không đang chạy.</param>
/// <param name="UpdateBusy">Whether an update is in progress or finalizing. Một update đang chạy hoặc đang hoàn tất.</param>
/// <param name="LlmStartupVisible">Whether the LLM startup modal is visible. Modal khởi động LLM có đang hiển thị không.</param>
/// <param name="CaptureRunning">Whether the capture pipeline is running. Pipeline capture có đang chạy không.</param>
/// <param name="OtherModalOpen">Whether another modal is open. Một modal khác có đang mở không.</param>
/// <param name="Manual">Whether this is an explicit manual request, which bypasses only the capture and seen-version gates. Đây có phải yêu cầu thủ công trực tiếp, chỉ bỏ qua gate capture và version đã xem.</param>
public sealed record WhatsNewState(
    string CurrentVersion,
    string? LastSeenVersion,
    bool SetupReady,
    bool UpdateBusy,
    bool LlmStartupVisible,
    bool CaptureRunning,
    bool OtherModalOpen,
    bool Manual = false);
