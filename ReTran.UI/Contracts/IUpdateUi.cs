namespace ReTran_App.Services.Update;

/// <summary>
/// Minimal display information for an available application update.
/// Thông tin hiển thị tối thiểu của một bản cập nhật ứng dụng khả dụng.
/// </summary>
/// <param name="TagName">The release tag shown by badges and notifications. Tag release dùng cho badge và thông báo.</param>
public sealed record UpdateReleaseInfo(string TagName);

/// <summary>
/// Outcome of a single update check.
/// Kết quả của một lần kiểm tra cập nhật.
/// </summary>
public enum UpdateCheckResult
{
    /// <summary>A release newer than the current version is available. Có bản mới hơn phiên bản hiện tại.</summary>
    UpdateAvailable,

    /// <summary>The current version is already the latest. Phiên bản hiện tại đã là mới nhất.</summary>
    AlreadyLatest,

    /// <summary>The check could not complete and the previous state was kept. Không thể kiểm tra và trạng thái trước đó được giữ nguyên.</summary>
    Failed,
}

/// <summary>
/// The kind of failure that stopped the update pipeline.
/// Loại lỗi khiến luồng cập nhật dừng giữa chừng.
/// </summary>
public enum UpdateError
{
    /// <summary>Download of the update package failed. Tải gói cập nhật thất bại.</summary>
    DownloadFailed,

    /// <summary>Signature verification of the downloaded package failed. Xác thực chữ ký của gói đã tải thất bại.</summary>
    VerifyFailed,

    /// <summary>Stopping application services failed or timed out. Dừng các service của app thất bại hoặc timeout.</summary>
    StopServicesFailed,

    /// <summary>Launching the updater failed. Khởi chạy updater thất bại.</summary>
    InstallFailed,
}

/// <summary>
/// Exposes update display state and user actions without exposing download, verification, or installation APIs.
/// Expose trạng thái hiển thị và thao tác cập nhật mà không expose API tải, xác thực hoặc cài đặt.
/// </summary>
public interface IUpdateUi
{
    /// <summary>Gets the short application version for display. Lấy phiên bản app dạng ngắn để hiển thị.</summary>
    string Version { get; }

    /// <summary>Gets whether the update feature is enabled. Lấy trạng thái bật của tính năng cập nhật.</summary>
    bool FeatureEnabled { get; }

    /// <summary>Gets the available release badge information, if any. Lấy thông tin release cho badge nếu có.</summary>
    UpdateReleaseInfo? AvailableRelease { get; }

    /// <summary>Gets whether an update is running. Lấy trạng thái có update đang chạy hay không.</summary>
    bool UpdateInProgress { get; }

    /// <summary>Gets whether services are stopping or the installer is launching. Lấy trạng thái đang dừng service hoặc khởi chạy installer.</summary>
    bool IsFinalizing { get; }

    /// <summary>Gets download progress from 0 through 100. Lấy tiến độ tải từ 0 đến 100.</summary>
    int DownloadPercent { get; }

    /// <summary>Raised when the available-release badge changes. Bắn khi trạng thái badge release thay đổi.</summary>
    event Action? StateChanged;

    /// <summary>Raised once when an unavailable-to-available transition discovers a release. Bắn một lần khi chuyển từ không có sang phát hiện release khả dụng.</summary>
    event Action<UpdateReleaseInfo>? UpdateFound;

    /// <summary>Raised when progress or finalization display state changes. Bắn khi trạng thái hiển thị tiến độ hoặc finalize thay đổi.</summary>
    event Action? Changed;

    /// <summary>Raised when the update pipeline fails. Bắn khi luồng cập nhật thất bại.</summary>
    event Action<UpdateError>? Failed;

    /// <summary>Raised when the user cancels before finalization. Bắn khi user hủy trước finalize.</summary>
    event Action? Cancelled;

    /// <summary>Runs one update check through the existing check service. Chạy một lần kiểm tra qua check service hiện có.</summary>
    /// <returns>The existing check outcome. Kết quả kiểm tra hiện có.</returns>
    Task<UpdateCheckResult> CheckOnceAsync();

    /// <summary>Starts the currently available release, or completes immediately when none is available. Bắt đầu release hiện khả dụng, hoặc hoàn tất ngay khi không có release.</summary>
    /// <returns>A task that completes when the existing update pipeline ends. Task hoàn tất khi pipeline update hiện có kết thúc.</returns>
    Task StartAvailableUpdate();

    /// <summary>Cancels the active update before finalization. Hủy update đang chạy trước finalize.</summary>
    void CancelUpdate();
}
