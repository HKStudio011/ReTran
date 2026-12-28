using System.Text;
using System.Text.Json.Nodes;
using ReTran.Core.Capture;
using ReTran.Core.Capture.Hook;
using ReTran.Core.Cli;
using ReTran.Core.Config;
using ReTran.Core.JsonRpc;
using ReTran.Core.Llm;
using ReTran.Core.Ocr;
using ReTran.Core.Ocr.Onnx;
using ReTran.Core.OcrClient;
using ReTran.Core.Serve;
using ReTran.Core.Translate;

namespace ReTran.Core;

/// <summary>
/// Entry point: `--serve` runs the long-running JSON-RPC peer; a subcommand runs one-shot.
/// Điểm vào: `--serve` chạy peer JSON-RPC dài hạn; subcommand chạy một lần rồi thoát.
/// </summary>
public static class Program
{
    /// <summary>App version reported by core.version and the CLI.</summary>
    public const string Version = "0.1.0";

    /// <summary>Main entry: dispatches to --serve mode or a one-shot subcommand.</summary>
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] == "--serve" || args[0] == "serve")
            return await RunServeAsync();

        var dispatcher = new CommandDispatcher();
        dispatcher.Register("version", _ => Task.FromResult(WriteStdout(Version)));
        CaptureCommands.Register(dispatcher);
        OcrCommands.Register(dispatcher);
        TranslateCommands.Register(dispatcher);
        return await dispatcher.DispatchAsync(args);
    }

    private static int WriteStdout(string s) { Console.Out.Write(s + "\n"); return 0; }

    /// <summary>
    /// Registers core method ocr.spot: validates {image} (-32602) and delegates to the pipeline (-32603 when unavailable).
    /// Đăng ký phương thức core ocr.spot: kiểm tra {image} (-32602) và ủy quyền cho pipeline (-32603 khi không sẵn sàng).
    /// </summary>
    /// <param name="server">Server to register on. Server cần đăng ký.</param>
    /// <param name="pipeline">Pipeline to sidecar, or null when the sidecar could not start. Pipeline tới sidecar, hoặc null khi chưa khởi tạo được.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="server"/> is null.</exception>
    public static void RegisterOcrMethod(JsonRpcServer server, OcrPipeline? pipeline)
    {
        ArgumentNullException.ThrowIfNull(server);
        server.Register("ocr.spot", async p =>
        {
            if (p?["image"] is not JsonValue jv || !jv.TryGetValue<string>(out var image) || image.Length == 0)
                throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                    "missing or empty 'image' (non-empty base64 PNG/JPEG string).");
            if (pipeline is null)
                throw new RpcMethodException(RpcErrorCodes.InternalError,
                    "sidecar not available (python/venv missing or spawn failed).");
            return await pipeline.SpotAsync(image);
        });
    }

    /// <summary>
    /// Builds the OCR RPC peer for the configured engine: the in-process ONNX adapter when
    /// <c>ocrEngine</c> is "onnx" (case-insensitive), otherwise the Python sidecar using the
    /// pre-existing spawn logic unchanged.
    /// Tạo peer RPC OCR cho engine đã cấu hình: adapter ONNX trong tiến trình khi <c>ocrEngine</c>
    /// là "onnx" (không phân biệt hoa thường), ngược lại sidecar Python giữ nguyên logic spawn cũ.
    /// </summary>
    /// <param name="config">Core configuration carrying the engine choice and model settings.
    /// Cấu hình lõi mang lựa chọn engine và cấu hình model.</param>
    /// <param name="ocrShmName">OCR shared-memory section name for the in-process engine;
    /// <see langword="null"/> uses <see cref="OcrShm.Name"/>, the same section the sidecar path
    /// uses. Tên vùng shared memory OCR cho engine trong tiến trình; <see langword="null"/> dùng
    /// <see cref="OcrShm.Name"/>, cùng vùng mà đường sidecar sử dụng.</param>
    /// <param name="repoRoot">Repo root override for the sidecar path (tests);
    /// <see langword="null"/> resolves it via <see cref="OcrBootstrap.FindRepoRoot"/>. Gốc repo
    /// ghi đè cho đường sidecar (test); <see langword="null"/> tự phân giải qua
    /// <see cref="OcrBootstrap.FindRepoRoot"/>.</param>
    /// <returns>The peer, or <see langword="null"/> when the sidecar engine is selected but no
    /// usable Python interpreter exists or the spawn fails. Peer, hoặc <see langword="null"/> khi
    /// chọn sidecar nhưng không có Python dùng được hoặc spawn thất bại.</returns>
    public static ISidecarRpc? BuildOcrRpc(CoreConfig config, string? ocrShmName = null, string? repoRoot = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (string.Equals(config.OcrEngine, "onnx", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("ocr engine: onnx");
            return new InProcessOcrRpc(new OnnxModelManager(DefaultOnnxModelsDir(config)), ocrShmName: ocrShmName);
        }

        Console.Error.WriteLine("ocr engine: sidecar");
        string? root = repoRoot ?? OcrBootstrap.FindRepoRoot();
        if (root is null) return null;
        string? python = OcrBootstrap.ResolvePythonExe(config, root);
        if (python is null) return null;
        try
        {
            // StartAsync is internally synchronous (Process.Start + Task.FromResult), so blocking
            // here preserves the serve-startup behavior with a synchronous factory signature.
            // StartAsync bản thân đồng bộ (Process.Start + Task.FromResult) nên chặn ở đây giữ
            // nguyên hành vi khởi động serve với chữ ký factory đồng bộ.
            return SidecarProcess.StartAsync(python, root, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"sidecar spawn failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// ONNX model directory for the config: the configured value when set, else the default cache
    /// location. Thư mục model ONNX cho cấu hình: giá trị đã cấu hình khi có, không thì vị trí
    /// cache mặc định.
    /// </summary>
    /// <remarks>
    /// The default mirrors <c>model_cache_dir()</c> in ReTran.OCR/src/retran_core/ocr/models.py:
    /// <c>PADDLE_PDX_CACHE_HOME</c> when set (non-empty), else <c>%LOCALAPPDATA%\ReTran\models</c>;
    /// ONNX models live in the <c>official_onnx</c> subdirectory.
    /// Mặc định mô phỏng <c>model_cache_dir()</c> trong ReTran.OCR/src/retran_core/ocr/models.py:
    /// <c>PADDLE_PDX_CACHE_HOME</c> khi được đặt (khác rỗng), không thì
    /// <c>%LOCALAPPDATA%\ReTran\models</c>; model ONNX nằm trong thư mục con <c>official_onnx</c>.
    /// </remarks>
    private static string DefaultOnnxModelsDir(CoreConfig config)
    {
        if (config.OnnxModelsDir is { Length: > 0 } configured) return configured;
        string env = Environment.GetEnvironmentVariable("PADDLE_PDX_CACHE_HOME") ?? string.Empty;
        string root = env.Length > 0
            ? env
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReTran", "models");
        return Path.Combine(root, "official_onnx");
    }

    /// <summary>Runs the long-running JSON-RPC peer on stdio (spawns the OCR sidecar when possible).</summary>
    private static async Task<int> RunServeAsync()
    {
        var server = new JsonRpcServer();
        server.Register("core.ping", _ => Task.FromResult<JsonNode?>(JsonValue.Create("pong")));
        server.Register("core.version", _ => Task.FromResult<JsonNode?>(JsonValue.Create(Version)));

        using var hookSessions = new HookSessionManager();
        server.Register("hook.inspect", p => hookSessions.InspectAsync(p, CancellationToken.None));
        server.Register("hook.authorize", p => hookSessions.AuthorizeAsync(p, CancellationToken.None));
        server.Register("hook.revoke", p => hookSessions.RevokeAsync(p, CancellationToken.None));

        Config.CoreConfig config = Config.CoreConfig.LoadFrom(Config.CoreConfig.DefaultPath);
        ISidecarRpc? rpc = BuildOcrRpc(config);
        // No eager warmup here: warming with a dummy spot before any pair is chosen would
        // make the engine auto-download models (spec C10). PipelineHost.StartAsync fires
        // the warmup after a successful core.start (and its ocr.models.set) instead.
        // Không warmup sớm ở đây: warm bằng spot dummy trước khi chọn cặp sẽ khiến engine
        // tự tải model (spec C10). PipelineHost.StartAsync bắn warmup sau một core.start
        // thành công (và sau ocr.models.set của nó).
        RegisterOcrMethod(server, rpc is null ? null : new OcrPipeline(rpc, new OcrDiff()));

        var registry = new TranslatorRegistry();
        registry.Register(new GoogleWebTranslator());

        // LLM provider (spec 2026-11-14): the managers live in Core — the setup wizard and the
        // Settings UI drive them through the llm.* RPCs; one lazy llama-server serves the active
        // model for this process and is killed on exit. Runtime binaries are downloaded by
        // setup / Settings, never shipped in the release zip.
        // Provider LLM (spec 2026-11-14): manager sống ở Core — setup wizard và UI Settings điều
        // khiển qua RPC llm.*; một llama-server lazy phục vụ model đang dùng cho process này và bị
        // kill khi thoát. Binary runtime do setup/Settings tải, không bao giờ nằm trong zip release.
        string llmRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReTran", "llm");
        var llmModels = new LlmModelManager(
            Path.Combine(llmRoot, "models"), Path.Combine(llmRoot, "models.json"));
        var llmRuntime = new LlamaRuntimeManager(
            Path.Combine(llmRoot, "runtime"), HttpUa.CreateClient(), errorWriter: Console.Error);
        var llmServers = new LlamaServerSlot();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => llmServers.Stop();

        ITranslator LlmFactory(LlmSettings llmSettings)
        {
            // The .NET default HttpClient timeout (100 s) would fire before OpenAiChatClient's own
            // CancelAfter (300 s); pin the client to infinite so the constant is the only cap.
            // Timeout mặc định 100 s của HttpClient sẽ chặn trước CancelAfter (300 s) của
            // OpenAiChatClient; đặt client về vô hạn để hằng số là trần duy nhất.
            var chat = new OpenAiChatClient(new HttpClient { Timeout = Timeout.InfiniteTimeSpan });
            if (!llmSettings.IsLocal)
            {
                llmServers.Stop(); // local → API must release llama.cpp/VRAM immediately
                return new LlmTranslator(chat, llmSettings);
            }

            string modelName = llmSettings.Model!;
            ILlamaServerHost serverRef = LlmServerRpc.ResolveHost(modelName, llmModels, llmRuntime, llmServers);
            return new LlmTranslator(chat, llmSettings, async ct =>
            {
                await llmServers.EnsureStartedAsync(serverRef, ct).ConfigureAwait(false);
                return serverRef.BaseUrl;
            });
        }

        await using var host = new PipelineHost(rpc, registry, server, Console.Error,
            sourceFactory: null, annotator: new FrameAnnotator(), annotatorFps: config.CaptureFps,
            llmFactory: LlmFactory, preparedHookFactory: hookSessions.PrepareSourceAsync);
        server.Register("core.start", p => host.StartAsync(p, CancellationToken.None));
        server.Register("core.stop", async p =>
        {
            try
            {
                return await host.StopAsync(p, CancellationToken.None);
            }
            finally
            {
                llmServers.Stop();
            }
        });
        // core.session.replace + core.warmup.* (spec 006 Release 1): in-place session
        // replacement and explicit OCR warmup readiness. The replace path deliberately does
        // NOT touch llmServers — a replacement must never stop a ready LLM host.
        // core.session.replace + core.warmup.* (spec 006 Release 1): thay phiên tại chỗ và
        // warmup OCR tường minh. Đường replace cố ý KHÔNG đụng llmServers — replacement không
        // bao giờ được dừng LLM host đã sẵn sàng.
        server.Register("core.session.replace", p => host.ReplaceAsync(p, CancellationToken.None));
        server.Register("core.warmup.start", p => host.WarmupStartAsync(p, CancellationToken.None));
        server.Register("core.warmup.status", _ => host.WarmupStatusAsync(CancellationToken.None));
        server.Register("core.list_sources", _ => host.ListSourcesAsync(CancellationToken.None));
        // ocr.models.* proxies: the App talks model management to the sidecar through the
        // core, keeping a single JSON-RPC channel.
        // Proxy ocr.models.*: App nói chuyện quản lý model với sidecar qua core, giữ
        // đúng một kênh JSON-RPC.
        server.Register("ocr.models.list", p => host.ListOcrModelsAsync(p, CancellationToken.None));
        server.Register("ocr.models.download", p => host.DownloadOcrModelAsync(p, CancellationToken.None));
        server.Register("ocr.models.delete", p => host.DeleteOcrModelAsync(p, CancellationToken.None));
        server.Register("ocr.models.set", p => host.SetOcrModelPairAsync(p, CancellationToken.None));
        server.Register("ocr.models.recommend", p => host.RecommendOcrModelsAsync(p, CancellationToken.None));
        // sidecar.* proxies: the setup wizard pings the sidecar and probes its device
        // capability through the core; without these registrations both verbs answer -32601
        // and the VerifyingSidecar step can never pass.
        // Proxy sidecar.*: wizard thiết lập ping sidecar và dò capability thiết bị qua core;
        // thiếu hai registration này cả hai verb trả -32601 và bước VerifyingSidecar không
        // bao giờ qua được.
        server.Register("sidecar.ping", p => host.SidecarPingAsync(p, CancellationToken.None));
        server.Register("sidecar.device", p => host.SidecarDeviceAsync(p, CancellationToken.None));
        // llm.*: runtime + model của provider LLM, quản lý phía Core — setup wizard và Settings
        // dùng chung một đường RPC với các verb khác.
        LlmRpcHandlers.Register(server, llmModels, llmRuntime);
        LlmServerRpc.Register(server, llmModels, llmRuntime, llmServers);
        // ocr.config.* proxies: the Settings UI reads the engine-parameter schema and saves
        // values through the core; the core forces deferReload from the session state.
        // Proxy ocr.config.*: UI Settings đọc schema tham số engine và lưu giá trị qua core;
        // core ép deferReload theo trạng thái phiên.
        server.Register("ocr.config.schema", _ => host.OcrConfigSchemaAsync(CancellationToken.None));
        server.Register("ocr.config.set", p => host.SetOcrConfigAsync(p, CancellationToken.None));

        var transport = new LineJsonRpcTransport(
            new StreamReader(Console.OpenStandardInput()),
            new StreamWriter(Console.OpenStandardOutput()) { NewLine = "\n" });
        await server.RunAsync(transport, CancellationToken.None);
        await host.DisposeAsync(); // stop the pipeline while the sidecar is still alive
        llmServers.Stop();
        // SidecarProcess is IAsyncDisposable; the in-process ONNX adapter is IDisposable.
        // SidecarProcess là IAsyncDisposable; adapter ONNX trong tiến trình là IDisposable.
        if (rpc is SidecarProcess sidecar) await sidecar.DisposeAsync();
        else (rpc as IDisposable)?.Dispose();
        return 0;
    }
}
