namespace ReTran_App.Core;

/// <summary>
/// The pipeline surface the floating menu and stats consume: start/stop, source listing, run state.
/// The App-owned pipeline controller implements it so both consumers can be faked in tests.
/// Bề mặt pipeline mà menu nổi và thống kê dùng: start/dừng, liệt kê nguồn, trạng thái chạy.
/// Pipeline controller do App sở hữu implement để test fake được.
/// </summary>
public interface IPipelineControl
{
    /// <summary>Whether the full pipeline is currently running. Pipeline đầy đủ có đang chạy hay không.</summary>
    bool IsRunning { get; }

    /// <summary>
    /// The capture source of the current session, or <see langword="null"/> when no session is active.
    /// Nguồn capture của phiên hiện tại, hoặc <see langword="null"/> khi không có phiên đang chạy.
    /// </summary>
    SourceSelection? ActiveSource { get; }

    /// <summary>Shared runtime snapshot consumed by every UI surface. Ảnh chụp runtime dùng chung mà mọi bề mặt UI tiêu thụ.</summary>
    PipelineRuntimeSnapshot Runtime { get; }

    /// <summary>Starts a full-compatible pipeline session for the given source. Khởi động phiên pipeline tương thích đầy đủ cho nguồn đã cho.</summary>
    Task StartAsync(SourceSelection source, CancellationToken ct);

    /// <summary>Starts Core, loads models and enters the ready preview session. Khởi động Core, nạp model và vào phiên preview đã sẵn sàng.</summary>
    /// <param name="source">Capture source prepared for the first session. Nguồn capture được chuẩn bị cho phiên đầu tiên.</param>
    /// <param name="ct">Token used to cancel preparation. Token dùng để hủy việc chuẩn bị.</param>
    /// <returns>A task that completes when the preview session is ready. Task hoàn tất khi phiên preview đã sẵn sàng.</returns>
    Task StartCoreAsync(SourceSelection source, CancellationToken ct);

    /// <summary>Replaces the ready preview session with the full capture/OCR session. Thay phiên preview đã sẵn sàng bằng phiên capture/OCR đầy đủ.</summary>
    /// <param name="ct">Token used to cancel the replacement. Token dùng để hủy việc thay thế.</param>
    /// <returns>A task that completes when the full session is running. Task hoàn tất khi phiên đầy đủ đang chạy.</returns>
    Task RunAsync(CancellationToken ct);

    /// <summary>Replaces the full session with the idle-OCR preview session. Thay phiên đầy đủ bằng phiên preview để OCR rảnh.</summary>
    /// <param name="ct">Token used to cancel the replacement. Token dùng để hủy việc thay thế.</param>
    /// <returns>A task that completes when the preview session is paused. Task hoàn tất khi phiên preview đã tạm dừng.</returns>
    Task PauseAsync(CancellationToken ct);

    /// <summary>Re-runs the current session mode and source without restarting Core. Chạy lại mode và nguồn của phiên hiện tại mà không khởi động lại Core.</summary>
    /// <param name="ct">Token used to cancel the restart. Token dùng để hủy việc khởi động lại.</param>
    /// <returns>A task that completes when the restarted session is ready. Task hoàn tất khi phiên đã khởi động lại sẵn sàng.</returns>
    Task RestartAsync(CancellationToken ct);

    /// <summary>Replaces the active session source without persisting the selection. Thay nguồn của phiên đang hoạt động mà không lưu lựa chọn.</summary>
    /// <param name="source">Persisted replacement capture source. Nguồn thay thế đã được bên gọi lưu.</param>
    /// <param name="ct">Token used to cancel the replacement. Token dùng để hủy việc thay thế.</param>
    /// <returns>A task that completes when the replacement session is active. Task hoàn tất khi phiên thay thế đang hoạt động.</returns>
    Task ReplaceSourceAsync(SourceSelection source, CancellationToken ct);

    /// <summary>Stops the current session (Core treats the stop as idempotent). Dừng phiên hiện tại (Core coi lệnh dừng là idempotent).</summary>
    Task StopAsync(CancellationToken ct);

    /// <summary>Lists the capturable monitors and windows. Liệt kê các màn hình và cửa sổ có thể capture.</summary>
    Task<(IReadOnlyList<MonitorInfo> Monitors, IReadOnlyList<WindowInfo> Windows)> ListSourcesAsync(CancellationToken ct);

    /// <summary>
    /// Raised whenever the run state or active source changes — a user start/stop and an abrupt
    /// pipeline stop alike. Được phát mỗi khi trạng thái chạy hoặc nguồn thay đổi — cả start/dừng do
    /// người dùng lẫn dừng đột xuất.
    /// </summary>
    event Action? StateChanged;

    /// <summary>
    /// Raised after every shared runtime snapshot transition. Được phát sau mỗi lần chuyển ảnh chụp runtime dùng chung.
    /// </summary>
    event Action? RuntimeChanged;

    /// <summary>
    /// Raised when Core reports the loop stopped unexpectedly (sidecar died, capture error). A
    /// normal user stop does not raise it. Được phát khi Core báo loop dừng đột xuất (sidecar chết,
    /// lỗi capture). Dừng bình thường do người dùng không phát event này.
    /// </summary>
    event Action<bool, string?>? PipelineStateChanged;
}
