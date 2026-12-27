using ReTran_App.Core;

namespace ReTran_App.Services;

/// <summary>Outcome of a compare-and-restore source rollback.</summary>
/// <remarks>Kết quả của việc so sánh và khôi phục khi rollback nguồn.</remarks>
public enum SourceSelectionRestoreResult
{
    /// <summary>The persisted source still matched the failed operation and was restored.</summary>
    /// <remarks>Fonte đã lưu vẫn khớp với thao tác thất bại và đã được khôi phục.</remarks>
    Restored,

    /// <summary>A newer source selection won, so its persisted values were left untouched.</summary>
    /// <remarks>Một lựa chọn nguồn mới hơn đã thắng, vì giá trị đã lưu của nó được giữ nguyên.</remarks>
    Superseded,

    /// <summary>The rollback could not be persisted.</summary>
    /// <remarks>Rollback không thể được lưu.</remarks>
    Failed,
}

/// <summary>
/// Serializes capture-source persistence, replacement and rollback across UI surfaces.
/// tuần tự hóa việc lưu, thay thế và rollback nguồn capture giữa các bề mặt UI.
/// </summary>
public sealed class SourceSelectionCoordinator
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IAppSettingsStore _settings;

    /// <summary>Creates the coordinator over the shared settings store.</summary>
    /// <remarks>Tạo coordinator trên kho settings dùng chung.</remarks>
    /// <param name="settings">Settings store used for source persistence.</param>
    /// <param name="settings">Kho settings dùng để lưu nguồn.</param>
    public SourceSelectionCoordinator(IAppSettingsStore settings) =>
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

    /// <summary>Runs one source operation without allowing another source operation to interleave.</summary>
    /// <remarks>Chạy một thao tác nguồn mà không cho thao tác nguồn khác chen vào.</remarks>
    /// <param name="operation">Persist, replace and rollback work for one source selection.</param>
    /// <param name="operation">Công việc lưu, thay thế và rollback cho một lựa chọn nguồn.</param>
    public async Task RunExclusiveAsync(Func<Task> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await operation().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Persists the normalized source triple for a selection.</summary>
    /// <remarks>Lưu bộ ba nguồn đã chuẩn hóa cho một lựa chọn.</remarks>
    /// <param name="source">Selection to persist.</param>
    /// <param name="source">Lựa chọn cần lưu.</param>
    /// <returns>The settings saved by the store.</returns>
    /// <returns>Cài đặt đã được kho lưu.</returns>
    public AppSettings Persist(SourceSelection source) => _settings.Update(current => current with
    {
        SourceUseWindow = source.UseWindow,
        SourceMonitor = source.UseWindow ? 0 : source.Monitor,
        SourceHwnd = source.UseWindow ? source.HwndHex : null,
    });

    /// <summary>
    /// Restores the previous source triple only when the persisted source still equals the failed write.
    /// chỉ khôi phục bộ ba nguồn trước khi nguồn đã lưu vẫn bằng giá trị ghi thất bại.
    /// </summary>
    /// <param name="before">Settings read before the failed selection was persisted.</param>
    /// <param name="before">Cài đặt đọc trước khi lưu lựa chọn thất bại.</param>
    /// <param name="written">Source selection persisted by the failed operation.</param>
    /// <param name="written">Lựa chọn nguồn đã được thao tác thất bại lưu.</param>
    /// <returns>The restore outcome; a newer selection is never overwritten.</returns>
    /// <returns>Kết quả khôi phục; không bao giờ ghi đè lựa chọn mới hơn.</returns>
    public SourceSelectionRestoreResult RestoreIfUnchanged(
        AppSettings before,
        SourceSelection written)
    {
        ArgumentNullException.ThrowIfNull(before);
        bool restored = false;
        try
        {
            _settings.Update(current =>
            {
                if (!Matches(current, written)) return current;
                restored = true;
                return current with
                {
                    SourceUseWindow = before.SourceUseWindow,
                    SourceMonitor = before.SourceMonitor,
                    SourceHwnd = before.SourceHwnd,
                };
            });
            return restored ? SourceSelectionRestoreResult.Restored : SourceSelectionRestoreResult.Superseded;
        }
        catch (Exception)
        {
            return SourceSelectionRestoreResult.Failed;
        }
    }

    private static bool Matches(AppSettings current, SourceSelection written) =>
        current.SourceUseWindow == written.UseWindow &&
        current.SourceMonitor == (written.UseWindow ? 0 : written.Monitor) &&
        current.SourceHwnd == (written.UseWindow ? written.HwndHex : null);
}
