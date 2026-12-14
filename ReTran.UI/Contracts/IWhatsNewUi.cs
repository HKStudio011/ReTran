namespace ReTran_App.Services;

/// <summary>
/// Exposes the versions needed by What's New and persists explicit user dismissal without performing release lookups.
/// Expose các phiên bản cần cho What's New và lưu thao tác đóng rõ ràng của user mà không tra cứu release.
/// </summary>
public interface IWhatsNewUi
{
    /// <summary>Gets the full current assembly version, not the shortened display version. Lấy full assembly version hiện tại, không phải phiên bản hiển thị rút gọn.</summary>
    string CurrentVersion { get; }

    /// <summary>Gets the full version explicitly marked as seen, or <see langword="null"/> for a fresh or legacy installation. Lấy full version đã được đánh dấu đã xem, hoặc <see langword="null"/> với bản cài mới hoặc legacy.</summary>
    string? LastSeenVersion { get; }

    /// <summary>
    /// Persists only the current full version as seen, without changing appearance state; persistence exceptions propagate to the caller.
    /// Chỉ lưu full version hiện tại là đã xem, không thay đổi trạng thái appearance; exception persistence được truyền tới caller.
    /// </summary>
    void MarkCurrentSeen();
}
