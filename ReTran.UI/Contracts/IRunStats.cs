namespace ReTran_App.Core;

/// <summary>
/// Exposes the shared run statistics read by UI surfaces.
/// Expose thống kê chạy dùng chung mà các bề mặt UI đọc.
/// </summary>
public interface IRunStats
{
    /// <summary>Gets preview frames per second over the current measurement window. Lấy số khung preview mỗi giây trong cửa sổ đo hiện tại.</summary>
    double Fps { get; }

    /// <summary>Gets the text-box count on the latest overlay frame. Lấy số hộp văn bản trên khung overlay mới nhất.</summary>
    int BoxCount { get; }

    /// <summary>Gets the count of boxes carrying a non-empty translation. Lấy số hộp có bản dịch không rỗng.</summary>
    int TranslatedLineCount { get; }

    /// <summary>Raised when a published statistic changes. Bắn khi một thống kê đã publish thay đổi.</summary>
    event Action? Changed;
}
