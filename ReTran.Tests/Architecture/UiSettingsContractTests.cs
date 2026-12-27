using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using ReTran_App;
using ReTran_App.Components.Layout;
using ReTran_App.Components.Pages;
using ReTran_App.Components.Shared;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.Setup;
using ReTran_App.Services.Update;
using ReTran.UI;
using Dispatcher = Microsoft.AspNetCore.Components.Dispatcher;
using OcrModelInfo = ReTran_App.Core.OcrModelInfo;

#pragma warning disable BL0006 // Test-only renderer lifecycle and display batch handling.
public class UiSettingsContractTests
{
    private const string FakeCurrentVersion = "0.4.0.0";
    private const string WhatsNewComponentName = "ReTran_App.Components.Shared.WhatsNewModal";
    private const string HookGamePath = @"C:\Games\ReTran Fixture\game.exe";

    private static HookAllowlistInfo HookEntry() => new(
        HookGamePath, new string('a', 64), "game.exe", new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc));

    private static readonly string[] SettingsPipelineMethods =
    [
        "ApplyOcrPairIfIdleAsync", "CancelLlmStartupAsync", "CheckLlmRuntimeAsync",
        "DownloadLlmModelAsync", "DownloadLlmRuntimeAsync", "DownloadOcrModelAsync",
        "GetLlmRuntimeStatusAsync", "GetLlmServerStatusAsync", "GetOcrConfigSchemaAsync",
        "IsLlmComponentMissing", "IsOcrModelMissing", "ListLlmModelsAsync",
        "ListOcrModelsAsync", "SetLlmModelAsync", "SetOcrConfigAsync",
    ];

    [Fact]
    public void SettingsSlice_IsOwnedByUiWithPortableHelpersAndAppImplementations()
    {
        string repositoryRoot = FindRepositoryRoot();
        Assembly uiAssembly = typeof(UiAssembly).Assembly;
        Assembly appAssembly = typeof(MauiProgram).Assembly;
        Type[] uiTypes =
        [
            typeof(Settings), typeof(SettingsPanel), typeof(SettingsPanelSync),
            typeof(OcrParamSpec), typeof(OcrConfigSetResult), typeof(LlmRuntimeCheckInfo),
            typeof(LlmServerStatusInfo), typeof(LlmRuntimePoll), typeof(OcrConfigValidation),
            typeof(OcrMergeThresholds), typeof(OcrModelCoverage), typeof(LlmPromptDefaults),
        ];
        foreach (Type type in uiTypes)
            Assert.Equal(uiAssembly, type.Assembly);

        Assert.Equal(appAssembly, typeof(PipelineController).Assembly);
        Assert.Equal(appAssembly, typeof(AppSettingsService).Assembly);
        Assert.Equal(appAssembly, typeof(SetupCoordinator).Assembly);
        Assert.Equal("/settings", typeof(Settings).GetCustomAttribute<RouteAttribute>()?.Template);
        Assert.True(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.UI", "Components", "Shared", "SettingsPanel.razor")));
        Assert.True(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.UI", "Components", "Pages", "Settings.razor")));
        Assert.False(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.App", "Components", "Shared", "SettingsPanel.razor")));
        Assert.False(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.App", "Components", "Pages", "Settings.razor")));
    }

    [Fact]
    public void PipelineSettingsContract_ReusesOneFacadeForEveryModelConfigAndRuntimeOperation()
    {
        Assert.Equal(
            SettingsPipelineMethods,
            typeof(IPipelineUi).GetMethods().Where(method => !method.IsSpecialName)
                .Select(method => method.Name).Order().ToArray());
        Assert.Equal(typeof(Task<OcrConfigSetResult>),
            typeof(IPipelineUi).GetMethod("SetOcrConfigAsync")?.ReturnType);
        Assert.Equal(typeof(Task<bool>),
            typeof(IPipelineUi).GetMethod("ApplyOcrPairIfIdleAsync")?.ReturnType);
        Assert.Equal(typeof(Task<long>),
            typeof(IPipelineUi).GetMethod("DownloadLlmRuntimeAsync")?.ReturnType);
    }

    [Fact]
    public void SettingsPanel_InjectsOnlyUiServicesAndExistingContracts()
    {
        PropertyInfo[] injected = typeof(SettingsPanel)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(property => property.GetCustomAttribute<InjectAttribute>() is not null)
            .ToArray();

        Assert.Equal(
            new[]
            {
                typeof(I18nService), typeof(IAppSettingsStore), typeof(IPipelineUi),
                typeof(IHookConsentService), typeof(ISetupWizardUi), typeof(IUpdateUi),
                typeof(JsInteropService), typeof(ToastService),
                typeof(IWallpaperStore),
            }.Select(type => type.FullName).Order().ToArray(),
            injected.Select(property => property.PropertyType.FullName).Order().ToArray());
        Assert.All(injected, property =>
            Assert.NotEqual(typeof(MauiProgram).Assembly, property.PropertyType.Assembly));
    }

    [Fact]
    public async Task SettingsRegistrations_ForwardContractsToTheSameConcreteSingletons()
    {
        var services = new ServiceCollection();
        MauiProgram.AddPipelineServices(services);
        PipelineController pipeline = AddUninitialized<PipelineController>(services);
        AppSettingsService settings = AddUninitialized<AppSettingsService>(services);
        SetupCoordinator setup = AddUninitialized<SetupCoordinator>(services);
        MauiProgram.AddHomeUiServices(services);

        await using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Same(pipeline, provider.GetRequiredService<PipelineController>());
        Assert.Same(pipeline, provider.GetRequiredService<IPipelineControl>());
        Assert.Same(pipeline, provider.GetRequiredService<IPipelineUi>());
        Assert.Same(settings, provider.GetRequiredService<IAppSettingsStore>());
        Assert.Same(setup, provider.GetRequiredService<ISetupUi>());
        Assert.Same(setup, provider.GetRequiredService<ISetupWizardUi>());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IPipelineUi));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IAppSettingsStore));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ISetupWizardUi));
    }

    [Fact]
    public async Task SettingsPage_DeepLink_UsesShellModalInsteadOfASecondLongPage()
    {
        await using var fx = new SettingsTestHarness();

        Settings page = await fx.RenderPageAsync();

        Assert.Equal("/settings", typeof(Settings).GetCustomAttribute<RouteAttribute>()?.Template);
        Assert.Equal("/?settings=translation", fx.Navigation.LastLocation);
        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(page);
        Assert.DoesNotContain(frames, frame => frame.FrameType == RenderTreeFrameType.Component &&
            frame.ComponentType == typeof(SettingsPanel));
    }

    [Fact]
    public void SettingsShell_BackRemovingQuery_ClosesWithoutRedirectOrGenerationChurn()
    {
        using var fx = new SettingsTestHarness();
        MainLayout layout = CreateLayout(fx);
        SettingsModalContract.SetInjected<NavigationManager>(layout, fx.Navigation);
        fx.Navigation.SetCurrentLocation("http://localhost/?settings=appearance");
        SettingsModalContract.InvokePrivate(layout, "OpenSettingsFromLocation");
        Assert.True(SettingsModalContract.GetPrivateField<bool>(layout, "_settingsOpen"));
        int generation = SettingsModalContract.GetPrivateField<int>(layout, "_sheetGeneration");

        // Simulate browser Back/external navigation, then run the same location-sync entry point.
        fx.Navigation.SetCurrentLocation("http://localhost/");
        SettingsModalContract.InvokePrivate(layout, "OpenSettingsFromLocation");

        Assert.False(SettingsModalContract.GetPrivateField<bool>(layout, "_settingsOpen"));
        Assert.Equal(generation, SettingsModalContract.GetPrivateField<int>(layout, "_sheetGeneration"));
        Assert.Null(fx.Navigation.LastLocation);
    }

    [Fact]
    public async Task SettingsShell_GlobalModalPriority_UsesActualComponentMarkupAndGeneratedCss()
    {
        await using var fx = new SettingsTestHarness();
        fx.Updates.UpdateInProgress = true;
        fx.Setup.Step = SetupStep.Checking;
        fx.Setup.NeedsSetupResult = true;
        fx.Pipeline.LlmStartup = new LlmStartupInfo(
            0, "priority-fixture.gguf", "loading", null, null, null, false, null)
        {
            Generation = 101,
        };
        fx.Navigation.SetCurrentLocation("http://localhost/?settings=translation");

        string html = await fx.RenderLayoutHtmlAsync();
        string css = await File.ReadAllTextAsync(Path.Combine(
            FindRepositoryRoot(), "ReTran.UI", "wwwroot", "build", "assets", "styles.css"),
            TestContext.Current.CancellationToken);

        const string updateMarkup = "class=\"fixed inset-0 z-50 flex items-center justify-center bg-black/50 p-4\"";
        const string setupMarkup = "class=\"fixed inset-0 flex items-center justify-center bg-black/50 p-4\" style=\"z-index: 60;\"";
        const string llmMarkup = "class=\"rt-llm-startup-backdrop\"";
        const string settingsMarkup = "class=\"rt-settings-modal open\" role=\"dialog\" aria-modal=\"true\"";
        int updateIndex = RequireSingleMarkup(html, updateMarkup, "UpdateModal");
        int setupIndex = RequireSingleMarkup(html, setupMarkup, "SetupModal");
        int llmIndex = RequireSingleMarkup(html, llmMarkup, "LlmStartupModal");
        Assert.DoesNotContain(html, settingsMarkup, StringComparison.Ordinal);
        Assert.True(updateIndex < setupIndex && setupIndex < llmIndex,
            "MainLayout must preserve the real Update/Setup/LLM composition order.");

        Match updateClass = Regex.Match(updateMarkup, @"(?<![\w-])z-(?<value>\d+)(?![\w-])");
        Match setupStyle = Regex.Match(setupMarkup, @"z-index:\s*(?<value>\d+)");
        Assert.True(updateClass.Success && setupStyle.Success);
        int updateZ = int.Parse(updateClass.Groups["value"].Value);
        int setupZ = int.Parse(setupStyle.Groups["value"].Value);
        Assert.Equal(updateZ, CssZIndex(css, $"z-{updateZ}"));
        int llmZ = CssZIndex(css, "rt-llm-startup-backdrop");
        int settingsZ = CssZIndex(css, "rt-settings-modal");
        int whatsNewZ = CssZIndex(css, "rt-whats-new-backdrop");

        Assert.Equal(45, settingsZ);
        Assert.Equal(45, whatsNewZ);
        Assert.Equal(50, updateZ);
        Assert.Equal(60, setupZ);
        Assert.Equal(65, llmZ);
        Assert.True(settingsZ < updateZ && updateZ < setupZ && setupZ < llmZ,
            $"Unexpected production priority: Settings={settingsZ}, Update={updateZ}, Setup={setupZ}, LLM={llmZ}.");
        Assert.Matches(@"@media\s*\(prefers-reduced-motion:\s*reduce\)", css);
    }

    [Fact]
    public async Task SettingsShell_RootToastStack_OutranksEveryShellLayerAndStaysPassive()
    {
        await using var fx = new SettingsTestHarness();
        fx.Updates.UpdateInProgress = true;
        fx.Setup.Step = SetupStep.Checking;
        fx.Setup.NeedsSetupResult = true;
        fx.Pipeline.LlmStartup = new LlmStartupInfo(
            0, "stacking-fixture.gguf", "loading", null, null, null, false, null)
        {
            Generation = 102,
        };
        fx.Navigation.SetCurrentLocation("http://localhost/?settings=translation");

        MainLayout layout = await fx.RenderLayoutAsync();
        string html = await fx.RenderLayoutHtmlAsync();
        string css = await File.ReadAllTextAsync(Path.Combine(
            FindRepositoryRoot(), "ReTran.UI", "wwwroot", "build", "assets", "styles.css"),
            TestContext.Current.CancellationToken);

        fx.Toast.Show("stacking regression", ToastSeverity.Error);
        await fx.WaitUntilAsync(() =>
            SettingsModalContract.GetPrivateField<List<ToastItem>>(layout, "_toasts").Count == 1);
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokePrivate(layout, "StateHasChanged"));

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(layout);
        RequireElementFrame(
            frames, attributes => SettingsModalContract.HasClass(attributes, "rt-app"), ".rt-app");
        RenderedElementFrame toastStack = RequireElementFrame(
            frames, attributes => SettingsModalContract.HasClass(attributes, "rt-toasts"), ".rt-toasts");
        RenderedElementFrame toast = RequireElementFrame(
            frames, attributes => SettingsModalContract.HasClass(attributes, "rt-toast"), ".rt-toast");
        RenderedElementFrame profilesSheet = RequireElementFrame(
            frames, attributes => Equals(attributes.GetValueOrDefault("id"), "profiles-sheet"),
            "#profiles-sheet");
        int settingsIndex = RequireComponentIndex(frames, typeof(SettingsModal));
        int whatsNewIndex = RequireComponentIndex(frames, typeof(WhatsNewModal));

        int toastMarkupIndex = RequireSingleMarkup(
            html, "class=\"rt-toasts\" aria-live=\"polite\"", "root toast stack");
        int profilesSheetCloseIndex = html.IndexOf("</aside>", StringComparison.Ordinal);
        int rootAppCloseIndex = RequireRootAppCloseIndex(html);
        Assert.True(profilesSheetCloseIndex >= 0, "Actual Profiles sheet markup was not rendered.");
        Assert.True(toastMarkupIndex > profilesSheetCloseIndex,
            "The toast stack must render after the Profiles sheet markup.");
        Assert.True(toastMarkupIndex > rootAppCloseIndex,
            "The toast stack must render outside .rt-app.");
        Assert.True(toastStack.Index > Math.Max(
            profilesSheet.Index,
            Math.Max(settingsIndex, whatsNewIndex)),
            "The toast stack must be a render-tree sibling after Settings/Profiles/What's New.");
        Assert.Equal("div", toastStack.Frame.ElementName);
        Assert.Equal("polite", toastStack.Attributes.GetValueOrDefault("aria-live")?.ToString());
        Assert.False(toastStack.Attributes.ContainsKey("tabindex"));
        Assert.False(toastStack.Attributes.ContainsKey("autofocus"));
        Assert.Equal("div", toast.Frame.ElementName);
        Assert.False(toast.Attributes.ContainsKey("tabindex"));
        Assert.True(SettingsModalContract.HasClass(toast.Attributes, "err"));

        const string updateMarkup = "class=\"fixed inset-0 z-50 flex items-center justify-center bg-black/50 p-4\"";
        const string setupMarkup = "class=\"fixed inset-0 flex items-center justify-center bg-black/50 p-4\" style=\"z-index: 60;\"";
        RequireSingleMarkup(html, updateMarkup, "UpdateModal");
        RequireSingleMarkup(html, setupMarkup, "SetupModal");
        Match updateClass = Regex.Match(updateMarkup, @"(?<![\w-])z-(?<value>\d+)(?![\w-])");
        Match setupStyle = Regex.Match(setupMarkup, @"z-index:\s*(?<value>\d+)");
        Assert.True(updateClass.Success && setupStyle.Success);
        int updateZ = int.Parse(updateClass.Groups["value"].Value);
        int setupZ = int.Parse(setupStyle.Groups["value"].Value);
        int profilesBackdropZ = CssZIndex(css, "rt-backdrop");
        int profilesSheetZ = CssZIndex(css, "rt-sheet");
        int settingsZ = CssZIndex(css, "rt-settings-modal");
        int whatsNewZ = CssZIndex(css, "rt-whats-new-backdrop");
        int llmZ = CssZIndex(css, "rt-llm-startup-backdrop");
        int toastZ = CssZIndex(css, "rt-toasts");
        int[] shellZ =
        [
            profilesBackdropZ, settingsZ, whatsNewZ, updateZ, profilesSheetZ, setupZ, llmZ,
        ];

        Assert.Equal(100, toastZ);
        Assert.True(toastZ > shellZ.Max(),
            $"Toast z-index {toastZ} must exceed every shell layer: {string.Join(", ", shellZ)}.");
        Assert.True(profilesBackdropZ < settingsZ
            && settingsZ < updateZ
            && updateZ < setupZ
            && setupZ < llmZ,
            $"Unexpected shell priority: Profiles={profilesBackdropZ}/{profilesSheetZ}, Settings={settingsZ}, What's New={whatsNewZ}, Update={updateZ}, Setup={setupZ}, LLM={llmZ}.");
        Assert.Equal(profilesSheetZ, updateZ);

        string toastStackRule = CssRule(css, "rt-toasts");
        string toastRule = CssRule(css, "rt-toast");
        Assert.Contains("z-index:var(--rt-z-toasts)", toastStackRule);
        Assert.Contains("pointer-events:none", toastStackRule);
        Assert.Contains("font-family:var(--rt-ui)", toastStackRule);
        Assert.Contains("-webkit-font-smoothing:antialiased", toastStackRule);
        Assert.Contains("pointer-events:auto", toastRule);
    }

    [Fact]
    public async Task SettingsShell_RuntimeStatus_UsesSharedRuntimeSnapshotAndRuntimeChanged()
    {
        await using var fx = new SettingsTestHarness();
        MainLayout layout = await fx.RenderLayoutAsync();
        Assert.Equal(1, fx.Pipeline.RuntimeChangedAdds);

        SourceSelection source = new(false, 0, null);
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
        {
            fx.Pipeline.SetRuntime(new PipelineRuntimeSnapshot(
                PipelineRuntimePhase.Ready, false, source, source, null));
            fx.Pipeline.RaiseRuntimeChanged();
        });
        await fx.WaitUntilAsync(() => ContainsText(
            SettingsModalContract.RenderFrames(layout), fx.Localization["deck.status.ready"]));
        Assert.Empty(SettingsModalContract.FindElements(
            SettingsModalContract.RenderFrames(layout),
            attributes => SettingsModalContract.HasClass(attributes, "rt-chip") &&
                        SettingsModalContract.HasClass(attributes, "error")));

        await fx.Renderer.Dispatcher.InvokeAsync(() =>
        {
            fx.Pipeline.SetRuntime(new PipelineRuntimeSnapshot(
                PipelineRuntimePhase.Paused, false, source, source, null));
            fx.Pipeline.RaiseRuntimeChanged();
        });
        await fx.WaitUntilAsync(() => ContainsText(
            SettingsModalContract.RenderFrames(layout), fx.Localization["deck.status.ready"]));

        const string failure = "replacement failed";
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
        {
            fx.Pipeline.SetRuntime(new PipelineRuntimeSnapshot(
                PipelineRuntimePhase.Error, false, null, source, failure));
            fx.Pipeline.RaiseRuntimeChanged();
        });
        string errorText = fx.Localization.Fmt("deck.status.error", failure);
        await fx.WaitUntilAsync(() => ContainsText(
            SettingsModalContract.RenderFrames(layout), errorText));
        SettingsModalContract.FindElement(
            SettingsModalContract.RenderFrames(layout),
            attributes => SettingsModalContract.HasClass(attributes, "rt-chip") &&
                        SettingsModalContract.HasClass(attributes, "error"));
        Assert.True(ContainsText(SettingsModalContract.RenderFrames(layout), fx.Localization["deck.chip.error"]));

        await fx.Renderer.Dispatcher.InvokeAsync(() =>
        {
            fx.Pipeline.SetRuntime(new PipelineRuntimeSnapshot(
                PipelineRuntimePhase.Ready, false, source, source, null));
            fx.Pipeline.RaiseRuntimeChanged();
        });
        await fx.WaitUntilAsync(() => !ContainsText(
            SettingsModalContract.RenderFrames(layout), errorText));
        Assert.Empty(SettingsModalContract.FindElements(
            SettingsModalContract.RenderFrames(layout),
            attributes => SettingsModalContract.HasClass(attributes, "rt-chip") &&
                        SettingsModalContract.HasClass(attributes, "error")));
    }

    [Theory]
    [InlineData("update")]
    [InlineData("setup")]
    [InlineData("llm")]
    public async Task SettingsShell_HigherPriorityGate_FlushesAndClosesSettings(string gate)
    {
        await using var fx = new SettingsTestHarness();
        fx.Navigation.SetCurrentLocation("http://localhost/?settings=appearance");
        MainLayout layout = await fx.RenderLayoutAsync();
        RequireSettings(layout, open: true);
        SettingsPanel panel = SettingsModalContract.GetPrivateField<SettingsPanel>(layout, "_settingsPanel");
        AppSettings pending = fx.Settings.Load() with { AppearanceGlassStrength = 47 };
        await fx.InvokePanelAsync(panel, "PreviewAppearanceAsync", pending);

        await fx.Renderer.Dispatcher.InvokeAsync(() =>
        {
            switch (gate)
            {
                case "update":
                    fx.Updates.UpdateInProgress = true;
                    fx.Updates.RaiseChanged();
                    break;
                case "setup":
                    fx.Setup.Step = SetupStep.Checking;
                    fx.Setup.RaiseChanged();
                    break;
                default:
                    fx.Pipeline.LlmStartup = new LlmStartupInfo(
                        0, "priority-fixture.gguf", "loading", null, null, null, false, null)
                    {
                        Generation = 101,
                    };
                    fx.Pipeline.RaiseLlmStartupChanged();
                    break;
            }
        });

        await fx.WaitUntilAsync(() => !SettingsModalContract.GetPrivateField<bool>(layout, "_settingsOpen"));
        RequireSettings(layout, open: false);
        Assert.Equal(47, fx.Settings.Load().AppearanceGlassStrength);
    }

    [Fact]
    public async Task WhatsNewAuto_SettingsClosedByLlmGate_ReturnsAfterLlmClears()
    {
        await using var fx = new SettingsTestHarness();
        MainLayout layout = await fx.RenderLayoutAsync();
        RequireWhatsNew(layout, open: true);
        await OpenSettingsSectionAsync(fx, layout, SettingsSection.System);
        RequireWhatsNew(layout, open: false);
        fx.Pipeline.LlmStartup = new LlmStartupInfo(
            0, "priority-fixture.gguf", "loading", null, null, null, false, null)
        {
            Generation = 101,
        };
        await fx.Renderer.Dispatcher.InvokeAsync(() => fx.Pipeline.RaiseLlmStartupChanged());
        await fx.WaitUntilAsync(() => !SettingsModalContract.GetPrivateField<bool>(layout, "_settingsOpen"));
        RequireWhatsNew(layout, open: false);

        fx.Pipeline.LlmStartup = null;
        await fx.Renderer.Dispatcher.InvokeAsync(() => fx.Pipeline.RaiseLlmStartupChanged());

        await WaitForWhatsNewAsync(fx, layout, open: true);
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);
    }

    [Fact]
    public async Task SettingsShell_SetupGateReleaseWithoutLocationEvent_ReevaluatesOnOpenRequest()
    {
        await using var fx = new SettingsTestHarness();
        fx.Setup.Step = SetupStep.Checking;
        MainLayout layout = await fx.RenderLayoutAsync();
        RequireSettings(layout, open: false);
        fx.Setup.Step = SetupStep.Done;
        fx.Setup.SkippedForSession = true;

        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokePrivate(layout, "OpenSettings", SettingsSection.System));

        SettingsComponentFrame settings = RequireSettings(layout, open: true);
        Assert.Equal(SettingsSection.System, settings.Attributes.GetValueOrDefault("ActiveSection"));
    }

    [Fact]
    public async Task SettingsShell_UpdateBadge_OpensSystemInTheCenteredModal()
    {
        await using var fx = new SettingsTestHarness();
        MainLayout layout = CreateLayout(fx);
        I18nService localization = fx.Localization;
        SettingsElementFrame updateBadge = SettingsModalContract.FindElement(
            SettingsModalContract.RenderFrames(layout),
            attributes => Equals(attributes.GetValueOrDefault("title"), localization["update.badge"]));

        await SettingsModalContract.InvokeHandlerAsync(
            updateBadge.Attributes["onclick"], new MouseEventArgs());

        SettingsComponentFrame modal = SettingsModalContract.FindComponent(
            SettingsModalContract.RenderFrames(layout),
            "ReTran_App.Components.Shared.SettingsModal");
        Assert.Equal("System", modal.Attributes.GetValueOrDefault("ActiveSection")?.ToString());
        Assert.Equal(true, modal.Attributes.GetValueOrDefault("Open"));
        Assert.Equal(1, SettingsModalContract.GetPrivateField<int>(layout, "_sheetGeneration"));
    }

    [Fact]
    public void SettingsShell_WhatsNewEntryPoint_OpensAppearanceAndCanReturnToThePreviousSection()
    {
        using var fx = new SettingsTestHarness();
        MainLayout layout = CreateLayout(fx);

        // US4's CTA and manual close consume this shell entry point with Appearance and the saved section.
        OpenSettingsSection(layout, "Appearance");
        SettingsComponentFrame appearance = SettingsModalContract.FindComponent(
            SettingsModalContract.RenderFrames(layout),
            "ReTran_App.Components.Shared.SettingsModal");
        Assert.Equal("Appearance", appearance.Attributes.GetValueOrDefault("ActiveSection")?.ToString());

        OpenSettingsSection(layout, "System");
        SettingsComponentFrame returned = SettingsModalContract.FindComponent(
            SettingsModalContract.RenderFrames(layout),
            "ReTran_App.Components.Shared.SettingsModal");
        Assert.Equal("System", returned.Attributes.GetValueOrDefault("ActiveSection")?.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0.2.0.0")]
    [InlineData("0.1.0.0")]
    public async Task WhatsNewAuto_FreshUpgradeAndSkippedVersions_ShowOnlyCurrentLocalContent(
        string? lastSeen)
    {
        await using var fx = new SettingsTestHarness();
        fx.WhatsNew.LastSeenVersion = lastSeen;

        MainLayout layout = await fx.RenderLayoutAsync();

        SettingsComponentFrame modal = RequireWhatsNew(layout, open: true);
        var content = Assert.IsType<WhatsNewContent>(modal.Attributes.GetValueOrDefault("Content"));
        Assert.Equal(FakeCurrentVersion, content.Version);
        Assert.Equal("whatsNew.settingsAppearance.title", content.TitleKey);
        Assert.Equal(
            new string[]
            {
                "whatsNew.settingsAppearance.sections",
                "whatsNew.settingsAppearance.frosted",
                "whatsNew.settingsAppearance.synchronizedResults",
            },
            content.Features.Select(feature => feature.TitleKey));
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);
        Assert.Equal(0, fx.Updates.CheckCalls);
    }

    [Theory]
    [InlineData(FakeCurrentVersion, FakeCurrentVersion)]
    [InlineData(FakeCurrentVersion, "999.0.0.0")]
    [InlineData("0.2.0.0", null)]
    public async Task WhatsNewAuto_AlreadySeenDowngradeOrNoContent_NeverCreatesAnEmptyDialog(
        string currentVersion,
        string? lastSeen)
    {
        await using var fx = new SettingsTestHarness();
        fx.WhatsNew.CurrentVersion = currentVersion;
        fx.WhatsNew.LastSeenVersion = lastSeen;

        MainLayout layout = await fx.RenderLayoutAsync();

        SettingsComponentFrame modal = RequireWhatsNew(layout, open: false);
        Assert.Null(modal.Attributes.GetValueOrDefault("Content"));
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);
        Assert.Equal(0, fx.Updates.CheckCalls);
    }

    [Theory]
    [InlineData(SetupStep.Done, false, false, true)]
    [InlineData(SetupStep.Checking, true, false, true)]
    [InlineData(SetupStep.Checking, false, false, false)]
    [InlineData(SetupStep.Done, false, true, false)]
    [InlineData(SetupStep.Checking, true, true, false)]
    public async Task WhatsNewAuto_SetupReadyRequiresCompleteOrSkippedAndNotRunning(
        SetupStep step,
        bool skipped,
        bool running,
        bool expectedOpen)
    {
        await using var fx = new SettingsTestHarness();
        fx.Setup.Step = step;
        fx.Setup.SkippedForSession = skipped;
        fx.Setup.IsRunning = running;

        MainLayout layout = await fx.RenderLayoutAsync();

        RequireWhatsNew(layout, expectedOpen);
    }

    [Fact]
    public void WhatsNewAuto_WebViewReadyIsRequiredBeforeEligibility()
    {
        using var fx = new SettingsTestHarness();
        var js = new JsInteropService();
        js.Initialize(new FakeJsRuntime(fx.JsModule));
        MainLayout layout = CreateLayout(fx, js);

        SettingsModalContract.InvokePrivate(layout, "EvaluateWhatsNewVisibility");
        RequireWhatsNew(layout, open: false);

        js.NotifyWebViewReady();
        SettingsModalContract.InvokePrivate(layout, "EvaluateWhatsNewVisibility");

        RequireWhatsNew(layout, open: true);
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatsNewAuto_SetupCompletionOrSkip_ReevaluatesAndOpens(bool skipForSession)
    {
        await using var fx = new SettingsTestHarness();
        fx.Setup.Step = SetupStep.Checking;
        MainLayout layout = await fx.RenderLayoutAsync();
        RequireWhatsNew(layout, open: false);

        if (skipForSession) fx.Setup.SkippedForSession = true;
        else fx.Setup.Step = SetupStep.Done;
        await fx.Renderer.Dispatcher.InvokeAsync(() => fx.Setup.RaiseChanged());

        await WaitForWhatsNewAsync(fx, layout, open: true);
        RequireWhatsNew(layout, open: true);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task WhatsNewAuto_UpdateBusyOrFinalizing_ReevaluatesWhenIdle(
        bool updateInProgress,
        bool finalizing)
    {
        await using var fx = new SettingsTestHarness();
        fx.Updates.UpdateInProgress = updateInProgress;
        fx.Updates.IsFinalizing = finalizing;
        MainLayout layout = await fx.RenderLayoutAsync();
        RequireWhatsNew(layout, open: false);

        fx.Updates.UpdateInProgress = false;
        fx.Updates.IsFinalizing = false;
        await fx.Renderer.Dispatcher.InvokeAsync(() => fx.Updates.RaiseChanged());

        await WaitForWhatsNewAsync(fx, layout, open: true);
        RequireWhatsNew(layout, open: true);
    }

    [Fact]
    public async Task WhatsNewAuto_LlmStartupVisible_ReevaluatesWhenClosed()
    {
        await using var fx = new SettingsTestHarness();
        fx.Pipeline.LlmStartup = new LlmStartupInfo(
            0, "gate-fixture.gguf", "loading", null, null, null, false, null);
        MainLayout layout = await fx.RenderLayoutAsync();
        RequireWhatsNew(layout, open: false);

        fx.Pipeline.LlmStartup = null;
        await fx.Renderer.Dispatcher.InvokeAsync(() => fx.Pipeline.RaiseLlmStartupChanged());

        await WaitForWhatsNewAsync(fx, layout, open: true);
        RequireWhatsNew(layout, open: true);
    }

    [Fact]
    public async Task WhatsNewAuto_SettingsAndProfiles_SuppressUntilTheShellIsClear()
    {
        await using var fx = new SettingsTestHarness();
        fx.Navigation.SetCurrentLocation("http://localhost/?settings=system");
        MainLayout layout = await fx.RenderLayoutAsync();
        RequireWhatsNew(layout, open: false);
        SettingsComponentFrame settings = RequireSettings(layout, open: true);

        await SettingsModalContract.InvokeHandlerAsync(
            settings.Attributes["Closed"], new MouseEventArgs());
        await WaitForWhatsNewAsync(fx, layout, open: true);
        RequireSettings(layout, open: false);

        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokePrivate(layout, "OpenProfiles"));
        await WaitForWhatsNewAsync(fx, layout, open: false);
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);

        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokePrivate(layout, "CloseProfiles"));
        await WaitForWhatsNewAsync(fx, layout, open: true);
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);
    }

    [Theory]
    [InlineData("capture")]
    [InlineData("update")]
    public async Task WhatsNewAuto_TrayCaptureOrUpdate_ClosesWithoutSeenAndCanReturn(string gate)
    {
        await using var fx = new SettingsTestHarness();
        MainLayout layout = await fx.RenderLayoutAsync();
        RequireWhatsNew(layout, open: true);

        await fx.Renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (gate == "capture")
                await fx.Pipeline.StartAsync(new SourceSelection(false, 0, null), CancellationToken.None);
            else
            {
                fx.Updates.UpdateInProgress = true;
                fx.Updates.RaiseChanged();
            }
        });
        await WaitForWhatsNewAsync(fx, layout, open: false);
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);
        Assert.Null(fx.WhatsNew.LastSeenVersion);

        await fx.Renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (gate == "capture")
                await fx.Pipeline.StopAsync(CancellationToken.None);
            else
            {
                fx.Updates.UpdateInProgress = false;
                fx.Updates.RaiseChanged();
            }
        });
        await WaitForWhatsNewAsync(fx, layout, open: true);
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatsNewAuto_LaterOrExplore_MarksSeenOnceAndDoesNotReopen(bool explore)
    {
        await using var fx = new SettingsTestHarness();
        MainLayout layout = await fx.RenderLayoutAsync();
        SettingsComponentFrame modal = RequireWhatsNew(layout, open: true);

        await SettingsModalContract.InvokeHandlerAsync(
            modal.Attributes[explore ? "AppearanceRequested" : "Dismissed"],
            new MouseEventArgs());

        await WaitForWhatsNewAsync(fx, layout, open: false);
        Assert.Equal(1, fx.WhatsNew.MarkSeenCalls);
        Assert.Equal(FakeCurrentVersion, fx.WhatsNew.LastSeenVersion);
        SettingsComponentFrame settings = RequireSettings(layout, explore);
        if (explore)
            Assert.Equal(SettingsSection.Appearance, settings.Attributes.GetValueOrDefault("ActiveSection"));

        await fx.Renderer.Dispatcher.InvokeAsync(() => fx.Updates.RaiseStateChanged());
        RequireWhatsNew(layout, open: false);
        Assert.Equal(1, fx.WhatsNew.MarkSeenCalls);
    }

    [Fact]
    public async Task WhatsNewAuto_MarkSeenFailure_ToastsClosesAndAllowsALaterRetry()
    {
        await using var fx = new SettingsTestHarness();
        fx.WhatsNew.FailMarkSeen = true;
        MainLayout layout = await fx.RenderLayoutAsync();
        SettingsComponentFrame modal = RequireWhatsNew(layout, open: true);

        await SettingsModalContract.InvokeHandlerAsync(
            modal.Attributes["Dismissed"], new MouseEventArgs());

        await WaitForWhatsNewAsync(fx, layout, open: false);
        Assert.Null(fx.WhatsNew.LastSeenVersion);
        Assert.Equal(1, fx.WhatsNew.MarkSeenCalls);
        ToastItem error = Assert.Single(fx.Toasts, toast => toast.Severity == ToastSeverity.Error);
        Assert.Equal(fx.Localization["whatsNew.markSeenFailed"], error.Message);
        RequireSettings(layout, open: false);

        fx.WhatsNew.FailMarkSeen = false;
        await fx.Renderer.Dispatcher.InvokeAsync(() => fx.Updates.RaiseStateChanged());
        await WaitForWhatsNewAsync(fx, layout, open: true);
        modal = RequireWhatsNew(layout, open: true);
        await SettingsModalContract.InvokeHandlerAsync(
            modal.Attributes["Dismissed"], new MouseEventArgs());

        await WaitForWhatsNewAsync(fx, layout, open: false);
        Assert.Equal(2, fx.WhatsNew.MarkSeenCalls);
        Assert.Equal(FakeCurrentVersion, fx.WhatsNew.LastSeenVersion);
    }

    [Fact]
    public async Task WhatsNewManual_CaptureDoesNotBlockAndLaterReturnsToSystem()
    {
        await using var fx = new SettingsTestHarness();
        fx.WhatsNew.LastSeenVersion = FakeCurrentVersion;
        await fx.Pipeline.StartAsync(new SourceSelection(false, 0, null), CancellationToken.None);
        MainLayout layout = await fx.RenderLayoutAsync();
        RequireWhatsNew(layout, open: false);

        await OpenSettingsSectionAsync(fx, layout, SettingsSection.System);
        await ClickManualWhatsNewAsync(fx);

        await WaitForWhatsNewAsync(fx, layout, open: true);
        RequireSettings(layout, open: false);
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);
        await fx.Renderer.Dispatcher.InvokeAsync(() => fx.Pipeline.RaiseStateChanged());
        SettingsComponentFrame modal = RequireWhatsNew(layout, open: true);

        await SettingsModalContract.InvokeHandlerAsync(
            modal.Attributes["Dismissed"], new MouseEventArgs());

        await WaitForWhatsNewAsync(fx, layout, open: false);
        SettingsComponentFrame settings = RequireSettings(layout, open: true);
        Assert.Equal(SettingsSection.System, settings.Attributes.GetValueOrDefault("ActiveSection"));
        Assert.Equal(1, fx.WhatsNew.MarkSeenCalls);
    }

    [Fact]
    public async Task WhatsNewManual_Explore_AlwaysOpensAppearance()
    {
        await using var fx = new SettingsTestHarness();
        fx.WhatsNew.LastSeenVersion = FakeCurrentVersion;
        MainLayout layout = await fx.RenderLayoutAsync();
        await OpenSettingsSectionAsync(fx, layout, SettingsSection.System);
        await ClickManualWhatsNewAsync(fx);
        SettingsComponentFrame modal = RequireWhatsNew(layout, open: true);

        await SettingsModalContract.InvokeHandlerAsync(
            modal.Attributes["AppearanceRequested"], new MouseEventArgs());

        await WaitForWhatsNewAsync(fx, layout, open: false);
        SettingsComponentFrame settings = RequireSettings(layout, open: true);
        Assert.Equal(SettingsSection.Appearance, settings.Attributes.GetValueOrDefault("ActiveSection"));
        Assert.Equal(1, fx.WhatsNew.MarkSeenCalls);
    }

    [Theory]
    [InlineData("setup")]
    [InlineData("update")]
    [InlineData("llm")]
    public async Task SettingsShell_SetupUpdateAndLlmGates_RejectNewSettingsRequest(string gate)
    {
        await using var fx = new SettingsTestHarness();
        if (gate == "setup") fx.Setup.Step = SetupStep.Checking;
        if (gate == "update") fx.Updates.UpdateInProgress = true;
        if (gate == "llm")
            fx.Pipeline.LlmStartup = new LlmStartupInfo(
                0, "manual-gate.gguf", "loading", null, null, null, false, null);
        MainLayout layout = await fx.RenderLayoutAsync();

        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokePrivate(layout, "OpenSettings", SettingsSection.System));

        RequireSettings(layout, open: false);
        RequireWhatsNew(layout, open: false);
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);
    }

    [Fact]
    public async Task WhatsNewManual_NoCurrentContent_KeepsSystemAndRendersNoEmptyDialog()
    {
        await using var fx = new SettingsTestHarness();
        fx.WhatsNew.CurrentVersion = "0.2.0.0";
        MainLayout layout = await fx.RenderLayoutAsync();
        await OpenSettingsSectionAsync(fx, layout, SettingsSection.System);

        await ClickManualWhatsNewAsync(fx);

        SettingsComponentFrame modal = RequireWhatsNew(layout, open: false);
        Assert.Null(modal.Attributes.GetValueOrDefault("Content"));
        SettingsComponentFrame settings = RequireSettings(layout, open: true);
        Assert.Equal(SettingsSection.System, settings.Attributes.GetValueOrDefault("ActiveSection"));
    }

    [Theory]
    [InlineData("close")]
    [InlineData("close-reopen")]
    [InlineData("profiles")]
    [InlineData("section")]
    public async Task WhatsNewManual_DeferredFlush_StaleContinuationDoesNotReplaceNewerShellState(
        string action)
    {
        await using var fx = new SettingsTestHarness();
        fx.WhatsNew.LastSeenVersion = FakeCurrentVersion;
        MainLayout layout = await fx.RenderLayoutAsync();
        await OpenSystemSettingsFromTriggerAsync(fx, layout);
        SettingsPanel panel = fx.Renderer.Components.OfType<SettingsPanel>().Last();
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fx.SetFieldAsync(panel, "_appearancePendingSave", flush.Task);

        Task manualRequest = ClickManualWhatsNewAsync(fx);
        Task? closeRequest = null;
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
        {
            switch (action)
            {
                case "close":
                    SettingsComponentFrame settings = RequireSettings(layout, open: true);
                    closeRequest = SettingsModalContract.InvokeHandlerAsync(
                        settings.Attributes["Closed"], new MouseEventArgs());
                    break;
                case "close-reopen":
                    SettingsModalContract.InvokePrivate(layout, "CloseSettings");
                    SettingsModalContract.InvokePrivate(layout, "OpenSettings", SettingsSection.System);
                    break;
                case "profiles":
                    SettingsModalContract.InvokePrivate(layout, "OpenProfiles");
                    break;
                case "section":
                    SettingsModalContract.InvokePrivate(
                        layout, "OnSettingsSectionChanged", SettingsSection.Appearance);
                    break;
            }
            SettingsModalContract.InvokePrivate(layout, "StateHasChanged");
        });
        Assert.False(manualRequest.IsCompleted);
        if (action == "close")
        {
            Assert.NotNull(closeRequest);
            Assert.False(closeRequest.IsCompleted);
        }

        // Both requests await the same flush; the manual continuation was registered first.
        flush.TrySetResult();
        await manualRequest;
        if (closeRequest is not null) await closeRequest;

        RequireWhatsNew(layout, open: false);
        Assert.Equal(0, fx.WhatsNew.MarkSeenCalls);
        if (action == "profiles")
        {
            Assert.True(SettingsModalContract.GetPrivateField<bool>(layout, "_profilesOpen"));
            RequireSettings(layout, open: false);
        }
        else if (action == "close")
        {
            RequireSettings(layout, open: false);
            Assert.False(SettingsModalContract.GetPrivateField<bool>(layout, "_profilesOpen"));
        }
        else
        {
            SettingsComponentFrame settings = RequireSettings(layout, open: true);
            SettingsSection expected = action == "section"
                ? SettingsSection.Appearance : SettingsSection.System;
            Assert.Equal(expected, settings.Attributes.GetValueOrDefault("ActiveSection"));
        }
    }

    [Fact]
    public async Task WhatsNewManual_DeferredFlushAndRelease_PreservesTriggerAndReturnsSystem()
    {
        await using var fx = new SettingsTestHarness();
        fx.WhatsNew.LastSeenVersion = FakeCurrentVersion;
        MainLayout layout = await fx.RenderLayoutAsync();
        await OpenSystemSettingsFromTriggerAsync(fx, layout);
        ElementReference originalTrigger = SettingsModalContract.GetPrivateField<ElementReference>(
            layout, "_settingsTrigger");
        Assert.False(string.IsNullOrEmpty(originalTrigger.Id));
        var settingsModal = fx.Renderer.Components.OfType<SettingsModal>().Single();
        string oldSettingsOwner = SettingsModalContract.GetPrivateField<string>(
            settingsModal, "_activeFocusOwner");
        SettingsPanel panel = fx.Renderer.Components.OfType<SettingsPanel>().Last();
        var flush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fx.SetFieldAsync(panel, "_appearancePendingSave", flush.Task);
        var releaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReleaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStarts = 0;
        fx.JsModule.BeforeCall = async identifier =>
        {
            if (identifier != "releaseFocus") return;
            if (Interlocked.Increment(ref releaseStarts) == 2) secondReleaseStarted.TrySetResult();
            releaseStarted.TrySetResult();
            await releaseGate.Task;
        };

        Task manualRequest = ClickManualWhatsNewAsync(fx);
        await fx.Renderer.Dispatcher.InvokeAsync(() => { });
        Assert.False(manualRequest.IsCompleted);
        flush.TrySetResult();
        await manualRequest;
        await WaitForWhatsNewAsync(fx, layout, open: true);
        await releaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var whatsNewModal = fx.Renderer.Components.OfType<WhatsNewModal>().Single();
        await fx.WaitUntilAsync(() =>
            SettingsModalContract.GetPrivateField<bool>(whatsNewModal, "_trapActive"));

        SettingsComponentFrame whatsNew = RequireWhatsNew(layout, open: true);
        await fx.Renderer.Dispatcher.InvokeAsync(async () =>
            await SettingsModalContract.InvokeHandlerAsync(
                whatsNew.Attributes["Dismissed"], new MouseEventArgs()));
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokePrivate(layout, "StateHasChanged"));
        await fx.WaitUntilAsync(() =>
            SettingsModalContract.GetPrivateField<bool>(settingsModal, "_trapActive"));
        SettingsComponentFrame reopened = RequireSettings(layout, open: true);
        Assert.Equal(SettingsSection.System, reopened.Attributes.GetValueOrDefault("ActiveSection"));
        Assert.Equal(originalTrigger.Id,
            ((ElementReference?)reopened.Attributes.GetValueOrDefault("ReturnFocus"))?.Id);
        string newSettingsOwner = SettingsModalContract.GetPrivateField<string>(
            settingsModal, "_activeFocusOwner");
        Assert.NotEqual(oldSettingsOwner, newSettingsOwner);
        Assert.DoesNotContain(fx.JsModule.RuntimeCalls, IsDirectFocusCall);
        await secondReleaseStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        releaseGate.TrySetResult();
        await fx.WaitUntilAsync(() => fx.JsModule.Calls.Count(call => call.Name == "releaseFocus") >= 2);
        Assert.Single(fx.JsModule.Calls, call => call.Name == "releaseFocus" &&
            Equals(call.Args[0], oldSettingsOwner));
        Assert.DoesNotContain(fx.JsModule.RuntimeCalls, IsDirectFocusCall);

        await CloseSettingsFromCallbackAsync(fx, layout, originalTrigger.Id);
        Assert.Equal(SettingsSection.System,
            SettingsModalContract.GetPrivateField<SettingsSection>(layout, "_settingsSection"));
        Assert.Contains(fx.JsModule.RuntimeCalls, call => IsDirectFocusCall(call) &&
            call.Args.Any(argument => argument is ElementReference element &&
                element.Id == originalTrigger.Id));
        AssertNoBodyOrInvalidFocus(fx.JsModule.RuntimeCalls);
    }

    [Fact]
    public async Task WhatsNewAuto_CtaWithDeferredTrapAndRelease_UsesConnectedSettingsTrigger()
    {
        await using var fx = new SettingsTestHarness();
        MainLayout layout = await fx.RenderLayoutAsync();
        RequireWhatsNew(layout, open: true);
        var initialWhatsNew = fx.Renderer.Components.OfType<WhatsNewModal>().Single();
        await fx.WaitUntilAsync(() =>
            SettingsModalContract.GetPrivateField<bool>(initialWhatsNew, "_trapActive"));
        ElementReference settingsTrigger = SettingsModalContract.GetPrivateField<ElementReference>(
            layout, "_settingsTrigger");
        Assert.False(string.IsNullOrEmpty(settingsTrigger.Id));
        var releaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trapStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trapGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.JsModule.BeforeCall = async identifier =>
        {
            if (identifier == "releaseFocus")
            {
                releaseStarted.TrySetResult();
                await releaseGate.Task;
            }
            if (identifier == "trapFocus")
            {
                trapStarted.TrySetResult();
                await trapGate.Task;
            }
        };

        SettingsComponentFrame whatsNew = RequireWhatsNew(layout, open: true);
        await fx.Renderer.Dispatcher.InvokeAsync(async () =>
            await SettingsModalContract.InvokeHandlerAsync(
                whatsNew.Attributes["AppearanceRequested"], new MouseEventArgs()));
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokePrivate(layout, "StateHasChanged"));
        SettingsComponentFrame settings = RequireSettings(layout, open: true);
        Assert.Equal(SettingsSection.Appearance, settings.Attributes.GetValueOrDefault("ActiveSection"));
        Assert.Equal(settingsTrigger.Id,
            ((ElementReference?)settings.Attributes.GetValueOrDefault("ReturnFocus"))?.Id);
        await releaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await trapStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(fx.JsModule.RuntimeCalls, IsDirectFocusCall);

        releaseGate.TrySetResult();
        await fx.WaitUntilAsync(() => fx.JsModule.Calls.Any(call => call.Name == "releaseFocus"));
        Assert.DoesNotContain(fx.JsModule.RuntimeCalls, IsDirectFocusCall);
        trapGate.TrySetResult();
        var settingsModal = fx.Renderer.Components.OfType<SettingsModal>().Single();
        await fx.WaitUntilAsync(() =>
            SettingsModalContract.GetPrivateField<bool>(settingsModal, "_trapActive"));

        await CloseSettingsFromCallbackAsync(fx, layout, settingsTrigger.Id);
        Assert.Contains(fx.JsModule.RuntimeCalls, call => IsDirectFocusCall(call) &&
            call.Args.Any(argument => argument is ElementReference element &&
                element.Id == settingsTrigger.Id));
        AssertNoBodyOrInvalidFocus(fx.JsModule.RuntimeCalls);
    }

    [Fact]
    public async Task SettingsShell_ActiveSectionChange_DoesNotCreateANewSettingsGeneration()
    {
        await using var fx = new SettingsTestHarness();
        MainLayout layout = CreateLayout(fx);
        SettingsModalContract.InvokePrivate(layout, "OpenSettings");
        SettingsComponentFrame initial = SettingsModalContract.FindComponent(
            SettingsModalContract.RenderFrames(layout),
            "ReTran_App.Components.Shared.SettingsModal");
        object appearance = Enum.Parse(initial.Attributes["ActiveSection"]!.GetType(), "Appearance");
        int generation = SettingsModalContract.GetPrivateField<int>(layout, "_sheetGeneration");

        await SettingsModalContract.InvokeHandlerAsync(
            initial.Attributes["ActiveSectionChanged"], appearance);

        SettingsComponentFrame changed = SettingsModalContract.FindComponent(
            SettingsModalContract.RenderFrames(layout),
            "ReTran_App.Components.Shared.SettingsModal");
        Assert.Equal("Appearance", changed.Attributes.GetValueOrDefault("ActiveSection")?.ToString());
        Assert.Equal(generation, SettingsModalContract.GetPrivateField<int>(layout, "_sheetGeneration"));
    }

    [Fact]
    public async Task SettingsModal_SystemUnavailable_HidesMatchingTabAndPanel()
    {
        await using var fx = new SettingsTestHarness();
        fx.Setup.IsRunning = true;
        fx.Updates.FeatureEnabled = false;
        Type modalType = SettingsModalContract.RequireUiType("ReTran_App.Components.Shared.SettingsModal");
        IComponent modal = SettingsModalContract.CreateComponent(modalType);
        SettingsModalContract.TrySetInjected<ISetupWizardUi>(modal, fx.Setup);
        SettingsModalContract.TrySetInjected<IUpdateUi>(modal, fx.Updates);
        modalType.GetProperty("Open")!.SetValue(modal, true);
        modalType.GetProperty("ActiveSection")!.SetValue(modal, SettingsSection.Translation);

        RenderTreeFrame[] modalFrames = SettingsModalContract.RenderFrames(modal);
        Assert.Equal(4, SettingsModalContract.FindElements(modalFrames,
            attributes => Equals(attributes.GetValueOrDefault("role"), "tab")).Count);
        Assert.Empty(SettingsModalContract.FindElements(modalFrames, attributes =>
            Equals(attributes.GetValueOrDefault("id"), "settings-tab-system") ||
            Equals(attributes.GetValueOrDefault("aria-controls"), "settings-panel-system")));

        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.SetPanelSectionAsync(panel, SettingsSection.System);
        RenderTreeFrame[] panelFrames = SettingsModalContract.RenderFrames(panel);
        Assert.Empty(SettingsModalContract.FindElements(panelFrames,
            attributes => Equals(attributes.GetValueOrDefault("id"), "settings-panel-system")));
    }

    [Fact]
    public async Task SettingsModal_SystemBecomingUnavailable_SelectsTranslationWithoutReplacingChildContent()
    {
        await using var fx = new SettingsTestHarness();
        fx.Setup.IsRunning = false;
        fx.Updates.FeatureEnabled = false;
        Type modalType = SettingsModalContract.RequireUiType("ReTran_App.Components.Shared.SettingsModal");
        IComponent modal = SettingsModalContract.CreateComponent(modalType);
        SettingsModalContract.TrySetInjected<ISetupWizardUi>(modal, fx.Setup);
        SettingsModalContract.TrySetInjected<IUpdateUi>(modal, fx.Updates);
        object? selected = null;
        modalType.GetProperty("Open")!.SetValue(modal, true);
        modalType.GetProperty("ActiveSection")!.SetValue(modal, SettingsSection.System);
        PropertyInfo changed = modalType.GetProperty("ActiveSectionChanged")!;
        changed.SetValue(modal, SettingsModalContract.CreateEventCallback(
            changed.PropertyType, typeof(SettingsSection), value => selected = value));
        RenderFragment child = builder => builder.AddContent(0, "single settings owner");
        modalType.GetProperty("ChildContent")!.SetValue(modal, child);

        await SettingsModalContract.InvokeMethodAsync(modal, "OnParametersSetAsync");
        Assert.Null(selected);
        fx.Setup.IsRunning = true;
        await SettingsModalContract.InvokeMethodAsync(modal, "OnParametersSetAsync");

        Assert.Equal(SettingsSection.Translation, selected);
        Assert.Same(child, modalType.GetProperty("ChildContent")!.GetValue(modal));
    }

    [Fact]
    public async Task SettingsPanel_SectionChanges_PreserveDraftAndCatalogSchemaRequestCounts()
    {
        await using var fx = new SettingsTestHarness();
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(() => fx.Pipeline.OcrCatalogCalls > 0 &&
            fx.Pipeline.LlmCatalogCalls > 0 && fx.Pipeline.OcrSchemaCalls > 0);
        await fx.SetModelAsync(panel, "Provider", "llm");
        int ocrCalls = fx.Pipeline.OcrCatalogCalls;
        int llmCalls = fx.Pipeline.LlmCatalogCalls;
        int schemaCalls = fx.Pipeline.OcrSchemaCalls;
        PropertyInfo? activeSection = typeof(SettingsPanel).GetProperty("ActiveSection");
        Assert.NotNull(activeSection);

        foreach (string section in new[] { "Ocr", "Overlay", "Appearance", "System", "Translation" })
        {
            await fx.SetPanelSectionAsync(panel, Enum.Parse(activeSection!.PropertyType, section));
        }

        Assert.Equal("llm", await fx.GetModelValueAsync(panel, "Provider"));
        Assert.Equal(ocrCalls, fx.Pipeline.OcrCatalogCalls);
        Assert.Equal(llmCalls, fx.Pipeline.LlmCatalogCalls);
        Assert.Equal(schemaCalls, fx.Pipeline.OcrSchemaCalls);
    }

    [Fact]
    public async Task SettingsPanel_RuntimeSmoke_TranslationAppearanceOverlayAndSaveFailures()
    {
        await using var fx = new SettingsTestHarness();
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));

        await fx.SetModelAsync(panel, "Provider", "llm");
        await fx.SetModelAsync(panel, "Src", "en");
        await fx.SetModelAsync(panel, "Dst", "ja");
        await fx.SetFieldAsync(panel, "_llmMode", "api");
        await fx.SetFieldAsync(panel, "_llmBaseUrl", "http://127.0.0.1:11434/v1");
        await fx.SetFieldAsync(panel, "_llmApiKey", "secret");
        await fx.SetFieldAsync(panel, "_llmApiModel", "local-model");
        await fx.SetFieldAsync(panel, "_llmSystemPromptText", "system override");
        await fx.SetFieldAsync(panel, "_llmUserPromptText", "Translate: {source_text}");
        await fx.InvokePanelAsync(panel, "Save");

        AppSettings saved = fx.Settings.Load();
        Assert.Equal("llm", saved.Provider);
        Assert.Equal("en", saved.Src);
        Assert.Equal("ja", saved.Dst);
        Assert.Equal("api", saved.LlmMode);
        Assert.Equal("http://127.0.0.1:11434/v1", saved.LlmBaseUrl);
        Assert.Equal("secret", saved.LlmApiKey);
        Assert.Equal("local-model", saved.LlmApiModel);
        Assert.Equal("system override", saved.LlmSystemPrompt);
        Assert.Equal("Translate: {source_text}", saved.LlmUserPrompt);
        Assert.Equal("saved", await fx.GetFieldAsync<string?>(panel, "_statusKind"));

        fx.Settings.FailUpdates = true;
        await fx.SetFieldAsync<string?>(panel, "_statusKind", null);
        await fx.InvokePanelAsync(panel, "Save");
        Assert.Equal("saveFailed", await fx.GetFieldAsync<string?>(panel, "_statusKind"));
        Assert.Equal(saved, fx.Settings.Load());

        fx.Settings.FailUpdates = false;
        await fx.SetFieldAsync(panel, "_overlayCornerTicks", false);
        await fx.InvokePanelAsync(panel, "SaveOverlayCornerTicks");
        Assert.False(fx.Settings.Load().OverlayCornerTicks);
        Assert.False(await fx.GetFieldAsync<bool>(panel, "_overlayCornerTicksPersisted"));

        fx.Settings.FailUpdates = true;
        await fx.SetFieldAsync(panel, "_overlayCornerTicks", true);
        await fx.InvokePanelAsync(panel, "SaveOverlayCornerTicks");
        Assert.False(await fx.GetFieldAsync<bool>(panel, "_overlayCornerTicks"));
        Assert.False(fx.Settings.Load().OverlayCornerTicks);
        Assert.Contains(fx.Toasts, toast => toast.Severity == ToastSeverity.Error);

        await fx.InvokePanelAsync(panel, "SetThemeAsync", "light");
        await fx.InvokePanelAsync(panel, "SetLangAsync", "vi");
        Assert.Equal("light", await fx.GetFieldAsync<string>(panel, "_themeSetting"));
        Assert.Equal("vi", fx.Localization.Lang);
        Assert.Contains(fx.JsModule.Calls, call => call.Name == "setTheme" && Equals(call.Args[0], "light"));
        Assert.Contains(fx.JsModule.Calls, call => call.Name == "setLang" && Equals(call.Args[0], "vi"));
    }

    [Fact]
    public async Task SettingsPanel_ResultGameStyle_PersistsAndRollsBackOnFailure()
    {
        await using var fx = new SettingsTestHarness();
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));

        await fx.SetFieldAsync(panel, "_resultGameStyle", true);
        await fx.InvokePanelAsync(panel, "SaveResultGameStyle");
        Assert.True(fx.Settings.Load().ResultGameStyle);
        Assert.True(await fx.GetFieldAsync<bool>(panel, "_resultGameStylePersisted"));

        fx.Settings.FailUpdates = true;
        await fx.SetFieldAsync(panel, "_resultGameStyle", false);
        await fx.InvokePanelAsync(panel, "SaveResultGameStyle");
        Assert.True(await fx.GetFieldAsync<bool>(panel, "_resultGameStyle"));
        Assert.True(fx.Settings.Load().ResultGameStyle);
        Assert.Contains(fx.Toasts, toast => toast.Severity == ToastSeverity.Error);
    }

    [Fact]
    public void SettingsOverlayLocalization_ResultGameStyleExplainsScopeAndReplacement()
    {
        string[] keys =
        [
            "deck.settings.overlay.resultGameStyle",
            "deck.settings.overlay.resultGameStyleHint",
        ];
        foreach (string key in keys)
        {
            Assert.True(I18nStrings.Vi.TryGetValue(key, out string? vi) && !string.IsNullOrWhiteSpace(vi),
                $"Missing vi key {key}");
            Assert.True(I18nStrings.En.TryGetValue(key, out string? en) && !string.IsNullOrWhiteSpace(en),
                $"Missing en key {key}");
        }

        Assert.Contains("ổn định", I18nStrings.Vi["deck.settings.overlay.resultGameStyleHint"], StringComparison.Ordinal);
        Assert.Contains("thay thế", I18nStrings.Vi["deck.settings.overlay.resultGameStyleHint"], StringComparison.Ordinal);
        Assert.Contains("stability", I18nStrings.En["deck.settings.overlay.resultGameStyleHint"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("replaced", I18nStrings.En["deck.settings.overlay.resultGameStyleHint"], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AppearancePanel_ThemeAndLanguageCallbacks_RefreshSelectionParameters()
    {
        await using var fx = new SettingsTestHarness();
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.SetPanelSectionAsync(panel, SettingsSection.Appearance);
        AppearanceSection appearance = Assert.Single(fx.Renderer.Components.OfType<AppearanceSection>());

        await fx.InvokePanelAsync(panel, "SetThemeAsync", "light");
        await fx.Renderer.Dispatcher.InvokeAsync(() => { });
        Assert.Equal("light", appearance.ThemeSetting);

        await fx.InvokePanelAsync(panel, "SetLangAsync", "vi");
        await fx.Renderer.Dispatcher.InvokeAsync(() => { });
        Assert.Equal("vi", appearance.Language);
    }

    [Fact]
    public async Task SettingsPanel_RuntimeSmoke_OcrModelsConfigAndDeferredSaves()
    {
        await using var fx = new SettingsTestHarness();
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () =>
            await fx.GetFieldAsync<IReadOnlyList<OcrParamSpec>?>(panel, "_ocrSchema") is not null);

        fx.Pipeline.ApplyOcrPairResult = false;
        await fx.SetFieldAsync(panel, "_ocrDetPick", "PP-OCRv6_small_det");
        await fx.SetFieldAsync(panel, "_ocrRecPick", "PP-OCRv6_small_rec");
        await fx.InvokePanelAsync(panel, "SaveOcrPairAsync");
        Assert.Equal("PP-OCRv6_small_det", fx.Settings.Load().OcrDet);
        Assert.Equal("PP-OCRv6_small_rec", fx.Settings.Load().OcrRec);
        Assert.Equal(("PP-OCRv6_small_det", "PP-OCRv6_small_rec"), fx.Pipeline.LastOcrPair);

        OcrModelInfo downloaded = fx.Pipeline.OcrModels.Single(model => model.Name == "PP-OCRv6_small_det");
        await fx.InvokePanelAsync(panel, "DownloadOcrModelAsync", downloaded);
        Assert.Contains("PP-OCRv6_small_det", fx.Pipeline.DownloadedOcrModels);
        await fx.InvokePanelAsync(panel, "DeleteOcrModelAsync", downloaded);
        Assert.Contains("PP-OCRv6_small_det", fx.Setup.DeletedOcrModels);

        await fx.SetDictionaryValueAsync(panel, "_ocrText", "text_det_limit_side_len", "64");
        await fx.SetFieldAsync(panel, "_ocrFpsText", "7");
        await fx.SetFieldAsync(panel, "_captureFpsText", "13");
        await fx.SetFieldAsync(panel, "_mergeGapText", "0,8");
        await fx.SetFieldAsync(panel, "_mergeHeightText", "1.6");
        await fx.SetFieldAsync(panel, "_mergeOverlapText", "0.4");
        await fx.InvokePanelAsync(panel, "SaveOcrParamsAsync");

        Assert.Equal(64, fx.Pipeline.LastOcrConfig?["text_det_limit_side_len"]?.GetValue<int>());
        AppSettings saved = fx.Settings.Load();
        Assert.Equal(64, saved.OcrEngine?["text_det_limit_side_len"]?.GetValue<int>());
        Assert.Equal(7, saved.OcrFps);
        Assert.Equal(13, saved.CaptureFps);
        Assert.Equal(0.8, saved.OcrMergeGap);
        Assert.Equal(1.6, saved.OcrMergeHeight);
        Assert.Equal(0.4, saved.OcrMergeOverlap);
        Assert.Equal(fx.Localization["deck.ocr.params.deferred"],
            await fx.GetFieldAsync<string>(panel, "_ocrStatusText"));
    }

    [Fact]
    public async Task SettingsPanel_HookAllowlist_ListsWithoutCoreSchemaThenRevokes()
    {
        await using var fx = new SettingsTestHarness();
        fx.HookConsent.Entries.Add(HookEntry());
        fx.Pipeline.OcrSchemaError = new InvalidOperationException("schema unavailable");
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.SetPanelSectionAsync(panel, SettingsSection.Ocr);
        await fx.WaitUntilAsync(() => fx.HookConsent.ListCalls > 0 && fx.Pipeline.OcrSchemaCalls > 0);

        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(panel);
        SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("id"), "settings-capture-hook-allowlist"));
        string text = string.Join('\n', frames
            .Where(frame => frame.FrameType == RenderTreeFrameType.Text)
            .Select(frame => frame.TextContent));
        Assert.Contains(HookGamePath, text, StringComparison.Ordinal);
        Assert.Contains("2026", text, StringComparison.Ordinal);
        SettingsElementFrame revoke = SettingsModalContract.FindElement(frames,
            attributes => Equals(attributes.GetValueOrDefault("data-hook-revoke"), HookGamePath));

        await fx.Renderer.Dispatcher.InvokeAsync(() => SettingsModalContract.InvokeHandlerAsync(
            revoke.Attributes["onclick"], new MouseEventArgs()));

        Assert.Equal(HookGamePath, Assert.Single(fx.HookConsent.RevokedPaths));
        Assert.Empty(fx.HookConsent.Entries);
        Assert.Equal(0, fx.HookConsent.GrantCalls);
        Assert.True(fx.HookConsent.ListCalls >= 2, "Revoke must refresh the durable enabled list.");
    }

    [Fact]
    public async Task SettingsPanel_HookRevoke_KeepsSecondAttemptBlockedUntilReloadRenders()
    {
        await using var fx = new SettingsTestHarness();
        fx.HookConsent.Entries.Add(HookEntry());
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.SetPanelSectionAsync(panel, SettingsSection.Ocr);
        await fx.WaitUntilAsync(() => fx.HookConsent.ListCalls == 1);
        SettingsElementFrame revoke = SettingsModalContract.FindElement(
            SettingsModalContract.RenderFrames(panel),
            attributes => Equals(attributes.GetValueOrDefault("data-hook-revoke"), HookGamePath));
        fx.HookConsent.HoldListCall = 2;

        Task firstRevoke = fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokeHandlerAsync(revoke.Attributes["onclick"], new MouseEventArgs()));
        try
        {
            await fx.HookConsent.ReloadStarted.Task.WaitAsync(
                TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.False(firstRevoke.IsCompleted);
            await fx.Renderer.Dispatcher.InvokeAsync(() =>
                SettingsModalContract.InvokePrivate(panel, "StateHasChanged"));
            SettingsElementFrame staleAction = SettingsModalContract.FindElement(
                SettingsModalContract.RenderFrames(panel),
                attributes => Equals(attributes.GetValueOrDefault("data-hook-revoke"), HookGamePath));
            await fx.Renderer.Dispatcher.InvokeAsync(() => SettingsModalContract.InvokeHandlerAsync(
                staleAction.Attributes["onclick"], new MouseEventArgs()));

            Assert.Equal(HookGamePath, Assert.Single(fx.HookConsent.RevokedPaths));
            Assert.Equal(2, fx.HookConsent.ListCalls);
            Assert.Single(fx.Toasts);
            Assert.False(firstRevoke.IsCompleted);
            Assert.Equal(true, staleAction.Attributes.GetValueOrDefault("disabled"));
        }
        finally
        {
            fx.HookConsent.ReloadRelease.TrySetResult();
        }

        await firstRevoke.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(await fx.GetFieldAsync<bool>(panel, "_hookRevokeBusy"));
        Assert.Empty(await fx.GetFieldAsync<IReadOnlyList<HookAllowlistInfo>>(panel, "_hookAllowlist"));
        Assert.Empty(SettingsModalContract.FindElements(SettingsModalContract.RenderFrames(panel),
            attributes => Equals(attributes.GetValueOrDefault("data-hook-revoke"), HookGamePath)));
        Assert.Single(fx.Toasts);
    }

    [Fact]
    public async Task SettingsPanel_ActiveHookRevoke_SurfacesCleanupErrorWithoutReenablingConsent()
    {
        await using var fx = new SettingsTestHarness();
        fx.HookConsent.Entries.Add(HookEntry());
        fx.HookConsent.Pipeline = fx.Pipeline;
        fx.HookConsent.StopActiveOnRevoke = true;
        fx.HookConsent.RevokeError = new InvalidOperationException("core unavailable");
        await fx.Pipeline.StartAsync(
            new SourceSelection(true, 0, "0x10", UseHook: true, ProcessId: 42),
            TestContext.Current.CancellationToken);
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.SetPanelSectionAsync(panel, SettingsSection.Ocr);
        await fx.WaitUntilAsync(() => fx.HookConsent.ListCalls > 0);
        SettingsElementFrame revoke = SettingsModalContract.FindElement(
            SettingsModalContract.RenderFrames(panel),
            attributes => Equals(attributes.GetValueOrDefault("data-hook-revoke"), HookGamePath));

        await fx.Renderer.Dispatcher.InvokeAsync(() => SettingsModalContract.InvokeHandlerAsync(
            revoke.Attributes["onclick"], new MouseEventArgs()));

        Assert.False(fx.Pipeline.IsRunning);
        Assert.Empty(fx.HookConsent.Entries);
        Assert.Equal(HookGamePath, Assert.Single(fx.HookConsent.RevokedPaths));
        Assert.Equal(0, fx.HookConsent.GrantCalls);
        Assert.Contains(fx.Toasts, toast => toast.Severity == ToastSeverity.Error &&
            toast.Message.Contains("core unavailable", StringComparison.Ordinal));
        string text = string.Join('\n', SettingsModalContract.RenderFrames(panel)
            .Where(frame => frame.FrameType == RenderTreeFrameType.Text)
            .Select(frame => frame.TextContent));
        Assert.Contains("core unavailable", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsHookConsentLocalization_HasViAndEnListRevokeAndCleanupText()
    {
        string[] keys =
        [
            "settings.hook.title", "settings.hook.loading", "settings.hook.empty",
            "settings.hook.loadFailed", "settings.hook.consentedAt", "settings.hook.revoke",
            "settings.hook.revokeFor", "settings.hook.revoked", "settings.hook.revokeFailed",
        ];
        foreach (string key in keys)
        {
            Assert.True(I18nStrings.Vi.TryGetValue(key, out string? vi) && !string.IsNullOrWhiteSpace(vi),
                $"Missing vi key {key}");
            Assert.True(I18nStrings.En.TryGetValue(key, out string? en) && !string.IsNullOrWhiteSpace(en),
                $"Missing en key {key}");
        }
        Assert.Equal("Revoke", I18nStrings.En["settings.hook.revoke"]);
        Assert.Equal("Thu hồi", I18nStrings.Vi["settings.hook.revoke"]);
        Assert.Contains("{0}", I18nStrings.En["settings.hook.consentedAt"], StringComparison.Ordinal);
        Assert.Contains("{0}", I18nStrings.En["settings.hook.revokeFailed"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsPanel_RuntimeSmoke_LlmModelsRuntimeUpdateAndWizardRerun()
    {
        await using var fx = new SettingsTestHarness();
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () =>
            await fx.GetFieldAsync<IReadOnlyList<LlmModelInfo>?>(panel, "_llmModels") is not null);

        LlmModelInfo other = fx.Pipeline.LlmModels.Single(model => model.Name == "llm-other");
        await fx.InvokePanelAsync(panel, "DownloadLlmModelAsync", other);
        await fx.InvokePanelAsync(panel, "UseLlmModelAsync", other);
        Assert.Contains("llm-other", fx.Pipeline.DownloadedLlmModels);
        Assert.Equal("llm-other", fx.Pipeline.ActiveLlmModel);
        Assert.Equal("llm-other", fx.Settings.Load().LlmActiveModel);

        LlmModelInfo deleted = fx.Pipeline.LlmModels.Single(model => model.Name == "llm-delete");
        await fx.InvokePanelAsync(panel, "DeleteLlmModelAsync", deleted);
        Assert.Contains("llm-delete", fx.Setup.DeletedLlmModels);

        await fx.InvokePanelAsync(panel, "CheckLlmRuntimeAsync");
        Assert.Equal("cuda", fx.Pipeline.LastRuntimeCheckFlavor);
        await fx.InvokePanelAsync(panel, "DownloadLlmRuntimeAsync");
        Assert.Equal("cuda", fx.Pipeline.LastRuntimeDownloadFlavor);
        Assert.Equal(2, fx.Pipeline.RuntimeCheckCalls);

        await fx.InvokePanelAsync(panel, "CheckAsync");
        await fx.InvokePanelAsync(panel, "UpdateNow");
        Assert.Equal(1, fx.Updates.CheckCalls);
        Assert.Equal(1, fx.Updates.StartCalls);

        await fx.InvokePanelAsync(panel, "RerunSetup");
        await fx.WaitUntilAsync(() => fx.Setup.ForcedStarts.Contains(true));
    }

    [Fact]
    public async Task AppearanceSection_RendersEveryControlWithCompatibilityDefaultsAndCompleteLocalization()
    {
        Type section = SettingsModalContract.RequireUiType("ReTran_App.Components.Shared.AppearanceSection");
        Assert.Equal(typeof(UiAssembly).Assembly, section.Assembly);
        string[] keys =
        [
            "settings.appearance.glass", "settings.appearance.off", "settings.appearance.transparent",
            "settings.appearance.frosted", "settings.appearance.strength", "settings.appearance.wallpaper",
            "settings.appearance.choose", "settings.appearance.remove", "settings.appearance.fit",
            "settings.appearance.fit.fill", "settings.appearance.fit.fit", "settings.appearance.fit.stretch",
            "settings.appearance.opacity", "settings.appearance.blur", "settings.appearance.fade",
            "settings.appearance.preset", "settings.appearance.preview", "settings.appearance.previewText",
            "settings.appearance.saveFailed", "settings.appearance.importFailed",
            "settings.appearance.wallpaperUnavailable", "settings.appearance.hint",
        ];
        foreach (string key in keys)
        {
            Assert.True(I18nStrings.Vi.TryGetValue(key, out string? vi) && !string.IsNullOrWhiteSpace(vi), $"Missing vi key {key}");
            Assert.True(I18nStrings.En.TryGetValue(key, out string? en) && !string.IsNullOrWhiteSpace(en), $"Missing en key {key}");
        }

        await using var fx = new SettingsTestHarness();
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.SetPanelSectionAsync(panel, SettingsSection.Appearance);
        RenderTreeFrame[] frames = SettingsModalContract.RenderFrames(panel);
        Assert.Contains(frames, frame => frame.FrameType == RenderTreeFrameType.Component && frame.ComponentType == section);
        IComponent appearance = SettingsModalContract.CreateComponent(section);
        SettingsModalContract.TrySetInjected(appearance, fx.Localization);
        frames = SettingsModalContract.RenderFrames(appearance);
        string[] controlIds =
        [
            "appearance-theme-light", "appearance-theme-dark", "appearance-theme-system",
            "appearance-lang-vi", "appearance-lang-en", "appearance-glass-off",
            "appearance-glass-transparent", "appearance-glass-frosted", "appearance-glass-strength",
            "appearance-wallpaper-remove", "appearance-wallpaper-fit",
            "appearance-wallpaper-opacity", "appearance-wallpaper-blur", "appearance-wallpaper-fade",
            "appearance-preset", "appearance-result-preview",
        ];
        foreach (string id in controlIds)
        {
            Assert.True(SettingsModalContract.FindElements(frames,
                attributes => Equals(attributes.GetValueOrDefault("id"), id)).Count > 0, $"Missing control {id}");
        }
        SettingsComponentFrame picker = SettingsModalContract.FindComponent(frames, typeof(InputFile).FullName!);
        Assert.Equal("appearance-wallpaper-input", picker.Attributes.GetValueOrDefault("id"));

        AppSettings draft = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");
        Assert.Equal("off", draft.AppearanceGlass);
        Assert.Equal(60, draft.AppearanceGlassStrength);
        Assert.Null(draft.WallpaperAssetId);
        Assert.Equal("fill", draft.WallpaperFit);
        Assert.Equal(25, draft.WallpaperOpacity);
        Assert.Equal(8, draft.WallpaperBlur);
        Assert.True(draft.WallpaperFade);
    }

    [Fact]
    public async Task AppearancePanel_SliderPreviewIsImmediateAndPersistenceIsDebounced()
    {
        await using var fx = new SettingsTestHarness();
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        AppSettings draft = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");
        await fx.InvokePanelAsync(panel, "CommitAppearanceAsync", draft with { AppearanceGlass = "frosted" });
        Assert.Equal(1, fx.Settings.Load().AppearanceRevision);
        int persistedWrites = fx.Settings.UpdateCalls;
        fx.JsModule.Calls.Clear();

        foreach (int strength in new[] { 61, 62, 63 })
        {
            draft = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");
            await fx.InvokePanelAsync(panel, "PreviewAppearanceAsync", draft with { AppearanceGlassStrength = strength });
        }

        Assert.Equal(persistedWrites, fx.Settings.UpdateCalls);
        Assert.Equal(3, fx.JsModule.Calls.Count(call => call.Name == "applyAppearance"));
        Assert.Equal(63, (await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft")).AppearanceGlassStrength);
        await fx.WaitUntilAsync(() => fx.Settings.UpdateCalls == persistedWrites + 1);
        AppSettings saved = fx.Settings.Load();
        Assert.Equal(63, saved.AppearanceGlassStrength);
        Assert.Equal(2, saved.AppearanceRevision);

        draft = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");
        await fx.InvokePanelAsync(panel, "CommitAppearanceAsync", draft with
        {
            AppearanceGlass = "frosted",
            AppearanceGlassStrength = 60,
            WallpaperOpacity = 25,
            WallpaperBlur = 8,
            WallpaperFade = true,
        });
        saved = fx.Settings.Load();
        Assert.Equal("frosted", saved.AppearanceGlass);
        Assert.Equal(60, saved.AppearanceGlassStrength);
        Assert.Equal(25, saved.WallpaperOpacity);
        Assert.Equal(8, saved.WallpaperBlur);
        Assert.True(saved.WallpaperFade);
        Assert.Equal(3, saved.AppearanceRevision);
        Assert.DoesNotContain(fx.JsModule.Calls, call => call.Name == "setTheme");
    }

    [Fact]
    public async Task AppearancePanel_SettingsFailureRestoresPersistedControlsAndPreview()
    {
        await using var fx = new SettingsTestHarness();
        fx.Settings.Update(current => current with
        {
            AppearanceGlass = "transparent",
            AppearanceGlassStrength = 47,
            AppearanceRevision = 4,
        });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        fx.Settings.FailUpdates = true;

        AppSettings requested = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");
        await fx.InvokePanelAsync(panel, "CommitAppearanceAsync", requested with { AppearanceGlass = "frosted" });

        AppSettings draft = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");
        Assert.Equal("transparent", draft.AppearanceGlass);
        Assert.Equal(47, draft.AppearanceGlassStrength);
        Assert.Equal(4, fx.Settings.Load().AppearanceRevision);
        Assert.Equal("transparent", ReadAppearanceState(fx.JsModule.Calls.Last(call => call.Name == "applyAppearance")).GetProperty("glass").GetString());
        Assert.Contains(fx.Toasts, toast => toast.Severity == ToastSeverity.Error);

        await fx.InvokePanelAsync(panel, "PreviewAppearanceAsync", draft with { AppearanceGlassStrength = 88 });
        await fx.WaitUntilAsync(async () =>
            (await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft")).AppearanceGlassStrength == 47);
        Assert.Equal(47, fx.Settings.Load().AppearanceGlassStrength);
        Assert.Equal(47, ReadAppearanceState(fx.JsModule.Calls.Last(call => call.Name == "applyAppearance")).GetProperty("strength").GetInt32());
    }

    [Fact]
    public async Task AppearancePanel_ImportSettingsFailureDeletesOnlyTheNewAssetAndRestoresTheOldOne()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset, AppearanceRevision = 7 });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        fx.Settings.FailUpdates = true;

        await fx.InvokePanelAsync(panel, "ImportWallpaperAsync", new FakeBrowserFile("replacement.png"));

        string newAsset = Assert.IsType<string>(fx.Wallpaper.LastImportedId);
        Assert.Contains(newAsset, fx.Wallpaper.DeletedAssets);
        Assert.DoesNotContain(oldAsset, fx.Wallpaper.DeletedAssets);
        Assert.Equal(oldAsset, fx.Settings.Load().WallpaperAssetId);
        Assert.Equal(oldAsset, (await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft")).WallpaperAssetId);
        Assert.Equal(oldAsset, fx.Wallpaper.OpenedAssets.Last().AssetId);
        Assert.Contains(fx.Toasts, toast => toast.Severity == ToastSeverity.Error);
    }

    [Fact]
    public async Task AppearancePanel_ImportFailureLeavesOldAssetSettingsAndPreviewUntouched()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset, AppearanceRevision = 7 });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        int writes = fx.Settings.UpdateCalls;
        int previews = fx.JsModule.Calls.Count(call => call.Name == "applyAppearance");
        fx.Wallpaper.FailImport = true;

        await fx.InvokePanelAsync(panel, "ImportWallpaperAsync", new FakeBrowserFile("broken.png"));

        Assert.Equal(writes, fx.Settings.UpdateCalls);
        Assert.Equal(previews, fx.JsModule.Calls.Count(call => call.Name == "applyAppearance"));
        Assert.Equal(oldAsset, fx.Settings.Load().WallpaperAssetId);
        Assert.Equal(oldAsset, (await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft")).WallpaperAssetId);
        Assert.Empty(fx.Wallpaper.DeletedAssets);
    }

    [Fact]
    public async Task AppearancePanel_ReplaceAndRemoveDeleteSourcesOnlyAfterSuccessfulSettingsUpdates()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Wallpaper.CurrentSettings = () => fx.Settings.Load();
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));

        await fx.InvokePanelAsync(panel, "ImportWallpaperAsync", new FakeBrowserFile("replacement.jpg"));
        string newAsset = Assert.IsType<string>(fx.Wallpaper.LastImportedId);
        Assert.Equal(newAsset, fx.Settings.Load().WallpaperAssetId);
        Assert.Contains(oldAsset, fx.Wallpaper.DeletedAssets);
        Assert.Equal(newAsset, fx.Wallpaper.SettingsAssetAtDeletion[oldAsset]);

        fx.Settings.FailUpdates = true;
        await fx.InvokePanelAsync(panel, "RemoveWallpaperAsync");
        Assert.Equal(newAsset, fx.Settings.Load().WallpaperAssetId);
        Assert.DoesNotContain(newAsset, fx.Wallpaper.DeletedAssets);

        fx.Settings.FailUpdates = false;
        await fx.InvokePanelAsync(panel, "RemoveWallpaperAsync");
        Assert.Null(fx.Settings.Load().WallpaperAssetId);
        Assert.Contains(newAsset, fx.Wallpaper.DeletedAssets);
        Assert.Null(fx.Wallpaper.SettingsAssetAtDeletion[newAsset]);
        Assert.Null((await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft")).WallpaperAssetId);
        Assert.Equal("clearWallpaper", fx.JsModule.Calls.Last(call => call.Name is "clearWallpaper" or "setWallpaper").Name);
    }

    [Fact]
    public async Task AppearancePanel_RemoveDeleteFailureRestoresOldSettingsPreviewAndSource()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with
        {
            WallpaperAssetId = oldAsset,
            AppearanceGlassStrength = 47,
            AppearanceRevision = 5,
        });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        fx.Wallpaper.FailDelete = true;

        await fx.InvokePanelAsync(panel, "RemoveWallpaperAsync");

        Assert.Equal(oldAsset, fx.Settings.Load().WallpaperAssetId);
        Assert.Equal(47, fx.Settings.Load().AppearanceGlassStrength);
        Assert.Equal(7, fx.Settings.Load().AppearanceRevision);
        Assert.Equal(oldAsset, (await fx.GetFieldAsync<AppSettings>(panel, "_appearancePersisted")).WallpaperAssetId);
        Assert.Equal(oldAsset, (await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft")).WallpaperAssetId);
        Assert.Equal(oldAsset, Assert.Single(fx.Wallpaper.DeleteAttempts));
        Assert.Empty(fx.Wallpaper.DeletedAssets);
        Assert.True(fx.Wallpaper.HasAsset(oldAsset));
        Assert.Equal(oldAsset, fx.Wallpaper.OpenedAssets.Last().AssetId);
        Assert.Equal("setWallpaper", fx.JsModule.Calls.Last(call => call.Name is "clearWallpaper" or "setWallpaper").Name);
        Assert.Contains(fx.Toasts, toast => toast.Message.Contains("delete failure", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppearancePanel_RemoveDeleteAndRollbackFailuresPreserveCurrentStateAndReportBothErrors()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        fx.Wallpaper.FailDelete = true;
        fx.Settings.FailUpdatesFromCall = 3;

        await fx.InvokePanelAsync(panel, "RemoveWallpaperAsync");

        Assert.Null(fx.Settings.Load().WallpaperAssetId);
        Assert.Null((await fx.GetFieldAsync<AppSettings>(panel, "_appearancePersisted")).WallpaperAssetId);
        Assert.Null((await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft")).WallpaperAssetId);
        Assert.True(fx.Wallpaper.HasAsset(oldAsset));
        Assert.Equal(oldAsset, Assert.Single(fx.Wallpaper.DeleteAttempts));
        Assert.Equal("clearWallpaper", fx.JsModule.Calls.Last(call => call.Name is "clearWallpaper" or "setWallpaper").Name);
        Assert.Contains(fx.Toasts, toast =>
            toast.Message.Contains("delete failure", StringComparison.Ordinal) &&
            toast.Message.Contains("call 3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppearancePanel_ReplaceDeleteFailureRestoresOldAssetAndCleansNewAssetOnce()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset, AppearanceRevision = 2 });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        fx.Wallpaper.FailDeleteAssetId = oldAsset;

        await fx.InvokePanelAsync(panel, "ImportWallpaperAsync", new FakeBrowserFile("replacement.png"));

        string newAsset = Assert.IsType<string>(fx.Wallpaper.LastImportedId);
        Assert.Equal(oldAsset, fx.Settings.Load().WallpaperAssetId);
        Assert.Equal(4, fx.Settings.Load().AppearanceRevision);
        Assert.Equal(oldAsset, (await fx.GetFieldAsync<AppSettings>(panel, "_appearancePersisted")).WallpaperAssetId);
        Assert.Equal(oldAsset, (await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft")).WallpaperAssetId);
        Assert.True(fx.Wallpaper.HasAsset(oldAsset));
        Assert.False(fx.Wallpaper.HasAsset(newAsset));
        Assert.Equal(newAsset, Assert.Single(fx.Wallpaper.DeletedAssets));
        Assert.Contains(fx.Wallpaper.DeleteAttempts, id => id == oldAsset);
        Assert.Equal(oldAsset, fx.Wallpaper.OpenedAssets.Last().AssetId);
    }

    [Fact]
    public async Task AppearancePanel_ImportRevisionOverflowCleansNewAssetOnceAndKeepsOldAsset()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with
        {
            WallpaperAssetId = oldAsset,
            AppearanceRevision = int.MaxValue,
        });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        int writes = fx.Settings.UpdateCalls;

        await fx.InvokePanelAsync(panel, "ImportWallpaperAsync", new FakeBrowserFile("replacement.png"));

        string newAsset = Assert.IsType<string>(fx.Wallpaper.LastImportedId);
        Assert.Equal(writes, fx.Settings.UpdateCalls);
        Assert.Equal(newAsset, Assert.Single(fx.Wallpaper.DeletedAssets));
        Assert.DoesNotContain(oldAsset, fx.Wallpaper.DeleteAttempts);
        Assert.True(fx.Wallpaper.HasAsset(oldAsset));
        Assert.Equal(oldAsset, fx.Settings.Load().WallpaperAssetId);
        Assert.Equal(int.MaxValue, fx.Settings.Load().AppearanceRevision);
        Assert.Equal(oldAsset, (await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft")).WallpaperAssetId);
    }

    [Fact]
    public async Task AppearancePanel_ImportVersionMismatchCleansNewAssetOnceAndKeepsOldAsset()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset, AppearanceRevision = 7 });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        fx.Wallpaper.OpenReadHook = () =>
        {
            typeof(SettingsPanel)
                .GetField("_appearanceChangeVersion", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(panel, 999);
            return Task.CompletedTask;
        };
        int writes = fx.Settings.UpdateCalls;

        await fx.InvokePanelAsync(panel, "ImportWallpaperAsync", new FakeBrowserFile("replacement.png"));

        string newAsset = Assert.IsType<string>(fx.Wallpaper.LastImportedId);
        Assert.Equal(writes, fx.Settings.UpdateCalls);
        Assert.Equal(newAsset, Assert.Single(fx.Wallpaper.DeletedAssets));
        Assert.DoesNotContain(oldAsset, fx.Wallpaper.DeleteAttempts);
        Assert.True(fx.Wallpaper.HasAsset(oldAsset));
        Assert.Equal(oldAsset, fx.Settings.Load().WallpaperAssetId);
    }

    [Fact]
    public async Task AppearancePanel_DisposeAfterImportCleansNewAssetOnceAndRestoresOldPreview()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset, AppearanceRevision = 7 });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        fx.Wallpaper.OpenReadHook = async () => await panel.DisposeAsync();
        int writes = fx.Settings.UpdateCalls;

        await fx.InvokePanelAsync(panel, "ImportWallpaperAsync", new FakeBrowserFile("replacement.png"));

        string newAsset = Assert.IsType<string>(fx.Wallpaper.LastImportedId);
        Assert.Equal(writes, fx.Settings.UpdateCalls);
        Assert.Equal(newAsset, Assert.Single(fx.Wallpaper.DeletedAssets));
        Assert.DoesNotContain(oldAsset, fx.Wallpaper.DeleteAttempts);
        Assert.True(fx.Wallpaper.HasAsset(oldAsset));
        Assert.Equal(oldAsset, fx.Settings.Load().WallpaperAssetId);
        Assert.Equal(oldAsset, (await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft")).WallpaperAssetId);
        Assert.Equal(oldAsset, fx.Wallpaper.OpenedAssets.Last().AssetId);
    }

    [Fact]
    public async Task AppearancePanel_DisposeDuringWallpaperPreviewPersistsAndRestoresTheFinalStream()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        fx.Wallpaper.OpenReadHook = async () => await panel.DisposeAsync();
        AppSettings draft = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");

        await fx.InvokePanelAsync(panel, "PreviewAppearanceAsync", draft with { WallpaperBlur = 12 });

        Assert.Equal(12, fx.Settings.Load().WallpaperBlur);
        Assert.Equal(12, fx.Wallpaper.OpenedAssets.Last().Blur);
        Assert.Equal(1, fx.JsModule.Calls.Last(call => call.Name == "setWallpaper").Args[1]);
        Assert.Equal(2, fx.Settings.UpdateCalls);
    }

    [Fact]
    public async Task AppearancePanel_DisposeDuringDebounceFlushesExactlyOnceAndReopensPersistedState()
    {
        await using var fx = new SettingsTestHarness();
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        AppSettings draft = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");
        int writes = fx.Settings.UpdateCalls;
        await fx.InvokePanelAsync(panel, "PreviewAppearanceAsync", draft with { AppearanceGlassStrength = 87 });
        Assert.Equal(writes, fx.Settings.UpdateCalls);

        await fx.Renderer.DisposeAsync();

        Assert.Equal(writes + 1, fx.Settings.UpdateCalls);
        Assert.Equal(87, fx.Settings.Load().AppearanceGlassStrength);
        Assert.Equal(87, ReadAppearanceState(fx.JsModule.Calls.Last(call => call.Name == "applyAppearance"))
            .GetProperty("strength").GetInt32());
        await Task.Delay(450, TestContext.Current.CancellationToken);
        Assert.Equal(writes + 1, fx.Settings.UpdateCalls);

        fx.RecreateRenderer();
        SettingsPanel reopened = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(reopened, "_appearanceLoaded"));
        Assert.Equal(87, (await fx.GetFieldAsync<AppSettings>(reopened, "_appearanceDraft")).AppearanceGlassStrength);
        Assert.Equal(87, fx.Settings.Load().AppearanceGlassStrength);
        Assert.Equal(writes + 1, fx.Settings.UpdateCalls);
    }

    [Fact]
    public async Task AppearanceShell_ModalCloseAwaitsPendingFlushBeforePanelDisposal()
    {
        await using var fx = new SettingsTestHarness();
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        MainLayout layout = CreateLayout(fx);
        OpenSettingsSection(layout, "Appearance");
        FieldInfo? panelReference = typeof(MainLayout).GetField(
            "_settingsPanel", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(panelReference);
        panelReference!.SetValue(layout, panel);
        AppSettings draft = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");
        int writes = fx.Settings.UpdateCalls;
        await fx.InvokePanelAsync(panel, "PreviewAppearanceAsync", draft with { AppearanceGlassStrength = 89 });
        Assert.Equal(writes, fx.Settings.UpdateCalls);

        await SettingsModalContract.InvokeMethodAsync(layout, "CloseSettingsAsync");
        await panel.DisposeAsync();

        Assert.False(SettingsModalContract.GetPrivateField<bool>(layout, "_settingsOpen"));
        Assert.Equal(89, fx.Settings.Load().AppearanceGlassStrength);
        Assert.Equal(writes + 1, fx.Settings.UpdateCalls);
        Assert.Equal(89, ReadAppearanceState(fx.JsModule.Calls.Last(call => call.Name == "applyAppearance"))
            .GetProperty("strength").GetInt32());
    }

    [Fact]
    public async Task AppearanceShell_ModalCloseDuringWallpaperPreviewRestoresThePersistedStream()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        MainLayout layout = CreateLayout(fx);
        OpenSettingsSection(layout, "Appearance");
        typeof(MainLayout).GetField("_settingsPanel", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(layout, panel);
        AppSettings draft = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");
        bool closing = false;
        fx.Wallpaper.OpenReadHook = async () =>
        {
            if (closing) return;
            closing = true;
            await SettingsModalContract.InvokeMethodAsync(layout, "CloseSettingsAsync");
            await panel.DisposeAsync();
        };

        await fx.InvokePanelAsync(panel, "PreviewAppearanceAsync", draft with { WallpaperBlur = 12 });

        Assert.False(SettingsModalContract.GetPrivateField<bool>(layout, "_settingsOpen"));
        Assert.Equal(12, fx.Settings.Load().WallpaperBlur);
        Assert.Equal(12, fx.Wallpaper.OpenedAssets.Last().Blur);
        Assert.Equal(1, fx.JsModule.Calls.Last(call => call.Name == "setWallpaper").Args[1]);
        Assert.Equal(2, fx.Settings.UpdateCalls);
    }

    [Fact]
    public async Task AppearancePanel_OldOwnerOpenReadCompletingAfterReopenCannotOverwriteNewWallpaper()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        const string newAsset = "fedcba9876543210fedcba9876543210";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Wallpaper.Seed(newAsset, [4, 5, 6]);
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset, AppearanceRevision = 7 });
        SettingsPanel oldPanel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(oldPanel, "_appearanceLoaded"));
        fx.Wallpaper.DeferredOpenAssetId = oldAsset;

        Task oldDisposal = oldPanel.DisposeAsync().AsTask();
        await fx.Wallpaper.OpenReadStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        fx.Settings.Update(current => current with { WallpaperAssetId = newAsset, AppearanceRevision = 8 });
        SettingsPanel newPanel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(newPanel, "_appearanceLoaded"));
        Assert.Equal(8, fx.JsModule.Calls.Last(call => call.Name == "setWallpaper").Args[1]);

        fx.Wallpaper.OpenReadRelease.TrySetResult();
        await oldDisposal;

        Assert.Equal(8, fx.JsModule.Calls.Last(call => call.Name == "setWallpaper").Args[1]);
        Assert.Equal(newAsset, fx.Settings.Load().WallpaperAssetId);
    }

    [Fact]
    public async Task AppearancePanel_OldOwnerClearCompletingAfterReopenCannotClearNewWallpaper()
    {
        const string newAsset = "fedcba9876543210fedcba9876543210";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(newAsset, [4, 5, 6]);
        SettingsPanel oldPanel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(oldPanel, "_appearanceLoaded"));
        var clearStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clearRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.JsModule.BeforeCall = async identifier =>
        {
            if (!string.Equals(identifier, "clearWallpaper", StringComparison.Ordinal)) return;
            clearStarted.TrySetResult();
            await clearRelease.Task;
        };
        fx.JsModule.HonorAppearanceOwner = true;

        Task oldDisposal = oldPanel.DisposeAsync().AsTask();
        await clearStarted.Task.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        fx.Settings.Update(current => current with { WallpaperAssetId = newAsset, AppearanceRevision = 8 });
        SettingsPanel newPanel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(newPanel, "_appearanceLoaded"));
        Assert.Equal(8, fx.JsModule.Calls.Last(call => call.Name == "setWallpaper").Args[1]);

        clearRelease.TrySetResult();
        await oldDisposal;

        Assert.Equal(8, fx.JsModule.Calls.Last(call => call.Name == "setWallpaper").Args[1]);
        Assert.NotEqual("clearWallpaper", fx.JsModule.Calls.Last(call =>
            call.Name is "clearWallpaper" or "setWallpaper").Name);
        Assert.Equal(newAsset, fx.Settings.Load().WallpaperAssetId);
    }

    [Fact]
    public async Task AppearanceShell_ReloadKeepsActivePanelOwnershipForLaterPreviewAndImport()
    {
        const string oldAsset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(oldAsset, [1, 2, 3]);
        fx.Settings.Update(current => current with { WallpaperAssetId = oldAsset, AppearanceRevision = 7 });
        SettingsPanel panel = await fx.RenderPanelAsync();
        await fx.WaitUntilAsync(async () => await fx.GetFieldAsync<bool>(panel, "_appearanceLoaded"));
        MainLayout layout = CreateLayout(fx);
        OpenSettingsSection(layout, "Appearance");
        typeof(MainLayout).GetField("_settingsPanel", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(layout, panel);

        await SettingsModalContract.InvokeMethodAsync(layout, "ReloadAppearanceAsync");
        AppSettings draft = await fx.GetFieldAsync<AppSettings>(panel, "_appearanceDraft");
        await fx.InvokePanelAsync(panel, "PreviewAppearanceAsync", draft with { AppearanceGlassStrength = 88 });
        await fx.WaitUntilAsync(() => fx.Settings.Load().AppearanceGlassStrength == 88);
        Assert.Equal(88, ReadAppearanceState(fx.JsModule.Calls.Last(call => call.Name == "applyAppearance"))
            .GetProperty("strength").GetInt32());

        await fx.InvokePanelAsync(panel, "ImportWallpaperAsync", new FakeBrowserFile("replacement.png"));
        string newAsset = Assert.IsType<string>(fx.Wallpaper.LastImportedId);
        Assert.Equal(newAsset, fx.Settings.Load().WallpaperAssetId);
        Assert.Equal(9, fx.Settings.Load().AppearanceRevision);
        Assert.Equal(9, fx.JsModule.Calls.Last(call => call.Name == "setWallpaper").Args[1]);
        Assert.Equal(newAsset, fx.Wallpaper.OpenedAssets.Last().AssetId);
    }

    [Fact]
    public async Task AppearanceShell_ReloadStreamsPersistedWallpaperWithoutWritingTheme()
    {
        const string asset = "0123456789abcdef0123456789abcdef";
        await using var fx = new SettingsTestHarness();
        fx.Wallpaper.Seed(asset, [4, 5, 6]);
        fx.Settings.Update(current => current with
        {
            AppearanceGlass = "frosted",
            AppearanceGlassStrength = 72,
            WallpaperAssetId = asset,
            WallpaperFit = "stretch",
            WallpaperOpacity = 31,
            WallpaperBlur = 12,
            WallpaperFade = false,
            AppearanceRevision = 9,
        });
        MainLayout layout = CreateLayout(fx);

        await SettingsModalContract.InvokeMethodAsync(layout, "ReloadAppearanceAsync");

        JsonElement state = ReadAppearanceState(fx.JsModule.Calls.Last(call => call.Name == "applyAppearance"));
        Assert.Equal("frosted", state.GetProperty("glass").GetString());
        Assert.Equal(72, state.GetProperty("strength").GetInt32());
        Assert.Equal("stretch", state.GetProperty("fit").GetString());
        Assert.Equal(31, state.GetProperty("opacity").GetInt32());
        Assert.False(state.GetProperty("fade").GetBoolean());
        Assert.Equal((asset, 12), fx.Wallpaper.OpenedAssets.Last());
        Assert.Equal(9, fx.JsModule.Calls.Last(call => call.Name == "setWallpaper").Args[1]);
        Assert.DoesNotContain(fx.JsModule.Calls, call => call.Name is "setTheme" or "initTheme");
    }

    private static JsonElement ReadAppearanceState(JsCall call)
    {
        Assert.Equal("applyAppearance", call.Name);
        return JsonSerializer.SerializeToElement(call.Args[0]);
    }

    private static bool ContainsText(RenderTreeFrame[] frames, string expected) =>
        frames.Any(frame => frame.FrameType == RenderTreeFrameType.Text &&
                           string.Equals(frame.TextContent?.ToString(), expected, StringComparison.Ordinal));

    private static int RequireSingleMarkup(string html, string markup, string componentName)
    {
        int index = html.IndexOf(markup, StringComparison.Ordinal);
        Assert.True(index >= 0, $"Actual {componentName} markup was not rendered: {markup}");
        Assert.Equal(index, html.LastIndexOf(markup, StringComparison.Ordinal));
        return index;
    }

    private static int RequireRootAppCloseIndex(string html)
    {
        int appOpenIndex = html.IndexOf("class=\"rt-app", StringComparison.Ordinal);
        Assert.True(appOpenIndex >= 0, "Actual MainLayout markup did not render .rt-app.");
        int scanStartIndex = html.IndexOf('>', appOpenIndex) + 1;
        int depth = 1;
        foreach (Match match in Regex.Matches(
            html,
            "<div\\b[^>]*>|</div>",
            RegexOptions.IgnoreCase))
        {
            if (match.Index < scanStartIndex)
                continue;

            if (match.Value[1] == '/')
            {
                depth--;
                if (depth == 0)
                    return match.Index;
            }
            else
            {
                depth++;
            }
        }

        Assert.Fail("Actual .rt-app markup was not closed before the root shell siblings.");
        throw new InvalidOperationException(".rt-app was not closed.");
    }

    private static RenderedElementFrame RequireElementFrame(
        RenderTreeFrame[] frames,
        Func<IReadOnlyDictionary<string, object?>, bool> predicate,
        string description)
    {
        for (int index = 0; index < frames.Length; index++)
        {
            if (frames[index].FrameType != RenderTreeFrameType.Element)
                continue;

            var attributes = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int attributeIndex = index + 1;
                 attributeIndex < frames.Length &&
                 frames[attributeIndex].FrameType == RenderTreeFrameType.Attribute;
                 attributeIndex++)
            {
                attributes[frames[attributeIndex].AttributeName] =
                    frames[attributeIndex].AttributeValue;
            }

            if (predicate(attributes))
                return new RenderedElementFrame(index, frames[index], attributes);
        }

        Assert.Fail($"Actual MainLayout markup did not render {description}.");
        throw new InvalidOperationException(description);
    }

    private static int RequireComponentIndex(RenderTreeFrame[] frames, Type componentType)
    {
        int index = Array.FindIndex(frames, frame =>
            frame.FrameType == RenderTreeFrameType.Component &&
            frame.ComponentType == componentType);
        Assert.True(index >= 0, $"Actual MainLayout markup did not render {componentType.Name}.");
        return index;
    }

    private static int CssZIndex(string css, string selector)
    {
        Match match = Regex.Match(css,
            $@"\.{Regex.Escape(selector)}\{{[^}}]*\bz-index:(?<value>var\(--[\w-]+\)|\d+)",
            RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"Generated CSS has no z-index rule for .{selector}.");
        string value = match.Groups["value"].Value;
        if (!value.StartsWith("var(", StringComparison.Ordinal))
            return int.Parse(value, CultureInfo.InvariantCulture);

        Match token = Regex.Match(value, @"var\((?<token>--[\w-]+)\)");
        Assert.True(token.Success, $"Generated CSS z-index does not name a token: {value}.");
        Match declaration = Regex.Match(css,
            $"{Regex.Escape(token.Groups["token"].Value)}:\\s*(?<value>\\d+)");
        Assert.True(declaration.Success, $"Generated CSS has no declaration for {token.Groups["token"].Value}.");
        return int.Parse(declaration.Groups["value"].Value, CultureInfo.InvariantCulture);
    }

    private static string CssRule(string css, string selector)
    {
        Match match = Regex.Match(css, $@"\.{Regex.Escape(selector)}\{{[^}}]*\}}");
        Assert.True(match.Success, $"Generated CSS has no rule for .{selector}.");
        return match.Value;
    }

    private sealed record RenderedElementFrame(
        int Index,
        RenderTreeFrame Frame,
        IReadOnlyDictionary<string, object?> Attributes);

    private static SettingsComponentFrame RequireWhatsNew(MainLayout layout, bool open)
    {
        SettingsComponentFrame modal = SettingsModalContract.FindComponent(
            SettingsModalContract.RenderFrames(layout), WhatsNewComponentName);
        Assert.Equal(open, modal.Attributes.GetValueOrDefault("Open"));
        return modal;
    }

    private static SettingsComponentFrame RequireSettings(MainLayout layout, bool open)
    {
        SettingsComponentFrame modal = SettingsModalContract.FindComponent(
            SettingsModalContract.RenderFrames(layout),
            "ReTran_App.Components.Shared.SettingsModal");
        Assert.Equal(open, modal.Attributes.GetValueOrDefault("Open"));
        return modal;
    }

    private static async Task WaitForWhatsNewAsync(
        SettingsTestHarness fx,
        MainLayout layout,
        bool open)
    {
        await fx.WaitUntilAsync(() =>
            SettingsModalContract.GetPrivateField<bool>(layout, "_whatsNewOpen") == open);
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokePrivate(layout, "StateHasChanged"));
    }

    private static async Task OpenSystemSettingsFromTriggerAsync(
        SettingsTestHarness fx,
        MainLayout layout)
    {
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
        {
            SettingsModalContract.InvokePrivate(layout, "OpenSettings");
            SettingsModalContract.InvokePrivate(layout, "StateHasChanged");
        });
        await fx.WaitUntilAsync(() => fx.Renderer.Components.OfType<SettingsPanel>().Any());
        await OpenSettingsSectionAsync(fx, layout, SettingsSection.System);
        var settingsModal = fx.Renderer.Components.OfType<SettingsModal>().Single();
        await fx.WaitUntilAsync(() =>
            SettingsModalContract.GetPrivateField<bool>(settingsModal, "_trapActive"));
    }

    private static async Task CloseSettingsFromCallbackAsync(
        SettingsTestHarness fx,
        MainLayout layout,
        string returnFocusId)
    {
        // The custom renderer does not attach a JS context to @ref; preserve the production ID
        // while making that same trigger connected for the explicit restore assertion.
        var connectedTrigger = new ElementReference(
            returnFocusId, new WebElementReferenceContext(new FakeJsRuntime(fx.JsModule)));
        await fx.Renderer.Dispatcher.InvokeAsync(() => typeof(MainLayout)
            .GetField("_settingsReturnFocus", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(layout, connectedTrigger));
        SettingsComponentFrame settings = RequireSettings(layout, open: true);
        await fx.Renderer.Dispatcher.InvokeAsync(async () =>
            await SettingsModalContract.InvokeHandlerAsync(
                settings.Attributes["Closed"], new MouseEventArgs()));
        await fx.WaitUntilAsync(() =>
            !SettingsModalContract.GetPrivateField<bool>(layout, "_settingsOpen"));
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokePrivate(layout, "StateHasChanged"));
        await fx.WaitUntilAsync(() => fx.JsModule.RuntimeCalls.Any(IsDirectFocusCall));
    }

    private static bool IsDirectFocusCall(JsCall call) =>
        call.Name.Contains("focus", StringComparison.OrdinalIgnoreCase);

    private static void AssertNoBodyOrInvalidFocus(IEnumerable<JsCall> calls)
    {
        Assert.DoesNotContain(calls, call => IsDirectFocusCall(call) &&
            call.Args.Any(argument => argument is null
                || argument is string text && (string.IsNullOrWhiteSpace(text) ||
                    string.Equals(text, "body", StringComparison.OrdinalIgnoreCase))
                || argument is ElementReference element && string.IsNullOrEmpty(element.Id)));
    }

    private static async Task OpenSettingsSectionAsync(
        SettingsTestHarness fx,
        MainLayout layout,
        SettingsSection section)
    {
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
        {
            SettingsModalContract.InvokePrivate(layout, "OpenSettings", section);
            SettingsModalContract.InvokePrivate(layout, "StateHasChanged");
        });
        await fx.WaitUntilAsync(() => fx.Renderer.Components.OfType<SettingsPanel>().Any());
    }

    private static async Task ClickManualWhatsNewAsync(SettingsTestHarness fx)
    {
        SettingsPanel panel = fx.Renderer.Components.OfType<SettingsPanel>().Last();
        SettingsElementFrame button = SettingsModalContract.FindElement(
            SettingsModalContract.RenderFrames(panel),
            attributes => Equals(attributes.GetValueOrDefault("data-whats-new-action"), "manual"));
        await fx.Renderer.Dispatcher.InvokeAsync(async () =>
            await SettingsModalContract.InvokeHandlerAsync(
                button.Attributes["onclick"], new MouseEventArgs()));
        MainLayout layout = fx.Renderer.Components.OfType<MainLayout>().Last();
        await fx.Renderer.Dispatcher.InvokeAsync(() =>
            SettingsModalContract.InvokePrivate(layout, "StateHasChanged"));
    }

    private static MainLayout CreateLayout(SettingsTestHarness fx, JsInteropService? js = null)
    {
        var layout = new MainLayout();
        SettingsModalContract.SetInjected(layout, fx.Localization);
        SettingsModalContract.SetInjected<IPipelineUi>(layout, fx.Pipeline);
        SettingsModalContract.SetInjected<IUpdateUi>(layout, fx.Updates);
        SettingsModalContract.SetInjected(layout, fx.Toast);
        SettingsModalContract.SetInjected(layout, js ?? fx.Js);
        SettingsModalContract.TrySetInjected<ISetupWizardUi>(layout, fx.Setup);
        SettingsModalContract.TrySetInjected<IWhatsNewUi>(layout, fx.WhatsNew);
        SettingsModalContract.TrySetInjected<IAppSettingsStore>(layout, fx.Settings);
        SettingsModalContract.TrySetInjected<IWallpaperStore>(layout, fx.Wallpaper);
        SettingsModalContract.SetInjected<IJSRuntime>(layout, new FakeJsRuntime(fx.JsModule));
        return layout;
    }

    private static void OpenSettingsSection(MainLayout layout, string sectionName)
    {
        MethodInfo? open = typeof(MainLayout)
            .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .SingleOrDefault(method => method.Name == "OpenSettings" &&
                method.GetParameters().Length == 1);
        Assert.NotNull(open);
        object section = Enum.Parse(open!.GetParameters()[0].ParameterType, sectionName);
        SettingsModalContract.InvokePrivate(layout, "OpenSettings", section);
    }

    private static T AddUninitialized<T>(ServiceCollection services) where T : class
    {
        // Constructor work and native/process resources are outside this DI-identity harness.
        var instance = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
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

    private sealed class SettingsTestHarness : IAsyncDisposable, IDisposable
    {
        private readonly string _root;

        public SettingsTestHarness()
        {
            _root = Path.Combine(Path.GetTempPath(), $"retran-settings-ui-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
            Settings = new IsolatedSettingsStore(Path.Combine(_root, "settings.json"));
            Localization = new I18nService();
            Localization.Set("en");
            Js = new JsInteropService();
            Js.Initialize(new FakeJsRuntime(JsModule));
            Js.NotifyWebViewReady();
            Toasts = [];
            Toast = new ToastService();
            Toast.ToastAdded += Toasts.Add;

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IComponentActivator>(ComponentActivator);
            services.AddSingleton(Localization);
            services.AddSingleton(Toast);
            services.AddSingleton(Js);
            services.AddSingleton<IAppSettingsStore>(Settings);
            services.AddSingleton<IWallpaperStore>(Wallpaper);
            services.AddSingleton<IPipelineUi>(Pipeline);
            services.AddSingleton<IHookConsentService>(HookConsent);
            services.AddSingleton<ISetupWizardUi>(Setup);
            services.AddSingleton<IUpdateUi>(Updates);
            services.AddSingleton<IWhatsNewUi>(WhatsNew);
            services.AddSingleton<NavigationManager>(Navigation);
            services.AddSingleton<IJSRuntime>(new FakeJsRuntime(JsModule));
            services.AddSingleton<IErrorBoundaryLogger>(new NullErrorBoundaryLogger());
            services.AddSingleton<IProfileStore>(new EmptyProfileStore());
            services.AddSingleton<IProfileFileAdapter>(new NullProfileFileAdapter());
            Provider = services.BuildServiceProvider();
            Renderer = new SettingsTestRenderer(Provider, Provider.GetRequiredService<ILoggerFactory>(), ComponentActivator);
        }

        public TrackingComponentActivator ComponentActivator { get; } = new();
        public ServiceProvider Provider { get; }
        public SettingsTestRenderer Renderer { get; private set; }
        public IsolatedSettingsStore Settings { get; }
        public FakeWallpaperStore Wallpaper { get; } = new();
        public I18nService Localization { get; }
        public JsInteropService Js { get; }
        public ToastService Toast { get; }
        public List<ToastItem> Toasts { get; }
        public FakePipeline Pipeline { get; } = new();
        public FakeHookConsent HookConsent { get; } = new();
        public FakeSetupWizard Setup { get; } = new();
        public FakeUpdateUi Updates { get; } = new();
        public FakeWhatsNewUi WhatsNew { get; } = new();
        public FakeJsModule JsModule { get; } = new();
        public TestNavigationManager Navigation { get; } = new();

        public Task<SettingsPanel> RenderPanelAsync() => Renderer.RenderAsync<SettingsPanel>();
        public Task<Settings> RenderPageAsync() => Renderer.RenderAsync<Settings>();
        public Task<MainLayout> RenderLayoutAsync() => Renderer.RenderAsync<MainLayout>();

        public void RecreateRenderer() => Renderer = new SettingsTestRenderer(
            Provider, Provider.GetRequiredService<ILoggerFactory>(), ComponentActivator);

        public async Task<string> RenderLayoutHtmlAsync()
        {
            await using var renderer = new HtmlRenderer(Provider, Provider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                HtmlRootComponent root = await renderer.RenderComponentAsync<MainLayout>(ParameterView.Empty);
                return root.ToHtmlString();
            });
        }

        public Task InvokePanelAsync(SettingsPanel panel, string name, params object?[] args) =>
            Renderer.Dispatcher.InvokeAsync(async () =>
            {
                MethodInfo method = typeof(SettingsPanel).GetMethod(
                    name, BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new MissingMethodException(typeof(SettingsPanel).Name, name);
                if (method.Invoke(panel, args) is Task task) await task;
            });

        public Task SetFieldAsync<T>(SettingsPanel panel, string name, T value) =>
            Renderer.Dispatcher.InvokeAsync(() => typeof(SettingsPanel)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(panel, value));

        public Task<T> GetFieldAsync<T>(SettingsPanel panel, string name) =>
            Renderer.Dispatcher.InvokeAsync(() => (T)typeof(SettingsPanel)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(panel)!);

        public Task SetPanelSectionAsync(SettingsPanel panel, object section) =>
            Renderer.Dispatcher.InvokeAsync(() => panel.SetParametersAsync(
                ParameterView.FromDictionary(new Dictionary<string, object?>
                {
                    ["ActiveSection"] = section,
                })));

        public Task SetModelAsync(SettingsPanel panel, string property, string value) =>
            Renderer.Dispatcher.InvokeAsync(() =>
            {
                object model = typeof(SettingsPanel)
                    .GetField("_model", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(panel)!;
                model.GetType().GetProperty(property)!.SetValue(model, value);
            });

        public Task<string> GetModelValueAsync(SettingsPanel panel, string property) =>
            Renderer.Dispatcher.InvokeAsync(() =>
            {
                object model = typeof(SettingsPanel)
                    .GetField("_model", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(panel)!;
                return (string)model.GetType().GetProperty(property)!.GetValue(model)!;
            });

        public Task SetDictionaryValueAsync(
            SettingsPanel panel, string field, string key, string value) =>
            Renderer.Dispatcher.InvokeAsync(() =>
            {
                var values = (Dictionary<string, string>)typeof(SettingsPanel)
                    .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(panel)!;
                values[key] = value;
            });

        public async Task WaitUntilAsync(Func<bool> condition) =>
            await WaitUntilAsync(() => Task.FromResult(condition()));

        public async Task WaitUntilAsync(Func<Task<bool>> condition)
        {
            for (var attempt = 0; attempt < 500; attempt++)
            {
                if (await condition()) return;
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            Assert.Fail("Settings smoke did not reach the expected state within five seconds.");
        }

        public async ValueTask DisposeAsync()
        {
            Renderer.Dispose();
            await Provider.DisposeAsync();
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/settings");

        public string? LastLocation { get; private set; }

        public void SetCurrentLocation(string uri) => Uri = uri;

        protected override void NavigateToCore(string uri, bool forceLoad) => LastLocation = uri;

        protected override void NavigateToCore(string uri, NavigationOptions options) => LastLocation = uri;
    }

    private sealed class IsolatedSettingsStore : IAppSettingsStore
    {
        private readonly AppSettingsService _inner;

        public IsolatedSettingsStore(string path) => _inner = new AppSettingsService(path);

        public bool FailUpdates { get; set; }
        public int? FailUpdatesFromCall { get; set; }
        public int UpdateCalls { get; private set; }

        public event Action? Changed
        {
            add => _inner.Changed += value;
            remove => _inner.Changed -= value;
        }

        public AppSettings Load() => _inner.Load();

        public AppSettings Update(Func<AppSettings, AppSettings> update)
        {
            UpdateCalls++;
            if (FailUpdates || (FailUpdatesFromCall is int firstFailure && UpdateCalls >= firstFailure))
                throw new IOException($"isolated settings write failure at call {UpdateCalls}");
            return _inner.Update(update);
        }
    }

    private sealed class FakeWallpaperStore : IWallpaperStore
    {
        private readonly Dictionary<string, byte[]> _assets = new();

        public bool FailImport { get; set; }
        public bool FailDelete { get; set; }
        public string? FailDeleteAssetId { get; set; }
        public string? LastImportedId { get; private set; }
        public List<string> DeletedAssets { get; } = [];
        public List<string> DeleteAttempts { get; } = [];
        public List<(string AssetId, int Blur)> OpenedAssets { get; } = [];
        public Dictionary<string, string?> SettingsAssetAtDeletion { get; } = new();
        public Func<AppSettings>? CurrentSettings { get; set; }
        public Func<Task>? OpenReadHook { get; set; }
        public string? DeferredOpenAssetId { get; set; }
        public TaskCompletionSource OpenReadStarted { get; } = NewCompletionSource();
        public TaskCompletionSource OpenReadRelease { get; } = NewCompletionSource();

        public void Seed(string assetId, byte[] bytes) => _assets[assetId] = bytes;
        public bool HasAsset(string assetId) => _assets.ContainsKey(assetId);

        private static TaskCompletionSource NewCompletionSource() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WallpaperAssetInfo> ImportAsync(
            Stream input, string fileName, CancellationToken cancellationToken)
        {
            if (FailImport) throw new InvalidDataException("isolated wallpaper import failure");
            using var buffer = new MemoryStream();
            await input.CopyToAsync(buffer, cancellationToken);
            string id = Guid.NewGuid().ToString("N");
            _assets[id] = buffer.ToArray();
            LastImportedId = id;
            return new WallpaperAssetInfo(id, 1, 1, _assets[id].LongLength, "image/png");
        }

        public async Task<Stream> OpenReadAsync(
            string assetId, int blur, CancellationToken cancellationToken)
        {
            if (!_assets.TryGetValue(assetId, out byte[]? bytes))
                throw new FileNotFoundException("isolated wallpaper missing", assetId);
            OpenedAssets.Add((assetId, blur));
            if (string.Equals(DeferredOpenAssetId, assetId, StringComparison.Ordinal))
            {
                OpenReadStarted.TrySetResult();
                await OpenReadRelease.Task;
            }
            if (OpenReadHook is not null) await OpenReadHook();
            return new MemoryStream(bytes, writable: false);
        }

        public Task DeleteAsync(string assetId, CancellationToken cancellationToken)
        {
            DeleteAttempts.Add(assetId);
            SettingsAssetAtDeletion[assetId] = CurrentSettings?.Invoke().WallpaperAssetId;
            if (FailDelete || string.Equals(FailDeleteAssetId, assetId, StringComparison.Ordinal))
                throw new IOException($"isolated wallpaper delete failure: {assetId}");
            DeletedAssets.Add(assetId);
            _assets.Remove(assetId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeBrowserFile(string name) : IBrowserFile
    {
        private readonly byte[] _bytes = [137, 80, 78, 71];

        public string Name { get; } = name;
        public DateTimeOffset LastModified { get; } = DateTimeOffset.UnixEpoch;
        public long Size => _bytes.Length;
        public string ContentType => Name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : "image/png";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) =>
            new MemoryStream(_bytes, writable: false);
    }

    private sealed class FakeHookConsent : IHookConsentService
    {
        public List<HookAllowlistInfo> Entries { get; } = [];
        public List<string> RevokedPaths { get; } = [];
        public int ListCalls { get; private set; }
        public int GrantCalls { get; private set; }
        public FakePipeline? Pipeline { get; set; }
        public bool StopActiveOnRevoke { get; set; }
        public Exception? RevokeError { get; set; }
        public int? HoldListCall { get; set; }
        public TaskCompletionSource ReloadStarted { get; } = NewCompletionSource();
        public TaskCompletionSource ReloadRelease { get; } = NewCompletionSource();

        private static TaskCompletionSource NewCompletionSource() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<HookConsentInfo> InspectAsync(SourceSelection source, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task GrantAsync(HookIdentityInfo identity, CancellationToken ct)
        {
            GrantCalls++;
            return Task.CompletedTask;
        }

        public async Task<IReadOnlyList<HookAllowlistInfo>> ListEnabledAsync(CancellationToken ct)
        {
            int call = ++ListCalls;
            if (HoldListCall == call)
            {
                ReloadStarted.TrySetResult();
                await ReloadRelease.Task.WaitAsync(ct);
            }
            return Entries.ToArray();
        }

        public async Task RevokeAsync(string executablePath, CancellationToken ct)
        {
            RevokedPaths.Add(executablePath);
            Entries.RemoveAll(entry => entry.ExecutablePath == executablePath);
            if (StopActiveOnRevoke && Pipeline?.IsRunning == true && Pipeline.ActiveSource?.UseHook == true)
                await Pipeline.StopAsync(ct);
            if (RevokeError is not null) throw RevokeError;
        }
    }

    private sealed class FakePipeline : IPipelineUi
    {
        private PipelineRuntimeSnapshot _runtime = new(
            PipelineRuntimePhase.Stopped, false, null, null, null);

        public bool IsRunning => _runtime.Phase == PipelineRuntimePhase.Running;
        public SourceSelection? ActiveSource => _runtime.ActiveSource;
        public PipelineRuntimeSnapshot Runtime => _runtime;
        public LlmStartupInfo? LlmStartup { get; set; }
        public bool ApplyOcrPairResult { get; set; } = true;
        public int OcrCatalogCalls { get; private set; }
        public int LlmCatalogCalls { get; private set; }
        public int OcrSchemaCalls { get; private set; }
        public Exception? OcrSchemaError { get; set; }
        public int RuntimeCheckCalls { get; private set; }
        public string? ActiveLlmModel { get; private set; }
        public string? LastRuntimeCheckFlavor { get; private set; }
        public string? LastRuntimeDownloadFlavor { get; private set; }
        public (string Det, string Rec)? LastOcrPair { get; private set; }
        public IReadOnlyDictionary<string, JsonNode?>? LastOcrConfig { get; private set; }
        public List<string> DownloadedOcrModels { get; } = [];
        public List<string> DownloadedLlmModels { get; } = [];
        public List<OcrModelInfo> OcrModels { get; } =
        [
            new("PP-OCRv6_medium_det", "det", ["en"], 59.4, true, true),
            new("PP-OCRv6_medium_rec", "rec", ["en", "ja"], 73.3, true, true),
            new("PP-OCRv6_small_det", "det", ["en"], 9.6, true, false),
            new("PP-OCRv6_small_rec", "rec", ["en", "ja"], 20.4, true, false),
        ];
        public List<LlmModelInfo> LlmModels { get; } =
        [
            new("llm-active", "Q4", "1.8B", 1_000_000_000, true, true, false),
            new("llm-other", "Q4", "1.8B", 1_100_000_000, true, false, false),
            new("llm-delete", "Q4", "1.8B", 1_200_000_000, true, false, false),
        ];

        public int RuntimeChangedAdds { get; private set; }
        public int RuntimeChangedRemoves { get; private set; }

        private Action? _runtimeChanged;
        public event Action? StateChanged;
        public event Action? RuntimeChanged
        {
            add { _runtimeChanged += value; RuntimeChangedAdds++; }
            remove { _runtimeChanged -= value; RuntimeChangedRemoves++; }
        }
        public event Action<bool, string?>? PipelineStateChanged { add { } remove { } }
        public event Action? LlmStartupChanged;

        public void SetRuntime(PipelineRuntimeSnapshot runtime) => _runtime = runtime;
        public void RaiseStateChanged() => StateChanged?.Invoke();
        public void RaiseRuntimeChanged() => _runtimeChanged?.Invoke();
        public void RaiseLlmStartupChanged() => LlmStartupChanged?.Invoke();

        public Task StartAsync(SourceSelection source, CancellationToken ct)
        {
            SetRuntime(new PipelineRuntimeSnapshot(
                PipelineRuntimePhase.Running, false, source, source, null));
            RaiseRuntimeChanged();
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }

        public Task StartCoreAsync(SourceSelection source, CancellationToken ct) => throw new NotSupportedException();
        public Task RunAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task PauseAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task RestartAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task ReplaceSourceAsync(SourceSelection source, CancellationToken ct) => throw new NotSupportedException();

        public Task StopAsync(CancellationToken ct)
        {
            SetRuntime(new PipelineRuntimeSnapshot(
                PipelineRuntimePhase.Stopped, false, null, null, null));
            RaiseRuntimeChanged();
            StateChanged?.Invoke();
            return Task.CompletedTask;
        }

        public Task<(IReadOnlyList<MonitorInfo> Monitors, IReadOnlyList<WindowInfo> Windows)> ListSourcesAsync(
            CancellationToken ct) => Task.FromResult<(IReadOnlyList<MonitorInfo>, IReadOnlyList<WindowInfo>)>(([], []));

        public Task<IReadOnlyList<OcrModelInfo>> ListOcrModelsAsync(CancellationToken ct)
        {
            OcrCatalogCalls++;
            return Task.FromResult<IReadOnlyList<OcrModelInfo>>(OcrModels);
        }

        public Task<IReadOnlyList<LlmModelInfo>> ListLlmModelsAsync(CancellationToken ct)
        {
            LlmCatalogCalls++;
            return Task.FromResult<IReadOnlyList<LlmModelInfo>>(LlmModels);
        }

        public Task<LlmRuntimeStatusInfo> GetLlmRuntimeStatusAsync(CancellationToken ct, string? flavor = null) =>
            Task.FromResult(new LlmRuntimeStatusInfo("runtime-2", true, "llama-server.exe")
            {
                Attempt = 41,
                AttemptState = LlmRuntimeAttemptState.Succeeded,
                Flavor = flavor ?? "cuda",
            });

        public bool IsOcrModelMissing(Exception? ex) => false;
        public bool IsLlmComponentMissing(Exception? ex) => false;
        public Task CancelLlmStartupAsync(long generation, CancellationToken ct) => Task.CompletedTask;

        public Task DownloadOcrModelAsync(string name, CancellationToken ct)
        {
            DownloadedOcrModels.Add(name);
            return Task.CompletedTask;
        }

        public Task<bool> ApplyOcrPairIfIdleAsync(string det, string rec, CancellationToken ct)
        {
            LastOcrPair = (det, rec);
            return Task.FromResult(ApplyOcrPairResult);
        }

        public Task<IReadOnlyList<OcrParamSpec>> GetOcrConfigSchemaAsync(CancellationToken ct)
        {
            OcrSchemaCalls++;
            if (OcrSchemaError is not null) throw OcrSchemaError;
            return Task.FromResult<IReadOnlyList<OcrParamSpec>>(
            [
                new("text_det_limit_side_len", "det", "int", JsonValue.Create(32), true, [], 1, 4096, 1, null),
            ]);
        }

        public Task<OcrConfigSetResult> SetOcrConfigAsync(
            IReadOnlyDictionary<string, JsonNode?> values, CancellationToken ct)
        {
            LastOcrConfig = values;
            return Task.FromResult(new OcrConfigSetResult([], values.Keys.ToArray(), true));
        }

        public Task DownloadLlmModelAsync(string name, CancellationToken ct)
        {
            DownloadedLlmModels.Add(name);
            return Task.CompletedTask;
        }

        public Task SetLlmModelAsync(string name, CancellationToken ct)
        {
            ActiveLlmModel = name;
            return Task.CompletedTask;
        }

        public Task<LlmRuntimeCheckInfo> CheckLlmRuntimeAsync(string flavor, CancellationToken ct)
        {
            RuntimeCheckCalls++;
            LastRuntimeCheckFlavor = flavor;
            return Task.FromResult(new LlmRuntimeCheckInfo("runtime-1", "runtime-2"));
        }

        public Task<long> DownloadLlmRuntimeAsync(string flavor, CancellationToken ct)
        {
            LastRuntimeDownloadFlavor = flavor;
            return Task.FromResult(41L);
        }

        public Task<LlmServerStatusInfo> GetLlmServerStatusAsync(CancellationToken ct) =>
            Task.FromResult(new LlmServerStatusInfo("ready", "llm-active", null, 1, "ready", null, null, null, false));
    }

    private sealed class FakeSetupWizard : ISetupWizardUi
    {
        public SetupStep Step { get; set; } = SetupStep.Done;
        public SetupMessage? Error => null;
        public SetupMessage? Notice => null;
        public IReadOnlyList<SetupCheckItem> Checks => [];
        public IReadOnlyList<SetupDownloadInfo> Downloads => [];
        public OcrFlavor Flavor => OcrFlavor.Gpu;
        public string? ActiveDet => null;
        public string? ActiveRec => null;
        public string? ActiveLang => null;
        public string? ActiveLlm => null;
        public FlavorSwitchInfo? PendingFlavorSwitch => null;
        public bool CanSwitchToCpuFlavor => false;
        public bool IsComplete => Step == SetupStep.Done;
        public bool IsRunning { get; set; }
        public bool SkippedForSession { get; set; }
        public List<string> DeletedOcrModels { get; } = [];
        public List<string> DeletedLlmModels { get; } = [];
        public List<bool> ForcedStarts { get; } = [];
        public event Action? Changed;

        public bool NeedsSetupResult { get; set; }

        public bool NeedsSetup() => NeedsSetupResult;
        public void RaiseChanged() => Changed?.Invoke();
        public SetupOcrQuestionSnapshot GetOcrQuestionSnapshot() => throw new NotSupportedException();
        public Task<SetupLlmQuestionSnapshot> GetLlmQuestionSnapshotAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task StartAsync(bool force = false, CancellationToken ct = default)
        {
            ForcedStarts.Add(force);
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public Task ContinueWithOcrModelsAsync(IReadOnlyList<string> dets, string activeDet,
            IReadOnlyList<string> recs, string activeRec, CancellationToken ct = default) => Task.CompletedTask;
        public Task ContinueWithLanguagesAsync(IReadOnlyList<string> langs, string? activeLang,
            CancellationToken ct = default) => Task.CompletedTask;
        public Task ContinueWithLlmModelsAsync(IReadOnlyList<string> llmModels, string? activeLlm,
            CancellationToken ct = default) => Task.CompletedTask;
        public Task ConfirmFlavorSwitchAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SwitchToCpuFlavorAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task RetryAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Skip() { }
        public void SkipForSession() { }

        public Task DeleteOcrModelAsync(string name, IReadOnlyCollection<string> installed,
            IReadOnlyCollection<string> engineActive, CancellationToken ct = default)
        {
            DeletedOcrModels.Add(name);
            return Task.CompletedTask;
        }

        public Task DeleteLlmModelAsync(string name, IReadOnlyCollection<string> installed,
            IReadOnlyCollection<string> engineActive, CancellationToken ct = default)
        {
            DeletedLlmModels.Add(name);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeUpdateUi : IUpdateUi
    {
        public string Version => "0.4.0";
        public bool FeatureEnabled { get; set; } = true;
        public UpdateReleaseInfo? AvailableRelease { get; } = new("v9.9.9");
        public bool UpdateInProgress { get; set; }
        public bool IsFinalizing { get; set; }
        public int DownloadPercent => 0;
        public int CheckCalls { get; private set; }
        public int StartCalls { get; private set; }
        public event Action? StateChanged;
        public event Action<UpdateReleaseInfo>? UpdateFound { add { } remove { } }
        public event Action? Changed;
        public event Action<UpdateError>? Failed { add { } remove { } }
        public event Action? Cancelled { add { } remove { } }

        public void RaiseStateChanged() => StateChanged?.Invoke();
        public void RaiseChanged() => Changed?.Invoke();

        public Task<UpdateCheckResult> CheckOnceAsync()
        {
            CheckCalls++;
            return Task.FromResult(UpdateCheckResult.UpdateAvailable);
        }

        public Task StartAvailableUpdate()
        {
            StartCalls++;
            return Task.CompletedTask;
        }

        public void CancelUpdate() { }
    }

    private sealed class FakeWhatsNewUi : IWhatsNewUi
    {
        public string CurrentVersion { get; set; } = FakeCurrentVersion;
        public string? LastSeenVersion { get; set; }
        public bool FailMarkSeen { get; set; }
        public int MarkSeenCalls { get; private set; }

        public void MarkCurrentSeen()
        {
            MarkSeenCalls++;
            if (FailMarkSeen) throw new IOException("isolated What's New persistence failure");
            LastSeenVersion = CurrentVersion;
        }
    }

    private sealed record JsCall(string Name, object?[] Args);

    private sealed class FakeJsModule : IJSObjectReference
    {
        public List<JsCall> Calls { get; } = [];
        public List<JsCall> RuntimeCalls { get; } = [];
        public Func<string, Task>? BeforeCall { get; set; }
        public bool HonorAppearanceOwner { get; set; }
        private long _currentAppearanceOwner = -1;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            Invoke<TValue>(identifier, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier, CancellationToken cancellationToken, object?[]? args) =>
            Invoke<TValue>(identifier, args);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private async ValueTask<TValue> Invoke<TValue>(string identifier, object?[]? args)
        {
            if (BeforeCall is not null) await BeforeCall(identifier);
            if (HonorAppearanceOwner && args is { Length: > 0 } && args[^1] is long owner)
            {
                if (owner < _currentAppearanceOwner) return default(TValue)!;
                _currentAppearanceOwner = owner;
            }
            Calls.Add(new JsCall(identifier, args ?? []));
            object? result = identifier == "getThemeSetting" ? "dark" : default(TValue);
            return (TValue)result!;
        }
    }

    private sealed class FakeJsRuntime(FakeJsModule module) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier == "import") return ValueTask.FromResult((TValue)(object)module);
            module.RuntimeCalls.Add(new JsCall(identifier, args ?? []));
            return ValueTask.FromResult(default(TValue)!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    private sealed class NullErrorBoundaryLogger : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => ValueTask.CompletedTask;
    }

    private sealed class EmptyProfileStore : IProfileStore
    {
        public Task<IReadOnlyList<ProfileContextInfo>> GetContextsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ProfileContextInfo>>([]);
        public Task<IReadOnlyList<ProfileEntryInfo>> GetEntriesAsync(
            string context, string? search, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> UpdateEntryAsync(string context, string text, string src, string dst,
            string translated, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> DeleteEntryAsync(string context, string text, string src, string dst,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteContextAsync(string context, CancellationToken ct) => throw new NotSupportedException();
        public Task ExportAsync(Stream output, string? context, CancellationToken ct) => throw new NotSupportedException();
        public Task<ProfileImportResult> ImportAsync(Stream input, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NullProfileFileAdapter : IProfileFileAdapter
    {
        public Task<Stream?> PickImportJsonAsync(string pickerTitle, CancellationToken ct) =>
            Task.FromResult<Stream?>(null);
        public Task<string> WriteExportAsync(string suggestedFileName,
            Func<Stream, CancellationToken, Task> writeAsync, CancellationToken ct) => throw new NotSupportedException();
        public void OpenExportFolder(string exportPath) { }
    }

    private sealed class TrackingComponentActivator : IComponentActivator
    {
        public List<IComponent> Components { get; } = [];

        public IComponent CreateInstance(Type componentType)
        {
            IComponent component = (IComponent)Activator.CreateInstance(componentType)!;
            Components.Add(component);
            return component;
        }
    }

    private sealed class SettingsTestRenderer(
        IServiceProvider services, ILoggerFactory loggerFactory, TrackingComponentActivator activator)
        : Renderer(services, loggerFactory)
    {
        public IReadOnlyList<IComponent> Components => activator.Components;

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
