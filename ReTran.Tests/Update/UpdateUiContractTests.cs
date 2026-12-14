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

public class UpdateUiContractTests : IDisposable
{
    private readonly string _settingsDirectory = Path.Combine(
        Path.GetTempPath(),
        $"retran-whats-new-ui-{Guid.NewGuid():N}");

    private string SettingsPath => Path.Combine(_settingsDirectory, "settings.json");

    public void Dispose()
    {
        try { Directory.Delete(_settingsDirectory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private AppSettingsService CreateSettingsService() => new(SettingsPath);

    [Fact]
    public void UpdateContractAndComponents_AreProvidedByUiAssembly()
    {
        Assembly uiAssembly = typeof(UiAssembly).Assembly;

        Assert.Equal(uiAssembly, typeof(IUpdateUi).Assembly);
        Assert.Equal(uiAssembly, typeof(IWhatsNewUi).Assembly);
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
    public void WhatsNewContract_ExposesOnlyVersionStateAndMarkSeenAction()
    {
        string[] properties = typeof(IWhatsNewUi).GetProperties()
            .Select(property => property.Name)
            .Order()
            .ToArray();
        string[] methods = typeof(IWhatsNewUi).GetMethods()
            .Where(method => !method.IsSpecialName)
            .Select(method => method.Name)
            .ToArray();

        Assert.Equal(["CurrentVersion", "LastSeenVersion"], properties);
        Assert.Empty(typeof(IWhatsNewUi).GetEvents());
        Assert.Equal(["MarkCurrentSeen"], methods);
        Assert.Equal(typeof(void), typeof(IWhatsNewUi).GetMethod("MarkCurrentSeen")?.ReturnType);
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

    [Fact]
    public async Task WhatsNewUi_CurrentVersion_RemainsFullWhileUpdateUiVersionIsShort()
    {
        await using var fx = UpdateUiTestHarness.Create();
        fx.Updates.CurrentVersion = "12.34.0.0";
        var ui = new AppWhatsNewUi(fx.Updates, CreateSettingsService());

        Assert.Equal("12.34.0.0", ui.CurrentVersion);
        Assert.Equal("12.34", fx.Ui.Version);
        Assert.Equal(0, fx.Updates.CheckCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("9.0.0.0")]
    [InlineData("11.0.0.0")]
    public async Task WhatsNewUi_LastSeenVersion_ForwardsFreshUpgradeAndDowngradeWithoutNetwork(
        string? lastSeenVersion)
    {
        await using var fx = UpdateUiTestHarness.Create();
        fx.Updates.CurrentVersion = "10.0.0.0";
        AppSettingsService settings = CreateSettingsService();
        settings.Save(AppSettings.Default with { LastSeenWhatsNewVersion = lastSeenVersion });
        var ui = new AppWhatsNewUi(fx.Updates, settings);

        Assert.Equal("10.0.0.0", ui.CurrentVersion);
        Assert.Equal(lastSeenVersion, ui.LastSeenVersion);
        Assert.Equal(lastSeenVersion, settings.Load().LastSeenWhatsNewVersion);
        Assert.Equal(0, fx.Updates.CheckCalls);
    }

    [Fact]
    public async Task WhatsNewUi_LegacyLastSeen_LoadsNullWithoutRewritingSettings()
    {
        await using var fx = UpdateUiTestHarness.Create();
        fx.Updates.CurrentVersion = "10.0.0.0";
        Directory.CreateDirectory(_settingsDirectory);
        byte[] original = """{"provider":"google","src":"auto","dst":"vi","appearanceRevision":7}"""u8.ToArray();
        File.WriteAllBytes(SettingsPath, original);
        var ui = new AppWhatsNewUi(fx.Updates, CreateSettingsService());

        Assert.Null(ui.LastSeenVersion);
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
        Assert.Empty(Directory.GetFiles(_settingsDirectory, "*.tmp"));
        Assert.Equal(0, fx.Updates.CheckCalls);
    }

    [Fact]
    public async Task WhatsNewUi_LastSeenFullVersion_RoundTripsThroughSettings()
    {
        await using var fx = UpdateUiTestHarness.Create();
        fx.Updates.CurrentVersion = "11.0.0.0";
        AppSettingsService settings = CreateSettingsService();
        settings.Save(AppSettings.Default with { LastSeenWhatsNewVersion = "10.20.30.40" });
        var ui = new AppWhatsNewUi(fx.Updates, new AppSettingsService(SettingsPath));

        Assert.Equal("10.20.30.40", ui.LastSeenVersion);
        Assert.Equal("10.20.30.40", settings.Load().LastSeenWhatsNewVersion);
        Assert.Contains("\"lastSeenWhatsNewVersion\": \"10.20.30.40\"",
            File.ReadAllText(SettingsPath), StringComparison.Ordinal);
        Assert.Equal(0, fx.Updates.CheckCalls);
    }

    [Fact]
    public async Task WhatsNewUi_MarkCurrentSeen_PersistsFullVersionPreservesFieldsAndIsIdempotent()
    {
        await using var fx = UpdateUiTestHarness.Create();
        fx.Updates.CurrentVersion = "9.8.7.6";
        AppSettingsService settings = CreateSettingsService();
        var initial = new AppSettings("deepl", "en", "ja", "secret-key") with
        {
            OverlayOnGame = true,
            OcrFps = 7,
            CaptureFps = 19,
            OcrMergeLines = false,
            OverlayCornerTicks = false,
            AppearanceGlass = "frosted",
            AppearanceGlassStrength = 73,
            WallpaperAssetId = "0123456789abcdef0123456789ABCDEF",
            WallpaperFit = "fit",
            WallpaperOpacity = 62,
            WallpaperBlur = 13,
            WallpaperFade = false,
            AppearanceRevision = 41,
            LastSeenWhatsNewVersion = "1.0.0.0",
        };
        settings.Save(initial);
        var expected = initial with { LastSeenWhatsNewVersion = "9.8.7.6" };
        var ui = new AppWhatsNewUi(fx.Updates, settings);

        ui.MarkCurrentSeen();
        AppSettings first = settings.Load();
        byte[] firstBytes = File.ReadAllBytes(SettingsPath);
        ui.MarkCurrentSeen();
        AppSettings second = settings.Load();

        Assert.Equal(expected, first);
        Assert.Equal(expected, second);
        Assert.Equal(firstBytes, File.ReadAllBytes(SettingsPath));
        Assert.Equal(41, first.AppearanceRevision);
        Assert.Equal(41, second.AppearanceRevision);
        Assert.Equal("deepl", second.Provider);
        Assert.Equal("secret-key", second.ApiKey);
        Assert.Equal("frosted", second.AppearanceGlass);
        Assert.Equal(0, fx.Updates.CheckCalls);
    }

    [Fact]
    public async Task WhatsNewUi_MarkCurrentSeen_PersistenceExceptionPropagates()
    {
        await using var fx = UpdateUiTestHarness.Create();
        fx.Updates.CurrentVersion = "5.4.3.2";
        var persistenceFailure = new IOException("expected settings persistence failure");
        var settings = new AppSettingsService(
            SettingsPath,
            fileExists: _ => true,
            readText: _ => throw persistenceFailure);
        var ui = new AppWhatsNewUi(fx.Updates, settings);

        IOException thrown = Assert.Throws<IOException>(new Action(() => ui.MarkCurrentSeen()));

        Assert.Same(persistenceFailure, thrown);
        Assert.False(File.Exists(SettingsPath));
        Assert.Equal(0, fx.Updates.CheckCalls);
    }

    [Fact]
    public async Task MauiWhatsNewRegistrations_UseSameFacadeUpdateAndSettingsSingletons()
    {
        await using var fx = UpdateUiTestHarness.Create();
        fx.Updates.CurrentVersion = "6.7.8.9";
        AppSettingsService settings = CreateSettingsService();
        settings.Save(AppSettings.Default with { AppearanceRevision = 12 });
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(settings);
        MauiProgram.AddUpdateServices(services);
        MauiProgram.AddHomeUiServices(services);
        services.AddSingleton<IAppUpdateService>(fx.Updates);
        services.AddSingleton<IUpdateStopper>(fx.Stopper);
        services.AddSingleton<IAppShutdown>(fx.Shutdown);
        services.AddSingleton<IAppRecovery>(fx.Recovery);
        await using var provider = services.BuildServiceProvider();

        var concrete = provider.GetRequiredService<AppWhatsNewUi>();
        var ui = provider.GetRequiredService<IWhatsNewUi>();
        Assert.Same(concrete, ui);
        Assert.Same(ui, provider.GetRequiredService<IWhatsNewUi>());
        Assert.Same(fx.Updates, provider.GetRequiredService<IAppUpdateService>());
        Assert.Same(settings, provider.GetRequiredService<AppSettingsService>());
        Assert.Same(settings, provider.GetRequiredService<IAppSettingsStore>());
        Assert.Same(provider.GetRequiredService<AppUpdateUi>(), provider.GetRequiredService<IUpdateUi>());
        Assert.Same(provider.GetRequiredService<UpdateCheckService>(),
            provider.GetRequiredService<UpdateCheckService>());
        Assert.Same(provider.GetRequiredService<UpdateCoordinator>(),
            provider.GetRequiredService<UpdateCoordinator>());

        Assert.Equal("6.7.8.9", ui.CurrentVersion);
        ui.MarkCurrentSeen();
        Assert.Equal("6.7.8.9", settings.Load().LastSeenWhatsNewVersion);
        Assert.Equal(12, settings.Load().AppearanceRevision);
        Assert.Equal(0, fx.Updates.CheckCalls);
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

        public string CurrentVersion { get; set; } = "9.9.8.0";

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
