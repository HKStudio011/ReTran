using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReTran_App;
using ReTran_App.Components.Shared;
using ReTran_App.Core;
using ReTran_App.Data;
using ReTran_App.Services;
using Dispatcher = Microsoft.AspNetCore.Components.Dispatcher;

public class LlmStartupModalStateTests
{
    [Fact]
    public void ErrorDismissal_IsGenerationScopedAcrossConsecutivePreAcceptFailures()
    {
        LlmStartupInfo first = ErrorInfo(generation: 11, attempt: 0, "first pre-accept failure");
        long? dismissed = first.Generation;
        Assert.False(LlmStartupModalState.IsVisible(first, dismissed));

        LlmStartupInfo second = ErrorInfo(generation: 12, attempt: 0, "second pre-accept failure");

        Assert.True(LlmStartupModalState.IsVisible(second, dismissed));
        Assert.Equal(0, second.Attempt); // no Core attempt is required for a visible error
    }

    [Fact]
    public void AcceptedAttempt_StaysWithinTheSameDismissalGeneration()
    {
        LlmStartupInfo preAccept = ErrorInfo(generation: 21, attempt: 0, "failed before accept");
        long? dismissed = preAccept.Generation;
        LlmStartupInfo accepted = preAccept with { Attempt = 7, Error = "failed after accept" };

        Assert.False(LlmStartupModalState.IsVisible(accepted, dismissed));
    }

    [Fact]
    public void LoadingOrNoSnapshot_IsVisibleOnlyWhileStartupExists()
    {
        var loading = new LlmStartupInfo(
            0, "fixture-model", "loading", null, null, null, false, null)
        {
            Generation = 31,
        };

        Assert.True(LlmStartupModalState.IsVisible(loading, dismissedGeneration: 31));
        Assert.False(LlmStartupModalState.IsVisible(null, dismissedGeneration: null));
    }

    [Fact]
    public async Task Modal_RendersDeterminateProgressBytesSpeedAndEta()
    {
        var pipeline = new StartupPipeline();
        var localization = new I18nService();
        localization.Set("en");
        pipeline.LlmStartup = new LlmStartupInfo(
            4, "fixture-model.gguf", "loading", 512 * 1024, 1024 * 1024, 256 * 1024, true, null)
        {
            Generation = 41,
        };

        string html = await RenderModalAsync(pipeline, localization);

        Assert.Contains("role=\"dialog\"", html, StringComparison.Ordinal);
        Assert.Contains("fixture-model.gguf", html, StringComparison.Ordinal);
        Assert.Contains("role=\"progressbar\"", html, StringComparison.Ordinal);
        Assert.Contains("aria-valuenow=\"50\"", html, StringComparison.Ordinal);
        Assert.Contains("50%", html, StringComparison.Ordinal);
        Assert.Contains("512 KB", html, StringComparison.Ordinal);
        Assert.Contains("1 MB", html, StringComparison.Ordinal);
        Assert.Contains("256 KB", html, StringComparison.Ordinal);
        Assert.Contains("0:02", html, StringComparison.Ordinal);
        Assert.Contains(HtmlEncoder.Default.Encode(localization["llm.startup.cancel"]), html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Modal_RendersReadyAsComplete()
    {
        var pipeline = new StartupPipeline();
        var localization = new I18nService();
        localization.Set("en");
        pipeline.LlmStartup = new LlmStartupInfo(
            5, "fixture-model", "ready", 10, 10, null, false, null)
        {
            Generation = 42,
        };

        string readyHtml = await RenderModalAsync(pipeline, localization);

        Assert.Contains("aria-valuenow=\"100\"", readyHtml, StringComparison.Ordinal);
        Assert.Contains("100%", readyHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Modal_RendersErrorWithIndeterminateProgressAndCloseAction()
    {
        var pipeline = new StartupPipeline();
        var localization = new I18nService();
        localization.Set("en");
        pipeline.LlmStartup = ErrorInfo(43, 0, "startup failed before accept");

        string errorHtml = await RenderModalAsync(pipeline, localization);

        Assert.Contains("class=\"rt-llm-progress indeterminate\"", errorHtml, StringComparison.Ordinal);
        Assert.Contains("role=\"alert\"", errorHtml, StringComparison.Ordinal);
        Assert.Contains("startup failed before accept", errorHtml, StringComparison.Ordinal);
        Assert.Contains(HtmlEncoder.Default.Encode(localization["llm.startup.close"]), errorHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(HtmlEncoder.Default.Encode(localization["llm.startup.cancel"]), errorHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Modal_CancelAsync_ForwardsTheCapturedGeneration()
    {
        var pipeline = new StartupPipeline
        {
            LlmStartup = new LlmStartupInfo(
                0, "fixture-model", "loading", null, null, null, false, null)
            {
                Generation = 73,
            },
        };
        var localization = new I18nService();
        var services = ModalServices(localization);
        await using ServiceProvider provider = services.BuildServiceProvider();
        using var renderer = new ModalTestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        LlmStartupModal modal = await renderer.RenderAsync<LlmStartupModal>(ModalParameters(pipeline));

        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            Task cancel = (Task)CancelMethod().Invoke(modal, null)!;
            await cancel;
        });

        Assert.Equal(73, Assert.Single(pipeline.CancelledGenerations));
        Assert.Equal("cancelling", pipeline.LlmStartup?.Phase);
    }

    [Fact]
    public async Task Modal_ErrorClose_DismissesOnlyThatGeneration()
    {
        var pipeline = new StartupPipeline
        {
            LlmStartup = ErrorInfo(81, 0, "first failure"),
        };
        var localization = new I18nService();
        var services = ModalServices(localization);
        await using ServiceProvider provider = services.BuildServiceProvider();
        using var renderer = new ModalTestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        LlmStartupModal modal = await renderer.RenderAsync<LlmStartupModal>(ModalParameters(pipeline));

        await renderer.Dispatcher.InvokeAsync(() =>
        {
            _ = CloseMethod().Invoke(modal, null);
        });

        Assert.False(IsVisible(modal));
        Assert.Equal(81, DismissedGeneration(modal));

        await renderer.Dispatcher.InvokeAsync(() =>
            pipeline.Publish(pipeline.LlmStartup! with { Attempt = 9, Error = "accepted attempt failed" }));
        Assert.False(IsVisible(modal));

        await renderer.Dispatcher.InvokeAsync(() =>
            pipeline.Publish(ErrorInfo(82, 0, "new startup failure")));
        Assert.True(IsVisible(modal));
        Assert.Equal(81, DismissedGeneration(modal));
    }

    [Fact]
    public async Task MauiPipelineRegistrations_ForwardBothInterfacesToTheSameControllerSingleton()
    {
        string settingsPath = Path.Combine(Path.GetTempPath(), $"retran-llm-ui-{Guid.NewGuid():N}.json");
        var peer = new NoopCorePeer();
        var options = new DbContextOptionsBuilder<RetranDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new RetranDbContext(options);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ICorePeer>(peer);
        services.AddSingleton(new AppSettingsService(settingsPath));
        services.AddSingleton(new TranslationCache(db));
        services.AddSingleton<OverlayState>();
        services.AddSingleton<PreviewState>();

        MauiProgram.AddPipelineServices(services);

        await using ServiceProvider provider = services.BuildServiceProvider();
        var controller = provider.GetRequiredService<PipelineController>();
        var control = provider.GetRequiredService<IPipelineControl>();
        var ui = provider.GetRequiredService<IPipelineUi>();
        Assert.Same(controller, control);
        Assert.Same(controller, ui);
        Assert.Same(ui, provider.GetRequiredService<IPipelineUi>());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(PipelineController));

        await ui.CancelLlmStartupAsync(long.MaxValue, CancellationToken.None);
        Assert.Equal(0, peer.CallCount); // stale/no-active cancel neither polls nor calls Core
    }

    private static ServiceCollection ModalServices(I18nService localization)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(localization);
        return services;
    }

    private static ParameterView ModalParameters(StartupPipeline pipeline) =>
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(LlmStartupModal.Pipeline)] = pipeline,
        });

    private static async Task<string> RenderModalAsync(StartupPipeline pipeline, I18nService localization)
    {
        ServiceCollection services = ModalServices(localization);
        await using ServiceProvider provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            HtmlRootComponent root = await renderer.RenderComponentAsync<LlmStartupModal>(ModalParameters(pipeline));
            return root.ToHtmlString();
        });
    }

    private static bool IsVisible(LlmStartupModal modal) =>
        (bool)(typeof(LlmStartupModal)
            .GetProperty("Visible", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(modal) ?? false);

    private static long? DismissedGeneration(LlmStartupModal modal) =>
        (long?)typeof(LlmStartupModal)
            .GetField("_dismissedGeneration", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(modal);

    private static MethodInfo CancelMethod() =>
        typeof(LlmStartupModal).GetMethod("CancelAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static MethodInfo CloseMethod() =>
        typeof(LlmStartupModal).GetMethod("Close", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static LlmStartupInfo ErrorInfo(long generation, long attempt, string error) =>
        new(attempt, "fixture-model", "error", null, null, null, false, error)
        {
            Generation = generation,
        };

    private sealed class StartupPipeline : IPipelineUi
    {
        public LlmStartupInfo? LlmStartup { get; set; }

        public bool IsRunning => false;

        public SourceSelection? ActiveSource => null;

        public PipelineRuntimeSnapshot Runtime => new(
            PipelineRuntimePhase.Stopped, false, null, null, null);

        public List<long> CancelledGenerations { get; } = [];

        public event Action? LlmStartupChanged;
        public event Action? StateChanged { add { } remove { } }
        public event Action? RuntimeChanged { add { } remove { } }
        public event Action<bool, string?>? PipelineStateChanged { add { } remove { } }

        public Task CancelLlmStartupAsync(long generation, CancellationToken ct)
        {
            CancelledGenerations.Add(generation);
            if (LlmStartup is { } current && current.Generation == generation && current.Phase != "error")
                LlmStartup = current with { Phase = "cancelling" };
            LlmStartupChanged?.Invoke();
            return Task.CompletedTask;
        }

        public void Publish(LlmStartupInfo? info)
        {
            LlmStartup = info;
            LlmStartupChanged?.Invoke();
        }

        public Task StartAsync(SourceSelection source, CancellationToken ct) => throw new NotSupportedException();
        public Task StartCoreAsync(SourceSelection source, CancellationToken ct) => throw new NotSupportedException();
        public Task RunAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task PauseAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task RestartAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task ReplaceSourceAsync(SourceSelection source, CancellationToken ct) => throw new NotSupportedException();
        public Task StopAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<(IReadOnlyList<MonitorInfo> Monitors, IReadOnlyList<WindowInfo> Windows)> ListSourcesAsync(CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<OcrModelInfo>> ListOcrModelsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<LlmModelInfo>> ListLlmModelsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<LlmRuntimeStatusInfo> GetLlmRuntimeStatusAsync(CancellationToken ct, string? flavor = null) =>
            throw new NotSupportedException();
        public bool IsOcrModelMissing(Exception? ex) => false;
        public bool IsLlmComponentMissing(Exception? ex) => false;
        public Task DownloadOcrModelAsync(string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> ApplyOcrPairIfIdleAsync(string det, string rec, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<OcrParamSpec>> GetOcrConfigSchemaAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<OcrConfigSetResult> SetOcrConfigAsync(IReadOnlyDictionary<string, JsonNode?> values, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadLlmModelAsync(string name, CancellationToken ct) => throw new NotSupportedException();
        public Task SetLlmModelAsync(string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<LlmRuntimeCheckInfo> CheckLlmRuntimeAsync(string flavor, CancellationToken ct) => throw new NotSupportedException();
        public Task<long> DownloadLlmRuntimeAsync(string flavor, CancellationToken ct) => throw new NotSupportedException();
        public Task<LlmServerStatusInfo> GetLlmServerStatusAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NoopCorePeer : ICorePeer
    {
        public bool IsStarted => true;

        public int CallCount { get; private set; }

        public event Action<string, JsonNode?>? NotificationReceived
        {
            add { }
            remove { }
        }

        public event Action<Exception>? HandlerError
        {
            add { }
            remove { }
        }

        public event Action<int>? Exited
        {
            add { }
            remove { }
        }

        public Task StartCoreAsync(CancellationToken ct) => Task.CompletedTask;

        public Task<JsonNode?> CallAsync(string method, JsonNode? @params, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult<JsonNode?>(new JsonObject());
        }

        public void SetRequestHandler(Func<string, JsonNode?, Task<JsonNode?>> handler)
        {
        }
    }

#pragma warning disable BL0006 // Test-only renderer for real component lifecycle and event dispatch.
    private sealed class ModalTestRenderer(IServiceProvider services, ILoggerFactory loggerFactory)
        : Renderer(services, loggerFactory)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task<TComponent> RenderAsync<TComponent>(ParameterView parameters)
            where TComponent : IComponent =>
            Dispatcher.InvokeAsync(async () =>
            {
                var component = (TComponent)InstantiateComponent(typeof(TComponent));
                await RenderRootComponentAsync(AssignRootComponentId(component), parameters);
                return component;
            });

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

        protected override void HandleException(Exception exception) =>
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
#pragma warning restore BL0006
}
