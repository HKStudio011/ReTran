namespace ReTran_App.Services.FloatingMenu;

/// <summary>
/// Exposes the existing floating-menu visibility control used by Home.
/// Expose thao tác điều khiển hiển thị menu nổi hiện có mà Home dùng.
/// </summary>
public interface IFloatingMenuControl
{
    /// <summary>Shows or hides the floating menu and persists the choice. Hiện hoặc ẩn menu nổi và lưu lựa chọn.</summary>
    /// <param name="on">Desired visibility. Trạng thái hiển thị mong muốn.</param>
    void SetEnabled(bool on);
}
