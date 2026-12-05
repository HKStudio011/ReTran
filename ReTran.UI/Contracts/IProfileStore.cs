namespace ReTran_App.Services;

/// <summary>
/// One translation-cache context ("profile") with its entry count. Một ngữ cảnh cache dịch
/// ("profile") kèm số entry.
/// </summary>
/// <param name="Context">Content-context key, e.g. <c>notepad.exe</c> or <c>screen:0</c>. Key ngữ cảnh nội dung, vd <c>notepad.exe</c> hoặc <c>screen:0</c>.</param>
/// <param name="Count">Number of cached entries for the context. Số entry đã cache của ngữ cảnh.</param>
public sealed record ProfileContextInfo(string Context, int Count);

/// <summary>
/// One cached translation row as shown in the profiles sheet. Một dòng bản dịch đã cache như hiển
/// thị trong sheet profiles.
/// </summary>
/// <param name="Context">Content-context key. Key ngữ cảnh nội dung.</param>
/// <param name="Text">Source text. Văn bản nguồn.</param>
/// <param name="Src">Source language code. Mã ngôn ngữ nguồn.</param>
/// <param name="Dst">Target language code. Mã ngôn ngữ đích.</param>
/// <param name="Translated">Translated text. Văn bản dịch.</param>
/// <param name="CreatedAtUtc">Row creation time in UTC. Thời điểm tạo dòng (UTC).</param>
public sealed record ProfileEntryInfo(string Context, string Text, string Src, string Dst, string Translated, DateTime CreatedAtUtc);

/// <summary>
/// Outcome of one JSON import: inserted, updated and skipped rows. Kết quả một lượt import JSON:
/// số dòng thêm mới, cập nhật và bị bỏ.
/// </summary>
/// <param name="Added">Rows inserted. Số dòng được chèn.</param>
/// <param name="Updated">Existing keys whose translation was replaced. Số key đã có được thay bản dịch.</param>
/// <param name="Skipped">Invalid rows ignored (missing fields, non-string values, duplicates inside the file). Số dòng bỏ qua (thiếu field, sai kiểu, trùng trong file).</param>
public sealed record ProfileImportResult(int Added, int Updated, int Skipped);

/// <summary>
/// Exposes the existing profile browse, edit, delete, import and export operations without exposing persistence types.
/// Expose các thao tác xem, sửa, xóa, import và export profile hiện có mà không expose kiểu persistence.
/// </summary>
public interface IProfileStore
{
    /// <summary>Lists every cache context with its entry count. Liệt kê mọi ngữ cảnh cache kèm số entry.</summary>
    /// <param name="ct">Token used to cancel the query. Token dùng để hủy truy vấn.</param>
    /// <returns>The contexts in ordinal order. Các ngữ cảnh theo thứ tự ordinal.</returns>
    Task<IReadOnlyList<ProfileContextInfo>> GetContextsAsync(CancellationToken ct);

    /// <summary>Lists entries of one context, optionally filtered by source or translated text. Liệt kê entry của một ngữ cảnh, có thể lọc theo text nguồn hoặc bản dịch.</summary>
    /// <param name="context">Content-context key to list. Key ngữ cảnh cần liệt kê.</param>
    /// <param name="search">Substring filter, or <see langword="null"/> for all rows. Chuỗi con để lọc, hoặc <see langword="null"/> để lấy hết.</param>
    /// <param name="limit">Maximum rows returned. Số dòng tối đa trả về.</param>
    /// <param name="ct">Token used to cancel the query. Token dùng để hủy truy vấn.</param>
    /// <returns>The matching entries. Các entry khớp.</returns>
    Task<IReadOnlyList<ProfileEntryInfo>> GetEntriesAsync(
        string context, string? search, int limit, CancellationToken ct);

    /// <summary>Replaces the translation of one cache row. Thay bản dịch của một dòng cache.</summary>
    /// <param name="context">Content-context key of the row. Key ngữ cảnh của dòng.</param>
    /// <param name="text">Source text of the row. Text nguồn của dòng.</param>
    /// <param name="src">Source language code. Mã ngôn ngữ nguồn.</param>
    /// <param name="dst">Target language code. Mã ngôn ngữ đích.</param>
    /// <param name="translated">New translation to store. Bản dịch mới cần lưu.</param>
    /// <param name="ct">Token used to cancel the write. Token dùng để hủy việc ghi.</param>
    /// <returns><see langword="true"/> when the row existed and was updated. <see langword="true"/> khi dòng tồn tại và đã cập nhật.</returns>
    Task<bool> UpdateEntryAsync(
        string context, string text, string src, string dst, string translated, CancellationToken ct);

    /// <summary>Deletes one cache row. Xóa một dòng cache.</summary>
    /// <param name="context">Content-context key of the row. Key ngữ cảnh của dòng.</param>
    /// <param name="text">Source text of the row. Text nguồn của dòng.</param>
    /// <param name="src">Source language code. Mã ngôn ngữ nguồn.</param>
    /// <param name="dst">Target language code. Mã ngôn ngữ đích.</param>
    /// <param name="ct">Token used to cancel the write. Token dùng để hủy việc ghi.</param>
    /// <returns><see langword="true"/> when the row existed and was deleted. <see langword="true"/> khi dòng tồn tại và đã xóa.</returns>
    Task<bool> DeleteEntryAsync(
        string context, string text, string src, string dst, CancellationToken ct);

    /// <summary>Deletes every cache row of one context. Xóa toàn bộ dòng cache của một ngữ cảnh.</summary>
    /// <param name="context">Content-context key to clear. Key ngữ cảnh cần xóa.</param>
    /// <param name="ct">Token used to cancel the write. Token dùng để hủy việc ghi.</param>
    /// <returns>The number of deleted rows. Số dòng đã xóa.</returns>
    Task<int> DeleteContextAsync(string context, CancellationToken ct);

    /// <summary>Streams selected profile data as versioned JSON and leaves the output open. Ghi dữ liệu profile đã chọn ra JSON có phiên bản và không đóng output.</summary>
    /// <param name="output">Destination stream. Stream đích.</param>
    /// <param name="context">Only export this context, or <see langword="null"/> for everything. Chỉ export ngữ cảnh này, hoặc <see langword="null"/> để export tất cả.</param>
    /// <param name="ct">Token used to cancel the export. Token dùng để hủy export.</param>
    Task ExportAsync(Stream output, string? context, CancellationToken ct);

    /// <summary>Imports and upserts profile rows from the versioned JSON format. Import và upsert các dòng profile từ định dạng JSON có phiên bản.</summary>
    /// <param name="input">JSON stream to read. Stream JSON cần đọc.</param>
    /// <param name="ct">Token used to cancel the import. Token dùng để hủy import.</param>
    /// <returns>Insert/update/skip counts. Số liệu thêm/cập nhật/bỏ.</returns>
    /// <exception cref="FormatException">Thrown when the stream is not valid JSON or lacks the entries array. Khi stream không phải JSON hợp lệ hoặc thiếu mảng entries.</exception>
    Task<ProfileImportResult> ImportAsync(Stream input, CancellationToken ct);
}
