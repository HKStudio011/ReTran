using System.Reflection;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReTran_App;
using ReTran_App.Components.Shared;
using ReTran_App.Services;
using ReTran_App.Services.Update;
using ReTran.UI;

namespace ReTran.Tests.Update;

public class UpdateUiContractTests
{
    [Fact]
    public void UpdateContractAndComponents_AreProvidedByUiAssembly()
    {
        Assembly uiAssembly = typeof(UiAssembly).Assembly;

        Assert.Equal(uiAssembly, typeof(IUpdateUi).Assembly);
        Assert.Equal(uiAssembly, typeof(UpdateReleaseInfo).Assembly);
        Assert.Equal(uiAssembly, typeof(UpdateModal).Assembly);
        Assert.Equal(uiAssembly, typeof(LoggingErrorBoundary).Assembly);
    }

    [Fact]
    public void UpdateContract_ExposesOnlyDisplayStateEventsAndNamedActions()
    {
        string[] properties = typeof(IUpdateUi).GetProperties().Select(property => property.Name).Order().ToArray();
        string[] events = typeof(IUpdateUi).GetEvents().Select(@event => @event.Name).Order().ToArray();
        string[] methods = typeof(IUpdateUi).GetMethods()
            .Where(method => !method.IsSpecialName)
            .Select(method => method.Name)
            .Order()
            .ToArray();

        Assert.Equal(
            ["AvailableRelease", "DownloadPercent", "FeatureEnabled", "IsFinalizing", "UpdateInProgress", "Version"],
            properties);
        Assert.Equal(["Cancelled", "Changed", "Failed", "StateChanged", "UpdateFound"], events);
        Assert.Equal(["CancelUpdate", "CheckOnceAsync", "StartAvailableUpdate"], methods);
        Assert.Equal(["TagName"], typeof(UpdateReleaseInfo).GetProperties().Select(property => property.Name).ToArray());
        Assert.Equal(typeof(Task<UpdateCheckResult>), typeof(IUpdateUi).GetMethod("CheckOnceAsync")?.ReturnType);
    }

    [Fact]
    public async Task UpdateModal_RendersProgressAndHidesAfterFacadeCancel()
    {
        await using var fx = UpdateUiTestHarness.Create();
        await fx.Ui.CheckOnceAsync();
        fx.Updates.ProgressToReport = 37;
        var cancelled = 0;
        fx.Ui.Cancelled += () => cancelled++;

        Task update = fx.Ui.StartAvailableUpdate();
        await fx.WaitUntilAsync(
            () => fx.Ui.UpdateInProgress && fx.Ui.DownloadPercent == 37,
            "facade phải quan sát progress của cùng coordinator");

        string progressHtml = await fx.RenderUpdateModalAsync();
        Assert.Contains("role=\"dialog\"", progressHtml, StringComparison.Ordinal);
        Assert.Contains("37%", progressHtml, StringComparison.Ordinal);
        Assert.Contains(HtmlEncoder.Default.Encode(fx.Localization["update.cancel"]), progressHtml, StringComparison.Ordinal);

        fx.Ui.CancelUpdate();
        Assert.True(fx.Updates.DownloadCancellationToken.IsCancellationRequested);
        fx.Updates.DownloadTcs.TrySetResult(Path.Combine(Path.GetTempPath(), "cancelled-ui-update.zip"));
        await update;

        string hiddenHtml = await fx.RenderUpdateModalAsync();
        Assert.DoesNotContain("role=\"dialog\"", hiddenHtml, StringComparison.Ordinal);
        Assert.Equal(1, cancelled);
        Assert.False(fx.Stopper.StopCalled);
    }

    [Fact]
    public async Task UpdateModal_RendersFinalizeWithoutCancelAndCancelRemainsNoOp()
    {
        await using var fx = UpdateUiTestHarness.Create();
        await fx.Ui.CheckOnceAsync();
        fx.Updates.ProgressToReport = 68;
        fx.Updates.DownloadTcs.SetResult(Path.Combine(Path.GetTempPath(), "finalizing-ui-update.zip"));
        TaskCompletionSource<bool> stopBlock = fx.Stopper.BlockStop();
        var cancelled = 0;
        fx.Ui.Cancelled += () => cancelled++;

        Task update = fx.Ui.StartAvailableUpdate();
        await fx.WaitUntilAsync(() => fx.Ui.IsFinalizing, "modal phải nhận trạng thái finalize");

        string html = await fx.RenderUpdateModalAsync();
        Assert.Contains(HtmlEncoder.Default.Encode(fx.Localization["update.preparing"]), html, StringComparison.Ordinal);
        Assert.DoesNotContain(HtmlEncoder.Default.Encode(fx.Localization["update.cancel"]), html, StringComparison.Ordinal);
        Assert.DoesNotContain("68%", html, StringComparison.Ordinal);

        fx.Ui.CancelUpdate();
        Assert.Equal(0, cancelled);
        Assert.True(fx.Ui.UpdateInProgress);

        stopBlock.SetResult(true);
        await update;
        Assert.Equal(["download", "verify", "stop", "install", "quit"], fx.Calls);
    }

    [Fact]
    public async Task LoggingErrorBoundary_LogsRenderFailureAndShowsLocalizedRetryFallback()
    {
        var localization = new I18nService();
        var logger = new ListLogger<LoggingErrorBoundary>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(localization);
        services.AddSingleton<ILogger<LoggingErrorBoundary>>(logger);
        services.AddSingleton<IErrorBoundaryLogger>(new NullErrorBoundaryLogger());
        RenderFragment child = builder =>
        {
            builder.OpenComponent<ThrowingComponent>(0);
            builder.CloseComponent();
        };

        string html = await RenderAsync<LoggingErrorBoundary>(
            services,
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(ErrorBoundary.ChildContent)] = child,
            }));

        Assert.Contains("role=\"alert\"", html, StringComparison.Ordinal);
        Assert.Contains(HtmlEncoder.Default.Encode(localization["setup.renderError"]), html, StringComparison.Ordinal);
        Assert.Contains(HtmlEncoder.Default.Encode(localization["setup.error.retry"]), html, StringComparison.Ordinal);
        LogEntry entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.IsType<InvalidOperationException>(entry.Exception);
        Assert.Equal("render boom", entry.Exception.Message);
        Assert.Contains("ErrorBoundary caught", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MauiUpdateRegistrations_FacadeUsesSameCheckAndCoordinatorSingletons()
    {
        await using var fx = UpdateUiTestHarness.Create();
        var services = new ServiceCollection();
        services.AddLogging();
        MauiProgram.AddUpdateServices(services);
        // Replace only external/platform boundaries; concrete update services and their UI forwarding stay real.
        services.AddSingleton<IAppUpdateService>(fx.Updates);
        services.AddSingleton<IUpdateStopper>(fx.Stopper);
        services.AddSingleton<IAppShutdown>(fx.Shutdown);
        services.AddSingleton<IAppRecovery>(fx.Recovery);
        await using var provider = services.BuildServiceProvider();

        var check = provider.GetRequiredService<UpdateCheckService>();
        var coordinator = provider.GetRequiredService<UpdateCoordinator>();
        var ui = provider.GetRequiredService<IUpdateUi>();
        Assert.Same(ui, provider.GetRequiredService<IUpdateUi>());
        Assert.Same(ui, provider.GetRequiredService<AppUpdateUi>());
        Assert.Same(check, provider.GetRequiredService<UpdateCheckService>());
        Assert.Same(coordinator, provider.GetRequiredService<UpdateCoordinator>());

        await check.CheckOnceAsync();
        Assert.Equal("v9.9.9", ui.AvailableRelease?.TagName);

        Task update = coordinator.StartUpdateAsync(fx.Release);
        await fx.WaitUntilAsync(() => ui.UpdateInProgress, "facade phải đọc coordinator do DI resolve");
        ui.CancelUpdate();
        Assert.True(fx.Updates.DownloadCancellationToken.IsCancellationRequested);
        fx.Updates.DownloadTcs.TrySetResult(null);
        await update;
        Assert.False(coordinator.UpdateInProgress);
    }

    private static async Task<string> RenderAsync<TComponent>(
        ServiceCollection services,
        ParameterView parameters)
        where TComponent : IComponent
    {
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<TComponent>(parameters);
            return root.ToHtmlString();
        });
    }

    public sealed class ThrowingComponent : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            throw new InvalidOperationException("render boom");
    }

    private sealed class NullErrorBoundaryLogger : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => ValueTask.CompletedTask;
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add(new(logLevel, formatter(state, exception), exception));
    }
}

/// <summary>Real update services with controllable external boundaries for facade/Razor runtime regressions.</summary>
internal sealed class UpdateUiTestHarness : IAsyncDisposable
{
    private UpdateUiTestHarness()
    {
        Localization = new();
        Updates = new(Release, Calls);
        Stopper = new(Calls);
        Shutdown = new(Calls);
        Recovery = new();
        Check = new(Updates, NullLogger<UpdateCheckService>.Instance);
        Coordinator = new(
            Updates,
            Stopper,
            Shutdown,
            NullLogger<UpdateCoordinator>.Instance,
            Recovery);
        Ui = new AppUpdateUi(Updates, Check, Coordinator);
    }

    public ReleaseInfo Release { get; } = new(
        "v9.9.9",
        "https://github.com/HKStudio011/retran/releases/tag/v9.9.9",
        "release notes stay in the App model",
        [new ReleaseAsset("retran.zip", "https://example.com/retran.zip")]);

    public List<string> Calls { get; } = [];

    public I18nService Localization { get; }

    public FakeAppUpdateService Updates { get; }

    public FakeUpdateStopper Stopper { get; }

    public FakeAppShutdown Shutdown { get; }

    public FakeAppRecovery Recovery { get; }

    public UpdateCheckService Check { get; }

    public UpdateCoordinator Coordinator { get; }

    public IUpdateUi Ui { get; }

    public static UpdateUiTestHarness Create() => new();

    public async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.True(condition(), $"điều kiện không đạt trong 5s: {because}");
    }

    public async Task<string> RenderUpdateModalAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Localization);
        services.AddSingleton(Ui);
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<UpdateModal>(ParameterView.Empty);
            return root.ToHtmlString();
        });
    }

    public async ValueTask DisposeAsync()
    {
        Updates.DownloadTcs.TrySetResult(null);
        Stopper.StopBlock?.TrySetResult(true);
        Coordinator.Dispose();
        await Check.DisposeAsync();
    }

    internal sealed class FakeAppUpdateService(ReleaseInfo release, List<string> calls) : IAppUpdateService
    {
        private int _checkCalls;

        public TaskCompletionSource<string?> DownloadTcs { get; set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int? ProgressToReport { get; set; }

        public bool VerifyResult { get; set; } = true;

        public string CurrentVersion => "9.9.8.0";

        public string? DownloadedZipPath { get; set; }

        public ReleaseInfo? DownloadRelease { get; private set; }

        public CancellationToken DownloadCancellationToken { get; private set; }

        public int CheckCalls => Volatile.Read(ref _checkCalls);

        public Task<ReleaseInfo?> CheckForUpdatesAsync()
        {
            Interlocked.Increment(ref _checkCalls);
            return Task.FromResult<ReleaseInfo?>(release);
        }

        public bool IsUpdateAvailable(ReleaseInfo candidate) => true;

        public async Task<string?> DownloadUpdateAsync(
            ReleaseInfo candidate,
            IProgress<int>? progress,
            CancellationToken cancellationToken = default)
        {
            DownloadRelease = candidate;
            DownloadCancellationToken = cancellationToken;
            calls.Add("download");
            if (ProgressToReport is int percent)
                progress?.Report(percent);
            return await DownloadTcs.Task;
        }

        public bool VerifyDownloadedPackage()
        {
            calls.Add("verify");
            return VerifyResult;
        }

        public Task<bool> InstallUpdateAsync()
        {
            calls.Add("install");
            return Task.FromResult(true);
        }
    }

    internal sealed class FakeUpdateStopper(List<string> calls) : IUpdateStopper
    {
        private int _stopCalled;

        public bool StopCalled => Volatile.Read(ref _stopCalled) != 0;

        public TaskCompletionSource<bool>? StopBlock { get; private set; }

        public TaskCompletionSource<bool> BlockStop()
        {
            StopBlock = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return StopBlock;
        }

        public async Task StopServicesAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _stopCalled);
            calls.Add("stop");
            if (StopBlock is not null)
                await StopBlock.Task.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    internal sealed class FakeAppShutdown(List<string> calls) : IAppShutdown
    {
        public void Quit() => calls.Add("quit");
    }

    internal sealed class FakeAppRecovery : IAppRecovery
    {
        public void RestartCurrentApp() => throw new InvalidOperationException("Recovery is not expected in this harness.");
    }
}
