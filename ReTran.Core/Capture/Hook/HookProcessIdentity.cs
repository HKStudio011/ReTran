namespace ReTran.Core.Capture.Hook;

/// <summary>
/// Current executable identity resolved by Core from a live process and its owned window.
/// Identity executable hiện tại do Core resolve từ process đang sống và cửa sổ thuộc process đó.
/// </summary>
/// <param name="ProcessId">Positive process identifier. Process ID dương.</param>
/// <param name="Hwnd">Nonzero window owned by the process. HWND khác không thuộc process.</param>
/// <param name="ExecutablePath">Canonical absolute executable path read from the process. Full path executable chuẩn được đọc từ process.</param>
/// <param name="Sha256">Lowercase executable SHA-256 computed by Core. SHA-256 executable viết thường do Core tính.</param>
/// <param name="DisplayName">Executable display name. Tên hiển thị của executable.</param>
public sealed record HookProcessIdentity(
    int ProcessId, nint Hwnd, string ExecutablePath, string Sha256, string DisplayName);

/// <summary>
/// Preserves a typed hook capture failure reason for pipeline error reporting.
/// Giữ nguyên nhân lỗi capture hook theo kiểu để pipeline báo lỗi.
/// </summary>
public sealed class HookCaptureException : Exception
{
    /// <summary>
    /// Creates a capture exception with a stable reason suffix.
    /// Tạo capture exception với hậu tố nguyên nhân ổn định.
    /// </summary>
    /// <param name="reason">Stable suffix such as <c>consent-denied</c>. Hậu tố ổn định như <c>consent-denied</c>.</param>
    /// <param name="message">Diagnostic message. Thông điệp chẩn đoán.</param>
    /// <param name="innerException">Optional underlying failure. Lỗi gốc tùy chọn.</param>
    public HookCaptureException(string reason, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
    }

    /// <summary>Stable reason suffix used after <c>capture-error:</c>. Hậu tố nguyên nhân dùng sau <c>capture-error:</c>.</summary>
    public string Reason { get; }
}
