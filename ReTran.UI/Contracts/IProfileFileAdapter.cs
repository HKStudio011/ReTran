namespace ReTran_App.Services;

/// <summary>
/// Provides host-owned file picking, export-file creation and folder opening for the profiles UI.
/// Cung cấp chọn file, tạo file export và mở thư mục do host sở hữu cho UI profiles.
/// </summary>
public interface IProfileFileAdapter
{
    /// <summary>Selects a JSON import file and opens its contents for reading. Chọn một file JSON import và mở nội dung để đọc.</summary>
    /// <param name="pickerTitle">Localized picker title. Tiêu đề picker đã localize.</param>
    /// <param name="ct">Token used to cancel the operation. Token dùng để hủy thao tác.</param>
    /// <returns>The readable stream, or <see langword="null"/> when the user cancels. Stream có thể đọc, hoặc <see langword="null"/> khi user hủy.</returns>
    Task<Stream?> PickImportJsonAsync(string pickerTitle, CancellationToken ct);

    /// <summary>Creates an export destination, writes it through the supplied callback and closes the file. Tạo đích export, ghi qua callback được cung cấp rồi đóng file.</summary>
    /// <param name="suggestedFileName">File name without directory components. Tên file không chứa thư mục.</param>
    /// <param name="writeAsync">Callback that writes the export content to the destination stream. Callback ghi nội dung export vào stream đích.</param>
    /// <param name="ct">Token used to cancel the write. Token dùng để hủy việc ghi.</param>
    /// <returns>The full path of the completed export. Đường dẫn đầy đủ của file export đã hoàn tất.</returns>
    Task<string> WriteExportAsync(
        string suggestedFileName,
        Func<Stream, CancellationToken, Task> writeAsync,
        CancellationToken ct);

    /// <summary>Opens the host file manager and selects an exported file. Mở file manager của host và chọn file đã export.</summary>
    /// <param name="exportPath">Full path of the exported file. Đường dẫn đầy đủ của file export.</param>
    void OpenExportFolder(string exportPath);
}
