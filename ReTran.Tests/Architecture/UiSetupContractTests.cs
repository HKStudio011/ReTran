using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReTran_App;
using ReTran_App.Components.Shared;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.Setup;
using Dispatcher = Microsoft.AspNetCore.Components.Dispatcher;

#pragma warning disable BL0006 // Test-only renderer lifecycle and display batch handling.
public class UiSetupContractTests
{
    [Fact]
    public void SetupSlice_IsOwnedByUiWhileStateCatalogAndDeletionLifecycleStayInApp()
    {
        string repositoryRoot = FindRepositoryRoot();
        Assembly uiAssembly = typeof(ReTran.UI.UiAssembly).Assembly;
        Assembly appAssembly = typeof(MauiProgram).Assembly;
        Type[] uiTypes =
        [
            typeof(SetupModal), typeof(ISetupWizardUi), typeof(SetupStep), typeof(SetupMessage),
            typeof(SetupCheckItem), typeof(SetupCheckState), typeof(OcrFlavor), typeof(FlavorSwitchInfo),
            typeof(SetupDownloadInfo), typeof(LanguageChoice), typeof(ModelPreselect),
            typeof(SetupOptionalModelPreselection), typeof(SetupOcrQuestionSnapshot),
            typeof(SetupLlmQuestionSnapshot), typeof(SetupModelPreselection), typeof(SetupModalState),
            typeof(SetupModelDisplay), typeof(DownloadProgressText),
        ];
        foreach (Type type in uiTypes)
            Assert.Equal(uiAssembly, type.Assembly);

        Assert.Equal(appAssembly, typeof(SetupCoordinator).Assembly);
        Assert.Equal(appAssembly, typeof(SetupState).Assembly);
        Assert.Equal(appAssembly, typeof(SetupPaths).Assembly);
        Assert.Equal(appAssembly, typeof(OcrCatalogDisplay).Assembly);
        Assert.Equal(appAssembly, typeof(OcrModelChoices).Assembly);
        Assert.True(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.UI", "Components", "Shared", "SetupModal.razor")));
        Assert.False(File.Exists(Path.Combine(
            repositoryRoot, "ReTran.App", "Components", "Shared", "SetupModal.razor")));
    }

    [Fact]
    public void WizardFacade_ExtendsTheHomeGateWithoutExposingAppStateOrHostTypes()
    {
        Assert.Contains(typeof(ISetupUi), typeof(ISetupWizardUi).GetInterfaces());
        Assert.Equal(
            ["IsComplete", "IsRunning", "SkippedForSession"],
            typeof(ISetupUi).GetProperties().Select(property => property.Name).Order().ToArray());
        Assert.Equal(["Changed"], typeof(ISetupUi).GetEvents().Select(@event => @event.Name).ToArray());
        Assert.Equal(
            [
                "ActiveDet", "ActiveLang", "ActiveLlm", "ActiveRec", "CanSwitchToCpuFlavor",
                "Checks", "Downloads", "Error", "Flavor", "Notice", "PendingFlavorSwitch", "Step",
            ],
            typeof(ISetupWizardUi).GetProperties().Select(property => property.Name).Order().ToArray());
        Assert.Equal(
            [
                "ConfirmFlavorSwitchAsync", "ContinueWithLanguagesAsync",
                "ContinueWithLlmModelsAsync", "ContinueWithOcrModelsAsync", "DeleteLlmModelAsync",
                "DeleteOcrModelAsync", "GetLlmQuestionSnapshotAsync", "GetOcrQuestionSnapshot",
                "NeedsSetup", "RetryAsync", "Skip", "SkipForSession",
                "StartAsync", "SwitchToCpuFlavorAsync",
            ],
            typeof(ISetupWizardUi).GetMethods().Where(method => !method.IsSpecialName)
                .Select(method => method.Name).Order().ToArray());

        AssertPortableContract(typeof(ISetupWizardUi));
        AssertPortableContract(typeof(SetupOcrQuestionSnapshot));
        AssertPortableContract(typeof(SetupLlmQuestionSnapshot));
    }

    [Fact]
    public async Task WizardRegistrations_ForwardGateAndFullFacadeToTheSameCoordinator()
    {
        var services = new ServiceCollection();
        SetupCoordinator setup = (SetupCoordinator)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(SetupCoordinator));
        services.AddSingleton(setup);

        MauiProgram.AddHomeUiServices(services);

        await using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Same(setup, provider.GetRequiredService<ISetupUi>());
        Assert.Same(setup, provider.GetRequiredService<ISetupWizardUi>());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(ISetupWizardUi));
    }

    [Fact]
    public async Task SetupModal_RuntimeSmoke_AllStepsActionsAndFreshQuestionSnapshots()
    {
        var setup = new FakeSetupWizard();
        var localization = new I18nService();
        localization.Set("en");
        var renderErrors = new RecordingLogger<LoggingErrorBoundary>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(localization);
        services.AddSingleton<ISetupWizardUi>(setup);
        services.AddSingleton<ILogger<LoggingErrorBoundary>>(renderErrors);
        services.AddSingleton<IErrorBoundaryLogger>(new NullErrorBoundaryLogger());
        await using ServiceProvider provider = services.BuildServiceProvider();
        using var renderer = new SetupTestRenderer(provider, provider.GetRequiredService<ILoggerFactory>());

        SetupModal modal = await renderer.RenderAsync<SetupModal>();
        await WaitUntilAsync(() => setup.StartCalls == 1, "initial setup start");
        Assert.True(setup.NeedsSetupCalls > 0);
        Assert.Equal([false], setup.ForcedStarts);

        foreach (SetupStep step in Enum.GetValues<SetupStep>())
        {
            await PublishStepAsync(renderer, setup, step);
            if (step == SetupStep.ChoosingLlmModels)
                await WaitUntilAsync(() => !GetField<bool>(modal, "_llmLoading"), "LLM catalog load");
        }

        // Re-enter every question after visiting other steps: the modal must ask the App for a new
        // snapshot each time instead of retaining installed state from the previous visit.
        await PublishStepAsync(renderer, setup, SetupStep.ChoosingOcrModels);
        await InvokeModalAsync(renderer, modal, "ConfirmOcrModelsAsync");
        Assert.Equal(["det-small"], setup.LastDets);
        Assert.Equal("det-small", setup.LastActiveDet);
        Assert.Equal(["rec-small"], setup.LastRecs);
        Assert.Equal("rec-small", setup.LastActiveRec);

        await PublishStepAsync(renderer, setup, SetupStep.ChoosingLanguages);
        await InvokeModalAsync(renderer, modal, "ConfirmLanguagesAsync");
        Assert.Equal(["ko-rec"], setup.LastLanguages);
        Assert.Equal("ko-rec", setup.LastActiveLanguage);

        await PublishStepAsync(renderer, setup, SetupStep.ChoosingLlmModels);
        await WaitUntilAsync(() => !GetField<bool>(modal, "_llmLoading"), "second LLM catalog load");
        await InvokeModalAsync(renderer, modal, "ConfirmLlmModelsAsync");
        Assert.Equal(["llm-one"], setup.LastLlmModels);
        Assert.Equal("llm-one", setup.LastActiveLlm);

        await PublishStepAsync(renderer, setup, SetupStep.ConfirmingFlavorSwitch);
        await InvokeModalAsync(renderer, modal, "ConfirmFlavorSwitchAsync");
        Assert.Equal(1, setup.FlavorConfirmations);

        await PublishStepAsync(renderer, setup, SetupStep.Failed);
        await InvokeModalAsync(renderer, modal, "RetryAsync");
        await InvokeModalAsync(renderer, modal, "SwitchToCpuFlavorAsync");
        await InvokeModalAsync(renderer, modal, "ShowSkipConfirm");
        await InvokeModalAsync(renderer, modal, "ConfirmSkipForSession");
        Assert.Equal(1, setup.RetryCalls);
        Assert.Equal(1, setup.CpuSwitches);
        Assert.True(setup.SkippedForSession);
        await InvokeModalAsync(renderer, modal, "ConfirmExit");
        Assert.Equal(1, setup.ExitCalls);

        Assert.Equal(4, setup.OcrSnapshotCalls);
        Assert.Equal(2, setup.LlmSnapshotCalls);
        Assert.Empty(renderErrors.Entries);
    }

    private static async Task PublishStepAsync(
        SetupTestRenderer renderer, FakeSetupWizard setup, SetupStep step)
    {
        int previous = renderer.RenderCount;
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            setup.Step = step;
            setup.Publish();
        });
        await WaitUntilAsync(() => renderer.RenderCount > previous, $"render {step}");
    }

    private static async Task InvokeModalAsync(
        SetupTestRenderer renderer, SetupModal modal, string name)
    {
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            MethodInfo method = typeof(SetupModal).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(typeof(SetupModal).Name, name);
            if (method.Invoke(modal, null) is Task task) await task;
        });
    }

    private static T GetField<T>(SetupModal modal, string name) =>
        (T)(typeof(SetupModal).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(modal) ?? throw new MissingFieldException(typeof(SetupModal).Name, name));

    private static async Task WaitUntilAsync(Func<bool> predicate, string description)
    {
        for (int attempt = 0; attempt < 300; attempt++)
        {
            if (predicate()) return;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Setup smoke timed out waiting for {description}.");
    }

    private static void AssertPortableContract(Type contract)
    {
        IEnumerable<Type> exposed = contract.IsInterface
            ? contract.GetProperties().Select(property => property.PropertyType).Concat(
                contract.GetMethods().SelectMany(method => new[] { method.ReturnType }
                    .Concat(method.GetParameters().Select(parameter => parameter.ParameterType))))
            : contract.GetProperties().Select(property => property.PropertyType);
        foreach (Type type in exposed.SelectMany(ExpandType))
        {
            Assert.NotEqual(typeof(MauiProgram).Assembly, type.Assembly);
            Assert.False(type.Namespace?.StartsWith("Microsoft.Maui", StringComparison.Ordinal) == true,
                $"Contract '{contract}' exposes MAUI type '{type}'.");
            Assert.False(type.Namespace?.StartsWith("System.IO", StringComparison.Ordinal) == true,
                $"Contract '{contract}' exposes filesystem type '{type}'.");
        }
    }

    private static IEnumerable<Type> ExpandType(Type type)
    {
        yield return type;
        foreach (Type argument in type.GetGenericArguments())
        foreach (Type expanded in ExpandType(argument))
            yield return expanded;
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

    private sealed class FakeSetupWizard : ISetupWizardUi
    {
        private static readonly SetupOcrQuestionSnapshot OcrSnapshot = new(
            ["det-small", "det-medium"],
            ["rec-small", "rec-medium"],
            [new LanguageChoice("ko", ["ko-rec"])],
            new Dictionary<string, float>
            {
                ["det-small"] = 10, ["det-medium"] = 20,
                ["rec-small"] = 11, ["rec-medium"] = 21, ["ko-rec"] = 12,
            },
            ["det-small", "rec-small", "ko-rec"],
            new ModelPreselect(["det-small"], ["det-small"], "det-small"),
            new ModelPreselect(["rec-small"], ["rec-small"], "rec-small"),
            new SetupOptionalModelPreselection(["ko-rec"], ["ko-rec"], "ko-rec"),
            new Dictionary<string, string> { ["ko"] = "ko-rec" });

        private static readonly IReadOnlyList<LlmModelInfo> LlmModels =
            [new("llm-one", "Q4", "1.8B", 1_000_000_000, true, true, false)];

        public SetupStep Step { get; set; } = SetupStep.Checking;
        public SetupMessage? Error { get; set; } = SetupMessage.Of("setup.fail.unexpected", "fake failure");
        public SetupMessage? Notice { get; set; }
        public IReadOnlyList<SetupCheckItem> Checks { get; set; } =
            [new("files", SetupCheckState.Ok, SetupMessage.Of("setup.check.files"))];
        public IReadOnlyList<SetupDownloadInfo> Downloads { get; set; } =
            [new("det-small", 50, 100, 10, 1, 1)];
        public OcrFlavor Flavor { get; set; } = OcrFlavor.Gpu;
        public string? ActiveDet { get; set; }
        public string? ActiveRec { get; set; }
        public string? ActiveLang { get; set; }
        public string? ActiveLlm { get; set; }
        public bool IsComplete => Step == SetupStep.Done;
        public bool IsRunning { get; set; }
        public bool SkippedForSession { get; set; }
        public FlavorSwitchInfo? PendingFlavorSwitch { get; set; } = new(OcrFlavor.Cpu, OcrFlavor.Gpu);
        public bool CanSwitchToCpuFlavor { get; set; } = true;
        public event Action? Changed;

        public int NeedsSetupCalls { get; private set; }
        public int StartCalls { get; private set; }
        public int OcrSnapshotCalls { get; private set; }
        public int LlmSnapshotCalls { get; private set; }
        public int RetryCalls { get; private set; }
        public int CpuSwitches { get; private set; }
        public int FlavorConfirmations { get; private set; }
        public int ExitCalls { get; private set; }
        public List<bool> ForcedStarts { get; } = [];
        public IReadOnlyList<string>? LastDets { get; private set; }
        public IReadOnlyList<string>? LastRecs { get; private set; }
        public IReadOnlyList<string>? LastLanguages { get; private set; }
        public IReadOnlyList<string>? LastLlmModels { get; private set; }
        public string? LastActiveDet { get; private set; }
        public string? LastActiveRec { get; private set; }
        public string? LastActiveLanguage { get; private set; }
        public string? LastActiveLlm { get; private set; }

        public void Publish() => Changed?.Invoke();
        public bool NeedsSetup() { NeedsSetupCalls++; return true; }
        public SetupOcrQuestionSnapshot GetOcrQuestionSnapshot() { OcrSnapshotCalls++; return OcrSnapshot; }
        public Task<SetupLlmQuestionSnapshot> GetLlmQuestionSnapshotAsync(CancellationToken ct)
        {
            LlmSnapshotCalls++;
            return Task.FromResult(new SetupLlmQuestionSnapshot(
                LlmModels, new SetupOptionalModelPreselection(["llm-one"], ["llm-one"], "llm-one")));
        }
        public Task StartAsync(bool force, CancellationToken ct)
        {
            StartCalls++;
            ForcedStarts.Add(force);
            return Task.CompletedTask;
        }
        public Task ContinueWithOcrModelsAsync(IReadOnlyList<string> dets, string activeDet,
            IReadOnlyList<string> recs, string activeRec, CancellationToken ct)
        {
            LastDets = [.. dets]; LastActiveDet = activeDet;
            LastRecs = [.. recs]; LastActiveRec = activeRec;
            return Task.CompletedTask;
        }
        public Task ContinueWithLanguagesAsync(IReadOnlyList<string> langs, string? activeLang, CancellationToken ct)
        {
            LastLanguages = [.. langs]; LastActiveLanguage = activeLang;
            return Task.CompletedTask;
        }
        public Task ContinueWithLlmModelsAsync(IReadOnlyList<string> models, string? activeLlm, CancellationToken ct)
        {
            LastLlmModels = [.. models]; LastActiveLlm = activeLlm;
            return Task.CompletedTask;
        }
        public Task ConfirmFlavorSwitchAsync(CancellationToken ct) { FlavorConfirmations++; return Task.CompletedTask; }
        public Task SwitchToCpuFlavorAsync(CancellationToken ct) { CpuSwitches++; return Task.CompletedTask; }
        public Task RetryAsync(CancellationToken ct) { RetryCalls++; return Task.CompletedTask; }
        public void Skip() => ExitCalls++;
        public void SkipForSession() => SkippedForSession = true;
        public Task DeleteOcrModelAsync(string name, IReadOnlyCollection<string> installed,
            IReadOnlyCollection<string> engineActive, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteLlmModelAsync(string name, IReadOnlyCollection<string> installed,
            IReadOnlyCollection<string> engineActive, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NullErrorBoundaryLogger : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => ValueTask.CompletedTask;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error) Entries.Add(formatter(state, exception));
        }
    }

    private sealed class SetupTestRenderer(IServiceProvider services, ILoggerFactory loggerFactory)
        : Renderer(services, loggerFactory)
    {
        private int _renderCount;
        public int RenderCount => _renderCount;
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        public Task<TComponent> RenderAsync<TComponent>() where TComponent : IComponent =>
            Dispatcher.InvokeAsync(async () =>
            {
                var component = (TComponent)InstantiateComponent(typeof(TComponent));
                await RenderRootComponentAsync(AssignRootComponentId(component), ParameterView.Empty);
                return component;
            });

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
        {
            _renderCount++;
            return Task.CompletedTask;
        }

        protected override void HandleException(Exception exception) =>
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
}
#pragma warning restore BL0006
