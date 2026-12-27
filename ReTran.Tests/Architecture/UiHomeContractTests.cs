using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReTran_App;
using ReTran_App.Components.Pages;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.FloatingMenu;
using ReTran_App.Services.OverlayFeed;
using ReTran_App.Services.OverlayWindow;
using ReTran_App.Services.Setup;
using ReTran_App.Services.Tray;
using Dispatcher = Microsoft.AspNetCore.Components.Dispatcher;
using OcrModelInfo = ReTran_App.Core.OcrModelInfo;

#pragma warning disable BL0006 // Test-only renderer lifecycle and display batch handling.
public class UiHomeContractTests
{
    private const string HookDialogName = "ReTran_App.Components.Shared.HookConsentDialog";
    private static readonly HookIdentityInfo OriginalIdentity = new(
        42, "0x10", @"C:\Games\ReTran Fixture\game.exe", new string('a', 64), "game.exe");

    [Fact]
    public void HomeSlice_IsOwnedByUiWithPortableContractsAndAppImplementations()
    {
        string repositoryRoot = FindRepositoryRoot();
        Assembly uiAssembly = typeof(ReTran.UI.UiAssembly).Assembly;
        Assembly appAssembly = typeof(MauiProgram).Assembly;

        Type[] uiTypes =
        [
            typeof(Home), typeof(IPipelineControl), typeof(IPipelineUi), typeof(IPreviewState),
            typeof(IRunStats), typeof(IOverlayFeed), typeof(IFloatingMenuControl), typeof(IOverlayToggle),
            typeof(IAppSettingsStore), typeof(ISetupUi), typeof(AppSettings), typeof(DownloadProgress),
            typeof(PipelineGate), typeof(SourceSelection), typeof(MonitorInfo), typeof(WindowInfo),
            typeof(OcrModelInfo), typeof(LlmModelInfo), typeof(LlmRuntimeStatusInfo),
            typeof(LlmRuntimeAttemptState), typeof(PreviewFrame),
        ];
        foreach (Type type in uiTypes)
            Assert.Equal(uiAssembly, type.Assembly);

        Assert.Equal(appAssembly, typeof(PipelineController).Assembly);
        Assert.Equal(appAssembly, typeof(PreviewState).Assembly);
        Assert.Equal(appAssembly, typeof(RunStats).Assembly);
        Assert.Equal(appAssembly, typeof(OverlayFeedServer).Assembly);
        Assert.Equal(appAssembly, typeof(FloatingMenuService).Assembly);
        Assert.Equal(appAssembly, typeof(OverlayWindowService).Assembly);
        Assert.Equal(appAssembly, typeof(AppSettingsService).Assembly);
        Assert.Equal(appAssembly, typeof(SetupCoordinator).Assembly);
        Assert.True(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.UI", "Components", "Pages", "Home.razor")));
        Assert.False(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.App", "Components", "Pages", "Home.razor")));
    }

    [Fact]
    public void HomeContracts_ExposeOnlyTheSpecifiedGateSettingsAndControlSurface()
    {
        Assert.Equal(
            ["IsComplete", "IsRunning", "SkippedForSession"],
            typeof(ISetupUi).GetProperties().Select(property => property.Name).Order().ToArray());
        Assert.Equal(["Changed"], typeof(ISetupUi).GetEvents().Select(@event => @event.Name).ToArray());
        Assert.DoesNotContain(typeof(ISetupUi).GetMethods(), method => !method.IsSpecialName);

        Assert.Equal(
            ["Load", "Update"],
            typeof(IAppSettingsStore).GetMethods().Where(method => !method.IsSpecialName)
                .Select(method => method.Name).Order().ToArray());
        Assert.Equal(["Changed"], typeof(IAppSettingsStore).GetEvents().Select(@event => @event.Name).ToArray());
        Assert.Empty(typeof(IAppSettingsStore).GetProperties());

        Assert.Equal(["Latest"], typeof(IPreviewState).GetProperties().Select(property => property.Name).ToArray());
        Assert.Equal(["Changed"], typeof(IPreviewState).GetEvents().Select(@event => @event.Name).ToArray());
        Assert.DoesNotContain(typeof(IPreviewState).GetMethods(), method => !method.IsSpecialName);

        Assert.Equal(
            ["BoxCount", "Fps", "TranslatedLineCount"],
            typeof(IRunStats).GetProperties().Select(property => property.Name).Order().ToArray());
        Assert.Equal(["Changed"], typeof(IRunStats).GetEvents().Select(@event => @event.Name).ToArray());

        Assert.Equal(
            ["Port", "Started"],
            typeof(IOverlayFeed).GetProperties().Select(property => property.Name).Order().ToArray());
        Assert.Equal(
            ["StartAsync"],
            typeof(IOverlayFeed).GetMethods().Where(method => !method.IsSpecialName)
                .Select(method => method.Name).ToArray());

        Assert.Equal(
            ["SetEnabled"],
            typeof(IFloatingMenuControl).GetMethods().Where(method => !method.IsSpecialName)
                .Select(method => method.Name).ToArray());
        Assert.Empty(typeof(IFloatingMenuControl).GetProperties());
        Assert.Equal(["IsEnabled"], typeof(IOverlayToggle).GetProperties().Select(property => property.Name).ToArray());
        Assert.Equal(
            ["SetEnabled"],
            typeof(IOverlayToggle).GetMethods().Where(method => !method.IsSpecialName)
                .Select(method => method.Name).ToArray());

        Assert.Contains(typeof(IPipelineControl), typeof(IPipelineUi).GetInterfaces());
        Assert.Equal(
            [
                "ApplyOcrPairIfIdleAsync", "CancelLlmStartupAsync", "CheckLlmRuntimeAsync",
                "DownloadLlmModelAsync", "DownloadLlmRuntimeAsync", "DownloadOcrModelAsync",
                "GetLlmRuntimeStatusAsync", "GetLlmServerStatusAsync", "GetOcrConfigSchemaAsync",
                "IsLlmComponentMissing", "IsOcrModelMissing", "ListLlmModelsAsync",
                "ListOcrModelsAsync", "SetLlmModelAsync", "SetOcrConfigAsync",
            ],
            typeof(IPipelineUi).GetMethods().Where(method => !method.IsSpecialName)
                .Select(method => method.Name).Order().ToArray());
        Assert.Equal("core-exited", typeof(IPipelineUi).GetField("CoreExitedReason")?.GetRawConstantValue());
    }

    [Fact]
    public void PipelineControl_ContractExposesSharedRuntimeStateAndLifecycleActions()
    {
        Assembly uiAssembly = typeof(ReTran.UI.UiAssembly).Assembly;
        Assert.Equal(uiAssembly, typeof(PipelineRuntimePhase).Assembly);
        Assert.Equal(uiAssembly, typeof(PipelineRuntimeSnapshot).Assembly);
        Assert.Equal(
            ["Stopped", "Starting", "Ready", "Running", "Paused", "Stopping", "Error"],
            Enum.GetNames<PipelineRuntimePhase>());
        Assert.Equal(
            ["ActiveSource", "Error", "IsBusy", "PendingSource", "Phase"],
            typeof(PipelineRuntimeSnapshot).GetProperties()
                .Where(property => property.Name is not "EqualityContract")
                .Select(property => property.Name)
                .Order()
                .ToArray());
        Assert.Equal(
            ["Phase", "IsBusy", "ActiveSource", "PendingSource", "Error"],
            typeof(PipelineRuntimeSnapshot).GetConstructors().Single().GetParameters()
                .Select(parameter => parameter.Name).ToArray());

        Assert.Equal(
            ["ActiveSource", "IsRunning", "Runtime"],
            typeof(IPipelineControl).GetProperties().Select(property => property.Name).Order().ToArray());
        Assert.Equal(
            ["PipelineStateChanged", "RuntimeChanged", "StateChanged"],
            typeof(IPipelineControl).GetEvents().Select(@event => @event.Name).Order().ToArray());
        Assert.Equal(
            [
                "ListSourcesAsync", "PauseAsync", "ReplaceSourceAsync", "RestartAsync", "RunAsync",
                "StartAsync", "StartCoreAsync", "StopAsync",
            ],
            typeof(IPipelineControl).GetMethods().Where(method => !method.IsSpecialName)
                .Select(method => method.Name).Order().ToArray());
    }

    [Fact]
    public void Home_InjectsOnlyUiOwnedServicesAndContracts()
    {
        PropertyInfo[] injected = typeof(Home).GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(property => property.GetCustomAttribute<InjectAttribute>() is not null)
            .ToArray();
        string[] injectedTypes = injected.Select(property => property.PropertyType.FullName!).Order().ToArray();

        Assert.Equal(
            new[]
            {
                typeof(I18nService).FullName, typeof(IAppSettingsStore).FullName,
                typeof(IFloatingMenuControl).FullName, typeof(IOverlayFeed).FullName,
                typeof(IOverlayToggle).FullName, typeof(IPipelineUi).FullName,
                typeof(IHookConsentService).FullName,
                typeof(IPreviewState).FullName, typeof(IRunStats).FullName,
                typeof(ISetupUi).FullName, typeof(JsInteropService).FullName, typeof(ToastService).FullName,
                typeof(SourceSelectionCoordinator).FullName,
            }.Order().ToArray(),
            injectedTypes);
        Assert.All(injected, property =>
            Assert.NotEqual(typeof(MauiProgram).Assembly, property.PropertyType.Assembly));
    }

    [Fact]
    public async Task HomeRegistrations_ForwardEveryContractToTheSameConcreteSingleton()
    {
        var services = new ServiceCollection();
        PreviewState preview = AddUninitialized<PreviewState>(services);
        OverlayFeedServer feed = AddUninitialized<OverlayFeedServer>(services);
        RunStats stats = AddUninitialized<RunStats>(services);
        FloatingMenuService menu = AddUninitialized<FloatingMenuService>(services);
        AppSettingsService settings = AddUninitialized<AppSettingsService>(services);
        SetupCoordinator setup = AddUninitialized<SetupCoordinator>(services);
        OverlayWindowService overlay = AddUninitialized<OverlayWindowService>(services);

        MauiProgram.AddHomeUiServices(services);

        await using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Same(preview, provider.GetRequiredService<IPreviewState>());
        Assert.Same(feed, provider.GetRequiredService<IOverlayFeed>());
        Assert.Same(stats, provider.GetRequiredService<IRunStats>());
        Assert.Same(menu, provider.GetRequiredService<IFloatingMenuControl>());
        Assert.Same(settings, provider.GetRequiredService<IAppSettingsStore>());
        Assert.Same(setup, provider.GetRequiredService<ISetupUi>());
        Assert.Same(overlay, provider.GetRequiredService<IOverlayToggle>());
        Assert.Same(
            provider.GetRequiredService<SourceSelectionCoordinator>(),
            provider.GetRequiredService<SourceSelectionCoordinator>());

        Type[] contracts =
        [
            typeof(IPreviewState), typeof(IOverlayFeed), typeof(IRunStats), typeof(IFloatingMenuControl),
            typeof(IAppSettingsStore), typeof(ISetupUi), typeof(IOverlayToggle),
        ];
        foreach (Type contract in contracts)
        {
            ServiceDescriptor descriptor = Assert.Single(services, item => item.ServiceType == contract);
            Assert.Equal(ServiceLifetime.Singleton, descriptor.Lifetime);
            Assert.NotNull(descriptor.ImplementationFactory);
        }
    }

    [Fact]
    public void SourceSelection_HookKeepsWindowAnchorAndThreeArgumentDefaults()
    {
        var legacy = new SourceSelection(true, 0, "0x42");
        Assert.False(legacy.UseHook);
        Assert.Equal(0, legacy.ProcessId);

        var game = new SourceSelection(true, 0, "0x42", UseHook: true, ProcessId: 99);
        Assert.True(game.UseWindow);
        Assert.Equal("0x42", game.HwndHex);
        Assert.True(game.UseHook);
        Assert.Equal(99, game.ProcessId);

        ParameterInfo[] parameters = typeof(SourceSelection).GetConstructors().Single().GetParameters();
        Assert.Equal(
            new[] { "UseWindow", "Monitor", "HwndHex", "UseHook", "ProcessId" },
            parameters.Select(parameter => parameter.Name));
        Assert.True(parameters[3].HasDefaultValue);
        Assert.Equal(false, parameters[3].DefaultValue);
        Assert.True(parameters[4].HasDefaultValue);
        Assert.Equal(0, parameters[4].DefaultValue);
    }

    [Fact]
    public async Task Home_GameOption_UsesExistingWindowListAndRequiresWindow()
    {
        await using var fx = new HomeTestHarness();
        Home home = await fx.RenderHomeAsync();
        await SelectGameAsync(fx, home);

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(home);
        SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-source-kind"), "game"));
        Assert.NotEmpty(SettingsModalContract.FindElements(frames,
            attributes => Equals(attributes.GetValueOrDefault("value"), "0x10")));

        await fx.SetFieldAsync(home, "_windowHwnd", string.Empty);
        await fx.InvokeHomeAsync(home, "StartPipelineAsync");

        Assert.Equal(fx.Localization["deck.error.pickWindow"],
            SettingsModalContract.GetPrivateField<string?>(home, "_pipelineError"));
        Assert.Equal(0, fx.HookConsent.InspectCalls);
        Assert.Equal(0, fx.Pipeline.StartCoreCalls);
    }

    [Fact]
    public async Task Home_GameAlreadyAllowed_InspectsThenStartsWithoutGrantingAgain()
    {
        await using var fx = new HomeTestHarness();
        fx.HookConsent.NextConsent = new HookConsentInfo(OriginalIdentity, IsAllowed: true);
        Home home = await fx.RenderHomeAsync();
        await SelectGameAsync(fx, home);

        await fx.InvokeHomeAsync(home, "StartPipelineAsync");

        Assert.Equal(1, fx.HookConsent.InspectCalls);
        Assert.Empty(fx.HookConsent.Granted);
        SourceSelection source = Assert.IsType<SourceSelection>(fx.Pipeline.LastSource);
        Assert.True(source.UseWindow);
        Assert.True(source.UseHook);
        Assert.Equal("0x10", source.HwndHex);
        Assert.Equal(42, source.ProcessId);
        Assert.Equal(1, fx.Pipeline.StartCoreCalls);
    }

    [Fact]
    public async Task Home_GameConsentCancel_ClearsPendingWithoutGrantOrStart()
    {
        await using var fx = new HomeTestHarness();
        Home home = await fx.RenderHomeAsync();
        await SelectGameAsync(fx, home);
        await fx.InvokeHomeAsync(home, "StartPipelineAsync");

        HookConsentInfo? pending = SettingsModalContract.GetPrivateField<HookConsentInfo?>(
            home, "_pendingHookConsent");
        Assert.NotNull(pending);
        Assert.Equal(OriginalIdentity.ExecutablePath, pending.Identity.ExecutablePath);
        SettingsComponentFrame dialog = SettingsModalContract.FindComponent(
            SettingsModalContract.RenderFrames(home), HookDialogName);
        await fx.Renderer.Dispatcher.InvokeAsync(() => SettingsModalContract.InvokeHandlerAsync(
            dialog.Attributes["Cancelled"], new MouseEventArgs()));

        Assert.Null(SettingsModalContract.GetPrivateField<HookConsentInfo?>(home, "_pendingHookConsent"));
        Assert.Empty(fx.HookConsent.Granted);
        Assert.Equal(0, fx.Pipeline.StartCoreCalls);
    }

    [Fact]
    public async Task Home_GameConsentAllow_GrantsBeforeStartingInspectedIdentity()
    {
        await using var fx = new HomeTestHarness();
        Home home = await fx.RenderHomeAsync();
        await SelectGameAsync(fx, home);
        await fx.InvokeHomeAsync(home, "StartPipelineAsync");
        SettingsComponentFrame dialog = SettingsModalContract.FindComponent(
            SettingsModalContract.RenderFrames(home), HookDialogName);

        await fx.Renderer.Dispatcher.InvokeAsync(() => SettingsModalContract.InvokeHandlerAsync(
            dialog.Attributes["Allowed"], new MouseEventArgs()));

        Assert.Equal(["inspect", "grant", "start"], fx.Pipeline.HookEvents);
        HookIdentityInfo granted = Assert.Single(fx.HookConsent.Granted);
        Assert.Equal(OriginalIdentity, granted);
        SourceSelection source = Assert.IsType<SourceSelection>(fx.Pipeline.LastSource);
        Assert.True(source.UseHook);
        Assert.Equal(42, source.ProcessId);
        Assert.Equal("0x10", source.HwndHex);
        Assert.Null(SettingsModalContract.GetPrivateField<HookConsentInfo?>(home, "_pendingHookConsent"));
    }

    [Fact]
    public async Task Home_GameChangedHash_PromptsAgainInsteadOfStarting()
    {
        await using var fx = new HomeTestHarness();
        Home home = await fx.RenderHomeAsync();
        await SelectGameAsync(fx, home);
        await fx.InvokeHomeAsync(home, "StartPipelineAsync");
        SettingsComponentFrame initialDialog = SettingsModalContract.FindComponent(
            SettingsModalContract.RenderFrames(home), HookDialogName);
        await fx.Renderer.Dispatcher.InvokeAsync(() => SettingsModalContract.InvokeHandlerAsync(
            initialDialog.Attributes["Allowed"], new MouseEventArgs()));
        await fx.InvokeHomeAsync(home, "StopPipelineAsync");

        HookIdentityInfo changed = OriginalIdentity with { Sha256 = new string('b', 64) };
        fx.HookConsent.NextConsent = new HookConsentInfo(changed, IsAllowed: false);
        await fx.InvokeHomeAsync(home, "StartPipelineAsync");

        HookConsentInfo? pending = SettingsModalContract.GetPrivateField<HookConsentInfo?>(
            home, "_pendingHookConsent");
        Assert.NotNull(pending);
        Assert.Equal(changed.Sha256, pending.Identity.Sha256);
        Assert.Single(fx.HookConsent.Granted);
        Assert.Equal(1, fx.Pipeline.StartCoreCalls);
    }

    [Fact]
    public void HomeRuntimeLocalization_HasExactBilingualControlLabels()
    {
        (string Key, string Vi, string En)[] expected =
        [
            ("home.control.start", "Khởi động", "Start"),
            ("home.control.run", "Chạy", "Run"),
            ("home.control.pause", "Tạm dừng", "Pause"),
            ("home.control.restart", "Khởi động lại", "Restart"),
            ("home.control.stop", "Dừng", "Stop"),
            ("home.control.starting", "Đang khởi động", "Starting"),
            ("home.control.replacingSource", "Đang thay nguồn", "Replacing source"),
        ];

        foreach ((string key, string vi, string en) in expected)
        {
            Assert.True(I18nStrings.Vi.TryGetValue(key, out string? actualVi), $"Missing vi key {key}");
            Assert.True(I18nStrings.En.TryGetValue(key, out string? actualEn), $"Missing en key {key}");
            Assert.Equal(vi, actualVi);
            Assert.Equal(en, actualEn);
        }
    }

    [Fact]
    public void Home_DoesNotKeepDuplicateRunningState()
    {
        FieldInfo[] fields = typeof(Home).GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
        PropertyInfo[] properties = typeof(Home).GetProperties(BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.DoesNotContain(fields, field => field.Name is "_pipelineState" or "_isRunning" or "_running");
        Assert.DoesNotContain(properties, property => property.Name == "IsRunning");
    }

    [Fact]
    public async Task Home_NoPreview_RendersExactlyOnePrimaryAction()
    {
        await using var fx = new HomeTestHarness();
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Stopped, null);
        Home home = await fx.RenderHomeAsync();

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(home);
        IReadOnlyList<SettingsElementFrame> primaryActions = SettingsModalContract.FindElements(
            frames,
            attributes => Equals(attributes.GetValueOrDefault("aria-label")?.ToString(),
                            fx.Localization["home.control.start"]) &&
                        attributes.ContainsKey("onclick"));

        SettingsElementFrame primary = Assert.Single(primaryActions);
        Assert.Equal("primary", primary.Attributes["data-home-control"]?.ToString());
    }

    [Fact]
    public async Task Home_PrimaryControl_FollowsSharedRuntimePhase()
    {
        await using var fx = new HomeTestHarness();
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Stopped, null);
        Home home = await fx.RenderHomeAsync();

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(home);
        SettingsElementFrame primary = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-home-control"), "primary"));
        Assert.True(SettingsModalContract.HasClass(primary.Attributes, "rt-btn-primary"));
        Assert.Equal(fx.Localization["home.control.start"], primary.Attributes["aria-label"]?.ToString());
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokeHandlerAsync(primary.Attributes["onclick"], null));

        Assert.Equal(1, fx.Pipeline.StartCoreCalls);
        Assert.Equal(0, fx.Pipeline.StartCalls);
        Assert.Equal(PipelineRuntimePhase.Ready, fx.Pipeline.Phase);

        primary = SettingsModalContract.FindElement(SettingsModalContract.RenderFrames(home),
            attributes => Equals(attributes.GetValueOrDefault("data-home-control"), "primary"));
        Assert.Equal(fx.Localization["home.control.run"], primary.Attributes["aria-label"]?.ToString());
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokeHandlerAsync(primary.Attributes["onclick"], null));
        Assert.Equal(1, fx.Pipeline.RunCalls);
        Assert.Equal(PipelineRuntimePhase.Running, fx.Pipeline.Phase);

        primary = SettingsModalContract.FindElement(SettingsModalContract.RenderFrames(home),
            attributes => Equals(attributes.GetValueOrDefault("data-home-control"), "primary"));
        Assert.Equal(fx.Localization["home.control.pause"], primary.Attributes["aria-label"]?.ToString());
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokeHandlerAsync(primary.Attributes["onclick"], null));
        Assert.Equal(1, fx.Pipeline.PauseCalls);
        Assert.Equal(PipelineRuntimePhase.Paused, fx.Pipeline.Phase);
    }

    [Fact]
    public async Task Home_SessionControls_ShowRestartAndStopAndUseControllerActions()
    {
        await using var fx = new HomeTestHarness();
        var source = new SourceSelection(false, 0, null);
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Running, source);
        Home home = await fx.RenderHomeAsync();

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(home);
        SettingsElementFrame restart = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-home-control"), "restart"));
        SettingsElementFrame stop = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-home-control"), "stop"));
        Assert.Equal(fx.Localization["home.control.restart"], restart.Attributes["aria-label"]?.ToString());
        Assert.Equal(fx.Localization["home.control.stop"], stop.Attributes["aria-label"]?.ToString());

        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokeHandlerAsync(restart.Attributes["onclick"], null));
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokeHandlerAsync(stop.Attributes["onclick"], null));

        Assert.Equal(1, fx.Pipeline.RestartCalls);
        Assert.Equal(1, fx.Pipeline.StopCalls);
        Assert.Equal(PipelineRuntimePhase.Stopped, fx.Pipeline.Phase);
    }

    [Fact]
    public async Task Home_TransitioningControls_AreDisabledAndLabeled()
    {
        await using var fx = new HomeTestHarness();
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Starting, null);
        Home home = await fx.RenderHomeAsync();

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(home);
        SettingsElementFrame primary = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-home-control"), "primary"));
        Assert.Equal(fx.Localization["home.control.starting"], primary.Attributes["aria-label"]?.ToString());
        Assert.True(primary.Attributes.ContainsKey("disabled"));
        SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-source-kind"), "game") &&
                        attributes.ContainsKey("disabled"));
    }

    [Fact]
    public async Task Home_SourceSelection_WhileReady_PersistsThenReplaces()
    {
        await using var fx = new HomeTestHarness();
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Ready, new SourceSelection(false, 0, null));
        Home home = await fx.RenderHomeAsync();
        await fx.SetFieldAsync(home, "_windowHwnd", "0x10");

        await fx.InvokeHomeAsync(home, "SetSourceKind", "window");

        AppSettings settings = fx.Settings.Load();
        Assert.True(settings.SourceUseWindow);
        Assert.Equal("0x10", settings.SourceHwnd);
        Assert.Equal(1, fx.Pipeline.ReplaceCalls);
        Assert.Equal(new SourceSelection(true, 0, "0x10"), fx.Pipeline.LastSource);
    }

    [Fact]
    public async Task HomeAndFloatingMenu_SourceReplacement_AreSerialized()
    {
        await using var fx = new HomeTestHarness();
        SourceSelection committed = new(false, 0, null);
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Ready, committed);
        Home home = await fx.RenderHomeAsync();
        await fx.SetFieldAsync(home, "_windowHwnd", "0x10");
        fx.Pipeline.ReplaceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.ReplaceRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.SecondReplaceStarted = new TaskCompletionSource<SourceSelection>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        Task homeTask = fx.InvokeHomeAsync(home, "SetSourceKind", "window");
        await fx.Pipeline.ReplaceStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        FakeMenuHost menuHost = new();
        PreviewState preview = new();
        OverlayState overlay = new();
        using RunStats stats = new(preview, overlay, fx.Pipeline, now: () => 0);
        using FloatingMenuService menu = new(
            fx.Settings,
            fx.SourceSelections,
            fx.Overlay,
            fx.Pipeline,
            menuHost,
            new AppNotifier(
                new ToastService(),
                new FakeTray(),
                windowVisible: () => false,
                windowIsForeground: () => false,
                NullLogger<AppNotifier>.Instance),
            stats,
            fx.Localization,
            NullLogger<FloatingMenuService>.Instance);
        Task menuTask = menu.SelectSourceAsync(new SourceItem(true, 1, "Màn hình 2", null));
        bool secondReplacementEnteredBeforeFirstCompleted =
            fx.Pipeline.SecondReplaceStarted.Task.IsCompleted;

        fx.Pipeline.ReplaceRelease.TrySetResult();
        await homeTask;
        await menuTask;

        Assert.False(secondReplacementEnteredBeforeFirstCompleted);
        Assert.Equal(1, fx.Pipeline.MaxConcurrentReplaces);
        Assert.Equal(
            [new SourceSelection(true, 0, "0x10"), new SourceSelection(false, 1, null)],
            fx.Pipeline.ReplacementCalls);
        SourceSelection requested = new(false, 1, null);
        Assert.Equal(requested, fx.Pipeline.ActiveSource);
        AppSettings persisted = fx.Settings.Load();
        Assert.False(persisted.SourceUseWindow);
        Assert.Equal(1, persisted.SourceMonitor);
        Assert.Null(persisted.SourceHwnd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HomeAndFloatingMenu_StaleSnapshotReplacementFailure_KeepsNewerSource(bool hookConsent)
    {
        await using var fx = new HomeTestHarness();
        SourceSelection committed = new(false, 0, null);
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Ready, committed);
        Home home = await fx.RenderHomeAsync();
        AppSettings stale = fx.Settings.Load();
        if (hookConsent)
            await SelectGameAsync(fx, home);
        else
        {
            await fx.SetFieldAsync(home, "_sourceKind", "window");
            await fx.SetFieldAsync(home, "_windowHwnd", "0x10");
        }

        SourceSelection newer = new(false, 1, null);
        SourceSelection homeSelection = hookConsent
            ? new SourceSelection(true, 0, "0x10", UseHook: true, ProcessId: 42)
            : new SourceSelection(true, 0, "0x10");
        fx.Pipeline.ReplaceRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.FailReplacement = homeSelection;

        FakeMenuHost menuHost = new();
        PreviewState preview = new();
        OverlayState overlay = new();
        using RunStats stats = new(preview, overlay, fx.Pipeline, now: () => 0);
        using FloatingMenuService menu = new(
            fx.Settings,
            fx.SourceSelections,
            fx.Overlay,
            fx.Pipeline,
            menuHost,
            new AppNotifier(
                new ToastService(),
                new FakeTray(),
                windowVisible: () => false,
                windowIsForeground: () => false,
                NullLogger<AppNotifier>.Instance),
            stats,
            fx.Localization,
            NullLogger<FloatingMenuService>.Instance);
        Task menuTask = menu.SelectSourceAsync(new SourceItem(true, 1, "Màn hình 2", null));
        Assert.Equal(1, fx.Pipeline.ReplaceCalls);
        Assert.Equal(newer, fx.Pipeline.LastAttemptedSource);

        StaleReadSettingsStore staleStore = new(fx.Settings, stale) { StaleReads = true };
        SettingsModalContract.SetInjected<IAppSettingsStore>(home, staleStore);
        Task homeTask = await fx.InvokeHomeDetachedAsync(
            home,
            hookConsent ? "AllowHookConsentAsync" : "ApplySourceSelectionAsync");
        Assert.False(homeTask.IsCompleted);

        staleStore.StaleReads = false;
        fx.Pipeline.ReplaceRelease.TrySetResult();
        await menuTask;
        await homeTask;

        Assert.Equal([newer, homeSelection], fx.Pipeline.ReplacementCalls);
        Assert.Equal(newer, fx.Pipeline.ActiveSource);
        Assert.Equal(newer, fx.Pipeline.LastSource);
        AppSettings persisted = fx.Settings.Load();
        Assert.False(persisted.SourceUseWindow);
        Assert.Equal(1, persisted.SourceMonitor);
        Assert.Null(persisted.SourceHwnd);
        Assert.Equal("screen", await fx.GetFieldAsync<string>(home, "_sourceKind"));
        Assert.Equal("1", await fx.GetFieldAsync<string>(home, "_monitorId"));
        Assert.Equal(string.Empty, await fx.GetFieldAsync<string>(home, "_windowHwnd"));
        string? error = await fx.GetFieldAsync<string?>(home, "_pipelineError");
        Assert.Contains("home replacement failed", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_GameSourceReplacement_InspectsBeforePersistAndReplace()
    {
        await using var fx = new HomeTestHarness();
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Ready, new SourceSelection(false, 0, null));
        fx.HookConsent.NextConsent = new HookConsentInfo(OriginalIdentity, IsAllowed: true);
        Home home = await fx.RenderHomeAsync();
        await fx.SetFieldAsync(home, "_windowHwnd", "0x10");

        await fx.InvokeHomeAsync(home, "SetSourceKind", "game");

        Assert.Equal(1, fx.HookConsent.InspectCalls);
        Assert.Equal(1, fx.Pipeline.ReplaceCalls);
        SourceSelection source = Assert.IsType<SourceSelection>(fx.Pipeline.LastSource);
        Assert.True(source.UseHook);
        Assert.Equal(42, source.ProcessId);
        Assert.Equal("0x10", fx.Settings.Load().SourceHwnd);
    }

    [Fact]
    public async Task Home_ErrorRecovery_RespectsSetupGateAndUsesIntendedSource()
    {
        await using var fx = new HomeTestHarness();
        fx.Settings.Save(AppSettings.Default with
        {
            SourceUseWindow = true,
            SourceMonitor = 0,
            SourceHwnd = "0x10",
        });
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Error, null);
        fx.Setup.IsComplete = false;
        Home home = await fx.RenderHomeAsync();

        await fx.InvokeHomeAsync(home, "PrimaryActionAsync");
        Assert.Equal(0, fx.Pipeline.StartCoreCalls);
        Assert.Equal(0, fx.Pipeline.RestartCalls);

        fx.Setup.IsComplete = true;
        fx.Setup.IsRunning = true;
        await fx.InvokeHomeAsync(home, "PrimaryActionAsync");
        Assert.Equal(0, fx.Pipeline.StartCoreCalls);
        Assert.Equal(0, fx.Pipeline.RestartCalls);

        fx.Setup.IsRunning = false;
        await fx.InvokeHomeAsync(home, "PrimaryActionAsync");
        Assert.Equal(1, fx.Pipeline.StartCoreCalls);
        Assert.Equal(0, fx.Pipeline.RestartCalls);
        Assert.Equal(new SourceSelection(true, 0, "0x10"), fx.Pipeline.LastSource);
    }

    [Fact]
    public async Task Home_SourceReplacementFailure_RestoresCommittedSelection()
    {
        await using var fx = new HomeTestHarness();
        var committed = new SourceSelection(false, 0, null);
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Ready, committed);
        fx.Pipeline.FailNextReplace = true;
        Home home = await fx.RenderHomeAsync();
        await fx.SetFieldAsync(home, "_windowHwnd", "0x10");

        await fx.InvokeHomeAsync(home, "SetSourceKind", "window");

        Assert.Equal(1, fx.Pipeline.ReplaceCalls);
        Assert.Equal(new SourceSelection(true, 0, "0x10"), fx.Pipeline.LastAttemptedSource);
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        Assert.Equal(PipelineRuntimePhase.Ready, fx.Pipeline.Phase);
        Assert.False(fx.Settings.Load().SourceUseWindow);
        Assert.Null(fx.Settings.Load().SourceHwnd);
        Assert.Equal("screen", await fx.GetFieldAsync<string>(home, "_sourceKind"));
        Assert.Equal("0", await fx.GetFieldAsync<string>(home, "_monitorId"));
        Assert.Contains("replacement failed",
            SettingsModalContract.GetPrivateField<string?>(home, "_pipelineError"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_GameReplacementConsentCancel_RestoresCommittedSelection()
    {
        await using var fx = new HomeTestHarness();
        var committed = new SourceSelection(false, 0, null);
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Ready, committed);
        Home home = await fx.RenderHomeAsync();
        await fx.SetFieldAsync(home, "_windowHwnd", "0x10");

        await fx.InvokeHomeAsync(home, "SetSourceKind", "game");
        Assert.NotNull(SettingsModalContract.GetPrivateField<HookConsentInfo?>(home, "_pendingHookConsent"));
        Assert.Equal(new SourceSelection(true, 0, "0x10", UseHook: true),
            SettingsModalContract.GetPrivateField<SourceSelection?>(home, "_pendingHookReplacement"));
        Assert.Equal("screen", await fx.GetFieldAsync<string>(home, "_sourceKind"));

        await fx.InvokeHomeAsync(home, "CancelHookConsent");

        Assert.Null(SettingsModalContract.GetPrivateField<HookConsentInfo?>(home, "_pendingHookConsent"));
        Assert.Null(SettingsModalContract.GetPrivateField<SourceSelection?>(home, "_pendingHookReplacement"));
        Assert.Equal(0, fx.Pipeline.ReplaceCalls);
        Assert.False(fx.Settings.Load().SourceUseWindow);
        Assert.Equal("screen", await fx.GetFieldAsync<string>(home, "_sourceKind"));
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
    }

    [Fact]
    public async Task Home_RuntimeSmoke_StartPreviewRunPauseSourceRestartStop_ScreenAndWindow()
    {
        await using var fx = new HomeTestHarness();
        Home home = await fx.RenderHomeAsync();
        Assert.True(fx.Pipeline.RuntimeSubscriberCount > 0);

        await fx.InvokeHomeAsync(home, "StartPipelineAsync");
        Assert.Equal(PipelineRuntimePhase.Ready, fx.Pipeline.Phase);
        await fx.PublishPreviewAsync(new PreviewFrame(1, 640, 360, "AQ=="));
        await fx.WaitUntilAsync(async () =>
            await fx.GetFieldAsync<string?>(home, "_previewSrc") == "data:image/jpeg;base64,AQ==");
        await fx.InvokeHomeAsync(home, "RunPipelineAsync");
        Assert.Equal(PipelineRuntimePhase.Running, fx.Pipeline.Phase);
        await fx.InvokeHomeAsync(home, "PausePipelineAsync");
        Assert.Equal(PipelineRuntimePhase.Paused, fx.Pipeline.Phase);

        await fx.SetFieldAsync(home, "_windowHwnd", "0x10");
        await fx.InvokeHomeAsync(home, "SetSourceKind", "window");
        Assert.Equal(1, fx.Pipeline.ReplaceCalls);
        Assert.Equal(new SourceSelection(true, 0, "0x10"), fx.Pipeline.LastSource);
        await fx.InvokeHomeAsync(home, "RestartPipelineAsync");
        await fx.InvokeHomeAsync(home, "StopPipelineAsync");
        Assert.Equal(PipelineRuntimePhase.Stopped, fx.Pipeline.Phase);

        await fx.InvokeHomeAsync(home, "StartPipelineAsync");
        Assert.Equal(new SourceSelection(true, 0, "0x10"), fx.Pipeline.LastSource);
        await fx.InvokeHomeAsync(home, "RunPipelineAsync");
        await fx.InvokeHomeAsync(home, "PausePipelineAsync");
        await fx.InvokeHomeAsync(home, "SetSourceKind", "screen");
        Assert.Equal(2, fx.Pipeline.ReplaceCalls);
        Assert.Equal(new SourceSelection(false, 0, null), fx.Pipeline.LastSource);
        await fx.InvokeHomeAsync(home, "RestartPipelineAsync");
        await fx.InvokeHomeAsync(home, "StopPipelineAsync");

        Assert.Equal(2, fx.Pipeline.RestartCalls);
        Assert.Equal(2, fx.Pipeline.StopCalls);
        Assert.Equal(PipelineRuntimePhase.Stopped, fx.Pipeline.Phase);
    }

    [Fact]
    public void HookConsentDialog_RendersFullPathWarningAndSafeCancelDefault()
    {
        Type dialogType = SettingsModalContract.RequireUiType(HookDialogName);
        IComponent dialog = SettingsModalContract.CreateComponent(dialogType);
        var localization = new I18nService();
        localization.Set("en");
        SettingsModalContract.SetInjected(dialog, localization);
        dialogType.GetProperty("Identity")!.SetValue(dialog, OriginalIdentity);
        var allowed = 0;
        var cancelled = 0;
        dialogType.GetProperty("Allowed")!.SetValue(dialog,
            EventCallback.Factory.Create(new object(), () => allowed++));
        dialogType.GetProperty("Cancelled")!.SetValue(dialog,
            EventCallback.Factory.Create(new object(), () => cancelled++));

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(dialog);
        string text = string.Join('\n', frames
            .Where(frame => frame.FrameType == RenderTreeFrameType.Text)
            .Select(frame => frame.TextContent));
        Assert.Contains(OriginalIdentity.DisplayName, text, StringComparison.Ordinal);
        Assert.Contains(OriginalIdentity.ExecutablePath, text, StringComparison.Ordinal);
        Assert.Contains(localization["hook.consent.warning"], text, StringComparison.Ordinal);
        Assert.Contains("inject", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("anti-cheat", text, StringComparison.OrdinalIgnoreCase);
        SettingsElementFrame path = SettingsModalContract.FindElement(frames,
            attributes => attributes.ContainsKey("data-hook-consent-path"));
        Assert.Contains("overflow-wrap:anywhere", path.Attributes["style"]?.ToString(), StringComparison.Ordinal);
        Assert.Contains("user-select:text", path.Attributes["style"]?.ToString(), StringComparison.Ordinal);
        SettingsModalContract.FindElement(frames, attributes =>
            Equals(attributes.GetValueOrDefault("role"), "dialog") &&
            Equals(attributes.GetValueOrDefault("aria-modal"), "true"));
        SettingsElementFrame cancel = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-hook-consent-action"), "cancel"));
        Assert.True(cancel.Attributes.ContainsKey("autofocus"));

        SettingsModalContract.InvokeHandlerAsync(cancel.Attributes["onclick"], new MouseEventArgs())
            .GetAwaiter().GetResult();
        Assert.Equal(1, cancelled);
        Assert.Equal(0, allowed);
        SettingsModalContract.InvokeMethodAsync(dialog, "OnDialogKeyDown",
            new KeyboardEventArgs { Key = "Escape" }).GetAwaiter().GetResult();
        Assert.Equal(2, cancelled);
        Assert.Equal(0, allowed);
    }

    [Fact]
    public void HookConsentLocalization_HasViAndEnSourceWarningScopeAndActions()
    {
        string[] keys =
        [
            "deck.source.game", "deck.capture.hook", "hook.consent.title", "hook.consent.path",
            "hook.consent.warning", "hook.consent.scope", "hook.consent.cancel", "hook.consent.allow",
        ];
        foreach (string key in keys)
        {
            Assert.True(I18nStrings.Vi.TryGetValue(key, out string? vi) && !string.IsNullOrWhiteSpace(vi),
                $"Missing vi key {key}");
            Assert.True(I18nStrings.En.TryGetValue(key, out string? en) && !string.IsNullOrWhiteSpace(en),
                $"Missing en key {key}");
        }
        Assert.Equal("Game", I18nStrings.En["deck.source.game"]);
        Assert.Equal("Game", I18nStrings.Vi["deck.source.game"]);
        foreach (IReadOnlyDictionary<string, string> strings in new[] { I18nStrings.Vi, I18nStrings.En })
        {
            Assert.Contains("inject", strings["hook.consent.warning"], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("anti-cheat", strings["hook.consent.warning"], StringComparison.OrdinalIgnoreCase);
            Assert.Contains("SHA-256", strings["hook.consent.scope"], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Home_RuntimeSmoke_SourceGateStartStopFloatingOverlayAndQuickSettings()
    {
        await using var fx = new HomeTestHarness();
        fx.Setup.IsComplete = false;
        Home home = await fx.RenderHomeAsync();

        await fx.InvokeHomeAsync(home, "StartPipelineAsync");
        Assert.Equal(0, fx.Pipeline.StartCoreCalls);

        fx.Setup.IsComplete = true;
        await fx.InvokeHomeAsync(home, "StartPipelineAsync");
        Assert.Equal(1, fx.Pipeline.StartCoreCalls);
        Assert.Equal(new SourceSelection(false, 0, null), fx.Pipeline.LastSource);
        Assert.Equal(PipelineRuntimePhase.Ready, fx.Pipeline.Phase);
        await fx.InvokeHomeAsync(home, "RunPipelineAsync");
        Assert.True(fx.Pipeline.IsRunning);

        await fx.InvokeHomeAsync(home, "ToggleOverlay");
        Assert.True(fx.Overlay.IsEnabled);
        await fx.InvokeHomeAsync(home, "ToggleMenu");
        Assert.Equal([false], fx.Menu.Changes);
        await fx.SetFieldAsync(home, "_quickDst", "ja");
        await fx.InvokeHomeAsync(home, "SaveQuickDst");
        Assert.Equal("ja", fx.Settings.Load().Dst);

        await fx.InvokeHomeAsync(home, "StopPipelineAsync");
        Assert.Equal(1, fx.Pipeline.StopCalls);
        Assert.False(fx.Pipeline.IsRunning);
    }

    [Fact]
    public async Task Home_QuickDst_SessionPersistsThenReplacesSameActiveSource()
    {
        await using var fx = new HomeTestHarness();
        SourceSelection committed = new(false, 1, null);
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Running, committed);
        Home home = await fx.RenderHomeAsync();
        await fx.SetFieldAsync(home, "_quickDst", "ja");

        await fx.InvokeHomeAsync(home, "SaveQuickDst");

        Assert.Equal("ja", fx.Settings.Load().Dst);
        Assert.Equal(1, fx.Pipeline.ReplaceCalls);
        Assert.Equal(committed, fx.Pipeline.LastSource);
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        Assert.Equal(PipelineRuntimePhase.Running, fx.Pipeline.Phase);
    }

    [Fact]
    public async Task Home_QuickDst_ReplaceFailureRestoresPersistedAndBoundValue()
    {
        await using var fx = new HomeTestHarness();
        SourceSelection committed = new(false, 0, null);
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Ready, committed);
        fx.Pipeline.FailNextReplace = true;
        Home home = await fx.RenderHomeAsync();
        await fx.SetFieldAsync(home, "_quickDst", "ja");

        await fx.InvokeHomeAsync(home, "SaveQuickDst");

        Assert.Equal("vi", fx.Settings.Load().Dst);
        Assert.Equal("vi", await fx.GetFieldAsync<string>(home, "_quickDst"));
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        Assert.Contains("replacement failed",
            SettingsModalContract.GetPrivateField<string?>(home, "_pipelineError"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_QuickDst_WithoutSessionPersistsWithoutReplacing()
    {
        await using var fx = new HomeTestHarness();
        Home home = await fx.RenderHomeAsync();
        await fx.SetFieldAsync(home, "_quickDst", "ja");

        await fx.InvokeHomeAsync(home, "SaveQuickDst");

        Assert.Equal("ja", fx.Settings.Load().Dst);
        Assert.Equal(0, fx.Pipeline.ReplaceCalls);
    }

    [Fact]
    public async Task Home_QuickDst_PersistFailureRestoresBoundValueAndReportsError()
    {
        await using var fx = new HomeTestHarness();
        Home home = await fx.RenderHomeAsync();
        Directory.CreateDirectory(fx.SettingsPath); // make the destination path unwritable without touching user settings
        await fx.SetFieldAsync(home, "_quickDst", "ja");

        await fx.InvokeHomeAsync(home, "SaveQuickDst");

        Assert.Equal("vi", await fx.GetFieldAsync<string>(home, "_quickDst"));
        Assert.Equal("vi", fx.Settings.Load().Dst);
        Assert.Equal(0, fx.Pipeline.ReplaceCalls);
        Assert.Equal(fx.Localization["settings.status.saveFailed"],
            SettingsModalContract.GetPrivateField<string?>(home, "_pipelineError"));
    }

    [Fact]
    public async Task Home_QuickDst_NewerChangeDuringReplacement_IsNotOverwritten()
    {
        await using var fx = new HomeTestHarness();
        SourceSelection committed = new(false, 0, null);
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Running, committed);
        fx.Pipeline.ReplaceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.ReplaceRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.FailNextReplace = true;
        Home home = await fx.RenderHomeAsync();
        await fx.SetFieldAsync(home, "_quickDst", "ja");

        Task save = fx.InvokeHomeAsync(home, "SaveQuickDst");
        await fx.Pipeline.ReplaceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        fx.Settings.Save(fx.Settings.Load() with { Dst = "ko" });
        fx.Pipeline.ReplaceRelease.TrySetResult();
        await save;

        Assert.Equal("ko", fx.Settings.Load().Dst);
        Assert.Equal("ko", await fx.GetFieldAsync<string>(home, "_quickDst"));
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        Assert.Contains("replacement failed",
            SettingsModalContract.GetPrivateField<string?>(home, "_pipelineError"),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_QuickDst_RollbackPersistenceFailureKeepsPersistedValueVisibleAndReportsError()
    {
        await using var fx = new HomeTestHarness();
        SourceSelection committed = new(false, 0, null);
        fx.Pipeline.SetPhase(PipelineRuntimePhase.Ready, committed);
        fx.Pipeline.ReplaceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.ReplaceRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.FailNextReplace = true;
        Home home = await fx.RenderHomeAsync();
        await fx.SetFieldAsync(home, "_quickDst", "ja");

        Task save = fx.InvokeHomeAsync(home, "SaveQuickDst");
        await fx.Pipeline.ReplaceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        File.SetAttributes(fx.SettingsPath, FileAttributes.ReadOnly);
        try
        {
            fx.Pipeline.ReplaceRelease.TrySetResult();
            await save;
        }
        finally
        {
            File.SetAttributes(fx.SettingsPath, FileAttributes.Normal);
        }

        Assert.Equal("ja", fx.Settings.Load().Dst);
        Assert.Equal("ja", await fx.GetFieldAsync<string>(home, "_quickDst"));
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        string error = SettingsModalContract.GetPrivateField<string?>(home, "_pipelineError")!;
        Assert.Contains("replacement failed", error, StringComparison.Ordinal);
        Assert.Contains(fx.Localization["settings.status.saveFailed"], error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Home_RuntimeSmoke_PreviewThrottleObsUrlAndFeedReuse()
    {
        await using var fx = new HomeTestHarness();
        fx.Feed.Started = false;
        fx.Feed.Port = 18001;
        Home first = await fx.RenderHomeAsync();

        Assert.Equal(1, fx.Feed.StartCalls);
        Assert.True(fx.Feed.Started);
        Assert.Equal("http://127.0.0.1:18001/overlay",
            await fx.GetPropertyAsync<string>(first, "OverlayUrl"));

        var frameOne = new PreviewFrame(1, 640, 360, "AQ==");
        await fx.PublishPreviewAsync(frameOne);
        await fx.WaitUntilAsync(async () =>
            await fx.GetFieldAsync<string?>(first, "_previewSrc") == "data:image/jpeg;base64,AQ==");
        await fx.SetFieldAsync(first, "_lastPreviewRender", Environment.TickCount64);
        await fx.PublishPreviewAsync(new PreviewFrame(2, 800, 450, "Ag=="));

        Assert.Equal("data:image/jpeg;base64,AQ==", await fx.GetFieldAsync<string?>(first, "_previewSrc"));
        Assert.Equal(800, await fx.GetFieldAsync<int>(first, "_frameW"));
        Assert.Equal(450, await fx.GetFieldAsync<int>(first, "_frameH"));
        Assert.Equal(1, fx.Preview.SubscriberCount);

        await fx.RestartRendererAsync();
        Home second = await fx.RenderHomeAsync();
        Assert.Equal(1, fx.Feed.StartCalls);
        Assert.Equal(1, fx.Preview.SubscriberCount);
        Assert.Equal("http://127.0.0.1:18001/overlay",
            await fx.GetPropertyAsync<string>(second, "OverlayUrl"));
    }

    private static async Task SelectGameAsync(HomeTestHarness fx, Home home)
    {
        await fx.InvokeHomeAsync(home, "SetSourceKind", "game");
        await fx.SetFieldAsync(home, "_windowHwnd", "0x10");
    }

    private static T AddUninitialized<T>(ServiceCollection services) where T : class
    {
        // DI identity is the behavior under test; constructors and native resources are deliberately outside this harness.
        var instance = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        FieldInfo? disposed = typeof(T).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic);
        if (disposed?.FieldType == typeof(bool)) disposed.SetValue(instance, true);
        if (disposed?.FieldType == typeof(int)) disposed.SetValue(instance, 1);
        FieldInfo? gate = typeof(T).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic);
        if (gate?.FieldType == typeof(object)) gate.SetValue(instance, new object());
        services.AddSingleton(instance);
        return instance;
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ReTran Project.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Could not find the ReTran solution above the test output.");
    }

    private sealed class HomeTestHarness : IAsyncDisposable
    {
        private readonly string _root;

        public HomeTestHarness()
        {
            _root = Path.Combine(Path.GetTempPath(), $"retran-home-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
            SettingsPath = Path.Combine(_root, "settings.json");
            Settings = new AppSettingsService(SettingsPath);
            SourceSelections = new SourceSelectionCoordinator(Settings);
            Localization = new I18nService();
            HookConsent = new FakeHookConsent(Pipeline);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(Localization);
            services.AddSingleton<ToastService>();
            services.AddSingleton<JsInteropService>();
            services.AddSingleton<IAppSettingsStore>(Settings);
            services.AddSingleton(SourceSelections);
            services.AddSingleton<IPipelineUi>(Pipeline);
            services.AddSingleton<IHookConsentService>(HookConsent);
            services.AddSingleton<IPreviewState>(Preview);
            services.AddSingleton<IRunStats>(Stats);
            services.AddSingleton<IOverlayFeed>(Feed);
            services.AddSingleton<IFloatingMenuControl>(Menu);
            services.AddSingleton<IOverlayToggle>(Overlay);
            services.AddSingleton<ISetupUi>(Setup);
            Provider = services.BuildServiceProvider();
            Renderer = new HomeTestRenderer(Provider, Provider.GetRequiredService<ILoggerFactory>());
        }

        public ServiceProvider Provider { get; }
        public HomeTestRenderer Renderer { get; private set; }
        public AppSettingsService Settings { get; }
        public SourceSelectionCoordinator SourceSelections { get; }
        public string SettingsPath { get; }
        public I18nService Localization { get; }
        public FakePipeline Pipeline { get; } = new();
        public FakeHookConsent HookConsent { get; }
        public FakePreview Preview { get; } = new();
        public FakeStats Stats { get; } = new();
        public FakeFeed Feed { get; } = new() { Started = true, Port = 17863 };
        public FakeMenu Menu { get; } = new();
        public FakeOverlay Overlay { get; } = new();
        public FakeSetup Setup { get; } = new() { IsComplete = true };

        public Task<Home> RenderHomeAsync() => Renderer.RenderAsync<Home>();

        public async Task RestartRendererAsync()
        {
            Renderer.Dispose();
            Renderer = new HomeTestRenderer(Provider, Provider.GetRequiredService<ILoggerFactory>());
            await Task.Yield();
        }

        public Task InvokeHomeAsync(Home home, string name, params object?[] args) =>
            Renderer.Dispatcher.InvokeAsync(async () =>
            {
                MethodInfo method = typeof(Home).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new MissingMethodException(typeof(Home).Name, name);
                if (method.Invoke(home, args) is Task task) await task;
            });

        public async Task<Task> InvokeHomeDetachedAsync(Home home, string name)
        {
            object? result = await Renderer.Dispatcher.InvokeAsync(() =>
            {
                MethodInfo method = typeof(Home).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new MissingMethodException(typeof(Home).Name, name);
                return method.Invoke(home, Array.Empty<object?>());
            });
            return (Task)result!;
        }

        public Task SetFieldAsync<T>(Home home, string name, T value) =>
            Renderer.Dispatcher.InvokeAsync(() => typeof(Home)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(home, value));

        public Task<T> GetFieldAsync<T>(Home home, string name) =>
            Renderer.Dispatcher.InvokeAsync(() => (T)typeof(Home)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(home)!);

        public Task<T> GetPropertyAsync<T>(Home home, string name) =>
            Renderer.Dispatcher.InvokeAsync(() => (T)typeof(Home)
                .GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(home)!);

        public Task PublishPreviewAsync(PreviewFrame frame) =>
            Renderer.Dispatcher.InvokeAsync(() => Preview.Publish(frame));

        public async Task WaitUntilAsync(Func<Task<bool>> condition)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                if (await condition()) return;
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.Fail("Home did not reach the expected state within two seconds.");
        }

        public async ValueTask DisposeAsync()
        {
            Renderer.Dispose();
            await Provider.DisposeAsync();
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class FakePipeline : IPipelineUi
    {
        private Action? _runtimeChanged;
        private SourceSelection? _activeSource;

        public PipelineRuntimePhase Phase { get; private set; } = PipelineRuntimePhase.Stopped;
        public bool IsRunning => Phase == PipelineRuntimePhase.Running;
        public SourceSelection? ActiveSource => Phase is
            PipelineRuntimePhase.Ready or PipelineRuntimePhase.Running or PipelineRuntimePhase.Paused
                ? _activeSource
                : null;
        public PipelineRuntimeSnapshot Runtime => new(Phase, false, ActiveSource, _activeSource, null);
        public SourceSelection? LastSource { get; private set; }
        public SourceSelection? LastAttemptedSource { get; private set; }
        public bool FailNextReplace { get; set; }
        public SourceSelection? FailReplacement { get; set; }
        public TaskCompletionSource? ReplaceStarted { get; set; }
        public TaskCompletionSource? ReplaceRelease { get; set; }
        public int StartCalls { get; private set; }
        public int StartCoreCalls { get; private set; }
        public int RunCalls { get; private set; }
        public int PauseCalls { get; private set; }
        public int RestartCalls { get; private set; }
        private int _replaceCalls;
        public int ReplaceCalls => _replaceCalls;
        public List<SourceSelection> ReplacementCalls { get; } = [];
        public TaskCompletionSource<SourceSelection>? SecondReplaceStarted { get; set; }
        private int _activeReplaces;
        public int MaxConcurrentReplaces { get; private set; }
        public int StopCalls { get; private set; }
        public int RuntimeSubscriberCount => _runtimeChanged?.GetInvocationList().Length ?? 0;
        public List<string> HookEvents { get; } = [];
        public LlmStartupInfo? LlmStartup => null;
        public event Action? StateChanged;
        public event Action? RuntimeChanged
        {
            add => _runtimeChanged += value;
            remove => _runtimeChanged -= value;
        }
        public event Action<bool, string?>? PipelineStateChanged { add { } remove { } }
        public event Action? LlmStartupChanged { add { } remove { } }

        public void SetPhase(PipelineRuntimePhase phase, SourceSelection? source)
        {
            Phase = phase;
            _activeSource = phase is
                PipelineRuntimePhase.Ready or PipelineRuntimePhase.Running or PipelineRuntimePhase.Paused
                    ? source
                    : null;
            PublishRuntimeChanged();
        }

        public Task StartAsync(SourceSelection source, CancellationToken ct)
        {
            StartCalls++;
            HookEvents.Add("start");
            LastSource = source;
            SetPhase(PipelineRuntimePhase.Running, source);
            return Task.CompletedTask;
        }

        public Task StartCoreAsync(SourceSelection source, CancellationToken ct)
        {
            StartCoreCalls++;
            HookEvents.Add("start");
            LastSource = source;
            SetPhase(PipelineRuntimePhase.Ready, source);
            return Task.CompletedTask;
        }

        public Task RunAsync(CancellationToken ct)
        {
            RunCalls++;
            SetPhase(PipelineRuntimePhase.Running, RequireSession());
            return Task.CompletedTask;
        }

        public Task PauseAsync(CancellationToken ct)
        {
            PauseCalls++;
            SetPhase(PipelineRuntimePhase.Paused, RequireSession());
            return Task.CompletedTask;
        }

        public Task RestartAsync(CancellationToken ct)
        {
            RestartCalls++;
            SetPhase(Phase, RequireSession());
            return Task.CompletedTask;
        }

        public async Task ReplaceSourceAsync(SourceSelection source, CancellationToken ct)
        {
            int call = System.Threading.Interlocked.Increment(ref _replaceCalls);
            ReplacementCalls.Add(source);
            RequireSession();
            LastAttemptedSource = source;
            int active = System.Threading.Interlocked.Increment(ref _activeReplaces);
            MaxConcurrentReplaces = Math.Max(MaxConcurrentReplaces, active);
            try
            {
                ReplaceStarted?.TrySetResult();
                if (call == 2) SecondReplaceStarted?.TrySetResult(source);
                if (ReplaceRelease is { } release) await release.Task;
                if (FailReplacement is { } failure && source == failure)
                    throw new InvalidOperationException("home replacement failed");
                if (FailNextReplace)
                {
                    FailNextReplace = false;
                    throw new InvalidOperationException("replacement failed");
                }
                LastSource = source;
                SetPhase(Phase, source);
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref _activeReplaces);
            }
        }

        public Task StopAsync(CancellationToken ct)
        {
            StopCalls++;
            SetPhase(PipelineRuntimePhase.Stopped, null);
            return Task.CompletedTask;
        }

        private SourceSelection RequireSession() =>
            ActiveSource ?? throw new InvalidOperationException("no pipeline session");

        private void PublishRuntimeChanged()
        {
            _runtimeChanged?.Invoke();
            StateChanged?.Invoke();
        }

        public Task<(IReadOnlyList<MonitorInfo> Monitors, IReadOnlyList<WindowInfo> Windows)> ListSourcesAsync(CancellationToken ct) =>
            Task.FromResult<(IReadOnlyList<MonitorInfo>, IReadOnlyList<WindowInfo>)>(
                (new[] { new MonitorInfo(0, "Primary") }, new[] { new WindowInfo("0x10", "Game", "game.exe") }));

        public Task<IReadOnlyList<OcrModelInfo>> ListOcrModelsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<OcrModelInfo>>(
                new[] { new OcrModelInfo("det", "det", new[] { "en" }, 1, true, true) });

        public Task<IReadOnlyList<LlmModelInfo>> ListLlmModelsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LlmModelInfo>>(
                new[] { new LlmModelInfo("model", "Q4", "1.8B", 1, true, true, false) });

        public Task<LlmRuntimeStatusInfo> GetLlmRuntimeStatusAsync(CancellationToken ct, string? flavor = null) =>
            Task.FromResult(new LlmRuntimeStatusInfo("runtime", true, "llama-server.exe"));

        public bool IsOcrModelMissing(Exception? ex) => false;
        public bool IsLlmComponentMissing(Exception? ex) => false;
        public Task CancelLlmStartupAsync(long generation, CancellationToken ct) => Task.CompletedTask;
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

    private sealed class FakeHookConsent(FakePipeline pipeline) : IHookConsentService
    {
        public HookConsentInfo NextConsent { get; set; } = new(OriginalIdentity, IsAllowed: false);
        public int InspectCalls { get; private set; }
        public List<HookIdentityInfo> Granted { get; } = [];

        public Task<HookConsentInfo> InspectAsync(SourceSelection source, CancellationToken ct)
        {
            InspectCalls++;
            pipeline.HookEvents.Add("inspect");
            return Task.FromResult(NextConsent);
        }

        public Task GrantAsync(HookIdentityInfo identity, CancellationToken ct)
        {
            Granted.Add(identity);
            pipeline.HookEvents.Add("grant");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<HookAllowlistInfo>> ListEnabledAsync(CancellationToken ct) =>
            throw new NotSupportedException();

        public Task RevokeAsync(string executablePath, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class FakePreview : IPreviewState
    {
        private Action<PreviewFrame>? _changed;
        public PreviewFrame? Latest { get; private set; }
        public int SubscriberCount { get; private set; }
        public event Action<PreviewFrame>? Changed
        {
            add { _changed += value; SubscriberCount++; }
            remove { _changed -= value; SubscriberCount--; }
        }
        public void Publish(PreviewFrame frame)
        {
            Latest = frame;
            _changed?.Invoke(frame);
        }
    }

    private sealed class FakeStats : IRunStats
    {
        public double Fps => 10;
        public int BoxCount => 2;
        public int TranslatedLineCount => 1;
        public event Action? Changed;
        public void Publish() => Changed?.Invoke();
    }

    private sealed class FakeFeed : IOverlayFeed
    {
        public int Port { get; set; }
        public bool Started { get; set; }
        public int StartCalls { get; private set; }
        public Task StartAsync(CancellationToken ct)
        {
            StartCalls++;
            Started = true;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeMenu : IFloatingMenuControl
    {
        public List<bool> Changes { get; } = [];
        public void SetEnabled(bool on) => Changes.Add(on);
    }

    private sealed class FakeOverlay : IOverlayToggle
    {
        public bool IsEnabled { get; private set; }
        public void SetEnabled(bool on) => IsEnabled = on;
    }

    private sealed class FakeSetup : ISetupUi
    {
        public bool IsComplete { get; set; }
        public bool IsRunning { get; set; }
        public bool SkippedForSession { get; set; }
        public event Action? Changed;
        public void Publish() => Changed?.Invoke();
    }

    private sealed class StaleReadSettingsStore(IAppSettingsStore inner, AppSettings stale) : IAppSettingsStore
    {
        public bool StaleReads { get; set; }

        public event Action? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        public AppSettings Load() => StaleReads ? stale : inner.Load();

        public AppSettings Update(Func<AppSettings, AppSettings> update) => inner.Update(update);
    }

    private sealed class FakeMenuHost : IMenuWindowHost
    {
        public bool MenuCreated => true;
        public nint MenuHwnd => 0;
        public void CreateMenu() { }
        public void ShowMenu(int x, int y, int width, int height) { }
        public void HideMenu() { }
        public void DrawMenu(System.Drawing.Bitmap bitmap) { }

        public event Action<int, int>? PanelClicked { add { } remove { } }
        public event Action<int, int>? DragFinished { add { } remove { } }
    }

    private sealed class FakeTray : ITrayHost
    {
        public bool IsCreated => true;
        public void Create(nint iconHandle, string tooltip, Func<IReadOnlyList<TrayCommand>> menuProvider) { }
        public void Remove() { }
        public void ShowBalloon(string title, string text, BalloonIcon icon) { }
        public event Action<TrayCommandId>? CommandSelected { add { } remove { } }
        public void Dispose() { }
    }

    private sealed class HomeTestRenderer(IServiceProvider services, ILoggerFactory loggerFactory)
        : Renderer(services, loggerFactory)
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task<TComponent> RenderAsync<TComponent>() where TComponent : IComponent =>
            Dispatcher.InvokeAsync(async () =>
            {
                var component = (TComponent)InstantiateComponent(typeof(TComponent));
                await RenderRootComponentAsync(AssignRootComponentId(component), ParameterView.Empty);
                return component;
            });

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;

        protected override void HandleException(Exception exception) =>
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
#pragma warning restore BL0006
}
