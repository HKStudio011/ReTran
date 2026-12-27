using System.Text.Json.Nodes;
using ReTran_App.Core;

namespace ReTran_App.Services.WhatsNewRuntimeSmoke;

/// <summary>Simulates capture and LLM startup state without starting Core, OCR, a server, or external work. Mô phỏng state capture và LLM startup mà không start Core, OCR, server hay tác vụ bên ngoài.</summary>
internal sealed class RuntimeSmokePipeline : IPipelineUi
{
    private readonly RuntimeSmokeControl _control;
    private SourceSelection? _activeSource;
    private PipelineRuntimePhase _phase = PipelineRuntimePhase.Stopped;

    public RuntimeSmokePipeline(RuntimeSmokeControl control)
    {
        _control = control;
        _control.StateChanged += OnControlStateChanged;
    }

    public bool IsRunning => _phase == PipelineRuntimePhase.Running;
    public SourceSelection? ActiveSource => _phase is
        PipelineRuntimePhase.Ready or PipelineRuntimePhase.Running or PipelineRuntimePhase.Paused
        ? _activeSource
        : null;
    public PipelineRuntimeSnapshot Runtime => new(
        _phase,
        false,
        ActiveSource,
        _activeSource,
        null);
    public LlmStartupInfo? LlmStartup => _control.LlmStartupVisible
        ? new LlmStartupInfo(0, "runtime-smoke-model", "loading", null, null, null, false, null)
        {
            Generation = 1,
        }
        : null;

    public event Action? StateChanged;
    public event Action? RuntimeChanged;
    public event Action<bool, string?>? PipelineStateChanged;
    public event Action? LlmStartupChanged;

    public Task StartAsync(SourceSelection source, CancellationToken ct) =>
        SetPhaseAsync(PipelineRuntimePhase.Running, source);

    public Task StartCoreAsync(SourceSelection source, CancellationToken ct) =>
        SetPhaseAsync(PipelineRuntimePhase.Ready, source);

    public Task RunAsync(CancellationToken ct) =>
        SetPhaseAsync(PipelineRuntimePhase.Running, RequireSession());

    public Task PauseAsync(CancellationToken ct) =>
        SetPhaseAsync(PipelineRuntimePhase.Paused, RequireSession());

    public Task RestartAsync(CancellationToken ct) =>
        HasSession()
            ? SetPhaseAsync(_phase, RequireSession())
            : StartCoreAsync(new SourceSelection(false, 0, null), ct);

    public Task ReplaceSourceAsync(SourceSelection source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        return SetPhaseAsync(HasSession() ? _phase : throw new InvalidOperationException("no pipeline session to replace"), source);
    }

    private bool HasSession() => _phase is
        PipelineRuntimePhase.Ready or PipelineRuntimePhase.Running or PipelineRuntimePhase.Paused;

    private SourceSelection RequireSession() =>
        HasSession() && _activeSource is { } source
            ? source
            : throw new InvalidOperationException("no pipeline session to replace");

    public Task StopAsync(CancellationToken ct)
    {
        _activeSource = null;
        _phase = PipelineRuntimePhase.Stopped;
        _control.SetState(captureRunning: false, llmStartupVisible: false);
        return Task.CompletedTask;
    }

    private Task SetPhaseAsync(PipelineRuntimePhase phase, SourceSelection? source)
    {
        _phase = phase;
        _activeSource = source;
        _control.SetState(captureRunning: phase is PipelineRuntimePhase.Ready
            or PipelineRuntimePhase.Running
            or PipelineRuntimePhase.Paused);
        return Task.CompletedTask;
    }

    public Task<(IReadOnlyList<MonitorInfo> Monitors, IReadOnlyList<WindowInfo> Windows)> ListSourcesAsync(
        CancellationToken ct) => Task.FromResult<(IReadOnlyList<MonitorInfo>, IReadOnlyList<WindowInfo>)>(
        ([new MonitorInfo(0, "Runtime smoke monitor")], []));

    public Task<IReadOnlyList<OcrModelInfo>> ListOcrModelsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OcrModelInfo>>([]);

    public Task<IReadOnlyList<LlmModelInfo>> ListLlmModelsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<LlmModelInfo>>([]);

    public Task<LlmRuntimeStatusInfo> GetLlmRuntimeStatusAsync(CancellationToken ct, string? flavor = null) =>
        Task.FromResult(new LlmRuntimeStatusInfo(null, false, null));

    public bool IsOcrModelMissing(Exception? ex) => false;
    public bool IsLlmComponentMissing(Exception? ex) => false;

    public Task CancelLlmStartupAsync(long generation, CancellationToken ct)
    {
        if (generation == LlmStartup?.Generation) _control.SetState(llmStartupVisible: false);
        return Task.CompletedTask;
    }

    public Task DownloadOcrModelAsync(string name, CancellationToken ct) => Task.CompletedTask;
    public Task<bool> ApplyOcrPairIfIdleAsync(string det, string rec, CancellationToken ct) =>
        Task.FromResult(!IsRunning);
    public Task<IReadOnlyList<OcrParamSpec>> GetOcrConfigSchemaAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<OcrParamSpec>>([]);
    public Task<OcrConfigSetResult> SetOcrConfigAsync(
        IReadOnlyDictionary<string, JsonNode?> values, CancellationToken ct) =>
        Task.FromResult(new OcrConfigSetResult([], [], false));
    public Task DownloadLlmModelAsync(string name, CancellationToken ct) => Task.CompletedTask;
    public Task SetLlmModelAsync(string name, CancellationToken ct) => Task.CompletedTask;
    public Task<LlmRuntimeCheckInfo> CheckLlmRuntimeAsync(string flavor, CancellationToken ct) =>
        Task.FromResult(new LlmRuntimeCheckInfo(null, null));
    public Task<long> DownloadLlmRuntimeAsync(string flavor, CancellationToken ct) => Task.FromResult(0L);
    public Task<LlmServerStatusInfo> GetLlmServerStatusAsync(CancellationToken ct) =>
        Task.FromResult(new LlmServerStatusInfo("stopped", null, null, 0, "stopped", null, null, null, false));

    private void OnControlStateChanged()
    {
        if ((_phase is PipelineRuntimePhase.Stopped or PipelineRuntimePhase.Error)
            && _control.CaptureRunning)
        {
            _phase = PipelineRuntimePhase.Running;
        }
        else if (HasSession() && !_control.CaptureRunning)
        {
            _phase = PipelineRuntimePhase.Stopped;
            _activeSource = null;
        }

        StateChanged?.Invoke();
        RuntimeChanged?.Invoke();
        PipelineStateChanged?.Invoke(IsRunning, null);
        LlmStartupChanged?.Invoke();
    }
}
