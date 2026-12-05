namespace ReTran_App.Services.Setup;

/// <summary>
/// Exposes the minimal setup gate consumed by Home; the full wizard contract extends this gate without changing its consumers.
/// Expose cổng setup tối thiểu mà Home dùng; full wizard contract mở rộng cổng này mà không thay đổi consumer hiện có.
/// </summary>
public interface ISetupUi
{
    /// <summary>Gets whether setup reached its completed step. Cho biết setup đã tới bước hoàn tất hay chưa.</summary>
    bool IsComplete { get; }

    /// <summary>Gets whether any coordinator operation is in flight. Cho biết một thao tác coordinator có đang chạy hay không.</summary>
    bool IsRunning { get; }

    /// <summary>Gets whether setup was skipped only for this session. Cho biết setup đã bị bỏ qua chỉ cho phiên này hay chưa.</summary>
    bool SkippedForSession { get; }

    /// <summary>Raised after every setup state change. Bắn sau mọi thay đổi trạng thái setup.</summary>
    event Action? Changed;
}

/// <summary>
/// Pipeline-start guard for the first-run setup gate: completion or a session skip is required,
/// and any active setup operation blocks startup.
/// Cổng chặn start pipeline cho setup lần đầu: cần setup hoàn tất hoặc skip theo phiên,
/// và mọi thao tác setup đang chạy đều chặn startup.
/// </summary>
public static class PipelineGate
{
    /// <summary>
    /// Whether the capture/OCR pipeline may start for the supplied setup state.
    /// Pipeline capture/OCR có được start với trạng thái setup đã cho hay không.
    /// </summary>
    /// <param name="setupComplete">True once setup reached its completed step. Đúng khi setup đã tới bước hoàn tất.</param>
    /// <param name="setupRunning">True while a coordinator operation is in flight. Đúng khi một thao tác coordinator đang chạy.</param>
    /// <param name="skippedForSession">True when setup was skipped for this session. Đúng khi setup đã bị bỏ qua cho phiên này.</param>
    /// <returns>True only when setup is complete or skipped and no operation is running. True chỉ khi setup hoàn tất hoặc đã skip và không có thao tác đang chạy.</returns>
    internal static bool CanStartPipeline(bool setupComplete, bool setupRunning, bool skippedForSession) =>
        (setupComplete || skippedForSession) && !setupRunning;
}
