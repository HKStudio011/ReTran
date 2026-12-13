using ReTran_App.Core;
using ReTran_App.Services.Setup;

namespace ReTran_App.Services.WhatsNewRuntimeSmoke;

/// <summary>Simulates only setup gate transitions while production Setup and shell components render them. Chỉ mô phỏng transition gate setup trong khi component Setup và shell production render chúng.</summary>
internal sealed class RuntimeSmokeSetup : ISetupWizardUi
{
    private static readonly ModelPreselect EmptyRequired = new([], [], "");
    private static readonly SetupOptionalModelPreselection EmptyOptional = new([], [], null);
    private readonly RuntimeSmokeControl _control;

    public RuntimeSmokeSetup(RuntimeSmokeControl control)
    {
        _control = control;
        _control.StateChanged += OnControlStateChanged;
    }

    public bool IsComplete => _control.SetupState == "complete";
    public bool IsRunning => _control.SetupState == "active";
    public bool SkippedForSession => _control.SetupState == "skipped";
    public SetupStep Step => _control.SetupState switch
    {
        "active" => SetupStep.Checking,
        "complete" => SetupStep.Done,
        _ => SetupStep.Failed,
    };
    public SetupMessage? Error => null;
    public SetupMessage? Notice => null;
    public IReadOnlyList<SetupCheckItem> Checks => [];
    public IReadOnlyList<SetupDownloadInfo> Downloads => [];
    public OcrFlavor Flavor => OcrFlavor.Cpu;
    public string? ActiveDet => null;
    public string? ActiveRec => null;
    public string? ActiveLang => null;
    public string? ActiveLlm => null;
    public FlavorSwitchInfo? PendingFlavorSwitch => null;
    public bool CanSwitchToCpuFlavor => false;

    public event Action? Changed;

    public bool NeedsSetup() => !IsComplete && !SkippedForSession;

    public SetupOcrQuestionSnapshot GetOcrQuestionSnapshot() => new(
        [], [], [], new Dictionary<string, float>(), [], EmptyRequired, EmptyRequired,
        EmptyOptional, new Dictionary<string, string>());

    public Task<SetupLlmQuestionSnapshot> GetLlmQuestionSnapshotAsync(CancellationToken ct = default) =>
        Task.FromResult(new SetupLlmQuestionSnapshot([], EmptyOptional));

    public Task StartAsync(bool force = false, CancellationToken ct = default)
    {
        if (force) _control.SetState(setup: "active");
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

    public void Skip()
    {
        // The fixture never exits the smoke host through a UI action.
    }

    public void SkipForSession() => _control.SetState(setup: "skipped");

    public Task DeleteOcrModelAsync(string name, IReadOnlyCollection<string> installed,
        IReadOnlyCollection<string> engineActive, CancellationToken ct = default) => Task.CompletedTask;

    public Task DeleteLlmModelAsync(string name, IReadOnlyCollection<string> installed,
        IReadOnlyCollection<string> engineActive, CancellationToken ct = default) => Task.CompletedTask;

    private void OnControlStateChanged() => Changed?.Invoke();
}
