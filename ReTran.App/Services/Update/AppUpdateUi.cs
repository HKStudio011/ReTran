namespace ReTran_App.Services.Update;

/// <summary>
/// Forwards the UI update contract to the existing singleton update services.
/// Forward contract update của UI tới các singleton update service hiện có.
/// </summary>
internal sealed class AppUpdateUi : IUpdateUi
{
    private readonly IAppUpdateService _updates;
    private readonly UpdateCheckService _check;
    private readonly UpdateCoordinator _coordinator;

    public AppUpdateUi(
        IAppUpdateService updates,
        UpdateCheckService check,
        UpdateCoordinator coordinator)
    {
        _updates = updates;
        _check = check;
        _coordinator = coordinator;
        _check.UpdateFound += OnUpdateFound;
    }

    public string Version => AppVersionFormatter.Format(_updates.CurrentVersion);

    public bool FeatureEnabled => UpdateFeature.IsEnabled;

    public UpdateReleaseInfo? AvailableRelease =>
        _check.AvailableRelease is { } release ? ToDisplayRelease(release) : null;

    public bool UpdateInProgress => _coordinator.UpdateInProgress;

    public bool IsFinalizing => _coordinator.IsFinalizing;

    public int DownloadPercent => _coordinator.DownloadPercent;

    public event Action? StateChanged
    {
        add => _check.StateChanged += value;
        remove => _check.StateChanged -= value;
    }

    public event Action<UpdateReleaseInfo>? UpdateFound;

    public event Action? Changed
    {
        add => _coordinator.Changed += value;
        remove => _coordinator.Changed -= value;
    }

    public event Action<UpdateError>? Failed
    {
        add => _coordinator.Failed += value;
        remove => _coordinator.Failed -= value;
    }

    public event Action? Cancelled
    {
        add => _coordinator.Cancelled += value;
        remove => _coordinator.Cancelled -= value;
    }

    public Task<UpdateCheckResult> CheckOnceAsync() => _check.CheckOnceAsync();

    public Task StartAvailableUpdate() =>
        _check.AvailableRelease is { } release
            ? _coordinator.StartUpdateAsync(release)
            : Task.CompletedTask;

    public void CancelUpdate() => _coordinator.CancelUpdate();

    private void OnUpdateFound(ReleaseInfo release) => UpdateFound?.Invoke(ToDisplayRelease(release));

    private static UpdateReleaseInfo ToDisplayRelease(ReleaseInfo release) => new(release.TagName);
}
