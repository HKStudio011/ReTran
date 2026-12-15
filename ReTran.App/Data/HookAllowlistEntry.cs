namespace ReTran_App.Data;

/// <summary>
/// Durable per-executable hook consent, uniquely keyed by its normalized full path.
/// Consent hook bền vững theo từng executable, có key độc nhất theo full path đã chuẩn hóa.
/// </summary>
public sealed class HookAllowlistEntry
{
    /// <summary>Surrogate primary key. Khóa chính giả danh.</summary>
    public int Id { get; set; }

    /// <summary>
    /// Unique uppercase normalized full path used for case-insensitive Windows lookups.
    /// Full path chuẩn hóa viết hoa, độc nhất, dùng để tra cứu Windows không phân biệt hoa thường.
    /// </summary>
    public string PathKey { get; set; } = "";

    /// <summary>
    /// Normalized full executable path preserved in display form.
    /// Full path executable đã chuẩn hóa, giữ dạng hiển thị.
    /// </summary>
    public string ExecutablePath { get; set; } = "";

    /// <summary>
    /// Lowercase 64-character SHA-256 hash captured at the latest explicit consent.
    /// Hash SHA-256 gồm 64 ký tự thường được ghi tại lần consent tường minh gần nhất.
    /// </summary>
    public string Sha256 { get; set; } = "";

    /// <summary>
    /// Non-empty process or display name; no process identifier is persisted.
    /// Tên process hoặc tên hiển thị không rỗng; không lưu process identifier.
    /// </summary>
    public string DisplayName { get; set; } = "";

    /// <summary>
    /// UTC timestamp of the latest explicit consent.
    /// Dấu thời gian UTC của lần consent tường minh gần nhất.
    /// </summary>
    public DateTime ConsentedAtUtc { get; set; }

    /// <summary>
    /// Whether consent is currently active; revocation sets this to <see langword="false"/>.
    /// Consent có đang hoạt động hay không; revoke đặt giá trị này thành <see langword="false"/>.
    /// </summary>
    public bool Enabled { get; set; }
}
