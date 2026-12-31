using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.Setup;

/// <summary>
/// Tests for <see cref="SetupCoordinator"/>: the first-run wizard state machine — retry ×3 on the
/// soft steps with the hard ones (Checking, VerifyingFiles) going straight to Failed without retry,
/// resume from <c>setup.json</c> (done steps skipped, language never re-asked), the Amendment-A2
/// flavor-switch pause (a different installed flavor must NOT be synced before the user confirms),
/// the GPU compute-capability gate on <c>sidecar.device</c> (CC &lt; 7.5 ⇒ distinct failure plus a
/// CPU-switch entry point that loops back into a <c>--group cpu</c> sync), and R59 full re-sync
/// retries when a failed sync leaves no venv behind. Every dependency is faked: an arg-aware process
/// runner behind the real <see cref="UvSyncRunner"/> (the same pattern as UvSyncRunnerTests), a
/// recording <see cref="ISetupCoreBridge"/>, and injected funcs for disk/network/file checks; state
/// and settings live in temp files.
/// Test cho <see cref="SetupCoordinator"/>: máy trạng thái wizard chạy lần đầu — retry ×3 ở các bước
/// mềm trong khi các bước cứng (Checking, VerifyingFiles) fail thẳng không retry, resume từ
/// <c>setup.json</c> (skip bước đã done, không hỏi lại ngôn ngữ), bước dừng xác nhận đổi flavor theo
/// Amendment A2 (flavor đang cài khác flavor đã check thì KHÔNG được sync trước khi user xác nhận),
/// cổng compute capability GPU trên verb <c>sidecar.device</c> (CC &lt; 7.5 ⇒ lỗi riêng kèm entry point
/// chuyển CPU, vòng lại bước sync <c>--group cpu</c>), và retry full re-sync theo R59 khi sync fail để
/// lại không venv. Mọi dependency đều là fake: process runner phân biệt tham số đứng sau
/// <see cref="UvSyncRunner"/> thật (pattern của UvSyncRunnerTests), <see cref="ISetupCoreBridge"/> ghi
/// lại calls, funcs inject cho đĩa/mạng/file; state và settings nằm trong file temp.
/// </summary>
public class SetupCoordinatorTests : IDisposable
{
    private const long GB = 1024L * 1024 * 1024;

    // Message wizard giờ là key + args (SetupMessage) — helper resolve đúng như UI (I18nService, VI)
    // để các assert chuỗi hiện có vẫn kiểm tra nguyên văn thông điệp người dùng thấy.
    private static string Text(SetupMessage? message)
    {
        var i18n = new I18nService();
        i18n.Set("vi");
        return message is null ? string.Empty : i18n.Fmt(message.Key, message.Args.ToArray());
    }

    // Chuỗi WMI đo thật trên máy dev (branch 16 ⇒ họ 6xx, driver 617.42 ≥ sàn 576.02) ⇒ flavor GPU.
    // Measured on the dev machine (branch 16 ⇒ 6xx family, driver 617.42 ≥ the 576.02 floor) ⇒ GPU.
    private static readonly VideoAdapterInfo NvidiaCurrent =
        new("NVIDIA GeForce RTX 5060 Ti", true, "32.0.16.1742");

    private readonly string _dir;
    private readonly string _setupJson;
    private readonly string _settingsJson;
    private readonly string _deletionJson;
    private readonly FakeUv _uvFake;
    private readonly UvSyncRunner _syncRunner;
    private readonly FakeCoreBridge _bridge;
    private readonly AppSettingsService _settings;

    private bool _closeAppCalled;
    private int _changedCount;

    public SetupCoordinatorTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"retran-setupcoord-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _setupJson = Path.Combine(_dir, "setup.json");
        _settingsJson = Path.Combine(_dir, "settings.json");
        _deletionJson = Path.Combine(_dir, "model-deletion.json");
        _uvFake = new FakeUv();
        _syncRunner = new UvSyncRunner(
            _uvFake, @"C:\retran-test-fake\runtimes\win-x64\uv.exe", Path.Combine(_dir, "ReTran.OCR"));
        _bridge = new FakeCoreBridge();
        _settings = new AppSettingsService(_settingsJson);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────────────

    private static IVideoAdapterSource Adapters(params VideoAdapterInfo[] items) => new FakeAdapters(items);

    private static string ReadArtifactText(string path)
    {
        if (path.EndsWith("llm-models.json", StringComparison.Ordinal))
        {
            return $$"""
                [{"name":"{{FakeCoreBridge.LlmCatalogNames[0]}}","file":"{{FakeCoreBridge.LlmCatalogNames[0]}}.gguf"},{"name":"{{FakeCoreBridge.LlmCatalogNames[1]}}","file":"{{FakeCoreBridge.LlmCatalogNames[1]}}.gguf"}]
                """;
        }
        if (path.EndsWith("runtime.json", StringComparison.Ordinal))
            return """{"tag":"b7234","flavor":"cuda"}""";
        return File.ReadAllText(path);
    }

    /// <summary>
    /// Builds a coordinator over the shared fakes; state and settings point at temp files, model
    /// polling runs at 10 ms so download tests finish in milliseconds. The host-reachability seam
    /// answers "reachable" by default; tests may replace it to hold the Checking step open. The
    /// download window (shared by the OCR-model and llm-runtime steps) defaults to 5 s; a test can
    /// shrink it to keep a never-finishing download cheap. The model-dir seam reports every model
    /// installed by default, so reconcile-driven reruns stay a no-op unless a test opts in.
    /// Dựng coordinator trên các fake chung; state và settings trỏ file temp, poll model chạy 10 ms
    /// để test download kết thúc trong vài mili-giây. Seam probe mạng mặc định trả lời "tới được";
    /// test có thể thay nó để giữ bước Checking mở ra. Cửa sổ tải (dùng chung cho bước tải model OCR
    /// và runtime LLM) mặc định 5 s; test có thể thu nhỏ để lượt tải không bao giờ xong chạy rẻ. Seam
    /// dò thư mục model mặc định báo mọi model đã cài, nên reconcile chỉ hành động khi test tự chỉ định.
    /// Seam cờ engine OCR mặc định là sidecar (hermetic — không đọc config.json thật của máy dev).
    /// </summary>
    private SetupCoordinator NewCoordinator(
        IVideoAdapterSource? adapters = null,
        Func<string, long>? diskFree = null,
        Func<string, bool>? isHostReachable = null,
        Func<string, bool>? fileExists = null,
        TimeSpan? modelDownloadTimeout = null,
        Func<string, int>? countModelEntries = null,
        Func<string, bool>? modelDirExists = null,
        Func<string, string>? readText = null,
        string? llmRoot = null,
        string? deletionJournalPath = null,
        TimeSpan? modelPollInterval = null,
        ILogger<SetupCoordinator>? logger = null,
        Func<SetupState>? stateFactory = null,
        Func<string, HashSet<string>>? scanInstalledModels = null,
        Func<CancellationToken, Task<IReadOnlyList<LlmModelInfo>>>? listLlmModels = null,
        Func<bool>? isOnnxEngine = null)
    {
        var coordinator = new SetupCoordinator(
            adapters ?? Adapters(NvidiaCurrent),
            diskFree ?? (_ => 100 * GB),
            isHostReachable ?? (_ => true),
            _syncRunner,
            _bridge,
            _settings,
            () => _closeAppCalled = true,
            stateFactory: stateFactory ?? (() => SetupState.Load(_setupJson)),
            fileExists: fileExists ?? (path => !path.EndsWith(".partial", StringComparison.Ordinal)),
            countModelEntries: countModelEntries ?? (_ => 0),
            modelDirExists: modelDirExists ?? (_ => true),
            readText: readText ?? ReadArtifactText,
            llmRoot: llmRoot,
            deletionJournalPath: deletionJournalPath ?? _deletionJson,
            modelPollInterval: modelPollInterval ?? TimeSpan.FromMilliseconds(10),
            modelDownloadTimeout: modelDownloadTimeout ?? TimeSpan.FromSeconds(5),
            logger: logger,
            scanInstalledModels: scanInstalledModels,
            listLlmModels: listLlmModels,
            // Hermetic: test không được đọc core\config.json THẬT của máy dev — một flag onnx
            // trên máy dev sẽ đổi hành vi cả vec test sidecar path.
            // Hermetic: tests must not read the dev machine's REAL core\config.json — an onnx flag
            // there would change the whole sidecar-path test vector.
            isOnnxEngine: isOnnxEngine ?? (() => false));
        coordinator.Changed += () => Interlocked.Increment(ref _changedCount);
        return coordinator;
    }

    private void WriteSetupJson(string json) => File.WriteAllText(_setupJson, json);

    private void WriteSettingsJson(string json) => File.WriteAllText(_settingsJson, json);

    private void WriteCompleteSetup(
        string[]? dets = null,
        string? activeDet = null,
        string[]? recs = null,
        string? activeRec = null,
        string[]? llmModels = null,
        string? activeLlm = null)
    {
        SetupState state = SetupState.Load(_setupJson) with
        {
            Flavor = "gpu",
            Language = "vi",
            Dets = [.. dets ?? [FakeCoreBridge.DetModel]],
            ActiveDet = activeDet ?? FakeCoreBridge.DetModel,
            Recs = [.. recs ?? [FakeCoreBridge.RecModel]],
            ActiveRec = activeRec ?? FakeCoreBridge.RecModel,
            Langs = [],
            ActiveLang = null,
            LlmModels = [.. llmModels ?? []],
            ActiveLlm = activeLlm,
            Steps = new Dictionary<string, string>
            {
                ["checking"] = "done",
                ["choosingocrmodels"] = "done",
                ["choosinglanguages"] = "done",
                ["choosingllmmodels"] = "done",
                ["verifyingfiles"] = "done",
                ["syncing"] = "done",
                ["verifyingsidecar"] = "done",
                ["downloadingllmruntime"] = "done",
                ["downloadingmodels"] = "done",
                ["applying"] = "done",
            },
            IsComplete = true,
        };
        state.Save();
    }

    /// <summary>
    /// True when a model-dir probe path points AT the named model's directory (the probe receives the
    /// full combined path, not the bare model name).
    /// Đúng khi path của seam dò trỏ ĐÚNG thư mục model tên đó (seam nhận full path đã ghép, không
    /// phải tên model trần).
    /// </summary>
    private static bool HasModelDir(string path, string name) =>
        path.EndsWith(Path.DirectorySeparatorChar + name, StringComparison.Ordinal);

    private SetupState ReadSetupJson() => SetupState.Load(_setupJson);

    /// <summary>
    /// The flavor a recorded uv sync call installed — also asserts the exact Amendment-A2 argv shape
    /// (one frozen group sync, nothing else).
    /// Flavor mà lệnh uv sync đã ghi nhận cài — đồng thời assert đúng hình dạng argv A2 (một group sync
    /// --frozen duy nhất, không thêm gì khác).
    /// </summary>
    private static OcrFlavor FlavorOfSyncCall(string[] args)
    {
        Assert.Equal("sync", args[0]);
        Assert.Equal("--no-default-groups", args[1]);
        Assert.Equal("--group", args[2]);
        Assert.Equal("--frozen", args[4]);
        return args[3] == "gpu" ? OcrFlavor.Gpu : OcrFlavor.Cpu;
    }

    // ── brief: bước cơ bản của máy trạng thái ─────────────────────────────────────────────────────

    [Fact]
    public async Task Start_NoLanguages_PausesAtChoosingLanguages()
    {
        // Model det/rec đã trả lời (file 16-11, migrate tự động); màn Ngôn ngữ còn thiếu ⇒ pause kế
        // tiếp là ChoosingLanguages — không còn màn "chọn ngôn ngữ chính".
        WriteSetupJson("""{"flavor":"gpu","tiers":["small"],"activeTier":"small"}""");
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.ChoosingLanguages, coordinator.Step);
        Assert.Equal(OcrFlavor.Gpu, coordinator.Flavor);
        Assert.Null(coordinator.Error);
        // Checking passed and was persisted; the wizard now waits for the language answers.
        // Checking đạt và đã lưu; wizard chờ trả lời màn Ngôn ngữ.
        SetupState state = ReadSetupJson();
        Assert.Equal("gpu", state.Flavor);
        Assert.Null(state.Langs);
        Assert.Equal("done", state.Steps!["checking"]);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
    }

    [Fact]
    public async Task FailedStep_RetriesThreeTimes_ThenFails()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        for (int i = 0; i < SetupCoordinator.MaxRetries + 1; i++)
            _uvFake.SyncResults.Enqueue((1, $"sync-fail-{i + 1}"));
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.NotNull(coordinator.Error);
        // 1 initial attempt + MaxRetries (3) retries = exactly 4 uv sync calls.
        // 1 lần thử đầu + MaxRetries (3) lần retry = đúng 4 lệnh uv sync.
        Assert.Equal(SetupCoordinator.MaxRetries + 1, _uvFake.SyncCalls.Count);
        Assert.Empty(_bridge.Calls); // never reached the sidecar step / chưa tới bước sidecar
    }

    [Fact]
    public async Task Retry_RestartsAttemptCounter()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        for (int i = 0; i < SetupCoordinator.MaxRetries + 1; i++)
            _uvFake.SyncResults.Enqueue((1, "fail"));
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Equal(SetupCoordinator.MaxRetries + 1, _uvFake.SyncCalls.Count);

        // The next attempt succeeds: the counter restarts from zero (no cap carried over).
        // Lần thử kế thành công: bộ đếm khởi động lại từ đầu (không mang trần cũ sang).
        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(SetupCoordinator.MaxRetries + 2, _uvFake.SyncCalls.Count); // 4 failed + 1 ok
    }

    [Fact]
    public async Task Resume_SkipsDoneSteps_KeepsLanguage()
    {
        // Everything through VerifyingSidecar is done and the language was already answered
        // (Review Focus #3): resume must not re-sync nor ask again.
        // Mọi thứ tới VerifyingSidecar đã xong và ngôn ngữ đã được trả lời (Review Focus #3):
        // resume không được sync lại hay hỏi lại.
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "ko",
              "tiers": ["small"],
              "activeTier": "small",
              "extraLangs": [],
              "llmModels": [],
              "steps": {
                "checking": "done",
                "choosinglanguage": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done"
              }
            }
            """);
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Single(_uvFake.SyncCalls); // BA 17-11: Syncing luôn chạy thật (verify/sửa venv)
        SetupState state = ReadSetupJson();
        Assert.Equal("ko", state.Language);
        Assert.True(state.IsComplete);
    }

    [Fact]
    public async Task AllModelsAlreadyInstalled_StillWritesSettingsPair()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Empty(_bridge.Downloaded); // nothing to download / không có gì để tải
        AppSettings settings = _settings.Load();
        // Review Focus #5: Applying ALWAYS writes the pair, even when nothing was downloaded.
        // Review Focus #5: bước Applying LUÔN ghi cặp model, kể cả khi không tải model nào.
        Assert.Equal(FakeCoreBridge.DetModel, settings.OcrDet);
        Assert.Equal(FakeCoreBridge.RecModel, settings.OcrRec);
    }

    [Fact]
    public async Task PartialModel_IsDownloadedAgain_OnResume()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        // det installed; rec carries a .partial marker ⇒ the catalog reports installed=false.
        // det đã cài; rec còn marker .partial ⇒ catalog báo installed=false.
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        // Only the missing model is requested again (Review Focus #2 — idempotent on the sidecar).
        // Chỉ model thiếu mới được yêu cầu tải lại (Review Focus #2 — idempotent phía sidecar).
        Assert.Equal([FakeCoreBridge.RecModel], _bridge.Downloaded);
    }

    [Fact]
    public async Task VerifyFiles_MissingUv_GoesToFailed_WithoutRetry()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        // uv.exe is present while Checking runs (probe #1) but gone by VerifyingFiles (probe #2):
        // the AV/SmartScreen quarantine window between the two steps.
        // uv.exe còn nguyên khi Checking chạy (lần dò #1) nhưng biến mất tới lúc VerifyingFiles
        // (lần dò #2): cửa sổ cách ly AV/SmartScreen giữa hai bước.
        int uvProbes = 0;
        Func<string, bool> fileExists = path =>
            path.EndsWith("uv.exe", StringComparison.OrdinalIgnoreCase) ? ++uvProbes == 1 : true;
        var coordinator = NewCoordinator(fileExists: fileExists);

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.NotNull(coordinator.Error);
        Assert.Contains("giải nén lại zip", Text(coordinator.Error), StringComparison.Ordinal);
        // Hard-fail step: exactly one VerifyingFiles probe (no auto-retry), nothing downstream ran.
        // Bước fail cứng: đúng 1 lần dò của VerifyingFiles (không retry tự động), không bước nào sau chạy.
        Assert.Equal(2, uvProbes);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
    }

    [Fact]
    public async Task Check_FailHard_GoesToFailed_Directly()
    {
        var coordinator = NewCoordinator(diskFree: _ => 1 * GB); // the GPU flavor needs 8 GB

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.NotNull(coordinator.Error);
        Assert.Contains("GB", Text(coordinator.Error), StringComparison.Ordinal);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
        // A hard Checking failure persists no "done" step at all.
        // Check fail cứng không lưu bất kỳ bước "done" nào.
        Assert.False(File.Exists(_setupJson));
    }

    [Fact]
    public async Task Check_FailHard_RetryRerunsTheGate_FromTheTop()
    {
        // Disk starts below the GPU floor (hard fail), then recovers: RetryAsync must re-run Checking
        // from the top — NOT jump into the pipeline at a later step.
        long freeBytes = 1 * GB;
        var coordinator = NewCoordinator(diskFree: _ => freeBytes);

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.Failed, coordinator.Step);

        freeBytes = 100 * GB; // the user freed space
        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step); // re-ran Checking, now waiting on the det/rec answer
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
    }

    [Fact]
    public async Task Check_FailHard_RetryWithPersistedLanguage_ProceedsIntoPipeline()
    {
        // Regression (review of b2fb834): the Checking retry branch used to fall through to
        // RunPipelineAsync(Checking) — Array.IndexOf returns -1 for a non-pipeline step, and
        // PipelineSteps[-1] throws IndexOutOfRangeException. Trigger: language already answered →
        // re-run Setup → Checking hard-fails (e.g. full disk) → user fixes it → clicks "Thử lại".
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        long freeBytes = 1 * GB; // below the GPU floor ⇒ Checking hard-fails
        var coordinator = NewCoordinator(diskFree: _ => freeBytes);

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.Failed, coordinator.Step);

        freeBytes = 100 * GB; // the user freed space, then retries
        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        // Must NOT throw — and must actually proceed into the pipeline (the first steps ran).
        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Single(_uvFake.SyncCalls); // VerifyingFiles passed ⇒ Syncing really ran
        Assert.Equal(OcrFlavor.Gpu, FlavorOfSyncCall(_uvFake.SyncCalls[0]));
    }

    [Fact]
    public async Task Skip_CallsCloseApp()
    {
        var coordinator = NewCoordinator();
        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step); // máy chưa trả lời gì → dừng ở màn det/rec

        coordinator.Skip();

        Assert.True(_closeAppCalled);
        // Skip writes no state: the language is still unanswered on disk (spec §3.6).
        // Skip không ghi state gì thêm: ngôn ngữ vẫn chưa được trả lời trên đĩa (spec §3.6).
        Assert.Null(ReadSetupJson().Language);
    }

    [Fact]
    public async Task Changed_FiresAfterStateChanges()
    {
        var coordinator = NewCoordinator();
        int before = _changedCount;

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        int afterStart = _changedCount;
        Assert.True(afterStart > before, "Changed must fire while the wizard moves Checking → ChoosingOcrModels");

        await coordinator.ContinueWithOcrModelsAsync([FakeCoreBridge.DetModel], FakeCoreBridge.DetModel,
            [FakeCoreBridge.RecModel], FakeCoreBridge.RecModel, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLanguages, coordinator.Step);
        await coordinator.ContinueWithLanguagesAsync([], null, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLlmModels, coordinator.Step);
        await coordinator.ContinueWithLlmModelsAsync([], null, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.True(_changedCount > afterStart, "Changed must fire on every subsequent step transition through Done");
    }

    // ── Tier OCR + ngôn ngữ bổ sung (2026-11-16 — màn A trước ngôn ngữ, màn B sau) ────────────────

    [Fact]
    public async Task Start_NoAnswers_PausesAtOcrModels()
    {
        // File cũ chỉ có language: lượt chạy đầu sau update hỏi màn det/rec trước — chưa tải gì,
        // chưa gọi sidecar.
        WriteSetupJson("""{"flavor":"gpu","language":"vi"}""");
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);
        Assert.Null(coordinator.ActiveDet);
        Assert.Null(ReadSetupJson().Dets);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
    }

    [Fact]
    public async Task Flow_Order_ModelsThenLanguagesThenLlm()
    {
        // Máy sạch: det/rec → Ngôn ngữ → LLM → pipeline tới Done; tải đủ cặp model.
        WriteSetupJson("""{"flavor":"gpu"}""");
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);

        await coordinator.ContinueWithOcrModelsAsync([FakeCoreBridge.DetModel], FakeCoreBridge.DetModel,
            [FakeCoreBridge.RecModel], FakeCoreBridge.RecModel, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLanguages, coordinator.Step);
        Assert.Equal(FakeCoreBridge.DetModel, coordinator.ActiveDet);

        await coordinator.ContinueWithLanguagesAsync([], null, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLlmModels, coordinator.Step);

        await coordinator.ContinueWithLlmModelsAsync([], null, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.Done, coordinator.Step);

        // Marker pre-pipeline được lưu (không hỏi lại) + downloads đủ cặp.
        SetupState state = ReadSetupJson();
        Assert.Equal("done", state.Steps!["choosingocrmodels"]);
        Assert.Equal("done", state.Steps["choosinglanguages"]);
        Assert.Equal("done", state.Steps["choosingllmmodels"]);
        Assert.Equal(new[] { FakeCoreBridge.DetModel }, state.Dets);
        Assert.Equal(FakeCoreBridge.RecModel, state.ActiveRec);
        Assert.Equal([FakeCoreBridge.DetModel, FakeCoreBridge.RecModel], _bridge.Downloaded);
    }

    [Fact]
    public async Task ContinueModels_ZeroDet_Throws()
    {
        var coordinator = NewCoordinator();

        await Assert.ThrowsAsync<ArgumentException>(
            () => coordinator.ContinueWithOcrModelsAsync([], FakeCoreBridge.DetModel,
                [FakeCoreBridge.RecModel], FakeCoreBridge.RecModel, TestContext.Current.CancellationToken));

        Assert.False(File.Exists(_setupJson)); // validate trước khi chạy → không ghi state
    }

    [Fact]
    public async Task ContinueModels_ZeroRec_Throws()
    {
        var coordinator = NewCoordinator();

        await Assert.ThrowsAsync<ArgumentException>(
            () => coordinator.ContinueWithOcrModelsAsync([FakeCoreBridge.DetModel], FakeCoreBridge.DetModel,
                [], FakeCoreBridge.RecModel, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ContinueModels_BadActive_Throws()
    {
        var coordinator = NewCoordinator();

        await Assert.ThrowsAsync<ArgumentException>(
            () => coordinator.ContinueWithOcrModelsAsync(
                [FakeCoreBridge.DetModel], "PP-OCRv6_medium_det",
                [FakeCoreBridge.RecModel], FakeCoreBridge.RecModel, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ContinueLanguages_BadLang_Throws()
    {
        var coordinator = NewCoordinator();

        await Assert.ThrowsAsync<ArgumentException>(
            () => coordinator.ContinueWithLanguagesAsync(["xx"], null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ContinueLanguages_BadActive_Throws()
    {
        var coordinator = NewCoordinator();

        await Assert.ThrowsAsync<ArgumentException>(
            () => coordinator.ContinueWithLanguagesAsync(
                ["korean_PP-OCRv5_mobile_rec"], "cyrillic_PP-OCRv5_mobile_rec",
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ContinueLlm_BadActive_Throws()
    {
        var coordinator = NewCoordinator();

        await Assert.ThrowsAsync<ArgumentException>(
            () => coordinator.ContinueWithLlmModelsAsync(["m1"], "m2", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ContinueLlm_Choices_ClearsDownloadMarkers()
    {
        // Máy đã setup (marker tải done); bước 4 chưa trả lời → trả lời CÓ chọn ⇒ marker bước 8/9
        // phải được xoá để chạy lại (tải bù runtime + GGUF) — spec §10.
        WriteSetupJson("""{"flavor":"cpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"steps":{"checking":"done","choosingocrtier":"done","choosinglanguage":"done","choosingextralanguages":"done","verifyingfiles":"done","syncing":"done","verifyingsidecar":"done","downloadingllmruntime":"done","downloadingmodels":"done","applying":"done"}}""");
        var coordinator = NewCoordinator(adapters: Adapters());

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLlmModels, coordinator.Step);

        await coordinator.ContinueWithLlmModelsAsync(["Hy-MT2-1.8B-UD-Q4_K_XL"], "Hy-MT2-1.8B-UD-Q4_K_XL",
            TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        // Bước 8 chạy lại (tải runtime) thay vì skip theo marker cũ.
        Assert.Equal(["cpu"], _bridge.LlmRuntimeDownloads);
        // Bước 9 chạy lại: tải OCR còn thiếu + GGUF đã chọn.
        Assert.Equal(["Hy-MT2-1.8B-UD-Q4_K_XL"], _bridge.LlmDownloaded);
    }

    [Fact]
    public void ActiveProps_Exposed()
    {
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "ko",
              "tiers": ["small", "medium"],
              "activeTier": "medium",
              "extraLangs": ["ru"],
              "llmModels": ["Hy-MT2-1.8B-UD-Q4_K_XL"],
              "activeLlm": "Hy-MT2-1.8B-UD-Q4_K_XL"
            }
            """);

        var coordinator = NewCoordinator();

        Assert.Equal("PP-OCRv6_medium_det", coordinator.ActiveDet);
        Assert.Equal("PP-OCRv6_medium_rec", coordinator.ActiveRec);
        Assert.Equal("korean_PP-OCRv5_mobile_rec", coordinator.ActiveLang);
        Assert.Equal("Hy-MT2-1.8B-UD-Q4_K_XL", coordinator.ActiveLlm);
    }

    [Fact]
    public async Task Flow_AllAnswered_SkipsPauses()
    {
        // Máy đã setup (answers + mọi marker done, chưa isComplete): lượt chạy đi thẳng tới Done —
        // không pause, không hỏi lại màn nào. BA 17-11: Syncing + VerifyingSidecar + 2 bước tải
        // LUÔN thực thi (sync thật; các bước tải bỏ qua phần đắt vì model đã cài thật).
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "vi",
              "tiers": ["small"],
              "activeTier": "small",
              "extraLangs": [],
              "llmModels": [],
              "steps": {
                "checking": "done",
                "choosingocrtier": "done",
                "choosinglanguage": "done",
                "choosingextralanguages": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Single(_uvFake.SyncCalls); // Syncing luôn chạy thật (BA 17-11)
        Assert.Empty(_bridge.Downloaded); // model đã cài thật → không tải lại
        Assert.Empty(_bridge.LlmRuntimeDownloads);
        // VerifyingSidecar LUÔN verify lại từ BA 17-11 (phiên mới không thể coi Core của phiên cũ còn sống).
        Assert.Contains(_bridge.Calls, c => c.Method == "sidecar.ping");
        Assert.DoesNotContain(_bridge.Calls, c => c.Method == "ocr.models.download");
        Assert.DoesNotContain(_bridge.Calls, c => c.Method.StartsWith("llm.runtime", StringComparison.Ordinal));
    }

    // ── Tải theo lựa chọn + Applying + reconcile (2026-11-16, Review Focus #3/#4/#5) ───────────────

    [Fact]
    public async Task DownloadSet_V2_TiersLegacyLlm()
    {
        // Tick det/rec small, tick tiếng Hàn ở bước 3, chọn 1 LLM ⇒ tải đủ 3 model OCR + 1 GGUF.
        WriteSetupJson("""
            {
              "flavor": "cpu",
              "language": "vi",
              "dets": ["PP-OCRv6_small_det"],
              "activeDet": "PP-OCRv6_small_det",
              "recs": ["PP-OCRv6_small_rec"],
              "activeRec": "PP-OCRv6_small_rec",
              "langs": ["korean_PP-OCRv5_mobile_rec"],
              "activeLang": null,
              "llmModels": ["Hy-MT2-1.8B-UD-Q4_K_XL"],
              "activeLlm": "Hy-MT2-1.8B-UD-Q4_K_XL"
            }
            """);
        var coordinator = NewCoordinator(adapters: Adapters()); // máy không NVIDIA → flavor CPU

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(
            new[] { "PP-OCRv6_small_det", "PP-OCRv6_small_rec", "korean_PP-OCRv5_mobile_rec" },
            _bridge.Downloaded);
        Assert.Equal(["Hy-MT2-1.8B-UD-Q4_K_XL"], _bridge.LlmDownloaded);
    }

    [Fact]
    public async Task DownloadSet_SkipsInstalled()
    {
        // Model có cả trên đĩa (seam) lẫn trong catalog (RPC) → không gọi download.
        WriteSetupJson("""{"flavor":"cpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        var coordinator = NewCoordinator(
            adapters: Adapters(),
            modelDirExists: path => HasModelDir(path, FakeCoreBridge.DetModel) || HasModelDir(path, FakeCoreBridge.RecModel));

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Empty(_bridge.Downloaded);
    }

    [Fact]
    public async Task Applying_TierAwarePair()
    {
        // auto + activeTier medium → cặp medium/medium; main ngoài phủ (ko) + tiny → tiny_det + korean rec.
        WriteSetupJson("""{"flavor":"cpu","language":"auto","tiers":["medium"],"activeTier":"medium","extraLangs":[],"llmModels":[]}""");
        var coordinator = NewCoordinator(adapters: Adapters());

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        AppSettings settings = _settings.Load();
        Assert.Equal("PP-OCRv6_medium_det", settings.OcrDet);
        Assert.Equal("PP-OCRv6_medium_rec", settings.OcrRec);

        WriteSetupJson("""{"flavor":"cpu","language":"ko","tiers":["tiny"],"activeTier":"tiny","extraLangs":[],"llmModels":[]}""");
        var second = NewCoordinator(adapters: Adapters());

        await second.StartAsync(ct: TestContext.Current.CancellationToken);

        settings = _settings.Load();
        Assert.Equal("PP-OCRv6_tiny_det", settings.OcrDet);
        Assert.Equal("korean_PP-OCRv5_mobile_rec", settings.OcrRec);
    }

    [Fact]
    public async Task Reconcile_MissingModel_ClearsDownload()
    {
        // Máy đã setup đủ marker; riêng medium_rec biến mất khỏi đĩa → chỉ bước tải chạy lại (tải bù).
        WriteSetupJson("""
            {
              "flavor": "cpu",
              "language": "vi",
              "tiers": ["small", "medium"],
              "activeTier": "medium",
              "extraLangs": [],
              "llmModels": [],
              "steps": {
                "checking": "done",
                "choosingocrtier": "done",
                "choosinglanguage": "done",
                "choosingextralanguages": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        WriteSettingsJson("""{"provider":"google","src":"auto","dst":"vi","ocrDet":"PP-OCRv6_medium_det","ocrRec":"PP-OCRv6_medium_rec"}""");
        var coordinator = NewCoordinator(
            adapters: Adapters(),
            modelDirExists: path => !HasModelDir(path, "PP-OCRv6_medium_rec"));

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Contains("PP-OCRv6_medium_rec", _bridge.Downloaded);
        Assert.Single(_uvFake.SyncCalls);             // BA 17-11: Syncing luôn chạy thật
        Assert.Empty(_bridge.LlmRuntimeDownloads);
        Assert.Equal("done", ReadSetupJson().Steps!["downloadingmodels"]);
    }

    [Fact]
    public async Task Reconcile_PairMismatch_ClearsApplying()
    {
        _bridge.Installed.Add("PP-OCRv6_small_det");
        _bridge.Installed.Add("PP-OCRv6_small_rec");
        _bridge.Installed.Add("PP-OCRv6_medium_det");
        _bridge.Installed.Add("PP-OCRv6_medium_rec");
        // Settings đang trỏ tiny, answers nói medium (model đủ trên đĩa) → chỉ bước áp dụng chạy lại.
        WriteSetupJson("""
            {
              "flavor": "cpu",
              "language": "vi",
              "tiers": ["small", "medium"],
              "activeTier": "medium",
              "extraLangs": [],
              "llmModels": [],
              "steps": {
                "checking": "done",
                "choosingocrtier": "done",
                "choosinglanguage": "done",
                "choosingextralanguages": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        WriteSettingsJson("""{"provider":"google","src":"auto","dst":"vi","ocrDet":"PP-OCRv6_tiny_det","ocrRec":"PP-OCRv6_tiny_rec"}""");
        var coordinator = NewCoordinator(adapters: Adapters());

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        AppSettings settings = _settings.Load();
        Assert.Equal("PP-OCRv6_medium_det", settings.OcrDet);
        Assert.Equal("PP-OCRv6_medium_rec", settings.OcrRec);
        Assert.Empty(_bridge.Downloaded); // model đủ (seam mặc định true) → không tải gì
    }

    [Fact]
    public async Task Reconcile_AllPresent_NoClears()
    {
        _bridge.Installed.Add("PP-OCRv6_small_det");
        _bridge.Installed.Add("PP-OCRv6_small_rec");
        // Khớp hết: đủ model + cặp đúng → không clear marker nào; lượt chạy đi thẳng (pass-through).
        WriteSetupJson("""
            {
              "flavor": "cpu",
              "language": "vi",
              "tiers": ["small"],
              "activeTier": "small",
              "extraLangs": [],
              "llmModels": [],
              "steps": {
                "checking": "done",
                "choosingocrtier": "done",
                "choosinglanguage": "done",
                "choosingextralanguages": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        var coordinator = NewCoordinator(adapters: Adapters());
        _bridge.Installed.Add("PP-OCRv6_small_det");
        _bridge.Installed.Add("PP-OCRv6_small_rec");

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        SetupState state = ReadSetupJson();
        Assert.Equal("done", state.Steps!["downloadingmodels"]);
        Assert.Equal("done", state.Steps["applying"]);
        // Marker được giữ (không clear); VerifyingSidecar vẫn verify lại (BA 17-11) nên Calls có
        // ping/list - phần đắt cần bỏ qua là DOWNLOAD, assert ở đó.
        Assert.DoesNotContain(_bridge.Calls, c => c.Method == "ocr.models.download");
    }

    [Fact]
    public async Task Applying_V2_PairAndLlmActive()
    {
        // activeLang (korean) thắng rec v6 khi Applying; activeLlm ghi settings + gọi llm.models.set.
        WriteSetupJson("""
            {
              "flavor": "cpu",
              "language": "vi",
              "dets": ["PP-OCRv6_medium_det"],
              "activeDet": "PP-OCRv6_medium_det",
              "recs": ["PP-OCRv6_medium_rec"],
              "activeRec": "PP-OCRv6_medium_rec",
              "langs": ["korean_PP-OCRv5_mobile_rec"],
              "activeLang": "korean_PP-OCRv5_mobile_rec",
              "llmModels": ["Hy-MT2-7B-Q5_K_M"],
              "activeLlm": "Hy-MT2-7B-Q5_K_M"
            }
            """);
        var coordinator = NewCoordinator(adapters: Adapters());

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        AppSettings settings = _settings.Load();
        Assert.Equal("PP-OCRv6_medium_det", settings.OcrDet);
        Assert.Equal("korean_PP-OCRv5_mobile_rec", settings.OcrRec);
        Assert.Equal("Hy-MT2-7B-Q5_K_M", settings.LlmActiveModel);
        Assert.Equal(["Hy-MT2-7B-Q5_K_M"], _bridge.LlmSetCalls);
    }

    [Fact]
    public async Task Applying_LlmSetFails_StillWritesSettings()
    {
        // llm.models.set từ chối (Core coi model chưa cài) ⇒ best-effort: settings vẫn ghi, không Failed.
        WriteSetupJson("""
            {
              "flavor": "cpu",
              "language": "vi",
              "dets": ["PP-OCRv6_small_det"],
              "activeDet": "PP-OCRv6_small_det",
              "recs": ["PP-OCRv6_small_rec"],
              "activeRec": "PP-OCRv6_small_rec",
              "langs": [],
              "llmModels": ["Hy-MT2-1.8B-UD-Q4_K_XL"],
              "activeLlm": "Hy-MT2-1.8B-UD-Q4_K_XL"
            }
            """);
        _bridge.LlmSetThrows = true;
        var coordinator = NewCoordinator(adapters: Adapters());

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal("Hy-MT2-1.8B-UD-Q4_K_XL", _settings.Load().LlmActiveModel);
        Assert.Empty(_bridge.LlmSetCalls); // RPC bị từ chối — không ghi nhận
    }

    [Fact]
    public async Task Reconcile_LlmActiveMismatch_ClearsApplying()
    {
        _bridge.Installed.Add("PP-OCRv6_small_det");
        _bridge.Installed.Add("PP-OCRv6_small_rec");
        _bridge.LlmInstalled.Add("Hy-MT2-1.8B-UD-Q4_K_XL");
        // Settings đang trỏ LLM khác activeLlm ⇒ chỉ bước Applying chạy lại (ghi lại + set lại model).
        WriteSetupJson("""
            {
              "flavor": "cpu",
              "language": "vi",
              "dets": ["PP-OCRv6_small_det"],
              "activeDet": "PP-OCRv6_small_det",
              "recs": ["PP-OCRv6_small_rec"],
              "activeRec": "PP-OCRv6_small_rec",
              "langs": [],
              "llmModels": ["Hy-MT2-1.8B-UD-Q4_K_XL"],
              "activeLlm": "Hy-MT2-1.8B-UD-Q4_K_XL",
              "steps": {
                "checking": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        WriteSettingsJson("""{"provider":"google","src":"auto","dst":"vi","ocrDet":"PP-OCRv6_small_det","ocrRec":"PP-OCRv6_small_rec","llmActiveModel":"Hy-MT2-7B-Q5_K_M"}""");
        var coordinator = NewCoordinator(adapters: Adapters());

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal("Hy-MT2-1.8B-UD-Q4_K_XL", _settings.Load().LlmActiveModel);
        Assert.Equal(["Hy-MT2-1.8B-UD-Q4_K_XL"], _bridge.LlmSetCalls);
        Assert.Empty(_bridge.Downloaded); // models đủ (seam mặc định true) → không tải gì
    }

    [Fact]
    public async Task Reconcile_OcrRuns_BeforeLlmAnswered()
    {
        // Bước 4 chưa trả lời vẫn phải reconcile phần OCR: medium_rec mất khỏi đĩa ⇒ clear marker
        // tải NGAY khi Checking xong, dù wizard đang dừng ở màn LLM.
        WriteSetupJson("""
            {
              "flavor": "cpu",
              "language": "vi",
              "tiers": ["small", "medium"],
              "activeTier": "medium",
              "extraLangs": [],
              "steps": {
                "checking": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        var coordinator = NewCoordinator(
            adapters: Adapters(),
            modelDirExists: path => !HasModelDir(path, "PP-OCRv6_medium_rec"));

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLlmModels, coordinator.Step);
        Assert.DoesNotContain("downloadingmodels", ReadSetupJson().Steps!.Keys);

        await coordinator.ContinueWithLlmModelsAsync([], null, TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Contains("PP-OCRv6_medium_rec", _bridge.Downloaded); // tải bù đúng model thiếu
    }

    // ── Amendment A2: đổi flavor phải được user xác nhận ──────────────────────────────────────────

    [Fact]
    public async Task FlavorMismatch_PausesForConfirmation_NoSyncBeforeConfirm()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        _uvFake.Installed = OcrFlavor.Cpu; // the machine currently runs the CPU wheel
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        // The wizard pauses BEFORE any uv sync: installed (CPU) differs from checked (GPU).
        // Wizard DỪNG TRƯỚC mọi lệnh uv sync: bản đã cài (CPU) khác bản đã check (GPU).
        Assert.Equal(SetupStep.ConfirmingFlavorSwitch, coordinator.Step);
        Assert.NotNull(coordinator.PendingFlavorSwitch);
        Assert.Equal(OcrFlavor.Cpu, coordinator.PendingFlavorSwitch!.Installed);
        Assert.Equal(OcrFlavor.Gpu, coordinator.PendingFlavorSwitch.Target);
        Assert.Contains("Đổi sang bản mới", Text(coordinator.Notice), StringComparison.Ordinal);
        Assert.Contains("1,6 GB", Text(coordinator.Notice), StringComparison.Ordinal);
        Assert.Contains("0,3 GB", Text(coordinator.Notice), StringComparison.Ordinal);
        Assert.Empty(_uvFake.SyncCalls); // no sync before confirmation / không sync trước xác nhận

        // The user confirms: the checked flavor is synced and setup.json records it.
        // User xác nhận: sync đúng flavor đã check và setup.json ghi lại.
        await coordinator.ConfirmFlavorSwitchAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Single(_uvFake.SyncCalls);
        Assert.Equal(OcrFlavor.Gpu, FlavorOfSyncCall(_uvFake.SyncCalls[0]));
        Assert.Equal("gpu", ReadSetupJson().Flavor);
    }

    // ── Addendum §3: cổng compute capability sống ở bước xác minh sidecar ─────────────────────────

    [Fact]
    public async Task GpuFlavor_LowCapability_Fails_AndCpuSwitchSyncsCpu()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        _uvFake.Installed = OcrFlavor.Gpu; // installed matches ⇒ no flavor-switch pause
        _bridge.DeviceResult = new JsonObject
        {
            ["device"] = "gpu:0",
            ["capability"] = new JsonArray(6, 1), // CC 6.1 < 7.5 (cu129 fatbins start at sm_75)
        };
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.NotNull(coordinator.Error);
        Assert.Contains("6.1", Text(coordinator.Error), StringComparison.Ordinal);
        Assert.Contains("PaddlePaddle 3.4.0", Text(coordinator.Error), StringComparison.Ordinal);
        Assert.True(coordinator.CanSwitchToCpuFlavor);

        // The CPU-switch entry point loops back into Syncing with flavor Cpu — the user does not have
        // to hunt for a "re-run setup" button (addendum §3).
        // Entry point chuyển CPU vòng lại bước Syncing với flavor Cpu — user không phải tự tìm nút
        // "chạy lại setup" (addendum §3).
        await coordinator.SwitchToCpuFlavorAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(OcrFlavor.Cpu, FlavorOfSyncCall(_uvFake.SyncCalls[^1])); // --group cpu
        Assert.Equal("cpu", ReadSetupJson().Flavor);
        // The capability probe ran exactly once (GPU attempt only; the CPU path never asks).
        // Verb sidecar.device được gọi đúng 1 lần (chỉ ở lượt GPU; đường CPU không hỏi).
        Assert.Single(_bridge.Calls, static c => c.Method == "sidecar.device");
    }

    [Fact]
    public async Task GpuFlavor_NullCapability_FailsWithCcGateNotice()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        _uvFake.Installed = OcrFlavor.Gpu;
        _bridge.DeviceResult = new JsonObject { ["device"] = "cpu", ["capability"] = null };
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.NotNull(coordinator.Error);
        Assert.Contains("PaddlePaddle 3.4.0", Text(coordinator.Error), StringComparison.Ordinal);
        Assert.True(coordinator.CanSwitchToCpuFlavor);
    }

    [Fact]
    public async Task CpuFlavor_SidecarVerificationSkipsDeviceCheck()
    {
        WriteSetupJson("""{"flavor":"cpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        _uvFake.Installed = null;
        var coordinator = NewCoordinator(adapters: Adapters()); // no NVIDIA ⇒ CPU flavor

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Single(_uvFake.SyncCalls);
        Assert.Equal(OcrFlavor.Cpu, FlavorOfSyncCall(_uvFake.SyncCalls[0]));
        // CPU flavor: ping + catalog are enough — the capability probe is never issued.
        // Flavor CPU: chỉ cần ping + catalog — không gọi verb kiểm tra capability.
        Assert.DoesNotContain(_bridge.Calls, static c => c.Method == "sidecar.device");
    }

    // ── T9: wizard tự tải runtime llama.cpp (spec 2026-11-14 D13) ─────────────────────────────────

    [Fact]
    public async Task LlmRuntime_DownloadsCudaFlavor_OnGpuMachine()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"]}""");
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        // Máy GPU (đã qua cổng capability) ⇒ runtime cuda; bước persist để rerun không tải lại.
        Assert.Equal(["cuda"], _bridge.LlmRuntimeDownloads);
        Assert.Equal("done", ReadSetupJson().Steps!["downloadingllmruntime"]);
    }

    [Fact]
    public async Task LlmRuntime_DownloadsCpuFlavor_OnCpuMachine()
    {
        WriteSetupJson("""{"flavor":"cpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"]}""");
        _uvFake.Installed = null;
        var coordinator = NewCoordinator(adapters: Adapters()); // no NVIDIA ⇒ CPU flavor

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(["cpu"], _bridge.LlmRuntimeDownloads);
    }

    [Fact]
    public async Task LlmRuntime_AlreadyInstalled_SkipsDownload()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"]}""");
        _bridge.LlmRuntimeInstalled = true;
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        // Rerun trên máy đã có runtime: một lời gọi status là đủ, không tải lại.
        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Empty(_bridge.LlmRuntimeDownloads);
    }

    [Fact]
    public async Task LlmRuntime_NeverInstalls_FailsSoftly_ThenRetrySucceeds()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"]}""");
        _bridge.LlmRuntimeDownloadCompletes = false; // "network" that never finishes
        var coordinator = NewCoordinator(modelDownloadTimeout: TimeSpan.FromMilliseconds(150));

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        // Bước mềm như DownloadingModels: 4 lần thử (mỗi lần hết cửa sổ tải), rồi Failed kèm
        // hướng dẫn tải lại từ Settings — không chặn user bỏ qua phiên.
        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.NotNull(coordinator.Error);
        Assert.Contains("runtime llama.cpp", Text(coordinator.Error), StringComparison.Ordinal);
        Assert.Equal(SetupCoordinator.MaxRetries + 1, _bridge.LlmRuntimeDownloads.Count);

        // User bấm "Thử lại" với mạng hoạt động: bước xong, pipeline chạy tiếp tới Done.
        _bridge.LlmRuntimeDownloadCompletes = true;
        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(SetupCoordinator.MaxRetries + 2, _bridge.LlmRuntimeDownloads.Count);
    }

    [Fact]
    public async Task LlmRuntime_AcceptedUpdate_OldInstallDoesNotCompleteBeforeAttempt()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"],"steps":{"checking":"done","verifyingfiles":"done","syncing":"done","verifyingsidecar":"done","downloadingmodels":"done","applying":"done"}}""");
        _bridge.LlmRuntimeInstalled = true;
        _bridge.LlmRuntimeTag = "b7000";
        _bridge.LlmRuntimeLatestTag = "b7234";
        _bridge.LlmRuntimeDownloadCompletes = false;
        var coordinator = NewCoordinator(modelDownloadTimeout: TimeSpan.FromMilliseconds(150));

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step); // accepted + old install is not completion of the new attempt
        Assert.Equal(SetupCoordinator.MaxRetries + 1, _bridge.LlmRuntimeDownloads.Count);
    }

    [Fact]
    public async Task LlmRuntime_ResumeFromOldSetupJson_RunsTheNewStep()
    {
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        // setup.json của bản cũ: mọi bước cũ đã done, chưa hoàn tất — bước mới vắng marker phải
        // chạy (và chỉ nó: các bước cũ vẫn được skip, không sync/không tải model lại).
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "vi",
              "tiers": ["small"],
              "activeTier": "small",
              "extraLangs": [],
              "llmModels": ["Hy-MT2-1.8B-UD-Q4_K_XL"],
              "steps": {
                "checking": "done",
                "choosinglanguage": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(["cuda"], _bridge.LlmRuntimeDownloads);
        Assert.Single(_uvFake.SyncCalls); // BA 17-11: Syncing luôn chạy thật
        Assert.Empty(_bridge.Downloaded);
        Assert.Equal("done", ReadSetupJson().Steps!["downloadingllmruntime"]);
    }

    [Fact]
    public async Task Llm_Empty_SkipsRuntimeDownload()
    {
        // Bước 4 để trống ⇒ bước 8 tự đánh dấu done, KHÔNG gọi llm.runtime.* nào (spec §7).
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[],"steps":{"checking":"done","verifyingfiles":"done","syncing":"done","verifyingsidecar":"done","downloadingmodels":"done","applying":"done"}}""");
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.DoesNotContain(_bridge.Calls, c => c.Method.StartsWith("llm.runtime", StringComparison.Ordinal));
        Assert.Equal("done", ReadSetupJson().Steps!["downloadingllmruntime"]);
    }

    [Fact]
    public async Task LlmRuntime_Outdated_ReDownloads()
    {
        // Đã cài nhưng tag cũ hơn bản mới nhất Core tra được ⇒ tải/cập nhật lại.
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"],"steps":{"checking":"done","verifyingfiles":"done","syncing":"done","verifyingsidecar":"done","downloadingmodels":"done","applying":"done"}}""");
        _bridge.LlmRuntimeInstalled = true;
        _bridge.LlmRuntimeTag = "b7000";
        _bridge.LlmRuntimeLatestTag = "b7234";
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal("cuda", Assert.Single(_bridge.LlmRuntimeChecks));
        Assert.Equal("cuda", Assert.Single(_bridge.LlmRuntimeDownloads)); // check và update cùng flavor
    }

    [Fact]
    public async Task LlmRuntime_OutdatedOnCpu_ChecksAndDownloadsCpuFlavor()
    {
        WriteSetupJson("""{"flavor":"cpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"],"steps":{"checking":"done","verifyingfiles":"done","syncing":"done","verifyingsidecar":"done","downloadingmodels":"done","applying":"done"}}""");
        _uvFake.Installed = null;
        _bridge.LlmRuntimeInstalled = true;
        _bridge.LlmRuntimeTag = "b7000";
        _bridge.LlmRuntimeLatestTag = "b7234";
        var coordinator = NewCoordinator(adapters: Adapters()); // no NVIDIA ⇒ CPU flavor

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal("cpu", Assert.Single(_bridge.LlmRuntimeChecks));
        Assert.Equal("cpu", Assert.Single(_bridge.LlmRuntimeDownloads));
    }

    [Fact]
    public async Task LlmRuntime_UpToDate_Skips()
    {
        // Tag đang cài == bản mới nhất ⇒ bỏ qua, không tải lại.
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"],"steps":{"checking":"done","verifyingfiles":"done","syncing":"done","verifyingsidecar":"done","downloadingmodels":"done","applying":"done"}}""");
        _bridge.LlmRuntimeInstalled = true;
        _bridge.LlmRuntimeTag = "b7234";
        _bridge.LlmRuntimeLatestTag = "b7234";
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Empty(_bridge.LlmRuntimeDownloads);
    }

    [Fact]
    public async Task Setup_MissingArtifactSameTag_ReportsRepairNotUpdate()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"],"steps":{"checking":"done","verifyingfiles":"done","syncing":"done","verifyingsidecar":"done","downloadingmodels":"done","applying":"done"}}""");
        _bridge.LlmRuntimeInstalled = false;
        _bridge.LlmRuntimeTag = "b7234";
        _bridge.LlmRuntimeLatestTag = "b7234";
        var logger = new RecordingLogger<SetupCoordinator>();
        var coordinator = NewCoordinator(logger: logger);

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal("cuda", Assert.Single(_bridge.LlmRuntimeChecks));
        Assert.Equal("cuda", Assert.Single(_bridge.LlmRuntimeDownloads));
        var decision = Assert.Single(logger.Entries, entry =>
            entry.Message.Contains("runtime llama.cpp decision", StringComparison.Ordinal));
        Assert.Contains("flavor=cuda", decision.Message, StringComparison.Ordinal);
        Assert.Contains("current=b7234", decision.Message, StringComparison.Ordinal);
        Assert.Contains("latest=b7234", decision.Message, StringComparison.Ordinal);
        Assert.Contains("installed=False", decision.Message, StringComparison.Ordinal);
        Assert.Contains("action=repair-same-tag", decision.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("cập nhật", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LlmRuntime_AcceptedCancelledAttempt_OldInstallDoesNotComplete()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"],"steps":{"checking":"done","verifyingfiles":"done","syncing":"done","verifyingsidecar":"done","downloadingmodels":"done","applying":"done"}}""");
        _bridge.LlmRuntimeInstalled = true;
        _bridge.LlmRuntimeTag = "b7000";
        _bridge.LlmRuntimeLatestTag = "b7234";
        _bridge.LlmRuntimeDownloadCompletes = false;
        _bridge.LlmRuntimeAttemptState = "Cancelled";
        var coordinator = NewCoordinator(modelDownloadTimeout: TimeSpan.FromMilliseconds(150));

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Equal(SetupCoordinator.MaxRetries + 1, _bridge.LlmRuntimeDownloads.Count);
    }

    [Theory]
    [InlineData("absent", SetupStep.Done)]
    [InlineData("null", SetupStep.Failed)]
    [InlineData("malformed", SetupStep.Failed)]
    [InlineData("succeeded", SetupStep.Done)]
    public async Task LlmRuntime_AttemptStatePresence_GatesLegacyCompletion(string wireCase, SetupStep expected)
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"],"steps":{"checking":"done","verifyingfiles":"done","syncing":"done","verifyingsidecar":"done","downloadingmodels":"done","applying":"done"}}""");
        _bridge.LlmRuntimeTag = "b7000";
        _bridge.LlmRuntimeLatestTag = "b7234";
        _bridge.LlmRuntimeStatusFactory = attempt =>
        {
            var status = new JsonObject
            {
                ["tag"] = "b7000",
                ["installed"] = true,
                ["serverPath"] = @"C:\fake\llm\runtime\b7000\llama-server.exe",
                ["downloadFailed"] = false,
                ["downloading"] = false,
                ["attempt"] = attempt,
            };
            if (wireCase != "absent")
            {
                status["attemptState"] = wireCase switch
                {
                    "null" => null,
                    "malformed" => JsonValue.Create(42),
                    "succeeded" => JsonValue.Create("Succeeded"),
                    _ => throw new ArgumentOutOfRangeException(nameof(wireCase)),
                };
            }
            return status;
        };
        var coordinator = NewCoordinator(
            modelPollInterval: TimeSpan.FromMilliseconds(5),
            modelDownloadTimeout: TimeSpan.FromMilliseconds(50));

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(expected, coordinator.Step);
        Assert.Equal(expected == SetupStep.Done ? 1 : SetupCoordinator.MaxRetries + 1,
            _bridge.LlmRuntimeDownloads.Count);
    }

    [Fact]
    public async Task LlmRuntime_Offline_SkipsAsOk()
    {
        // Mất mạng khi tra bản mới ⇒ coi bản đang cài là ok, không chặn wizard.
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"],"steps":{"checking":"done","verifyingfiles":"done","syncing":"done","verifyingsidecar":"done","downloadingmodels":"done","applying":"done"}}""");
        _bridge.LlmRuntimeInstalled = true;
        _bridge.LlmRuntimeCheckThrows = true;
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Empty(_bridge.LlmRuntimeDownloads);
    }

    // ── Checklist tiến độ Checking (2026-11-15) ──────────────────────────────────────────────────

    [Fact]
    public void Checks_BeforeAnyRun_Empty()
    {
        var coordinator = NewCoordinator();

        Assert.Empty(coordinator.Checks);
    }

    [Fact]
    public async Task CheckingProgress_Checks_ContainNineItems_InOrder_AllOk()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        // setup.json đã có language → lượt chạy đi trọn pipeline trên fake tới Done; Checking đã
        // điền xong danh sách trước đó và danh sách còn nguyên sau khi xong.
        Assert.Equal(SetupStep.Done, coordinator.Step);
        string[] expectedIds =
        [
            "files", "env", "models", "arch", "gpu", "disk",
            "net:pypi.org", "net:www.paddlepaddle.org.cn", "net:github.com",
        ];
        Assert.Equal(expectedIds, coordinator.Checks.Select(i => i.Id));
        Assert.All(coordinator.Checks, i => Assert.Equal(SetupCheckState.Ok, i.State));
        // fileExists fake mặc định true → env "đã có"; models fake 0 → "chưa có".
        Assert.Equal("setup.check.env.present",
            coordinator.Checks.Single(i => i.Id == "env").Detail!.Key);
        Assert.Equal("setup.check.models.absent",
            coordinator.Checks.Single(i => i.Id == "models").Detail!.Key);
    }

    [Fact]
    public async Task Checks_ResetOnRetry_NoStaleFailures()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        bool githubReachable = false;
        var coordinator = NewCoordinator(
            isHostReachable: host => githubReachable || host != "github.com");

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Contains(coordinator.Checks, i => i.Id == "net:github.com" && i.State == SetupCheckState.Fail);

        // Mạng sống lại: retry phải dựng lại danh sách sạch — không dính dòng ✗ cũ.
        githubReachable = true;
        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(9, coordinator.Checks.Count);
        Assert.DoesNotContain(coordinator.Checks, i => i.State == SetupCheckState.Fail);
        Assert.Equal("net:github.com", coordinator.Checks.Last().Id);
        Assert.Equal(SetupCheckState.Ok, coordinator.Checks.Last().State);
    }

    // ── R59: sync fail có thể để lại KHÔNG venv ⇒ mỗi retry là full re-sync ────────────────────────

    [Fact]
    public async Task SyncFailure_LeavesNoVenv_EachRetryIsFullResync()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        const string tail = "error: failed to install: paddlepaddle-gpu==3.4.0 (network timeout)";
        for (int i = 0; i < SetupCoordinator.MaxRetries + 1; i++)
            _uvFake.SyncResults.Enqueue((1, tail));
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        // R59: a failed sync can leave NO venv at all (uv replaces the environment before it fails),
        // so every one of the 4 attempts must be a full re-sync — the identical frozen group argv,
        // never a resume/patch. The failing command's tail is surfaced on the error screen.
        // R59: sync fail có thể để lại KHÔNG còn venv (uv thay env trước khi fail), nên cả 4 lần thử
        // đều phải là full re-sync — cùng một argv group --frozen, không có chế độ "sửa tiếp". Đuôi
        // output của lệnh fail phải lên màn hình lỗi.
        Assert.Equal(SetupCoordinator.MaxRetries + 1, _uvFake.SyncCalls.Count);
        foreach (string[] args in _uvFake.SyncCalls)
            Assert.Equal(["sync", "--no-default-groups", "--group", "gpu", "--frozen"], args);
        Assert.Contains(tail, Text(coordinator.Error), StringComparison.Ordinal);
    }

    // ── resume nhanh cho máy đã xong ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task StartAsync_AlreadyComplete_SkipsToDoneWithoutWork()
    {
        // State v2 hoàn chỉnh (mọi câu trả lời đã có — trả lời trống là [], không phải null).
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "vi",
              "dets": ["PP-OCRv6_small_det"],
              "activeDet": "PP-OCRv6_small_det",
              "recs": ["PP-OCRv6_small_rec"],
              "activeRec": "PP-OCRv6_small_rec",
              "langs": [],
              "llmModels": [],
              "isComplete": true,
              "steps": {
                "checking": "done",
                "choosingocrmodels": "done",
                "choosinglanguages": "done",
                "choosingllmmodels": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.True(coordinator.IsComplete);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
    }

    [Fact]
    public async Task StartAsync_LegacyCompleteState_RunsWizardForV2Questions()
    {
        // File 14-11 hoàn tất theo wizard CŨ (isComplete=true nhưng không có câu trả lời v2): lượt
        // StartAsync thường phải CHẠY (không short-circuit Done) và dừng ở câu hỏi v2 đầu tiên.
        // Bug thật 2026-11-17: cờ cũ không bị hạ → Reload app ẩn wizard vĩnh viễn dù langs/llmModels
        // chưa từng được hỏi (SetupState.NormalizeCompletion).
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "auto",
              "isComplete": true,
              "steps": {
                "checking": "done",
                "choosinglanguage": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);
        Assert.False(coordinator.IsComplete);
        Assert.Empty(_uvFake.SyncCalls); // chưa đụng pipeline — chỉ dừng hỏi
        Assert.Empty(_bridge.Calls);
    }

    // ── "Chạy lại setup" = chạy lại TỪ BƯỚC 1 (BA 17-11 chiều: rerun chỉ-đi-tiếp-bước-thiếu vô nghĩa khi dùng để sửa lỗi) ──

    [Fact]
    public async Task StartAsync_CompleteState_ButVenvMissing_RunsWizard()
    {
        // BA review 17-11 (I1 — dead path): NeedsSetup phát hiện venv mất, nhưng StartAsync thường
        // short-circuit Done trên state complete ⇒ wizard không bao giờ hiện để sửa. Gate mới:
        // short-circuit chỉ khi ARTIFACTS còn (venv + models).
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "vi",
              "dets": ["PP-OCRv6_small_det"],
              "activeDet": "PP-OCRv6_small_det",
              "recs": ["PP-OCRv6_small_rec"],
              "activeRec": "PP-OCRv6_small_rec",
              "langs": [],
              "llmModels": [],
              "isComplete": true,
              "steps": {
                "checking": "done",
                "choosingocrmodels": "done",
                "choosinglanguages": "done",
                "choosingllmmodels": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        _bridge.LlmInstalled.Add("Hy-MT2-1.8B-UD-Q4_K_XL");
        var coordinator = NewCoordinator(
            fileExists: path => !path.EndsWith("python.exe", StringComparison.Ordinal)); // venv MẤT

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        // Không short-circuit: wizard chạy sửa lại (sync thật + verify sidecar) rồi Done.
        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Single(_uvFake.SyncCalls);
        Assert.True(_bridge.RestartCount >= 1);
    }

    [Fact]
    public async Task DownloadSteps_AlwaysRun_GgufDeletedAfterCompletion()
    {
        // BA review 17-11 (I2 — LLM half of reconcile): GGUF bị xoá khỏi đĩa SAU khi hoàn tất ⇒ bước 9
        // phải chạy lại và tải bù, dù marker `downloadingmodels` còn "done".
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "vi",
              "dets": ["PP-OCRv6_small_det"],
              "activeDet": "PP-OCRv6_small_det",
              "recs": ["PP-OCRv6_small_rec"],
              "activeRec": "PP-OCRv6_small_rec",
              "langs": [],
              "llmModels": ["Hy-MT2-1.8B-UD-Q4_K_XL"],
              "isComplete": false,
              "steps": {
                "checking": "done",
                "choosingocrmodels": "done",
                "choosinglanguages": "done",
                "choosingllmmodels": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        _bridge.LlmInstalled.Add("Hy-MT2-1.8B-UD-Q4_K_XL");
        _bridge.LlmInstalled.Remove("Hy-MT2-1.8B-UD-Q4_K_XL"); // GGUF biến mất khỏi đĩa
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(["Hy-MT2-1.8B-UD-Q4_K_XL"], _bridge.LlmDownloaded); // tải bù
    }

    [Fact]
    public async Task LlmRuntimeDownload_FailedFlag_FailsAttemptFast()
    {
        // BA review 17-11 (runtime fail âm thầm): status báo downloadFailed ⇒ lượt thử fail NGAY
        // (vài lần gọi status) thay vì poll đủ cửa sổ 60 phút.
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":["Hy-MT2-1.8B-UD-Q4_K_XL"]}""");
        _bridge.LlmRuntimeInstalled = false;
        _bridge.LlmRuntimeDownloadCompletes = false;
        _bridge.LlmRuntimeDownloadFailed = true; // Core báo fail vĩnh viễn (không có release / mạng chết)
        var coordinator = NewCoordinator(modelDownloadTimeout: TimeSpan.FromSeconds(30));

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        // Fail-fast: ít lần gọi status (1/lượt thử × 4) — nếu vẫn poll thì sẽ là hàng chục.
        Assert.True(_bridge.Calls.Count(c => c.Method == "llm.runtime.status") <= 8,
            "wizard vẫn poll sau khi status báo downloadFailed");
        Assert.NotNull(coordinator.Error);
        Assert.Contains("fake release has no matching asset", Text(coordinator.Error), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CpuSwitch_SyncFails_Retry_DoesNotRePromptFlavorSwitch()
    {
        // BA review 17-11 (I4): sau CPU-switch, sync fail → Retry KHÔNG được hỏi lại
        // ConfirmingFlavorSwitch — lượt chuyển chính là xác nhận (Amendment A2).
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        _uvFake.Installed = OcrFlavor.Gpu; // wheel gpu đang cài — probe sẽ thấy gpu
        _bridge.DeviceResult = new JsonObject { ["device"] = "cpu", ["capability"] = null }; // CC gate
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.True(coordinator.CanSwitchToCpuFlavor);

        // Switch-sync sẽ fail CẢ 4 lần thử nội bộ (RunSyncLoopAsync) → Failed.
        for (int i = 0; i < 4; i++) _uvFake.SyncResults.Enqueue((1, "boom"));
        await coordinator.SwitchToCpuFlavorAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.Failed, coordinator.Step);

        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        // Retry: KHÔNG hỏi lại flavor switch — sync chạy lại (queue cạn → thành công) → Done.
        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Null(coordinator.PendingFlavorSwitch);
        Assert.True(_uvFake.SyncCalls.Count >= 2);
    }

    [Fact]
    public async Task Rerun_ForceReset_AsksEveryQuestionAndRepairsPipeline()
    {
        // A completed rerun is a fresh wizard, not an artifact-only repair: every old answer and legacy
        // migration field disappears before Checking, and no pipeline work starts before all answers.
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "vi",
              "tiers": ["small"],
              "activeTier": "small",
              "extraLangs": [],
              "dets": ["PP-OCRv6_small_det"],
              "activeDet": "PP-OCRv6_small_det",
              "recs": ["PP-OCRv6_small_rec"],
              "activeRec": "PP-OCRv6_small_rec",
              "langs": [],
              "llmModels": [],
              "isComplete": true,
              "steps": {
                "checking": "done",
                "choosingocrmodels": "done",
                "choosinglanguages": "done",
                "choosingllmmodels": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        _settings.Save(AppSettings.Default with
        {
            ApiKey = "fixture-key",
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
        });
        string settingsBefore = File.ReadAllText(_settingsJson);
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        _uvFake.Installed = OcrFlavor.Gpu;
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(force: true, ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);
        SetupState fresh = ReadSetupJson();
        Assert.False(fresh.IsComplete);
        Assert.Null(fresh.Language);
        Assert.Null(fresh.Tiers);
        Assert.Null(fresh.ActiveTier);
        Assert.Null(fresh.ExtraLangs);
        Assert.Null(fresh.Dets);
        Assert.Null(fresh.ActiveDet);
        Assert.Null(fresh.Recs);
        Assert.Null(fresh.ActiveRec);
        Assert.Null(fresh.Langs);
        Assert.Null(fresh.ActiveLang);
        Assert.Null(fresh.LlmModels);
        Assert.Null(fresh.ActiveLlm);
        Assert.Equal("done", fresh.Steps!["checking"]);
        Assert.Single(fresh.Steps);
        Assert.Equal(settingsBefore, File.ReadAllText(_settingsJson));
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);

        await coordinator.ContinueWithOcrModelsAsync([FakeCoreBridge.DetModel], FakeCoreBridge.DetModel,
            [FakeCoreBridge.RecModel], FakeCoreBridge.RecModel, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLanguages, coordinator.Step);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);

        await coordinator.ContinueWithLanguagesAsync([], null, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLlmModels, coordinator.Step);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);

        await coordinator.ContinueWithLlmModelsAsync([], null, TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        SetupState repaired = ReadSetupJson();
        Assert.Equal([FakeCoreBridge.DetModel], repaired.Dets);
        Assert.Equal([FakeCoreBridge.RecModel], repaired.Recs);
        Assert.Empty(repaired.Langs!);
        Assert.Empty(repaired.LlmModels!);
        Assert.True(repaired.IsComplete);
        Assert.Equal("done", repaired.Steps!["checking"]);
        Assert.Equal("done", repaired.Steps["syncing"]);
        Assert.Equal("done", repaired.Steps["downloadingmodels"]);
        Assert.Contains(_bridge.Calls, c => c.Method == "sidecar.ping");
        Assert.Single(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Downloaded); // installed OCR artifacts are reused, never downloaded again
        Assert.Equal("fixture-key", _settings.Load().ApiKey);
        Assert.Empty(_bridge.DeleteCalls);
    }

    [Fact]
    public async Task Rerun_CrashAfterFreshStart_DoesNotRestoreOldAnswers()
    {
        WriteCompleteSetup(llmModels: [FakeCoreBridge.LlmCatalogNames[0]],
            activeLlm: FakeCoreBridge.LlmCatalogNames[0]);
        SetupState populated = ReadSetupJson() with
        {
            Language = "ko",
            Tiers = ["small"],
            ActiveTier = "small",
            ExtraLangs = ["ru"],
        };
        populated.Save();
        var coordinator = NewCoordinator(
            isHostReachable: _ => throw new OperationCanceledException("injected crash during Checking"));

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            coordinator.StartAsync(force: true, ct: TestContext.Current.CancellationToken));

        // The fresh state was durable before Checking began; neither legacy migration nor the old
        // completion flag may resurrect any pre-rerun answer after a restart.
        SetupState afterCrash = ReadSetupJson();
        Assert.False(afterCrash.IsComplete);
        Assert.Null(afterCrash.Flavor);
        Assert.Null(afterCrash.Language);
        Assert.Null(afterCrash.Steps);
        Assert.Null(afterCrash.Tiers);
        Assert.Null(afterCrash.ActiveTier);
        Assert.Null(afterCrash.ExtraLangs);
        Assert.Null(afterCrash.Dets);
        Assert.Null(afterCrash.ActiveDet);
        Assert.Null(afterCrash.Recs);
        Assert.Null(afterCrash.ActiveRec);
        Assert.Null(afterCrash.Langs);
        Assert.Null(afterCrash.ActiveLang);
        Assert.Null(afterCrash.LlmModels);
        Assert.Null(afterCrash.ActiveLlm);
        Assert.Equal(1, afterCrash.Version);

        var restarted = NewCoordinator();
        await restarted.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.ChoosingOcrModels, restarted.Step);
        Assert.Null(ReadSetupJson().Dets);
        Assert.Null(ReadSetupJson().LlmModels);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
    }

    [Fact]
    public async Task Rerun_UnconfirmedDeletion_DoesNotResetStateOrJournal()
    {
        string deleted = FakeCoreBridge.LlmCatalogNames[1];
        WriteCompleteSetup(llmModels: [deleted], activeLlm: deleted);
        var coordinator = NewCoordinator();
        coordinator.BeginModelDeletion(
            deleted, [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel],
            [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel]);
        string setupBefore = File.ReadAllText(_setupJson);
        string journalBefore = File.ReadAllText(_deletionJson);
        _bridge.LlmListError = new IOException("catalog unavailable; deletion remains unconfirmed");

        await coordinator.StartAsync(force: true, ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Equal(setupBefore, File.ReadAllText(_setupJson));
        Assert.Equal(journalBefore, File.ReadAllText(_deletionJson));
        Assert.Contains("rollback", journalBefore, StringComparison.OrdinalIgnoreCase);
        SetupState preserved = ReadSetupJson();
        Assert.True(preserved.IsComplete);
        Assert.Equal([FakeCoreBridge.DetModel], preserved.Dets);
        Assert.Equal(deleted, preserved.ActiveLlm);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Downloaded);
        Assert.Empty(_bridge.LlmDownloaded);
    }

    [Fact]
    public async Task Rerun_UnreadableDeletion_DoesNotResetStateOrJournal()
    {
        WriteCompleteSetup();
        File.WriteAllText(_deletionJson, "not valid deletion journal json");
        string setupBefore = File.ReadAllText(_setupJson);
        string journalBefore = File.ReadAllText(_deletionJson);
        var coordinator = NewCoordinator();
        Assert.Equal(SetupStep.Failed, coordinator.Step);
        int failedIdleNotifications = 0;
        SetupStep? publishedStep = null;
        SetupMessage? publishedError = null;
        bool? publishedRunning = null;
        coordinator.Changed += () =>
        {
            if (coordinator.Step != SetupStep.Failed || coordinator.IsRunning) return;
            failedIdleNotifications++;
            publishedStep = coordinator.Step;
            publishedError = coordinator.Error;
            publishedRunning = coordinator.IsRunning;
        };

        await coordinator.StartAsync(force: true, ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Equal("settings.status.saveFailed", coordinator.Error?.Key);
        Assert.True(failedIdleNotifications > 0,
            "The existing fail-closed error must be published after EndRun makes IsRunning false.");
        Assert.Equal(SetupStep.Failed, publishedStep);
        Assert.Equal(coordinator.Error, publishedError);
        Assert.Equal(false, publishedRunning);
        Assert.False(coordinator.IsRunning);
        Assert.Equal(setupBefore, File.ReadAllText(_setupJson));
        Assert.Equal(journalBefore, File.ReadAllText(_deletionJson));
        Assert.True(ReadSetupJson().IsComplete);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
        Assert.Empty(_bridge.Downloaded);
        Assert.Empty(_bridge.LlmDownloaded);
    }

    [Fact]
    public async Task Resume_AfterSessionRestart_StillVerifiesSidecar()
    {
        // BA 2026-11-17 (file log bắt được): wizard dở ở bước 8 → app khởi động lại → resume SKIP
        // VerifyingSidecar theo marker của phiên cũ → Core chưa hề được start → mọi RPC bước 8 chết
        // với "Core not started" 4/4. Mỗi lượt chạy wizard phải verify sidecar lại (kill+start+ping — rẻ).
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "auto",
              "dets": ["PP-OCRv6_medium_det"],
              "activeDet": "PP-OCRv6_medium_det",
              "recs": ["PP-OCRv6_medium_rec"],
              "activeRec": "PP-OCRv6_medium_rec",
              "langs": [],
              "llmModels": ["Hy-MT2-1.8B-UD-Q4_K_XL"],
              "activeLlm": "Hy-MT2-1.8B-UD-Q4_K_XL",
              "isComplete": false,
              "steps": {
                "checking": "done",
                "choosinglanguage": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "applying": "done",
                "choosingocrmodels": "done",
                "choosinglanguages": "done",
                "choosingllmmodels": "done"
              }
            }
            """);
        _bridge.LlmInstalled.Add("Hy-MT2-1.8B-UD-Q4_K_XL"); // GGUF đã cài → bước 9 không tải
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.True(_bridge.RestartCount >= 1, "Core phải được start lại trong phiên mới");
        Assert.Contains(_bridge.Calls, c => c.Method == "sidecar.ping");
    }

    [Fact]
    public async Task Syncing_AlwaysRuns_EvenWhenSameFlavorInstalled()
    {
        // BA 2026-11-17: Syncing phải LUÔN chạy uv sync thật (kể cả khi wheel đúng đang cài) — sync
        // xác minh/sửa venv hỏng ngầm và nhận thư viện mới theo pyproject/lock của bản cập nhật.
        WriteSetupJson("""{"flavor":"gpu"}""");
        _uvFake.Installed = OcrFlavor.Gpu; // wheel "đúng" đã cài — điều kiện skip của đường nhanh cũ
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        await coordinator.ContinueWithOcrModelsAsync([FakeCoreBridge.DetModel], FakeCoreBridge.DetModel,
            [FakeCoreBridge.RecModel], FakeCoreBridge.RecModel, TestContext.Current.CancellationToken);
        await coordinator.ContinueWithLanguagesAsync([], null, TestContext.Current.CancellationToken);
        await coordinator.ContinueWithLlmModelsAsync([], null, TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Single(_uvFake.SyncCalls); // sync thật đã chạy, không skip
    }

    [Fact]
    public async Task LlmRuntimeDownload_ReportsProgress_InWizardDownloads()
    {
        // Bước 8 đang tải zip runtime → snapshot Downloads phải có "llama.cpp" với % + ETA
        // (BA 17-11: tải llama.cpp chưa có phần trăm và ETA).
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "vi",
              "dets": ["PP-OCRv6_small_det"],
              "activeDet": "PP-OCRv6_small_det",
              "recs": ["PP-OCRv6_small_rec"],
              "activeRec": "PP-OCRv6_small_rec",
              "langs": [],
              "llmModels": ["Hy-MT2-1.8B-UD-Q4_K_XL"],
              "isComplete": false,
              "steps": {
                "checking": "done",
                "choosingocrmodels": "done",
                "choosinglanguages": "done",
                "choosingllmmodels": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        _bridge.LlmRuntimeInstalled = false;
        _bridge.LlmRuntimeDownloadCompletes = false; // "mạng chậm" — tải không xong trong cửa sổ
        _bridge.LlmRuntimeProgress = new ReTran.Core.Llm.LlmDownloadProgress(150_000_000, 500_000_000, 25_000_000);
        var coordinator = NewCoordinator(modelDownloadTimeout: TimeSpan.FromMilliseconds(500));

        Task run = coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        // Đợi snapshot tiến độ xuất hiện (poll 10 ms của wizard).
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (coordinator.Downloads.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        SetupDownloadInfo info = Assert.Single(coordinator.Downloads);
        Assert.Equal("llama.cpp", info.Name);
        Assert.Equal(150_000_000, info.ReceivedBytes);
        Assert.Equal(500_000_000, info.TotalBytes);
        Assert.Equal(25_000_000, info.BytesPerSec);

        // Snapshot đổi phải Publish — không publish thì modal không bao giờ vẽ lại dòng % + ETA
        // (bug thật 2026-11-17: vòng poll cập nhật `_downloads` lặng lẽ).
        int seen = _changedCount;
        var changedDeadline = DateTime.UtcNow.AddSeconds(2);
        while (_changedCount <= seen && DateTime.UtcNow < changedDeadline)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(_changedCount > seen, "Downloads snapshot đổi nhưng không Publish — UI không hiện %/ETA");

        // Cho lượt thử kế tiếp hoàn tất → Done; snapshot rỗng sau khi tải xong.
        _bridge.LlmRuntimeDownloadCompletes = true;
        await run.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Empty(coordinator.Downloads);
    }

    // ── khởi tạo Step từ state đã lưu (micro-task 14c) ────────────────────────────────────────────

    [Fact]
    public void Construction_WithCompletePersistedState_StartsAtDone()
    {
        // The bug this pins: setup completed in a PREVIOUS session and the app restarts. SetupModal's
        // cheap path (NeedsSetup false) never calls StartAsync, so the singleton must not sit at
        // Checking — both the pipeline gate and the Settings recovery section read IsComplete off Step.
        // Bug được pin ở đây: setup đã xong ở PHIÊN TRƯỚC và app khởi động lại. Đường rẻ của SetupModal
        // (NeedsSetup false) không gọi StartAsync, nên singleton không được nằm ở Checking — cả gate
        // pipeline lẫn section khôi phục trong Settings đều đọc IsComplete từ Step.
        WriteSetupJson("""
            {
              "flavor": "gpu",
              "language": "vi",
              "dets": ["PP-OCRv6_small_det"],
              "activeDet": "PP-OCRv6_small_det",
              "recs": ["PP-OCRv6_small_rec"],
              "activeRec": "PP-OCRv6_small_rec",
              "langs": [],
              "llmModels": [],
              "isComplete": true,
              "steps": {
                "checking": "done",
                "choosingocrmodels": "done",
                "choosinglanguages": "done",
                "choosingllmmodels": "done",
                "verifyingfiles": "done",
                "syncing": "done",
                "verifyingsidecar": "done",
                "downloadingllmruntime": "done",
                "downloadingmodels": "done",
                "applying": "done"
              }
            }
            """);

        var coordinator = NewCoordinator(); // NO StartAsync call / KHÔNG gọi StartAsync

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.True(coordinator.IsComplete);
        Assert.False(coordinator.IsRunning);
        Assert.True(PipelineGate.CanStartPipeline(coordinator.IsComplete, coordinator.IsRunning, coordinator.SkippedForSession));
    }

    [Fact]
    public void Construction_WithIncompletePersistedState_StartsAtChecking()
    {
        // The other side of the pin: an incomplete persisted state keeps the default initial step.
        // Mặt còn lại của pin: state đã lưu chưa hoàn tất giữ nguyên bước khởi tạo mặc định.
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[],"steps":{"checking":"done"}}""");

        var coordinator = NewCoordinator();

        Assert.Equal(SetupStep.Checking, coordinator.Step);
        Assert.False(coordinator.IsComplete);
    }

    // ── IsRunning: cửa sổ race của "chạy lại setup" (máy đã xong, rerun force) ────────────────────

    [Fact]
    public async Task ForcedRerun_IsRunningTrueDuringCheckingWindow_FalseAfterQuestionPause()
    {
        // Production sequence: setup completes IN-SESSION (Step = Done), then the user clicks "Chạy
        // lại setup" on the same long-lived coordinator. During the forced re-run's synchronous
        // Checking window Step still holds Done, so IsComplete alone passes — IsRunning is what closes
        // the window.
        // Trình tự production: setup xong TRONG PHIÊN (Step = Done), rồi user bấm "Chạy lại setup" trên
        // cùng một coordinator sống lâu. Trong cửa sổ Checking đồng bộ của lượt chạy lại, Step vẫn giữ
        // Done nên IsComplete đơn lẻ sẽ pass — chính IsRunning là thứ chặn cửa sổ đó.
        var blockProbe = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The network-probe seam doubles as the window's latch: once blocking is armed, the first probe
        // call marks entry into the Checking window and holds it open until the test releases it (the
        // token keeps a cancelled test from leaking the blocked worker thread).
        // Seam probe mạng đóng vai chốt cửa sổ: khi bật chặn, lần gọi probe đầu đánh dấu vào cửa sổ
        // Checking và giữ nó mở tới khi test cho phép tiếp tục (token để test bị hủy không rò rỉ luồng
        // worker đang chặn).
        Func<string, bool> probe = _ =>
        {
            if (!blockProbe) return true;
            entered.TrySetResult();
            release.Task.Wait(TestContext.Current.CancellationToken); // the blind window under test
            return true;
        };
        var coordinator = NewCoordinator(isHostReachable: probe);

        // Phase 1: complete the wizard in-session (the three answers + full pipeline on the fast fakes).
        // Giai đoạn 1: hoàn tất wizard trong phiên (3 câu trả lời + toàn bộ pipeline trên fake nhanh).
        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);
        await coordinator.ContinueWithOcrModelsAsync([FakeCoreBridge.DetModel], FakeCoreBridge.DetModel,
            [FakeCoreBridge.RecModel], FakeCoreBridge.RecModel, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLanguages, coordinator.Step);
        await coordinator.ContinueWithLanguagesAsync([], null, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLlmModels, coordinator.Step);
        await coordinator.ContinueWithLlmModelsAsync([], null, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.True(coordinator.IsComplete);

        // Phase 2: force the re-run. StartAsync runs synchronously into the Checking step, so it must
        // run on its own thread — exactly how SettingsPanel.RerunSetup invokes it (Task.Run, fire and
        // forget).
        // Giai đoạn 2: buộc chạy lại. StartAsync chạy đồng bộ thẳng vào bước Checking nên phải chạy trên
        // luồng riêng — đúng cách SettingsPanel.RerunSetup gọi nó (Task.Run, không await).
        blockProbe = true;
        Task startTask = Task.Run(
            () => coordinator.StartAsync(force: true, TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // In flight: the run is in progress and now publishes Checking EARLY (BA 17-11 — the modal must
        // be visible during the probe window), so Step reads Checking, not the stale Done.
        // Đang chạy: lượt run đang diễn ra và giờ publish Checking SỚM (BA 17-11 — modal phải hiện
        // trong cửa sổ probe), nên Step đọc là Checking, không phải Done cũ.
        Assert.True(coordinator.IsRunning);
        Assert.Equal(SetupStep.Checking, coordinator.Step);
        Assert.False(coordinator.IsComplete);
        Assert.False(PipelineGate.CanStartPipeline(coordinator.IsComplete, coordinator.IsRunning, coordinator.SkippedForSession));

        release.SetResult();
        await startTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // The checking operation has finished, but the fresh wizard is now waiting for its first answer.
        // IsRunning must be false while paused, and the old completion cannot reopen the pipeline gate.
        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);
        Assert.False(coordinator.IsComplete);
        Assert.False(coordinator.IsRunning);
        Assert.Null(ReadSetupJson().Dets);
        Assert.Single(_uvFake.SyncCalls); // phase 1 only; the fresh rerun has not entered the pipeline
    }

    [Fact]
    public async Task IsRunning_FalseWhenRunPausesOrFails()
    {
        // Idle from construction: no operation in flight yet.
        // Rảnh ngay từ khi tạo: chưa có thao tác nào đang chạy.
        var coordinator = NewCoordinator();
        Assert.False(coordinator.IsRunning);

        // Pause: no det/rec answer yet — StartAsync returns having paused at ChoosingOcrModels; the run
        // is over even though the wizard still waits for user input.
        // Dừng chờ: chưa trả lời màn det/rec — StartAsync trả về sau khi dừng ở ChoosingOcrModels; lượt
        // chạy đã kết thúc dù wizard vẫn đang chờ user nhập liệu.
        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);
        Assert.False(coordinator.IsRunning);

        // Fail: hard Checking failure (disk below the GPU floor) — Failed; the run is over too.
        // Fail: Checking fail cứng (đĩa dưới sàn GPU) — Failed; lượt chạy cũng đã kết thúc.
        var failed = NewCoordinator(diskFree: _ => 1 * GB);
        await failed.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.Failed, failed.Step);
        Assert.False(failed.IsRunning);
    }

    // ── "Bỏ qua thiết lập" cho phiên này (popup xác nhận — spec 2026-11-13) ─────────────────────────

    [Fact]
    public void SkipForSession_SetsFlagAndPublishes_WithoutClosingApp()
    {
        var coordinator = NewCoordinator();
        int before = _changedCount;

        coordinator.SkipForSession();

        Assert.True(coordinator.SkippedForSession);
        Assert.True(_changedCount > before);
        Assert.False(_closeAppCalled);
        Assert.False(coordinator.IsComplete); // không ghi state: lần mở sau wizard nhắc lại
    }

    [Fact]
    public void Skip_ClosesApp()
    {
        var coordinator = NewCoordinator();

        coordinator.Skip();

        Assert.True(_closeAppCalled);
        Assert.False(coordinator.SkippedForSession);
    }

    [Fact]
    public async Task StartAsync_ClearsSessionSkip()
    {
        var coordinator = NewCoordinator();
        coordinator.SkipForSession();
        Assert.True(coordinator.SkippedForSession);

        // State trống → lượt chạy dừng ở ChoosingOcrModels; chỉ cần chứng minh cờ bị thu hồi khi lượt chạy bắt đầu.
        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.False(coordinator.SkippedForSession);
    }

    [Fact]
    public async Task SecondStartAsync_WhileRunInFlight_IsANoOp()
    {
        // Chống double-click (popup + nút rerun): lời gọi thứ hai trong lúc một lượt đang chạy phải
        // no-op — TryBeginRun giữ _running, không có lượt chồng. (Cùng kỹ thuật latch probe mạng như
        // test ForcedRerun ở trên.)
        var blockProbe = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<string, bool> probe = _ =>
        {
            if (!blockProbe) return true;
            entered.TrySetResult();
            release.Task.Wait(TestContext.Current.CancellationToken);
            return true;
        };
        var coordinator = NewCoordinator(isHostReachable: probe);
        blockProbe = true;
        Task first = Task.Run(
            () => coordinator.StartAsync(ct: TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Task second = coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.True(second.IsCompleted); // TryBeginRun false → trả về ngay, không chồng lượt
        Assert.True(coordinator.IsRunning);

        release.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(coordinator.IsRunning);
    }

    // ── Task 2: rerun/artifact integrity, Applying và deletion ─────────────────────────────────────

    [Fact]
    public async Task ForceRerun_ReanswersAndRepairsOnlyMissingArtifacts()
    {
        const string mediumDet = "PP-OCRv6_medium_det";
        const string otherLlm = "Hy-MT2-7B-Q5_K_M";
        WriteCompleteSetup(
            dets: [FakeCoreBridge.DetModel, mediumDet],
            activeDet: FakeCoreBridge.DetModel,
            llmModels: [FakeCoreBridge.LlmCatalogNames[0], otherLlm],
            activeLlm: FakeCoreBridge.LlmCatalogNames[0]);
        _settings.Save(AppSettings.Default with
        {
            ApiKey = "fixture-key",
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = FakeCoreBridge.LlmCatalogNames[0],
        });
        string settingsBefore = File.ReadAllText(_settingsJson);
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        _bridge.LlmInstalled.Add(FakeCoreBridge.LlmCatalogNames[0]);
        _bridge.LlmRuntimeInstalled = true;
        _bridge.LlmRuntimeTag = "b7234";
        _bridge.LlmRuntimeLatestTag = "b7234";
        var coordinator = NewCoordinator(
            modelDirExists: path => !HasModelDir(path, mediumDet));

        await coordinator.StartAsync(force: true, TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);
        SetupState fresh = ReadSetupJson();
        Assert.Null(fresh.Dets);
        Assert.Null(fresh.Recs);
        Assert.Null(fresh.Langs);
        Assert.Null(fresh.LlmModels);
        Assert.Equal(settingsBefore, File.ReadAllText(_settingsJson));
        Assert.Empty(_bridge.Downloaded);
        Assert.Empty(_bridge.LlmDownloaded);
        Assert.Empty(_uvFake.SyncCalls);

        await coordinator.ContinueWithOcrModelsAsync(
            [FakeCoreBridge.DetModel, mediumDet], FakeCoreBridge.DetModel,
            [FakeCoreBridge.RecModel], FakeCoreBridge.RecModel, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLanguages, coordinator.Step);
        Assert.Empty(_bridge.Downloaded);

        await coordinator.ContinueWithLanguagesAsync([], null, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLlmModels, coordinator.Step);
        Assert.Empty(_bridge.LlmDownloaded);

        await coordinator.ContinueWithLlmModelsAsync(
            [FakeCoreBridge.LlmCatalogNames[0], otherLlm], FakeCoreBridge.LlmCatalogNames[0],
            TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        SetupState state = ReadSetupJson();
        Assert.Equal([FakeCoreBridge.DetModel, mediumDet], state.Dets);
        Assert.Equal(FakeCoreBridge.DetModel, state.ActiveDet);
        Assert.Equal([FakeCoreBridge.RecModel], state.Recs);
        Assert.Empty(state.Langs!);
        Assert.Equal([FakeCoreBridge.LlmCatalogNames[0], otherLlm], state.LlmModels);
        Assert.Equal(FakeCoreBridge.LlmCatalogNames[0], state.ActiveLlm);
        Assert.Equal([mediumDet], _bridge.Downloaded);
        Assert.Equal([otherLlm], _bridge.LlmDownloaded);
        Assert.Empty(_bridge.LlmRuntimeDownloads);
        Assert.Equal("fixture-key", _settings.Load().ApiKey);
        Assert.Empty(_bridge.DeleteCalls);
    }

    [Fact]
    public async Task Applying_CallsOcrModelsSetBeforeDone()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        var coordinator = NewCoordinator();
        _bridge.OnOcrSet = () =>
        {
            Assert.Equal(SetupStep.Applying, coordinator.Step);
            AppSettings persisted = _settings.Load();
            Assert.Equal(FakeCoreBridge.DetModel, persisted.OcrDet);
            Assert.Equal(FakeCoreBridge.RecModel, persisted.OcrRec);
        };

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal([(FakeCoreBridge.DetModel, FakeCoreBridge.RecModel)], _bridge.OcrSetCalls);
    }

    [Fact]
    public async Task Applying_OcrSetFailure_DoesNotComplete_AndRetryIsIdempotent()
    {
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        _bridge.OcrSetFailuresRemaining = SetupCoordinator.MaxRetries + 1;
        var coordinator = NewCoordinator();

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.False(coordinator.IsComplete);
        Assert.Equal(SetupCoordinator.MaxRetries + 1, _bridge.OcrSetCalls.Count);
        Assert.All(_bridge.OcrSetCalls,
            pair => Assert.Equal((FakeCoreBridge.DetModel, FakeCoreBridge.RecModel), pair));
        Assert.False(ReadSetupJson().IsComplete);
        Assert.Equal(FakeCoreBridge.DetModel, _settings.Load().OcrDet);
        Assert.Equal(FakeCoreBridge.RecModel, _settings.Load().OcrRec);

        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(SetupCoordinator.MaxRetries + 2, _bridge.OcrSetCalls.Count);
        Assert.Equal((FakeCoreBridge.DetModel, FakeCoreBridge.RecModel), _bridge.OcrSetCalls[^1]);
    }

    [Fact]
    public void RemoveDeletedModel_UpdatesSetupSettingsAndPublishes()
    {
        const string deleted = "PP-OCRv6_medium_det";
        WriteCompleteSetup(
            dets: [FakeCoreBridge.DetModel, deleted], activeDet: deleted);
        _settings.Save(AppSettings.Default with
        {
            OcrDet = deleted,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = string.Empty,
        });
        var coordinator = NewCoordinator();
        int before = _changedCount;

        coordinator.RemoveDeletedModel(
            deleted,
            [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel],
            [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel]);

        SetupState state = ReadSetupJson();
        Assert.Equal([FakeCoreBridge.DetModel], state.Dets);
        Assert.Equal(FakeCoreBridge.DetModel, state.ActiveDet);
        Assert.Equal(FakeCoreBridge.DetModel, coordinator.ActiveDet);
        Assert.Equal(FakeCoreBridge.DetModel, _settings.Load().OcrDet);
        Assert.True(state.IsComplete);
        Assert.True(coordinator.IsComplete);
        Assert.True(_changedCount > before);
    }

    [Theory]
    [InlineData("setup.json")]
    [InlineData("settings.json")]
    public void Delete_PersistenceFailure_FailsClosed(string failingFile)
    {
        const string deleted = "PP-OCRv6_medium_det";
        WriteCompleteSetup(dets: [deleted], activeDet: deleted);
        _settings.Save(AppSettings.Default with
        {
            OcrDet = deleted,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = string.Empty,
        });
        var coordinator = NewCoordinator();
        int before = _changedCount;
        if (failingFile == "setup.json")
        {
            File.Delete(_setupJson);
            Directory.CreateDirectory(_setupJson);
        }
        else
        {
            File.Delete(_settingsJson);
            Directory.CreateDirectory(_settingsJson);
        }

        InvalidOperationException failure = Assert.Throws<InvalidOperationException>(() =>
            coordinator.RemoveDeletedModel(deleted, [], []));

        Assert.False(coordinator.IsComplete);
        Assert.False(PipelineGate.CanStartPipeline(
            coordinator.IsComplete, coordinator.IsRunning, coordinator.SkippedForSession));
        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Equal(string.Empty, coordinator.ActiveDet);
        Assert.Contains(failingFile, failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(_changedCount > before);
        if (failingFile == "settings.json")
        {
            SetupState persisted = ReadSetupJson();
            Assert.False(persisted.IsComplete);
            Assert.Equal(string.Empty, persisted.ActiveDet);
        }
    }

    [Fact]
    public async Task Delete_SettingsFailure_RepairNeverRestoresDeletedLlm()
    {
        string deleted = FakeCoreBridge.LlmCatalogNames[1];
        WriteCompleteSetup(llmModels: [deleted], activeLlm: deleted);
        _settings.Save(AppSettings.Default with
        {
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = deleted,
        });
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        var coordinator = NewCoordinator();
        File.Delete(_settingsJson);
        Directory.CreateDirectory(_settingsJson);
        Assert.Throws<InvalidOperationException>(() => coordinator.RemoveDeletedModel(
            deleted, [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel],
            [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel]));

        Directory.Delete(_settingsJson, recursive: true);
        _settings.Save(AppSettings.Default with
        {
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = deleted,
        });
        await coordinator.RetryAsync(TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLlmModels, coordinator.Step);

        await coordinator.ContinueWithLlmModelsAsync([], null, TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(string.Empty, _settings.Load().LlmActiveModel);
        Assert.DoesNotContain(deleted, _bridge.LlmSetCalls);
    }

    [Fact]
    public void BeginModelDeletion_PersistsIntentAndClosesGateBeforeCompletion()
    {
        WriteCompleteSetup();
        var coordinator = NewCoordinator();
        string deleted = FakeCoreBridge.LlmCatalogNames[1];

        coordinator.BeginModelDeletion(
            deleted, [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel],
            [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel]);

        Assert.True(File.Exists(_deletionJson));
        using JsonDocument journal = JsonDocument.Parse(File.ReadAllText(_deletionJson));
        Assert.Equal(deleted, journal.RootElement.GetProperty("name").GetString());
        Assert.False(coordinator.IsComplete);
        Assert.False(PipelineGate.CanStartPipeline(
            coordinator.IsComplete, coordinator.IsRunning, coordinator.SkippedForSession));
    }

    [Fact]
    public async Task Delete_RpcRejectedBeforeDelete_RestoresSelectionsAndOriginalError()
    {
        (string deleted, string replacement) = PrepareLlmDeletion();
        _bridge.DeleteError = new InvalidOperationException("RPC rejected before delete");
        var coordinator = NewCoordinator();

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.DeleteLlmModelAsync(deleted, [replacement], [], TestContext.Current.CancellationToken));

        Assert.Equal("RPC rejected before delete", error.Message);
        Assert.True(coordinator.IsComplete);
        Assert.Equal(deleted, coordinator.ActiveLlm);
        Assert.Equal(deleted, ReadSetupJson().ActiveLlm);
        Assert.Equal(deleted, _settings.Load().LlmActiveModel);
        Assert.Equal("fixture-secret", _settings.Load().ApiKey);
        Assert.False(File.Exists(_deletionJson));
        Assert.Single(_bridge.DeleteCalls);
        Assert.Empty(_bridge.LlmDownloaded);
    }

    [Fact]
    public async Task Delete_RpcErrorAfterConfirmedDelete_CompletesDeletedConfirmedState()
    {
        (string deleted, string replacement) = PrepareLlmDeletion();
        _bridge.DeleteError = new InvalidOperationException("response lost after delete");
        _bridge.DeleteErrorAfterRemoval = true;
        var coordinator = NewCoordinator();

        await coordinator.DeleteLlmModelAsync(
            deleted, [replacement], [], TestContext.Current.CancellationToken);

        Assert.True(coordinator.IsComplete);
        Assert.Equal(replacement, coordinator.ActiveLlm);
        Assert.Equal(replacement, ReadSetupJson().ActiveLlm);
        Assert.Equal(replacement, _settings.Load().LlmActiveModel);
        Assert.False(File.Exists(_deletionJson));
        Assert.Single(_bridge.DeleteCalls);
        Assert.Empty(_bridge.LlmDownloaded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_AmbiguousOutcome_SameSessionRetryReconcilesActualCatalog(bool confirmedMissing)
    {
        (string deleted, string replacement) = PrepareLlmDeletion();
        _bridge.DeleteError = new InvalidOperationException("unknown RPC outcome");
        _bridge.DeleteErrorAfterRemoval = confirmedMissing;
        _bridge.LlmListError = new IOException("catalog temporarily unavailable");
        var coordinator = NewCoordinator();

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.DeleteLlmModelAsync(deleted, [replacement], [], TestContext.Current.CancellationToken));

        Assert.Contains("unknown RPC outcome", error.Message, StringComparison.Ordinal);
        Assert.Contains("retry", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Equal(deleted, coordinator.ActiveLlm);
        Assert.Equal(deleted, ReadSetupJson().ActiveLlm);
        Assert.Equal("Pending", JsonDocument.Parse(File.ReadAllText(_deletionJson)).RootElement.GetProperty("state").GetString());
        Assert.Empty(_bridge.LlmDownloaded);

        _bridge.LlmListError = null;
        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        string expected = confirmedMissing ? replacement : deleted;
        Assert.Equal(expected, coordinator.ActiveLlm);
        Assert.Equal(expected, ReadSetupJson().ActiveLlm);
        Assert.Equal(expected, _settings.Load().LlmActiveModel);
        Assert.True(coordinator.IsComplete);
        Assert.False(File.Exists(_deletionJson));
        Assert.Single(_bridge.DeleteCalls); // retry reconciles; it never deletes again
        Assert.Empty(_bridge.LlmDownloaded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_AmbiguousOutcome_RestartReconcilesBeforeAnyDownload(bool confirmedMissing)
    {
        (string deleted, string replacement) = PrepareLlmDeletion();
        _bridge.DeleteError = new InvalidOperationException("process lost the RPC response");
        _bridge.DeleteErrorAfterRemoval = confirmedMissing;
        _bridge.LlmListError = new IOException("catalog temporarily unavailable");
        var coordinator = NewCoordinator();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.DeleteLlmModelAsync(deleted, [replacement], [], TestContext.Current.CancellationToken));

        var restarted = NewCoordinator();
        Assert.Equal(SetupStep.Failed, restarted.Step);
        Assert.Equal(deleted, restarted.ActiveLlm); // restart alone proves nothing about deletion
        Assert.Equal(deleted, ReadSetupJson().ActiveLlm);

        _bridge.LlmListError = null;
        await restarted.StartAsync(ct: TestContext.Current.CancellationToken);

        string expected = confirmedMissing ? replacement : deleted;
        Assert.Equal(expected, restarted.ActiveLlm);
        Assert.Equal(expected, ReadSetupJson().ActiveLlm);
        Assert.Equal(expected, _settings.Load().LlmActiveModel);
        Assert.True(restarted.IsComplete);
        Assert.False(File.Exists(_deletionJson));
        Assert.Single(_bridge.DeleteCalls);
        Assert.Empty(_bridge.LlmDownloaded);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Delete_AmbiguousOutcome_ColdCoreIsStartedBeforeCatalogReconciliation(
        bool confirmedMissing, bool useRetry)
    {
        (string deleted, string replacement) = PrepareLlmDeletion();
        _bridge.DeleteError = new InvalidOperationException("process lost the RPC response");
        _bridge.DeleteErrorAfterRemoval = confirmedMissing;
        _bridge.LlmListError = new IOException("catalog temporarily unavailable");
        var coordinator = NewCoordinator();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.DeleteLlmModelAsync(deleted, [replacement], [], TestContext.Current.CancellationToken));

        _bridge.LlmListError = null;
        _bridge.ColdCore = true;
        var restarted = NewCoordinator();
        if (useRetry) await restarted.RetryAsync(TestContext.Current.CancellationToken);
        else await restarted.StartAsync(ct: TestContext.Current.CancellationToken);

        string expected = confirmedMissing ? replacement : deleted;
        Assert.Equal(expected, restarted.ActiveLlm);
        Assert.Equal(expected, ReadSetupJson().ActiveLlm);
        Assert.Equal(expected, _settings.Load().LlmActiveModel);
        Assert.True(restarted.IsComplete);
        Assert.Equal(1, _bridge.EnsureStartedCount);
        Assert.False(_bridge.ColdCore);
        Assert.False(File.Exists(_deletionJson));
        Assert.Single(_bridge.DeleteCalls);
        Assert.Empty(_bridge.LlmDownloaded);
    }

    [Fact]
    public async Task Delete_ConfirmedMarkerPrecedesFailClosedSelectionPersistence()
    {
        (string deleted, string replacement) = PrepareLlmDeletion();
        var coordinator = NewCoordinator();
        File.Delete(_setupJson);
        Directory.CreateDirectory(_setupJson);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.DeleteLlmModelAsync(deleted, [replacement], [], TestContext.Current.CancellationToken));

        using JsonDocument journal = JsonDocument.Parse(File.ReadAllText(_deletionJson));
        Assert.Equal("DeletedConfirmed", journal.RootElement.GetProperty("state").GetString());
        Assert.Equal(deleted, journal.RootElement.GetProperty("name").GetString());
        Assert.False(coordinator.IsComplete);
        Assert.DoesNotContain(deleted, _bridge.LlmInstalled);
        Assert.DoesNotContain("fixture-secret", File.ReadAllText(_deletionJson), StringComparison.Ordinal);
    }

    private (string Deleted, string Replacement) PrepareLlmDeletion()
    {
        string deleted = FakeCoreBridge.LlmCatalogNames[1];
        string replacement = FakeCoreBridge.LlmCatalogNames[0];
        WriteCompleteSetup(llmModels: [deleted, replacement], activeLlm: deleted);
        _settings.Save(AppSettings.Default with
        {
            ApiKey = "fixture-secret",
            LlmApiKey = "fixture-llm-secret",
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = deleted,
        });
        _bridge.LlmInstalled.Add(deleted);
        _bridge.LlmInstalled.Add(replacement);
        _bridge.LlmRuntimeInstalled = true;
        _bridge.LlmRuntimeTag = "b7234";
        _bridge.LlmRuntimeLatestTag = "b7234";
        return (deleted, replacement);
    }

    [Fact]
    public void PendingDeletion_Restart_DoesNotApplyAfterDeleteOrExposeSecrets()
    {
        string deleted = FakeCoreBridge.LlmCatalogNames[1];
        WriteCompleteSetup(llmModels: [deleted], activeLlm: deleted);
        _settings.Save(AppSettings.Default with
        {
            ApiKey = "fixture-secret-never-journal",
            LlmApiKey = "fixture-llm-secret-never-journal",
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = deleted,
        });
        var coordinator = NewCoordinator();
        coordinator.BeginModelDeletion(deleted, [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel], []);

        var restarted = NewCoordinator();

        Assert.Equal(deleted, restarted.ActiveLlm); // Pending is intent, not proof of deletion
        Assert.Equal(SetupStep.Failed, restarted.Step);
        Assert.False(restarted.IsComplete);
        string journal = File.ReadAllText(_deletionJson);
        Assert.Contains("pending", journal, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fixture-secret", journal, StringComparison.Ordinal);
        Assert.DoesNotContain("apiKey", journal, StringComparison.Ordinal);
        Assert.Contains("rollback", journal, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(deleted, ReadSetupJson().ActiveLlm);
    }

    [Fact]
    public async Task Retry_NullActiveLlm_DoesNotCompleteUntilDeletedSettingsSynced()
    {
        string deleted = FakeCoreBridge.LlmCatalogNames[1];
        WriteCompleteSetup(llmModels: [], activeLlm: null);
        _settings.Save(AppSettings.Default with
        {
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = deleted,
        });
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        var coordinator = NewCoordinator();
        File.Delete(_settingsJson);
        Directory.CreateDirectory(_settingsJson);
        Assert.Throws<InvalidOperationException>(() => coordinator.RemoveDeletedModel(
            deleted, [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel],
            [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel]));

        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        Assert.False(coordinator.IsComplete);
        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.True(File.Exists(_deletionJson));

        Directory.Delete(_settingsJson, recursive: true);
        _settings.Save(AppSettings.Default with
        {
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = deleted,
        });
        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Equal(string.Empty, _settings.Load().LlmActiveModel);
        Assert.False(File.Exists(_deletionJson));
    }

    [Fact]
    public void Delete_PersistenceFailure_SkipForSession_KeepsGateClosed()
    {
        const string deleted = "PP-OCRv6_medium_det";
        WriteCompleteSetup(dets: [FakeCoreBridge.DetModel, deleted], activeDet: deleted);
        _settings.Save(AppSettings.Default with { OcrDet = deleted });
        var coordinator = NewCoordinator();
        File.Delete(_settingsJson);
        Directory.CreateDirectory(_settingsJson);
        Assert.Throws<InvalidOperationException>(() => coordinator.RemoveDeletedModel(
            deleted, [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel],
            [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel]));

        coordinator.SkipForSession();

        Assert.False(coordinator.SkippedForSession);
        Assert.False(PipelineGate.CanStartPipeline(
            coordinator.IsComplete, coordinator.IsRunning, coordinator.SkippedForSession));
    }

    [Fact]
    public async Task Delete_FirstSetupWriteFailure_RestartRestoresTombstoneWithoutRedownload()
    {
        string deleted = FakeCoreBridge.LlmCatalogNames[1];
        WriteCompleteSetup(llmModels: [deleted], activeLlm: deleted);
        _settings.Save(AppSettings.Default with
        {
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = deleted,
        });
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        string staleSetup = File.ReadAllText(_setupJson);
        var coordinator = NewCoordinator();
        File.Delete(_setupJson);
        Directory.CreateDirectory(_setupJson);
        Assert.Throws<InvalidOperationException>(() => coordinator.RemoveDeletedModel(
            deleted, [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel],
            [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel]));
        Directory.Delete(_setupJson, recursive: true);
        File.WriteAllText(_setupJson, staleSetup);

        var restarted = NewCoordinator();

        Assert.False(restarted.IsComplete);
        Assert.NotEqual(deleted, restarted.ActiveLlm);
        Assert.False(PipelineGate.CanStartPipeline(
            restarted.IsComplete, restarted.IsRunning, restarted.SkippedForSession));
        await restarted.StartAsync(ct: TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLlmModels, restarted.Step);
        Assert.DoesNotContain(deleted, _bridge.LlmDownloaded);
    }

    [Fact]
    public async Task Retry_DefaultReplacement_RequiresSuccessfulSettingsWriteBeforeJournalClear()
    {
        string replacement = AppSettings.Default.LlmActiveModel;
        string deleted = FakeCoreBridge.LlmCatalogNames[1];
        WriteCompleteSetup(llmModels: [deleted, replacement], activeLlm: deleted);
        _settings.Save(AppSettings.Default with
        {
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = deleted,
        });
        _bridge.Installed.Add(FakeCoreBridge.DetModel);
        _bridge.Installed.Add(FakeCoreBridge.RecModel);
        var coordinator = NewCoordinator();
        int settingsWrites = 0;
        _settings.Changed += () => settingsWrites++;
        File.Delete(_settingsJson);
        Directory.CreateDirectory(_settingsJson);
        Assert.Throws<InvalidOperationException>(() => coordinator.RemoveDeletedModel(
            deleted,
            [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel, replacement],
            [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel, replacement]));

        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        Assert.False(coordinator.IsComplete);
        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.True(File.Exists(_deletionJson));
        Assert.Equal(0, settingsWrites);

        Directory.Delete(_settingsJson, recursive: true);
        _settings.Save(AppSettings.Default with
        {
            OcrDet = FakeCoreBridge.DetModel,
            OcrRec = FakeCoreBridge.RecModel,
            LlmActiveModel = deleted,
        });
        settingsWrites = 0;
        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.True(settingsWrites > 0);
        Assert.Equal(replacement, _settings.Load().LlmActiveModel);
        Assert.NotEqual(deleted, _settings.Load().LlmActiveModel);
        Assert.False(File.Exists(_deletionJson));
    }

    // ── Task 3: observable setup faults and fail-fast model downloads ─────────────────────────────

    [Fact]
    public async Task StartAsync_SaveFault_PublishesFailedAndReleasesRun()
    {
        // A directory at setup.json makes the real atomic Save fail when it tries to replace that path.
        Directory.CreateDirectory(_setupJson);
        var logger = new RecordingLogger<SetupCoordinator>();
        var coordinator = NewCoordinator(logger: logger);
        SetupMessage? publishedError = null;
        var runningAtFailurePublishes = new List<bool>();
        coordinator.Changed += () =>
        {
            if (coordinator.Step != SetupStep.Failed) return;
            publishedError = coordinator.Error;
            runningAtFailurePublishes.Add(coordinator.IsRunning);
        };

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Equal("setup.fail.unexpected", coordinator.Error?.Key);
        Assert.NotEqual("setup.fail.unexpected", Text(coordinator.Error));
        Assert.NotNull(publishedError);
        Assert.Equal([true, false], runningAtFailurePublishes); // failure first, then the idle completion notification
        Assert.False(coordinator.IsRunning);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error && entry.Exception is not null);
    }

    [Fact]
    public async Task StartAsync_FaultFromDoneBeforeChecking_RetryRecoversFromChecking()
    {
        WriteCompleteSetup();
        int stateLoads = 0;
        SetupState StateFactory()
        {
            stateLoads++;
            if (stateLoads == 2) throw new InvalidOperationException("injected pre-check load fault");
            return SetupState.Load(_setupJson);
        }
        var coordinator = NewCoordinator(stateFactory: StateFactory);
        Assert.Equal(SetupStep.Done, coordinator.Step);
        string setupBefore = File.ReadAllText(_setupJson);

        await coordinator.StartAsync(force: true, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Equal(setupBefore, File.ReadAllText(_setupJson)); // no fresh reset when loading the old state failed

        // Retry keeps ordinary resume semantics; this is not a second forced reset.
        await coordinator.RetryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.NotEmpty(coordinator.Checks); // Retry really re-entered Checking instead of indexing PipelineSteps[-1].
        Assert.Single(_uvFake.SyncCalls);    // The normal recovery pipeline then ran through Done.
        Assert.False(coordinator.IsRunning);
    }

    [Fact]
    public async Task DownloadModels_DownloadError_FailsAttemptImmediately()
    {
        WriteCompleteSetup();
        _bridge.OcrDownloadErrors[FakeCoreBridge.DetModel] = "fake background download failed";
        var coordinator = NewCoordinator(
            modelPollInterval: TimeSpan.FromMinutes(1),
            modelDownloadTimeout: TimeSpan.FromMinutes(1));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));

        await coordinator.StartAsync(force: true, deadline.Token);
        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);
        Assert.Null(ReadSetupJson().Dets);
        Assert.False(File.Exists(_settingsJson)); // reset and question screens do not rewrite app settings
        Assert.Empty(_uvFake.SyncCalls);

        await coordinator.ContinueWithOcrModelsAsync([FakeCoreBridge.DetModel], FakeCoreBridge.DetModel,
            [FakeCoreBridge.RecModel], FakeCoreBridge.RecModel, deadline.Token);
        Assert.Equal(SetupStep.ChoosingLanguages, coordinator.Step);
        await coordinator.ContinueWithLanguagesAsync([], null, deadline.Token);
        Assert.Equal(SetupStep.ChoosingLlmModels, coordinator.Step);
        await coordinator.ContinueWithLlmModelsAsync([], null, deadline.Token);

        Assert.False(deadline.IsCancellationRequested); // no poll-interval or 60-minute wait after the failure
        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Equal("setup.fail.models", coordinator.Error?.Key);
        Assert.Equal(SetupCoordinator.MaxRetries + 1,
            _bridge.Downloaded.Count(name => name == FakeCoreBridge.DetModel));
        Assert.Equal(1, _bridge.Downloaded.Count(name => name == FakeCoreBridge.RecModel));
        Assert.False(coordinator.IsRunning);
    }

    [Fact]
    public async Task ForceRerun_AfterFailedDownload_ClearsStaleErrorDownloadsAndEma()
    {
        WriteCompleteSetup();
        SetupState incomplete = ReadSetupJson() with { IsComplete = false };
        incomplete.Save();
        _bridge.OcrDownloadErrors[FakeCoreBridge.DetModel] = "first download run failed";
        _bridge.OcrDownloadProgress[FakeCoreBridge.DetModel] = (50, 100, 100d);
        var coordinator = NewCoordinator();
        var previousSpeeds = new List<double?>();
        coordinator.Changed += () =>
        {
            if (coordinator.Step != SetupStep.DownloadingModels) return;
            previousSpeeds.AddRange(coordinator.Downloads.Select(download => download.BytesPerSec));
        };

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.Equal("setup.fail.models", coordinator.Error?.Key);
        Assert.Contains(100d, previousSpeeds); // the failed run really populated the EMA
        Assert.Empty(coordinator.Downloads);

        _bridge.OcrDownloadErrors.Remove(FakeCoreBridge.DetModel);
        _bridge.OcrDownloadProgress[FakeCoreBridge.DetModel] = (75, 100, 200d);
        await coordinator.StartAsync(force: true, ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);
        Assert.Null(coordinator.Error);
        Assert.Empty(coordinator.Downloads);
        var freshSnapshots = new List<SetupDownloadInfo>();
        coordinator.Changed += () =>
        {
            if (coordinator.Step == SetupStep.DownloadingModels)
                freshSnapshots.AddRange(coordinator.Downloads);
        };

        await coordinator.ContinueWithOcrModelsAsync([FakeCoreBridge.DetModel], FakeCoreBridge.DetModel,
            [FakeCoreBridge.RecModel], FakeCoreBridge.RecModel, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLanguages, coordinator.Step);
        await coordinator.ContinueWithLanguagesAsync([], null, TestContext.Current.CancellationToken);
        Assert.Equal(SetupStep.ChoosingLlmModels, coordinator.Step);
        await coordinator.ContinueWithLlmModelsAsync([], null, TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        SetupDownloadInfo fresh = Assert.Single(freshSnapshots);
        Assert.Equal(FakeCoreBridge.DetModel, fresh.Name);
        // A stale EMA would smooth 200 with the failed run's 100 and publish 130 instead.
        Assert.Equal(200d, fresh.BytesPerSec);
        Assert.Empty(coordinator.Downloads);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception, formatter(state, exception)));
    }

    // ── Full UI facade: cheap preflight and fresh question snapshots (T012) ────────────────────────

    [Fact]
    public void NeedsSetup_ReloadsStateAndReprobesArtifactsWithoutStartingCoreOrUv()
    {
        WriteCompleteSetup(
            llmModels: [FakeCoreBridge.LlmCatalogNames[0]],
            activeLlm: FakeCoreBridge.LlmCatalogNames[0]);
        int stateReads = 0;
        int artifactProbes = 0;
        var coordinator = NewCoordinator(
            stateFactory: () =>
            {
                stateReads++;
                return SetupState.Load(_setupJson);
            },
            fileExists: path =>
            {
                artifactProbes++;
                return !path.EndsWith(".partial", StringComparison.Ordinal);
            });
        int readsAfterConstruction = stateReads;
        int probesAfterConstruction = artifactProbes;

        Assert.False(coordinator.NeedsSetup());
        WriteSetupJson("""{"isComplete":false}""");
        Assert.True(coordinator.NeedsSetup());

        Assert.Equal(readsAfterConstruction + 2, stateReads);
        Assert.True(artifactProbes > probesAfterConstruction,
            "NeedsSetup must repeat the cheap selected-artifact probes instead of trusting cached installed state.");
        Assert.Empty(_bridge.Calls);
        Assert.Empty(_uvFake.SyncCalls);
    }

    [Fact]
    public void OcrQuestionSnapshot_RecomputesInstalledStateAndSettingsOnEveryCall()
    {
        WriteSettingsJson($$"""{"provider":"google","src":"auto","dst":"vi","ocrDet":"{{FakeCoreBridge.DetModel}}","ocrRec":"{{FakeCoreBridge.RecModel}}"}""");
        int scans = 0;
        var coordinator = NewCoordinator(scanInstalledModels: _ =>
        {
            scans++;
            return scans == 1
                ? [FakeCoreBridge.DetModel, FakeCoreBridge.RecModel]
                : ["PP-OCRv6_medium_det", "PP-OCRv6_medium_rec", "korean_PP-OCRv5_mobile_rec"];
        });

        SetupOcrQuestionSnapshot first = coordinator.GetOcrQuestionSnapshot();
        WriteSettingsJson("""{"provider":"google","src":"auto","dst":"vi","ocrDet":"PP-OCRv6_medium_det","ocrRec":"korean_PP-OCRv5_mobile_rec"}""");
        SetupOcrQuestionSnapshot second = coordinator.GetOcrQuestionSnapshot();

        Assert.Equal([FakeCoreBridge.DetModel], first.DetSelection.Ticked);
        Assert.Equal([FakeCoreBridge.DetModel], first.DetSelection.Locked);
        Assert.Equal(FakeCoreBridge.DetModel, first.DetSelection.Active);
        Assert.Equal(["PP-OCRv6_medium_det"], second.DetSelection.Ticked);
        Assert.Equal(["PP-OCRv6_medium_det"], second.DetSelection.Locked);
        Assert.Equal("PP-OCRv6_medium_det", second.DetSelection.Active);
        Assert.Equal(["korean_PP-OCRv5_mobile_rec"], second.LanguageSelection.Ticked);
        Assert.Equal("korean_PP-OCRv5_mobile_rec", second.LanguageSelection.Active);
        Assert.Equal("korean_PP-OCRv5_mobile_rec",
            second.LanguageVariants[Assert.Single(second.Languages, choice => choice.PrimaryLang == "ko").PrimaryLang]);
        Assert.Equal([FakeCoreBridge.DetModel], first.DetSelection.Ticked); // first snapshot is immutable
        Assert.Equal(2, scans);
    }

    [Fact]
    public async Task LlmQuestionSnapshot_ReloadsCatalogAndSettingsOnEveryCall()
    {
        string firstName = FakeCoreBridge.LlmCatalogNames[0];
        string secondName = FakeCoreBridge.LlmCatalogNames[1];
        WriteSettingsJson($$"""{"provider":"google","src":"auto","dst":"vi","llmActiveModel":"{{firstName}}"}""");
        int catalogReads = 0;
        var coordinator = NewCoordinator(listLlmModels: _ =>
        {
            catalogReads++;
            bool first = catalogReads == 1;
            return Task.FromResult<IReadOnlyList<LlmModelInfo>>(
            [
                new(firstName, "Q4", "1.8B", 1_000_000_000, first, first, false),
                new(secondName, "Q5", "7B", 4_000_000_000, !first, !first, false),
            ]);
        });

        SetupLlmQuestionSnapshot first = await coordinator.GetLlmQuestionSnapshotAsync(
            TestContext.Current.CancellationToken);
        WriteSettingsJson($$"""{"provider":"google","src":"auto","dst":"vi","llmActiveModel":"{{secondName}}"}""");
        SetupLlmQuestionSnapshot second = await coordinator.GetLlmQuestionSnapshotAsync(
            TestContext.Current.CancellationToken);

        Assert.Equal([firstName], first.Selection.Ticked);
        Assert.Equal(firstName, first.Selection.Active);
        Assert.Equal([secondName], second.Selection.Ticked);
        Assert.Equal([secondName], second.Selection.Locked);
        Assert.Equal(secondName, second.Selection.Active);
        Assert.Equal(2, catalogReads);
        Assert.Empty(_bridge.Calls); // the injected catalog seam is the same boundary used by production DI
    }

    // ── Task 10: cờ engine OCR (`ocrEngine` trong core\config.json) — wizard CHỈ ĐỌC và gate vùng
    //    artifact sidecar (venv/uv/paddle models) + cổng CC theo cờ ────────────────────────────────
    // ── Task 10: the OCR engine flag (`ocrEngine` in core\config.json) — the wizard only READS it
    //    and gates the sidecar artifact area (venv/uv/paddle models) + the CC gate by the flag ────

    [Fact]
    public async Task OnnxEngine_MissingVenvAndUv_StillProceedsToOcrModelsQuestion()
    {
        // Cờ onnx + venv/uv KHÔNG tồn tại: Checking không được fail cổng uv, các dòng checklist
        // env/models (báo thiếu artifact sidecar) bị bỏ, wizard dừng ở màn det/rec như máy mới.
        // The onnx flag + venv/uv NOT existing: Checking must not fail the uv gate, the env/models
        // checklist rows (reporting missing sidecar artifacts) are skipped, and the wizard pauses at
        // the det/rec screen like a fresh machine.
        var coordinator = NewCoordinator(
            isOnnxEngine: () => true,
            fileExists: _ => false); // uv.exe + venv python đều mất

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.ChoosingOcrModels, coordinator.Step);
        Assert.Null(coordinator.Error);
        Assert.DoesNotContain(coordinator.Checks, i => i.Id is "files" or "env" or "models");
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
    }

    [Fact]
    public async Task OnnxEngine_CompleteState_MissingVenv_ShortCircuitsDone()
    {
        // State hoàn tất + venv mất nhưng cờ onnx: venv/paddle không còn là artifact bắt buộc —
        // short-circuit Done vẫn được giữ (NeedsSetup không bắn lại wizard mỗi lần mở app).
        // Complete state + venv lost but the onnx flag: venv/paddle are no longer required artifacts
        // — the Done short-circuit still holds (NeedsSetup does not re-trigger the wizard on every
        // app launch). The sidecar counterpart is StartAsync_CompleteState_ButVenvMissing_RunsWizard.
        WriteCompleteSetup();
        var coordinator = NewCoordinator(
            isOnnxEngine: () => true,
            fileExists: path => !path.EndsWith("python.exe", StringComparison.Ordinal)); // venv MẤT

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
    }

    [Fact]
    public async Task OnnxEngine_GpuFlavor_NullCapability_SkipsCcGateAndSidecarSync()
    {
        // Carry bắt buộc từ review Task 8: InProcessOcrRpc.sidecar.device trả capability null
        // (engine in-process không report CC thật). Cờ onnx ⇒ cổng CC PHẢI được bypass (unknown
        // ≠ fail, không fake capability) và Syncing bỏ qua (không venv paddle để sync).
        // Mandatory carry from the Task 8 review: InProcessOcrRpc.sidecar.device returns a null
        // capability (the in-process engine reports no real CC). With the onnx flag the CC gate MUST
        // be bypassed (unknown ≠ fail, no fabricated capability) and Syncing is skipped (no paddle
        // venv to sync).
        WriteSetupJson("""{"flavor":"gpu","language":"vi","tiers":["small"],"activeTier":"small","extraLangs":[],"llmModels":[]}""");
        _bridge.DeviceResult = new JsonObject { ["device"] = "cpu", ["capability"] = null };
        var coordinator = NewCoordinator(isOnnxEngine: () => true);

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Done, coordinator.Step);
        Assert.Null(coordinator.Error);
        // Cổng CC không được hỏi nữa; sync sidecar không chạy; marker của hai bước bị skip KHÔNG
        // được ghi done — flag đổi lại sidecar phải còn đường kiểm tra thật.
        // The CC gate is never asked again; the sidecar sync does not run; the skipped steps' markers
        // are NOT recorded done — a flip back to sidecar must keep the real check path.
        Assert.DoesNotContain(_bridge.Calls, static c => c.Method == "sidecar.device");
        Assert.Empty(_uvFake.SyncCalls);
        SetupState saved = ReadSetupJson();
        Assert.Equal("done", saved.Steps!["verifyingsidecar"]);
        Assert.False(saved.Steps!.ContainsKey("verifyingfiles"));
        Assert.False(saved.Steps!.ContainsKey("syncing"));
    }

    [Fact]
    public async Task SidecarEngine_MissingUv_FailsCheckingAsBefore()
    {
        // Regression cổng: cờ sidecar (mặc định) + uv.exe mất ⇒ Checking vẫn fail cứng cổng uv như
        // cũ — việc gate theo cờ onnx không được lọt sang đường sidecar.
        // Gate regression: the sidecar flag (default) + uv.exe missing ⇒ Checking still hard-fails
        // the uv gate as before — the onnx gating must not leak into the sidecar path.
        var coordinator = NewCoordinator(
            fileExists: path => !path.EndsWith("uv.exe", StringComparison.OrdinalIgnoreCase));

        await coordinator.StartAsync(ct: TestContext.Current.CancellationToken);

        Assert.Equal(SetupStep.Failed, coordinator.Step);
        Assert.NotNull(coordinator.Error);
        Assert.Contains("giải nén lại zip", Text(coordinator.Error), StringComparison.Ordinal);
        Assert.Empty(_uvFake.SyncCalls);
        Assert.Empty(_bridge.Calls);
    }

    [Fact]
    public void SetupOcrEngine_MissingFile_DefaultsToSidecar()
    {
        string path = Path.Combine(_dir, "core", "config.json"); // file chưa tồn tại

        Assert.Equal("sidecar", SetupOcrEngine.Read(path));
        Assert.False(SetupOcrEngine.IsOnnx(path));
    }

    [Theory]
    [InlineData("""{"ocrEngine":"onnx"}""", true)]
    [InlineData("""{"ocrEngine":"ONNX"}""", true)]
    [InlineData("""{"ocrEngine":"OnNx"}""", true)]
    [InlineData("""{"ocrEngine":"sidecar"}""", false)]
    [InlineData("""{"ocrEngine":"weird"}""", false)]
    [InlineData("""{"ocrFps":5}""", false)]
    [InlineData("""{"ocrEngine":null}""", false)]
    [InlineData("{ not json", false)]
    public void SetupOcrEngine_Read_NormalizesFlagValues(string json, bool expectedOnnx)
    {
        string path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, json);

        Assert.Equal(expectedOnnx ? "onnx" : "sidecar", SetupOcrEngine.Read(path));
        Assert.Equal(expectedOnnx, SetupOcrEngine.IsOnnx(path));
    }

    // ── fakes ─────────────────────────────────────────────────────────────────────────────────────

    private sealed class FakeAdapters(VideoAdapterInfo[] items) : IVideoAdapterSource
    {
        public IReadOnlyList<VideoAdapterInfo> GetAdapters() => items;
    }

    /// <summary>
    /// Arg-aware uv fake: <c>pip show</c> probes answer from <see cref="Installed"/> by exit code only
    /// (R55 — the exit code IS the answer), and every <c>sync</c> call is recorded as its full argv and
    /// answered from <see cref="SyncResults"/> (default: success). Never launches a process.
    /// Fake uv phân biệt theo tham số: lệnh <c>pip show</c> trả lời từ <see cref="Installed"/> chỉ bằng
    /// exit code (R55 — exit code CHÍNH LÀ câu trả lời), mọi lệnh <c>sync</c> được ghi lại toàn bộ argv
    /// và trả lời từ <see cref="SyncResults"/> (mặc định: thành công). Không khởi tiến trình nào.
    /// </summary>
    private sealed class FakeUv : IProcessRunner
    {
        public OcrFlavor? Installed { get; set; }

        public List<string[]> SyncCalls { get; } = [];

        public Queue<(int Exit, string Tail)> SyncResults { get; } = new();

        public Task<(int ExitCode, string OutputTail)> RunAsync(
            string fileName, IReadOnlyList<string> args, string workingDir,
            IDictionary<string, string>? extraEnv, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (args[0] == "pip")
            {
                // `uv pip show <package>`: exit 0 ⇔ that flavor's paddle wheel is installed.
                bool present = Installed is not null &&
                    ((Installed == OcrFlavor.Gpu && args[2] == "paddlepaddle-gpu") ||
                     (Installed == OcrFlavor.Cpu && args[2] == "paddlepaddle"));
                return Task.FromResult((present ? 0 : 1, string.Empty));
            }

            SyncCalls.Add([.. args]);
            (int ExitCode, string OutputTail) result =
                SyncResults.Count > 0 ? SyncResults.Dequeue() : (0, "Using CPython 3.13.2 (managed)");
            return Task.FromResult(result);
        }
    }

    /// <summary>
    /// Recording <see cref="ISetupCoreBridge"/>: every call is stored; the model catalog answers from
    /// <see cref="Installed"/> and a download marks its model installed immediately (a fast network),
    /// so the coordinator's poll loop converges on the next <c>ocr.models.list</c>;
    /// <c>sidecar.device</c> returns <see cref="DeviceResult"/>. The llm-runtime verbs mirror that:
    /// <c>llm.runtime.status</c> answers from <see cref="LlmRuntimeInstalled"/> and a runtime
    /// download records its flavor and completes instantly unless
    /// <see cref="LlmRuntimeDownloadCompletes"/> is turned off (a "network" that never finishes).
    /// Fake <see cref="ISetupCoreBridge"/> ghi lại mọi lời gọi: catalog model trả lời từ
    /// <see cref="Installed"/>, một lệnh download đánh dấu model đó đã cài ngay lập tức (mạng nhanh) để
    /// vòng poll của coordinator hội tụ ở lần <c>ocr.models.list</c> kế tiếp; <c>sidecar.device</c> trả
    /// về <see cref="DeviceResult"/>. Hai verb runtime LLM phản chiếu đúng cách đó:
    /// <c>llm.runtime.status</c> trả lời từ <see cref="LlmRuntimeInstalled"/> và một lệnh tải runtime
    /// ghi lại flavor rồi hoàn tất ngay, trừ khi tắt <see cref="LlmRuntimeDownloadCompletes"/> (mạng
    /// không bao giờ xong).
    /// </summary>
    private sealed class FakeCoreBridge : ISetupCoreBridge
    {
        public const string DetModel = "PP-OCRv6_small_det";
        public const string RecModel = "PP-OCRv6_small_rec";

        /// <summary>All catalog names the fake reports — the real 16-entry catalog shape. Tất cả tên catalog fake báo — đúng hình dạng 16 mục như thật.</summary>
        private static readonly string[] CatalogNames =
        [
            "PP-OCRv6_tiny_det", "PP-OCRv6_small_det", "PP-OCRv6_medium_det",
            "PP-OCRv6_tiny_rec", "PP-OCRv6_small_rec", "PP-OCRv6_medium_rec",
            "korean_PP-OCRv5_mobile_rec", "cyrillic_PP-OCRv5_mobile_rec", "arabic_PP-OCRv5_mobile_rec",
            "th_PP-OCRv5_mobile_rec", "ta_PP-OCRv5_mobile_rec", "te_PP-OCRv5_mobile_rec",
            "devanagari_PP-OCRv5_mobile_rec", "el_PP-OCRv5_mobile_rec",
            "eslav_PP-OCRv5_mobile_rec", "chinese_cht_PP-OCRv3_mobile_rec",
        ];

        public List<(string Method, JsonNode? Params)> Calls { get; } = [];

        public HashSet<string> Installed { get; } = [];

        public List<string> Downloaded { get; } = [];

        /// <summary>Failed idle OCR downloads exposed by the catalog. Các lượt tải OCR đã dừng và báo lỗi trong catalog.</summary>
        public Dictionary<string, string> OcrDownloadErrors { get; } = new(StringComparer.Ordinal);

        /// <summary>Optional progress retained on OCR catalog entries. Tiến độ tùy chọn còn giữ trên các mục catalog OCR.</summary>
        public Dictionary<string, (long ReceivedBytes, long TotalBytes, double? BytesPerSec)> OcrDownloadProgress { get; } =
            new(StringComparer.Ordinal);

        /// <summary>OCR pairs accepted via ocr.models.set, in order. Cặp OCR nhận qua ocr.models.set, theo thứ tự.</summary>
        public List<(string Det, string Rec)> OcrSetCalls { get; } = [];

        /// <summary>Number of ocr.models.set calls that fail before success. Số lời gọi ocr.models.set fail trước khi thành công.</summary>
        public int OcrSetFailuresRemaining { get; set; }

        /// <summary>Runs after a successful pair update. Chạy sau khi cập nhật cặp thành công.</summary>
        public Action? OnOcrSet { get; set; }

        /// <summary>GGUF names the fake reports installed. Tên GGUF fake báo đã cài.</summary>
        public HashSet<string> LlmInstalled { get; } = [];

        /// <summary>Optional delete failure used to exercise rejection and lost-response outcomes. Lỗi xoá tùy chọn để kiểm tra reject và mất phản hồi.</summary>
        public Exception? DeleteError { get; set; }

        /// <summary>Whether the fake removes the artifact before throwing <see cref="DeleteError"/>. Có xoá artifact trước khi ném <see cref="DeleteError"/> hay không.</summary>
        public bool DeleteErrorAfterRemoval { get; set; }

        /// <summary>Optional catalog failures for ambiguous deletion reconciliation. Lỗi catalog tùy chọn cho reconcile xoá chưa rõ kết quả.</summary>
        public Exception? OcrListError { get; set; }
        public Exception? LlmListError { get; set; }

        /// <summary>Delete RPC names in call order. Tên các RPC xoá theo thứ tự gọi.</summary>
        public List<string> DeleteCalls { get; } = [];

        /// <summary>GGUF names accepted via <c>llm.models.download</c>, in order. Tên GGUF nhận qua <c>llm.models.download</c>, theo thứ tự.</summary>
        public List<string> LlmDownloaded { get; } = [];

        /// <summary>Names accepted via <c>llm.models.set</c>, in order. Tên nhận qua <c>llm.models.set</c>, theo thứ tự.</summary>
        public List<string> LlmSetCalls { get; } = [];

        /// <summary>When true, <c>llm.models.set</c> throws (model not installed on Core). Khi true, <c>llm.models.set</c> ném (Core báo model chưa cài).</summary>
        public bool LlmSetThrows { get; set; }

        /// <summary>Catalog names the fake lists via <c>llm.models.list</c>. Tên catalog fake liệt kê qua <c>llm.models.list</c>.</summary>
        public static readonly string[] LlmCatalogNames = ["Hy-MT2-1.8B-UD-Q4_K_XL", "Hy-MT2-7B-Q5_K_M"];

        /// <summary>Whether <c>llm.runtime.status</c> reports the runtime installed. <c>llm.runtime.status</c> có báo runtime đã cài không.</summary>
        public bool LlmRuntimeInstalled { get; set; }

        /// <summary>Tag <c>llm.runtime.check</c> reports as currently installed (null = unknown/offline). Tag <c>llm.runtime.check</c> báo đang cài (null = không rõ/mất mạng).</summary>
        public string? LlmRuntimeTag { get; set; }

        /// <summary>Tag <c>llm.runtime.check</c> reports as latest available (null = offline). Tag <c>llm.runtime.check</c> báo mới nhất (null = mất mạng).</summary>
        public string? LlmRuntimeLatestTag { get; set; }

        /// <summary>When true, <c>llm.runtime.check</c> throws (dead network). Khi true, <c>llm.runtime.check</c> ném (mạng chết).</summary>
        public bool LlmRuntimeCheckThrows { get; set; }

        /// <summary>When false, a runtime download records the flavor but never completes (dead network). Khi false, lệnh tải runtime ghi flavor nhưng không bao giờ xong (mạng chết).</summary>
        public bool LlmRuntimeDownloadCompletes { get; set; } = true;

        /// <summary>Whether the latest accepted runtime attempt is queued/in-flight. Attempt runtime mới nhận còn đang xếp hàng/chạy hay không.</summary>
        public bool LlmRuntimeDownloading { get; set; }

        /// <summary>Attempt state exposed by <c>llm.runtime.status</c>. Trạng thái attempt mà <c>llm.runtime.status</c> phơi ra.</summary>
        public string LlmRuntimeAttemptState { get; set; } = "None";

        /// <summary>Optional full status factory for wire-shape regressions. Factory status đầy đủ tuỳ chọn cho regression về wire shape.</summary>
        public Func<long, JsonObject>? LlmRuntimeStatusFactory { get; set; }

        private long _llmRuntimeAttempt;

        /// <summary>Optional <c>downloadFailed</c> flag the fake includes in <c>llm.runtime.status</c>. Cờ <c>downloadFailed</c> tuỳ chọn fake nhúng vào <c>llm.runtime.status</c>.</summary>
        public bool LlmRuntimeDownloadFailed { get; set; }

        /// <summary>Detailed error exposed as <c>downloadError</c> when <see cref="LlmRuntimeDownloadFailed"/> is set. Lỗi chi tiết phơi qua <c>downloadError</c> khi <see cref="LlmRuntimeDownloadFailed"/> bật.</summary>
        public string? LlmRuntimeDownloadError { get; set; } = "fake release has no matching asset";

        /// <summary>Optional <c>progress</c> object the fake includes in <c>llm.runtime.status</c> (wizard vòng 2 §9). Object <c>progress</c> tuỳ chọn fake nhúng vào <c>llm.runtime.status</c>.</summary>
        public ReTran.Core.Llm.LlmDownloadProgress? LlmRuntimeProgress { get; set; }

        /// <summary>Flavors of accepted <c>llm.runtime.download</c> calls, in order. Các flavor của lệnh <c>llm.runtime.download</c> đã nhận, theo thứ tự.</summary>
        public List<string> LlmRuntimeDownloads { get; } = [];

        /// <summary>Flavors sent to <c>llm.runtime.check</c>; null records a missing parameter. Flavor gửi tới <c>llm.runtime.check</c>; null nghĩa là thiếu tham số.</summary>
        public List<string?> LlmRuntimeChecks { get; } = [];

        public int RestartCount { get; private set; }

        /// <summary>Simulates a peer whose JSON-RPC calls fail until EnsureStartedAsync is called.</summary>
        public bool ColdCore { get; set; }

        /// <summary>Number of cold starts performed by EnsureStartedAsync.</summary>
        public int EnsureStartedCount { get; private set; }

        /// <summary>Starts the fake core only when it is cold.</summary>
        public Task EnsureStartedAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (ColdCore)
            {
                ColdCore = false;
                EnsureStartedCount++;
            }
            return Task.CompletedTask;
        }

        /// <summary>The dev machine's GPU (RTX 5060 Ti, CC 12.0 — measured 2026-11-08).</summary>
        public JsonNode? DeviceResult { get; set; } = new JsonObject
        {
            ["device"] = "gpu:0",
            ["capability"] = new JsonArray(12, 0),
        };

        public Task RestartAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            RestartCount++;
            return Task.CompletedTask;
        }

        public Task<JsonNode?> CallAsync(string method, JsonNode? @params, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (ColdCore) throw new InvalidOperationException("Core not started");
            Calls.Add((method, @params));
            return method switch
            {
                "sidecar.ping" => Task.FromResult<JsonNode?>(JsonValue.Create("pong")),
                "ocr.models.list" => ListOcrModels(),
                "ocr.models.delete" => DeleteOcrModel(@params),
                "ocr.models.recommend" => Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["det"] = DetModel,
                    ["rec"] = RecModel,
                }),
                "ocr.models.download" => Download(@params),
                "ocr.models.set" => SetOcrModelPair(@params),
                "sidecar.device" => Task.FromResult(DeviceResult),
                "llm.runtime.status" => Task.FromResult<JsonNode?>(BuildLlmRuntimeStatus()),
                "llm.runtime.download" => DownloadLlmRuntime(@params),
                "llm.runtime.check" => CheckLlmRuntime(@params),
                "llm.models.list" => ListLlmModels(),
                "llm.models.delete" => DeleteLlmModel(@params),
                "llm.models.download" => DownloadLlmModel(@params),
                "llm.models.set" => SetLlmModel(@params),
                _ => Task.FromResult<JsonNode?>(null),
            };
        }

        private JsonObject BuildLlmRuntimeStatus()
        {
            if (LlmRuntimeStatusFactory is { } factory) return factory(_llmRuntimeAttempt);
            return new JsonObject
            {
                ["tag"] = LlmRuntimeInstalled ? "b7234" : null,
                ["installed"] = LlmRuntimeInstalled,
                ["serverPath"] = LlmRuntimeInstalled
                    ? @"C:\fake\llm\runtime\b7234\llama-server.exe"
                    : null,
                ["downloadFailed"] = LlmRuntimeDownloadFailed,
                ["downloadError"] = LlmRuntimeDownloadFailed ? LlmRuntimeDownloadError : null,
                ["downloading"] = LlmRuntimeDownloading,
                ["attempt"] = _llmRuntimeAttempt,
                ["attemptState"] = LlmRuntimeAttemptState,
                ["progress"] = LlmRuntimeProgress is null
                    ? null
                    : new JsonObject
                    {
                        ["receivedBytes"] = LlmRuntimeProgress.ReceivedBytes,
                        ["totalBytes"] = LlmRuntimeProgress.TotalBytes,
                        ["bytesPerSec"] = LlmRuntimeProgress.BytesPerSec,
                    },
            };
        }

        private Task<JsonNode?> Download(JsonNode? @params)
        {
            string name = @params!["name"]!.GetValue<string>();
            Downloaded.Add(name);
            if (!OcrDownloadErrors.ContainsKey(name))
                Installed.Add(name); // the fake "download" completes immediately unless it failed in the background
            return Task.FromResult<JsonNode?>(new JsonObject { ["accepted"] = true });
        }

        private Task<JsonNode?> SetOcrModelPair(JsonNode? @params)
        {
            string det = @params!["det"]!.GetValue<string>();
            string rec = @params!["rec"]!.GetValue<string>();
            OcrSetCalls.Add((det, rec));
            if (OcrSetFailuresRemaining > 0)
            {
                OcrSetFailuresRemaining--;
                throw new InvalidOperationException("fake: ocr.models.set failed");
            }
            OnOcrSet?.Invoke();
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["active"] = new JsonObject { ["det"] = det, ["rec"] = rec },
            });
        }

        private Task<JsonNode?> DownloadLlmRuntime(JsonNode? @params)
        {
            LlmRuntimeDownloads.Add(@params!["flavor"]!.GetValue<string>());
            _llmRuntimeAttempt++;
            if (LlmRuntimeDownloadCompletes)
            {
                LlmRuntimeAttemptState = "Succeeded";
                LlmRuntimeInstalled = true; // fast network unless disabled
            }
            else if (LlmRuntimeDownloadFailed)
            {
                LlmRuntimeAttemptState = "Failed";
            }
            else if (LlmRuntimeAttemptState != "Cancelled")
            {
                LlmRuntimeAttemptState = "Running";
            }
            LlmRuntimeDownloading = LlmRuntimeAttemptState == "Running";
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["accepted"] = true,
                ["attempt"] = _llmRuntimeAttempt,
            });
        }

        private Task<JsonNode?> CheckLlmRuntime(JsonNode? @params)
        {
            LlmRuntimeChecks.Add(@params?["flavor"]?.GetValue<string>());
            if (LlmRuntimeCheckThrows) throw new InvalidOperationException("fake: llm.runtime.check offline");
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["current"] = LlmRuntimeTag,
                ["latest"] = LlmRuntimeLatestTag,
            });
        }

        private Task<JsonNode?> DownloadLlmModel(JsonNode? @params)
        {
            string name = @params!["name"]!.GetValue<string>();
            LlmDownloaded.Add(name);
            LlmInstalled.Add(name); // fake "download" completes immediately
            return Task.FromResult<JsonNode?>(new JsonObject { ["accepted"] = true });
        }

        private Task<JsonNode?> SetLlmModel(JsonNode? @params)
        {
            if (LlmSetThrows) throw new InvalidOperationException("fake: model not installed");
            LlmSetCalls.Add(@params!["name"]!.GetValue<string>());
            return Task.FromResult<JsonNode?>(new JsonObject { ["active"] = @params!["name"]!.GetValue<string>() });
        }

        private Task<JsonNode?> ListOcrModels()
        {
            if (OcrListError is not null) throw OcrListError;
            return Task.FromResult<JsonNode?>(BuildList());
        }

        private Task<JsonNode?> ListLlmModels()
        {
            if (LlmListError is not null) throw LlmListError;
            return Task.FromResult<JsonNode?>(BuildLlmList());
        }

        private Task<JsonNode?> DeleteOcrModel(JsonNode? @params)
        {
            string name = @params!["name"]!.GetValue<string>();
            DeleteCalls.Add($"ocr:{name}");
            if (DeleteError is null || DeleteErrorAfterRemoval) Installed.Remove(name);
            if (DeleteError is not null) throw DeleteError;
            return Task.FromResult<JsonNode?>(new JsonObject { ["deleted"] = true });
        }

        private Task<JsonNode?> DeleteLlmModel(JsonNode? @params)
        {
            string name = @params!["name"]!.GetValue<string>();
            DeleteCalls.Add($"llm:{name}");
            if (DeleteError is null || DeleteErrorAfterRemoval) LlmInstalled.Remove(name);
            if (DeleteError is not null) throw DeleteError;
            return Task.FromResult<JsonNode?>(new JsonObject { ["deleted"] = true });
        }

        private JsonNode BuildLlmList()
        {
            // Hình dạng thật: array entry phẳng (JsonSerializer của List<LlmModelInfo>).
            var models = new JsonArray();
            foreach (string name in LlmCatalogNames)
            {
                models.Add(new JsonObject
                {
                    ["name"] = name,
                    ["installed"] = LlmInstalled.Contains(name),
                });
            }
            return models;
        }

        private JsonNode BuildList()
        {
            var catalog = new JsonArray();
            foreach (string name in CatalogNames)
            {
                bool hasProgress = OcrDownloadProgress.TryGetValue(
                    name, out (long ReceivedBytes, long TotalBytes, double? BytesPerSec) progress);
                catalog.Add(new JsonObject
                {
                    ["name"] = name,
                    ["kind"] = name.EndsWith("det", StringComparison.Ordinal) ? "det" : "rec",
                    ["installed"] = Installed.Contains(name),
                    ["downloading"] = false,
                    ["downloadError"] = OcrDownloadErrors.TryGetValue(name, out string? error) ? error : null,
                    ["progress"] = hasProgress
                        ? new JsonObject
                        {
                            ["receivedBytes"] = progress.ReceivedBytes,
                            ["totalBytes"] = progress.TotalBytes,
                            ["bytesPerSec"] = progress.BytesPerSec,
                        }
                        : null,
                });
            }

            return new JsonObject
            {
                ["catalog"] = catalog,
                ["active"] = new JsonObject { ["det"] = DetModel, ["rec"] = RecModel },
            };
        }
    }
}
