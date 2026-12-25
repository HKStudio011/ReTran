using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ReTran_App.Services.Update;

namespace ReTran_App.Services.WhatsNewRuntimeSmoke;

/// <summary>Owns the opt-in local state and command channel for the real-WebView What's New fixture. Sở hữu state và kênh lệnh cục bộ opt-in cho fixture What's New trên WebView thật.</summary>
internal sealed class RuntimeSmokeControl : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string? _controlPath;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _updateGate = new();
    private IServiceProvider? _services;
    private Task? _loop;
    private Task? _updateTask;
    private string? _lastCommandId;
    private int _updateCheckCalls;
    private int _downloadCalls;

    internal RuntimeSmokeControl(string? controlPath = null)
    {
        _controlPath = controlPath;
        if (controlPath is not null && File.Exists(controlPath))
        {
            using JsonDocument initial = JsonDocument.Parse(File.ReadAllText(controlPath));
            ApplyState(initial.RootElement, publish: false);
        }
    }

    internal string CurrentVersion { get; private set; } = "0.4.0.0";
    internal string SetupState { get; private set; } = "complete";
    internal bool CaptureRunning { get; private set; }
    internal bool LlmStartupVisible { get; private set; }
    internal bool UpdateAvailable { get; private set; }
    internal int UpdateCheckCalls => Volatile.Read(ref _updateCheckCalls);
    internal int DownloadCalls => Volatile.Read(ref _downloadCalls);
    internal int ExternalRequestCalls => 0;

    internal event Action? StateChanged;

    internal void SetState(
        string? currentVersion = null,
        string? setup = null,
        bool? captureRunning = null,
        bool? llmStartupVisible = null,
        bool? updateAvailable = null)
    {
        if (currentVersion is not null)
        {
            if (!Version.TryParse(currentVersion, out _)) throw new ArgumentException("A full four-part version is required.", nameof(currentVersion));
            CurrentVersion = currentVersion;
        }
        if (setup is not null)
        {
            if (setup is not ("active" or "failed" or "complete" or "skipped"))
                throw new ArgumentException($"Unknown setup state '{setup}'.", nameof(setup));
            SetupState = setup;
        }
        if (captureRunning is bool capture) CaptureRunning = capture;
        if (llmStartupVisible is bool llm) LlmStartupVisible = llm;
        if (updateAvailable is bool available) UpdateAvailable = available;
        StateChanged?.Invoke();
    }

    internal void CountUpdateCheck() => Interlocked.Increment(ref _updateCheckCalls);
    internal void CountDownload() => Interlocked.Increment(ref _downloadCalls);

    internal void Start(IServiceProvider services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        if (_controlPath is null || _loop is not null) return;
        _loop = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        string directory = Path.GetDirectoryName(_controlPath!)!;
        Directory.CreateDirectory(directory);
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(_controlPath))
                {
                    using JsonDocument command = JsonDocument.Parse(await File.ReadAllTextAsync(_controlPath, _lifetime.Token));
                    JsonElement root = command.RootElement;
                    string? id = ReadString(root, "id");
                    if (!string.IsNullOrWhiteSpace(id) && id != _lastCommandId)
                    {
                        _lastCommandId = id;
                        await ProcessCommandAsync(id, root, directory);
                    }
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A partially replaced command file is retried on the next bounded poll.
                if (!string.IsNullOrWhiteSpace(_lastCommandId))
                    await WriteResponseAsync(directory, _lastCommandId, false, ex.Message);
            }

            try { await Task.Delay(50, _lifetime.Token); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { break; }
        }
    }

    private async Task ProcessCommandAsync(string id, JsonElement root, string directory)
    {
        string action = ReadString(root, "action") ?? "set";
        try
        {
            switch (action)
            {
                case "set":
                case "pulse":
                    ApplyState(root, publish: true);
                    break;
                case "updateStart":
                    await StartUpdateAsync();
                    break;
                case "updateCancel":
                    await CancelUpdateAsync();
                    break;
                case "toast":
                    ShowToast(root);
                    break;
                case "snapshot":
                    break;
                default:
                    throw new ArgumentException($"Unknown runtime-smoke action '{action}'.");
            }
            await WriteResponseAsync(directory, id, true, null);
        }
        catch (Exception ex)
        {
            await WriteResponseAsync(directory, id, false, ex.Message);
        }
    }

    private async Task StartUpdateAsync()
    {
        if (_services is null) throw new InvalidOperationException("The runtime-smoke controller is not started.");
        SetState(updateAvailable: true);
        IUpdateUi update = _services.GetRequiredService<IUpdateUi>();
        UpdateCheckResult result = await update.CheckOnceAsync();
        if (result != UpdateCheckResult.UpdateAvailable)
            throw new InvalidOperationException($"The local update fixture did not become available: {result}.");
        Task task = update.StartAvailableUpdate();
        lock (_updateGate) _updateTask = task;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!update.UpdateInProgress && !task.IsCompleted)
            await Task.Delay(10, timeout.Token);
        if (!update.UpdateInProgress) throw new InvalidOperationException("The real update coordinator did not enter its download state.");
    }

    private async Task CancelUpdateAsync()
    {
        if (_services is null) return;
        _services.GetRequiredService<IUpdateUi>().CancelUpdate();
        Task? task;
        lock (_updateGate)
        {
            task = _updateTask;
            _updateTask = null;
        }
        if (task is not null) await task;
    }

    private void ShowToast(JsonElement root)
    {
        if (_services is null)
            throw new InvalidOperationException("The runtime-smoke controller is not started.");
        string message = ReadString(root, "message") ?? "Runtime smoke error";
        _services.GetRequiredService<ToastService>().Show(message, ToastSeverity.Error);
    }

    private async Task WriteResponseAsync(string directory, string id, bool ok, string? error)
    {
        string response = Path.Combine(directory, $"response-{id}.json");
        string temporary = response + ".tmp";
        var payload = new
        {
            id,
            ok,
            error,
            state = Snapshot(),
        };
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(payload, JsonOptions));
        File.Move(temporary, response, overwrite: true);
    }

    private object Snapshot()
    {
        IUpdateUi? update = _services?.GetService<IUpdateUi>();
        return new
        {
            currentVersion = CurrentVersion,
            setup = SetupState,
            captureRunning = CaptureRunning,
            llmStartupVisible = LlmStartupVisible,
            updateAvailable = UpdateAvailable,
            updateCheckCalls = UpdateCheckCalls,
            downloadCalls = DownloadCalls,
            externalRequestCalls = ExternalRequestCalls,
            updateInProgress = update?.UpdateInProgress,
            updateFinalizing = update?.IsFinalizing,
            updateRelease = update?.AvailableRelease?.TagName,
        };
    }

    private void ApplyState(JsonElement root, bool publish)
    {
        string? version = ReadString(root, "currentVersion");
        string? setup = ReadString(root, "setup");
        bool? capture = ReadBool(root, "captureRunning");
        bool? llm = ReadBool(root, "llmStartupVisible");
        bool? update = ReadBool(root, "updateAvailable");
        if (!publish)
        {
            if (version is not null) CurrentVersion = Version.TryParse(version, out _) ? version : CurrentVersion;
            if (setup is "active" or "failed" or "complete" or "skipped") SetupState = setup;
            if (capture is bool initialCapture) CaptureRunning = initialCapture;
            if (llm is bool initialLlm) LlmStartupVisible = initialLlm;
            if (update is bool initialUpdate) UpdateAvailable = initialUpdate;
            return;
        }
        SetState(version, setup, capture, llm, update);
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? ReadBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
