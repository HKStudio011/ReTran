using ReTran_App.Core;

namespace ReTran_App.Services;

/// <summary>
/// Inspected identity of one game process and executable used for an explicit hook-consent decision.
/// Danh tính đã inspect của một process game và executable dùng cho quyết định consent hook tường minh.
/// </summary>
/// <param name="ProcessId">Inspected process ID. PID đã inspect.</param>
/// <param name="HwndHex">Inspected window handle in hexadecimal form. Handle cửa sổ đã inspect ở dạng hex.</param>
/// <param name="ExecutablePath">Canonical full executable path reported by Core. Path executable tuyệt đối chuẩn hóa do Core báo.</param>
/// <param name="Sha256">Lowercase SHA-256 of the executable at inspection time. SHA-256 thường của executable tại thời điểm inspect.</param>
/// <param name="DisplayName">Process name shown to the user. Tên process hiển thị cho user.</param>
public sealed record HookIdentityInfo(
    int ProcessId,
    string HwndHex,
    string ExecutablePath,
    string Sha256,
    string DisplayName);

/// <summary>
/// Combines an inspected game identity with its current exact path-and-hash consent state.
/// Kết hợp danh tính game đã inspect với trạng thái consent hiện tại theo đúng path và hash.
/// </summary>
/// <param name="Identity">Current inspected identity. Danh tính vừa inspect.</param>
/// <param name="IsAllowed">Whether an enabled durable row matches both path and hash. Có dòng bền vững đang bật khớp cả path lẫn hash hay không.</param>
public sealed record HookConsentInfo(
    HookIdentityInfo Identity,
    bool IsAllowed);

/// <summary>
/// Durable enabled consent shown in Settings; transient PID and HWND are deliberately absent.
/// Consent bền vững đang bật hiển thị trong Settings; cố ý không có PID và HWND tạm thời.
/// </summary>
/// <param name="ExecutablePath">Normalized full executable path. Path executable tuyệt đối đã chuẩn hóa.</param>
/// <param name="Sha256">Consented executable SHA-256. SHA-256 của executable đã consent.</param>
/// <param name="DisplayName">Display name stored at consent. Tên hiển thị đã lưu khi consent.</param>
/// <param name="ConsentedAtUtc">UTC timestamp of the latest explicit consent. Thời điểm UTC của lần consent tường minh gần nhất.</param>
public sealed record HookAllowlistInfo(
    string ExecutablePath,
    string Sha256,
    string DisplayName,
    DateTime ConsentedAtUtc);

/// <summary>
/// Exposes per-game hook inspection, explicit grant, durable listing, and revocation without exposing persistence types to UI.
/// Expose inspect, grant tường minh, liệt kê bền vững và revoke hook theo game mà không expose kiểu persistence cho UI.
/// </summary>
public interface IHookConsentService
{
    /// <summary>Inspects a selected game and checks its current durable consent. Inspect game đã chọn và kiểm tra consent bền vững hiện tại.</summary>
    /// <param name="source">Selected hook source with a target HWND. Nguồn hook đã chọn có HWND đích.</param>
    /// <param name="ct">Token used to cancel inspection and the consent query. Token hủy inspect và truy vấn consent.</param>
    /// <returns>The inspected identity and exact allowed state. Danh tính đã inspect và trạng thái allowed chính xác.</returns>
    Task<HookConsentInfo> InspectAsync(SourceSelection source, CancellationToken ct);

    /// <summary>Explicitly grants or refreshes consent for the inspected executable identity. Grant hoặc làm mới consent tường minh cho danh tính executable đã inspect.</summary>
    /// <param name="identity">Identity confirmed by the user's affirmative action. Danh tính được xác nhận bằng hành động đồng ý của user.</param>
    /// <param name="ct">Token used to cancel the durable write. Token hủy ghi bền vững.</param>
    /// <returns>A task that completes once consent is committed. Task hoàn tất khi consent đã được commit.</returns>
    Task GrantAsync(HookIdentityInfo identity, CancellationToken ct);

    /// <summary>Lists enabled durable consent without transient process identifiers. Liệt kê consent bền vững đang bật, không có định danh process tạm thời.</summary>
    /// <param name="ct">Token used to cancel the query. Token hủy truy vấn.</param>
    /// <returns>Enabled durable consent entries. Các mục consent bền vững đang bật.</returns>
    Task<IReadOnlyList<HookAllowlistInfo>> ListEnabledAsync(CancellationToken ct);

    /// <summary>Disables durable consent before revoking and cleaning up the matching hook session. Tắt consent bền vững trước khi revoke và cleanup session hook khớp.</summary>
    /// <param name="executablePath">Executable path whose consent is revoked. Path executable có consent bị revoke.</param>
    /// <param name="ct">Token used to cancel the durable write and cleanup wait. Token hủy ghi bền vững và việc chờ cleanup.</param>
    /// <returns>A task that completes after the durable revocation and requested cleanup. Task hoàn tất sau revoke bền vững và cleanup được yêu cầu.</returns>
    Task RevokeAsync(string executablePath, CancellationToken ct);
}
