using ReTran_App.Services.Update;

namespace ReTran_App.Services.WhatsNewRuntimeSmoke;

/// <summary>Provides deterministic local update metadata and a cancellable download without network or installer work. Cung cấp metadata update xác định và download có thể hủy mà không dùng mạng hay installer.</summary>
internal sealed class RuntimeSmokeUpdateService(RuntimeSmokeControl control) : IAppUpdateService
{
    private static readonly ReleaseInfo LocalRelease = new(
        "v99.0.0",
        "http://127.0.0.1/whats-new-runtime-smoke/release",
        null,
        [new ReleaseAsset("retran-runtime-smoke.zip", "http://127.0.0.1/whats-new-runtime-smoke/package.zip")]);

    public string CurrentVersion => control.CurrentVersion;

    public string? DownloadedZipPath => null;

    public Task<ReleaseInfo?> CheckForUpdatesAsync()
    {
        control.CountUpdateCheck();
        return Task.FromResult<ReleaseInfo?>(control.UpdateAvailable ? LocalRelease : null);
    }

    public bool IsUpdateAvailable(ReleaseInfo release) =>
        release is not null && control.UpdateAvailable;

    public Task<string?> DownloadUpdateAsync(
        ReleaseInfo release,
        IProgress<int>? progress,
        CancellationToken cancellationToken = default)
    {
        control.CountDownload();
        progress?.Report(37);
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration = cancellationToken.Register(
            () => completion.TrySetResult(null));
        completion.Task.ContinueWith(
            _ => registration.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        if (cancellationToken.IsCancellationRequested) completion.TrySetResult(null);
        return completion.Task;
    }

    public bool VerifyDownloadedPackage() => false;

    public Task<bool> InstallUpdateAsync() => Task.FromResult(false);
}
