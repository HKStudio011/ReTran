namespace ReTran.Core.Serve;

using System.Globalization;
using System.Text.Json.Nodes;
using ReTran.Core.Capture;
using ReTran.Core.Capture.Hook;
using ReTran.Core.Cli;
using ReTran.Core.Config;
using ReTran.Core.JsonRpc;
using ReTran.Core.Llm;
using ReTran.Core.Ocr;
using ReTran.Core.OcrClient;
using ReTran.Core.Serve.Results;
using ReTran.Core.Translate;

/// <summary>
/// Serve-mode orchestrator: implements the <c>core.start</c> / <c>core.stop</c> /
/// <c>core.list_sources</c> contract (spec §3.1) plus <c>core.session.replace</c> and
/// <c>core.warmup.start</c>/<c>core.warmup.status</c> (spec 006 Release 1), runs one session at a
/// time in the background — a full <see cref="OcrLoop"/> session or a capture+annotation-only
/// <c>preview</c> session — pushes <c>pipeline.state {running, reason}</c> notifications when the
/// loop dies on its own (spec §3.3), and — when a frame annotator is configured — publishes each
/// annotated JPEG into the preview shared memory (<see cref="PreviewProtocol.MapName"/>) and emits
/// the slim <c>frame.annotated {seq,w,h}</c> notification that tells the App to read it.
/// Điều phối viên serve mode: cung cấp hợp đồng <c>core.start</c> / <c>core.stop</c> /
/// <c>core.list_sources</c> (spec §3.1) cùng <c>core.session.replace</c> và
/// <c>core.warmup.start</c>/<c>core.warmup.status</c> (spec 006 Release 1), chạy nền mỗi phiên
/// một lần tại một thời điểm — phiên <see cref="OcrLoop"/> đầy đủ hoặc phiên <c>preview</c> chỉ
/// capture + ghi chú — đẩy thông báo <c>pipeline.state {running, reason}</c> khi loop tự chết
/// (spec §3.3), và — khi có bộ ghi chú khung — xuất bản từng JPEG đã ghi chú vào shared memory
/// preview (<see cref="PreviewProtocol.MapName"/>) rồi emit thông báo gọn <c>frame.annotated {seq,w,h}</c>
/// báo cho App đọc nó.
/// </summary>
/// <remarks>
/// Normal start/stop answer within their own request — no <c>pipeline.state</c> is sent for them.
/// Start/stop bình thường đã có kết quả request của chính nó — không gửi <c>pipeline.state</c>.
/// </remarks>
public sealed class PipelineHost : IAsyncDisposable
{
    /// <summary>Best-effort bound on waiting for the loop to wind down in <see cref="StopAsync"/>.
    /// Giới best-effort chờ loop dừng trong <see cref="StopAsync"/>.</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly object _sync = new();
    private readonly ISidecarRpc? _rpc;
    private readonly TranslatorRegistry _registry;
    private readonly Func<LlmSettings, ITranslator>? _llmFactory;
    private readonly JsonRpcServer _server;
    private readonly TextWriter _stderr;
    private readonly Func<OcrLoopOptions, ICaptureSource>? _sourceFactory;
    private readonly Func<HookTarget, Guid, int, CancellationToken, Task<ICaptureSource>>? _preparedHookFactory;
    private readonly IFrameAnnotator? _annotator;

    /// <summary>Annotation loop rate in fps (≤ capture fps). Tốc độ vòng ghi chú theo fps (≤ capture fps).</summary>
    private readonly int _annotatorFps;

    /// <summary>
    /// Shared-memory name of the preview channel; <see langword="null"/> means
    /// <see cref="PreviewProtocol.MapName"/>. Tên shared memory của channel preview;
    /// <see langword="null"/> nghĩa là <see cref="PreviewProtocol.MapName"/>.
    /// </summary>
    private readonly string? _previewMapName;
    private readonly string? _ocrShmName;

    private Session? _session;

    /// <summary>Upper bound for one explicit warmup attempt (the first spot also carries the
    /// one-time model load). Giới hạn trên cho một attempt warmup tường minh (spot đầu còn gánh
    /// lần nạp model một lần).</summary>
    private static readonly TimeSpan WarmupTimeout = TimeSpan.FromMinutes(5);

    // Explicit-warmup state machine (core.warmup.start/status), guarded by _warmupSync: a
    // monotonic attempt generation, the last state, the pair key, the failure message, the
    // cancellation source of the running attempt, and the stop flag that tells a cancellation
    // caused by core.stop from the attempt's own timeout.
    // Machine trạng thái warmup tường minh (core.warmup.start/status), bảo vệ bởi _warmupSync:
    // generation attempt tăng đơn điệu, state cuối, key cặp model, thông điệp lỗi, token hủy
    // của attempt đang chạy, và cờ stop phân biệt lệnh hủy do core.stop với timeout của attempt.
    private readonly object _warmupSync = new();
    private long _warmupAttempt;
    private string _warmupState = "idle";
    private string? _warmupPair;
    private string? _warmupError;
    private CancellationTokenSource? _warmupCts;
    private bool _warmupStopFlag;

    /// <summary>
    /// Incremented by every <see cref="CancelWarmup"/> (core.stop). A warmup start captures it
    /// before its sidecar validation and refuses to create an attempt if a stop completed in
    /// between, so a late start can never reset the stop or supersede it.
    /// Tăng bởi mọi <see cref="CancelWarmup"/> (core.stop). Một lần warmup start ghi nhận nó
    /// trước khi validate với sidecar và từ chối tạo attempt nếu một lệnh dừng hoàn tất giữa
    /// lúc đó, để lần start muộn không bao giờ reset hay thay thế lệnh dừng.
    /// </summary>
    private long _warmupStopGeneration;

    /// <summary>
    /// Creates an orchestrator over the shared sidecar/registry/peer.
    /// Tạo điều phối viên trên sidecar/registry/peer dùng chung.
    /// </summary>
    /// <param name="rpc">OCR sidecar peer, or <see langword="null"/> when it failed to start. Peer sidecar OCR, hoặc <see langword="null"/> khi chưa khởi tạo được.</param>
    /// <param name="registry">Translation providers resolved by <c>translate.provider</c>. Các nhà cung cấp dịch tra theo <c>translate.provider</c>.</param>
    /// <param name="server">Peer server used for <c>pipeline.state</c> and cache IPC. Peer server dùng cho <c>pipeline.state</c> và IPC cache.</param>
    /// <param name="stderr">Warnings/errors sink. Nơi ghi cảnh báo/lỗi.</param>
    /// <param name="sourceFactory">
    /// Optional capture-source factory (tests inject fakes); <see langword="null"/> uses
    /// <see cref="OcrLoop.CreateSource"/>. Factory capture-source tùy chọn (test inject bản giả);
    /// <see langword="null"/> dùng <see cref="OcrLoop.CreateSource"/>.
    /// </param>
    /// <param name="annotator">
    /// Frame annotator emitting <c>frame.annotated</c> notifications; <see langword="null"/>
    /// disables the annotation loop (old tests keep passing). Bộ ghi chú khung emit thông báo
    /// <c>frame.annotated</c>; <see langword="null"/> tắt vòng ghi chú (test cũ không vỡ).
    /// </param>
    /// <param name="annotatorFps">Annotation rate in fps (1..60). Tốc độ ghi chú theo fps (1..60).</param>
    /// <param name="previewMapName">
    /// Shared-memory name of the preview channel; <see langword="null"/> uses
    /// <see cref="PreviewProtocol.MapName"/> (tests pass a unique name to stay isolated).
    /// Tên shared memory của channel preview; <see langword="null"/> dùng
    /// <see cref="PreviewProtocol.MapName"/> (test truyền tên riêng để không đụng nhau).
    /// </param>
    /// <param name="llmFactory">
    /// Optional factory building the <c>llm</c> provider from parsed <c>translate.llm</c> settings;
    /// <see langword="null"/> makes <c>translate.provider = "llm"</c> a -32602. Factory tùy chọn dựng
    /// provider <c>llm</c> từ cài đặt <c>translate.llm</c> đã parse; <see langword="null"/> biến
    /// <c>translate.provider = "llm"</c> thành -32602.
    /// </param>
    /// <param name="preparedHookFactory">
    /// Optional factory that binds a permit and returns its prepared hook source without injection or
    /// nested App RPC; <see langword="null"/> keeps hook Start fail-closed until production wiring is supplied.
    /// Factory tùy chọn bind permit và trả prepared hook source, không injection hoặc RPC lồng về App;
    /// <see langword="null"/> giữ hook Start fail-closed cho tới khi có production wiring.
    /// </param>
    /// <param name="ocrShmName">
    /// Optional OCR frame shared-memory name; <see langword="null"/> uses <see cref="OcrShm.Name"/>.
    /// Tên shared memory khung OCR tùy chọn; <see langword="null"/> dùng <see cref="OcrShm.Name"/>.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when a non-nullable reference parameter is null. Ném khi tham số tham chiếu bắt buộc nào đó là null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="annotatorFps"/> is outside 1..60. Khi <paramref name="annotatorFps"/> ngoài khoảng 1..60.</exception>
    public PipelineHost(
        ISidecarRpc? rpc,
        TranslatorRegistry registry,
        JsonRpcServer server,
        TextWriter stderr,
        Func<OcrLoopOptions, ICaptureSource>? sourceFactory = null,
        IFrameAnnotator? annotator = null,
        int annotatorFps = 10,
        string? previewMapName = null,
        Func<LlmSettings, ITranslator>? llmFactory = null,
        Func<HookTarget, Guid, int, CancellationToken, Task<ICaptureSource>>? preparedHookFactory = null,
        string? ocrShmName = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(stderr);
        if (annotatorFps is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(annotatorFps), annotatorFps, "annotatorFps must be 1..60.");
        _rpc = rpc;
        _registry = registry;
        _llmFactory = llmFactory;
        _server = server;
        _stderr = stderr;
        _sourceFactory = sourceFactory;
        _preparedHookFactory = preparedHookFactory;
        _annotator = annotator;
        _annotatorFps = annotatorFps;
        _previewMapName = previewMapName;
        _ocrShmName = ocrShmName;
    }

    /// <summary>
    /// Starts one pipeline session (<c>core.start</c>): validates params, binds/prepares an
    /// authorized hook source before OCR mutation when requested, applies the requested OCR engine
    /// params (schema-filtered) and model pair, opens the capture source, launches the loops, then
    /// fires one fire-and-forget warmup spot. <c>mode: "preview"</c> skips every OCR step (no
    /// pipeline, no sink, no sidecar call, no warmup) and runs a capture+annotation-only session;
    /// the default <c>"full"</c> keeps the legacy behaviour. The response reports the effective
    /// mode (spec 006 Release 1).
    /// Khởi động một phiên pipeline (<c>core.start</c>): kiểm tra tham số, bind/prepare hook source
    /// được cấp phép trước OCR mutation khi được yêu cầu, áp tham số engine (lọc theo schema) và cặp
    /// model OCR, mở capture source, chạy các loop, rồi bắn một warmup spot fire-and-forget.
    /// <c>mode: "preview"</c> bỏ qua mọi bước OCR (không pipeline, không sink, không gọi sidecar,
    /// không warmup) và chạy phiên chỉ capture + ghi chú; mặc định <c>"full"</c> giữ hành vi cũ.
    /// Phản hồi báo mode hiệu dụng (spec 006 Release 1).
    /// </summary>
    /// <param name="@params">
    /// <c>{source:{kind:"screen",monitor}|{kind:"window",hwnd}|{kind:"hook",processId,hwnd,permit}, translate:{provider,src,dst},
    /// mode?, ocr?:{det,rec,params,mergeLines?,mergeGapRatio?,mergeHeightRatio?,mergeOverlapRatio?},
    /// ocrFps?, captureFps?, overlay?:{cornerTicks?}, result?:{gameStyle?}}</c> — missing fps values fall
    /// back to <see cref="CoreConfig"/> defaults; a missing <c>ocr</c> keeps the sidecar's
    /// current pair and engine config (no <c>ocr.models.*</c>/<c>ocr.config.set</c> call); a
    /// missing merge threshold keeps the shipped default (0.6 / 1.35 / 0.5). A missing overlay
    /// flag defaults to <see langword="true"/>; a present flag must be a JSON boolean. A missing
    /// <c>result.gameStyle</c> defaults to <see langword="false"/>; a present flag must be a JSON boolean.
    /// <c>mode</c> is <c>"full"</c> (default) or <c>"preview"</c>; JSON null counts as absent.
    /// Tham số theo hợp đồng spec §3.1 — fps thiếu thì lấy default từ
    /// <see cref="CoreConfig"/>; thiếu <c>ocr</c> thì giữ cặp model và cấu hình engine hiện
    /// tại của sidecar (không gọi <c>ocr.models.*</c>/<c>ocr.config.set</c>); thiếu ngưỡng gộp
    /// thì giữ mặc định gốc (0.6 / 1.35 / 0.5). Cờ overlay thiếu mặc định là
    /// <see langword="true"/>; nếu có thì phải là boolean JSON. <c>result.gameStyle</c> thiếu mặc định
    /// <see langword="false"/>; nếu có thì phải là boolean JSON.
    /// <c>mode</c> là <c>"full"</c> (mặc định) hoặc <c>"preview"</c>; JSON null được tính là thiếu.
    /// </param>
    /// <param name="ct">Caller token; the session runs on its own token. Token của caller; phiên chạy bằng token riêng.</param>
    /// <returns><c>{"running": true, "mode": "full"|"preview"}</c>. Kết quả <c>{"running": true, "mode": "full"|"preview"}</c>.</returns>
    /// <exception cref="RpcMethodException">
    /// -32602 on malformed params or unknown provider, including an
    /// <c>ocr.merge*Ratio</c> that is not a number or sits outside its spec-K2 range; -32600 when
    /// a session is already running;
    /// -32603 when the sidecar is unavailable, hook consent/preparation is denied, the capture
    /// source cannot be opened, or a requested OCR model is not installed (<c>ocr-model-missing</c>).
    /// -32602 khi tham số sai hoặc provider lạ, kể cả <c>ocr.merge*Ratio</c> không phải số hoặc
    /// ngoài dải spec K2; -32600 khi phiên đang chạy;
    /// -32603 khi sidecar không sẵn sàng, hook consent/preparation bị từ chối, không mở được
    /// capture source, hoặc model OCR yêu cầu chưa được cài (<c>ocr-model-missing</c>).
    /// </exception>
    public async Task<JsonNode?> StartAsync(JsonNode? @params, CancellationToken ct)
    {
        StartSpec spec = ParseStart(@params);
        return await StartSessionAsync(spec, ct);
    }

    /// <summary>
    /// Shared start body for <c>core.start</c> and <c>core.session.replace</c>: claims the slot,
    /// prepares the source (hook permit binding included), applies OCR mutations in full mode
    /// only, launches the session loops, and fires the legacy fire-and-forget warmup in full
    /// mode. Preview mode creates no <see cref="OcrPipeline"/>/<see cref="TranslateCycleSink"/>
    /// and touches no sidecar method at all. On any failure the half-started session (or the
    /// prepared hook source) is torn down before the error surfaces.
    /// Thân start dùng chung cho <c>core.start</c> và <c>core.session.replace</c>: chiếm slot,
    /// chuẩn bị source (kèm bind permit hook), chỉ áp các mutation OCR ở mode full, chạy các
    /// loop của phiên và bắn warmup fire-and-forget cũ ở mode full. Mode preview không tạo
    /// <see cref="OcrPipeline"/>/<see cref="TranslateCycleSink"/> và không đụng method sidecar
    /// nào. Khi thất bại, phiên nửa vời (hoặc hook source đã prepare) bị dỡ trước khi lỗi
    /// được ném ra.
    /// </summary>
    /// <param name="spec">Parsed start spec. Start spec đã parse.</param>
    /// <param name="ct">Caller token, honored on the sidecar/hook preparation calls. Token của
    /// caller, được tôn trọng trên các lời gọi sidecar/hook preparation.</param>
    /// <param name="ocrLog">Optional mutation log; when supplied, records every sidecar OCR
    /// mutation this attempt applies so <c>core.session.replace</c> can judge rollback
    /// reproducibility. Log tùy chọn; khi được cấp, ghi lại mọi mutation OCR sidecar mà lần
    /// attempt này áp để <c>core.session.replace</c> đánh giá khả năng tái tạo khi rollback.</param>
    /// <returns><c>{"running": true, "mode": ...}</c> for the started session. Cho phiên đã start.</returns>
    private async Task<JsonNode?> StartSessionAsync(StartSpec spec, CancellationToken ct, OcrMutationLog? ocrLog = null)
    {
        bool full = spec.Mode == SessionMode.Full;

        // Cheap state gates first, in the same order as before (-32600 running, then
        // -32603 sidecar); the lock is then dropped because the ocr.models.* calls below
        // await sidecar I/O that must never hold the session lock.
        // Hai cửa trạng thái rẻ chạy trước, giữ đúng thứ tự cũ (-32600 đang chạy, rồi
        // -32603 sidecar); sau đó nhả lock vì các lời gọi ocr.models.* bên dưới phải
        // await I/O sidecar, không được giữ lock phiên.
        lock (_sync)
        {
            if (_session is not null)
                throw new RpcMethodException(RpcErrorCodes.InvalidRequest,
                    "pipeline already running (core.stop first).");
        }

        ISidecarRpc rpc = _rpc
            ?? throw new RpcMethodException(RpcErrorCodes.InternalError,
                "sidecar not available (python/venv missing or spawn failed).");

        ICaptureSource? preparedHook = null;
        Session? startingSession = null;
        try
        {
            if (spec.Hook is { } hook)
            {
                if (_preparedHookFactory is null)
                {
                    throw new RpcMethodException(RpcErrorCodes.InternalError,
                        "capture-error:consent-denied: prepared hook capture is unavailable.");
                }

                try
                {
                    preparedHook = await _preparedHookFactory(hook, spec.HookPermit!.Value, spec.CaptureFps, ct);
                }
                catch (HookCaptureException ex)
                {
                    throw new RpcMethodException(RpcErrorCodes.InternalError,
                        $"capture-error:{ex.Reason}: {ex.Message}");
                }
                if (preparedHook is null)
                {
                    throw new RpcMethodException(RpcErrorCodes.InternalError,
                        "capture source unavailable: prepared hook factory returned null.");
                }
            }

            // core.start ocr.params: filter the requested engine params against the sidecar
            // schema — unknown keys are dropped with a warning (a hand-edited settings.json must
            // not break Start) — and apply them before the model pair is switched, so the session
            // this core.start launches runs with exactly the requested configuration.
            // Full mode only: a preview session never touches the sidecar (spec 006 Release 1).
            // core.start ocr.params: lọc tham số engine yêu cầu theo schema sidecar — key lạ bị bỏ
            // kèm cảnh báo (settings.json sửa tay không được làm hỏng lần Start) — và áp chúng
            // trước khi chuyển cặp model, để phiên mà core.start này chạy đúng cấu hình yêu cầu.
            // Chỉ mode full: phiên preview không đụng sidecar (spec 006 Release 1).
            if (full && spec.OcrParams is JsonObject requested)
            {
                HashSet<string> allowed = await LoadOcrSchemaKeysAsync(rpc, ct);
                var filtered = new JsonObject();
                foreach (KeyValuePair<string, JsonNode?> kv in requested)
                {
                    if (allowed.Contains(kv.Key)) filtered[kv.Key] = kv.Value?.DeepClone();
                    else _stderr.WriteLine($"warn: ocr.params: dropping unknown key '{kv.Key}'.");
                }
                await rpc.CallAsync("ocr.config.set",
                    new JsonObject { ["params"] = filtered, ["deferReload"] = false }, ct);
                ocrLog?.MarkConfigSet();
            }

            // core.start ocr:{det,rec}: verify both models against the sidecar catalog and
            // switch the pair BEFORE any loop (or warmup) can touch the engine — the sidecar's
            // ocr.models.set deliberately skips the installed check. Full mode only.
            // core.start ocr:{det,rec}: kiểm tra cả hai model với catalog sidecar và chuyển
            // cặp TRƯỚC khi bất kỳ loop (hoặc warmup) nào chạm engine — ocr.models.set của
            // sidecar cố ý bỏ qua bước kiểm tra installed. Chỉ mode full.
            if (full && spec.DetModel is string det && spec.RecModel is string rec)
                await EnsureOcrPairInstalledAsync(rpc, det, rec, ct, ocrLog);

            OverlayAppearance appearance = (spec.Appearance ?? OverlayAppearance.Off)
                .ValidateWallpaper(spec.WallpaperPath, _stderr);

            lock (_sync)
            {
                // Re-check: another core.start could have claimed the slot while the pair
                // RPC was in flight (the serve loop serializes requests; this guards direct
                // callers).
                // Kiểm tra lại: một core.start khác có thể đã chiếm slot khi RPC cặp model
                // đang bay (vòng serve tuần tự hoá request; phần này giữ cho caller trực
                // tiếp như test).
                if (_session is not null)
                    throw new RpcMethodException(RpcErrorCodes.InvalidRequest,
                        "pipeline already running (core.stop first).");

                ICaptureSource source;
                if (preparedHook is not null)
                {
                    source = preparedHook;
                }
                else
                {
                    try
                    {
                        Func<OcrLoopOptions, ICaptureSource> factory = _sourceFactory ?? OcrLoop.CreateSource;
                        source = factory(spec.ToOptions());
                    }
                    catch (ArgumentOutOfRangeException ex)
                    {
                        throw new RpcMethodException(RpcErrorCodes.InternalError,
                            $"capture source unavailable: {ex.Message}");
                    }
                }

                var snapshot = new AnnotationSnapshot();

                // Preview creates no OCR pipeline and no cycle sink: it captures and annotates
                // only, and touches no sidecar method (spec 006 Release 1). Source creation,
                // failure subscription, the annotation handler and cleanup stay shared.
                // Preview không tạo OCR pipeline và không có cycle sink: chỉ capture và ghi
                // chú, không đụng method sidecar nào (spec 006 Release 1). Việc tạo source,
                // đăng ký lỗi, handler ghi chú và dọn dẹp vẫn dùng chung.
                OcrPipeline? pipeline = null;
                ICycleSink? sink = null;
                IResultFrameComposer? composer = null;
                if (full)
                {
                    string context = spec.Hook is { } hookTarget
                        ? ContextKey.FromProcess(hookTarget.ProcessId)
                        : spec.UseWindow
                            ? ContextKey.FromHwnd(spec.Hwnd)
                            : ContextKey.FromMonitor(spec.Monitor);
                    pipeline = new OcrPipeline(rpc, new OcrDiff(), spec.MergeLines, spec.Merge);
                    sink = new TranslateCycleSink(context, spec.Src, spec.Dst, spec.Translator,
                        new JsonRpcCacheChannel(_server), _server, _stderr, snapshot, spec.CornerTicks, appearance);
                    composer = new ResultFrameComposer();
                }

                var session = new Session(source, snapshot, trackAnnotatedFrames: _annotator is not null)
                {
                    Spec = spec, // kept so core.session.replace can recreate this session on rollback
                    // Được giữ để core.session.replace có thể dựng lại phiên này khi rollback
                };
                startingSession = session;
                _session = session;

                if (source is ICaptureFailureSource failureSource)
                {
                    EventHandler<CaptureFailedEventArgs> onFailure = (_, e) => OnCaptureFailed(session, e);
                    session.FailureHandler = onFailure;
                    failureSource.Failed += onFailure;
                }

                // Subscribe the annotation handler BEFORE the OcrLoop starts (Task.Run below) so it
                // always runs first on FrameArrived and copies the frame into a pooled buffer before
                // OcrLoop can dispose the source frame. LatestFrameBuffer.Push (drop old) and
                // AnnotateLoopAsync (finally) both dispose the pooled frame, so buffers return to the
                // session pool exactly once.
                // Đăng handler ghi chú TRƯỚC khi OcrLoop chạy (Task.Run bên dưới) để nó luôn chạy đầu
                // trên FrameArrived và sao chép khung vào buffer từ pool trước khi OcrLoop có thể
                // dispose khung nguồn. LatestFrameBuffer.Push (drop cũ) và AnnotateLoopAsync (finally)
                // đều dispose frame từ pool nên buffer được trả về pool phiên đúng một lần.
                if (_annotator is not null)
                {
                    IFrameAnnotator annotator = _annotator;
                    // Created before the annotation loop starts; a creation failure only turns the
                    // preview channel off (the loop then emits nothing), never the rest of the pipeline.
                    // Tạo trước khi vòng ghi chú chạy; tạo lỗi chỉ tắt channel preview (loop không emit
                    // gì), không ảnh hưởng phần còn lại của pipeline.
                    session.PreviewWriter = TryCreatePreviewWriter();
                    IPixelPool pixelPool = session.PixelPool!;
                    EventHandler<FrameArrivedEventArgs> onAnnotFrame = (_, e) =>
                    {
                        try
                        {
                            byte[] source = e.Frame.Pixels;
                            byte[] buffer = pixelPool.Rent(source.Length);
                            Array.Copy(source, buffer, source.Length);
                            session.AnnotBuffer!.Push(Frame.FromBgra(
                                e.Frame.Width, e.Frame.Height, buffer, pixelPool));
                        }
                        catch (Exception ex)
                        {
                            // Annotation is best-effort and must never break capture. Ghi chú là best-effort, không bao giờ được làm hỏng capture.
                            _stderr.WriteLine($"warn: annotation frame copy failed: {ex.Message}");
                        }
                    };
                    session.AnnotHandler = onAnnotFrame;
                    source.FrameArrived += onAnnotFrame;
                    CancellationToken annotToken = session.Cts.Token;
                    session.AnnotLoop = Task.Run(() => AnnotateLoopAsync(session, annotator, annotToken));
                }

                session.Loop = full
                    ? Task.Run(() => RunSessionAsync(session, spec.ToOptions(), pipeline!, sink!, composer!))
                    : Task.Run(() => RunPreviewSessionAsync(session));
            }

            // Fire-and-forget warmup AFTER the loops start (and after ocr.models.set when a
            // pair was provided): the first real frame then pays only inference time, not the
            // one-time model load. Never blocks core.start, never crashes the process.
            // Full mode only — a preview session must not invoke OCR at all (spec 006).
            // Warmup fire-and-forget SAU khi các loop chạy (và sau ocr.models.set khi có
            // cặp model): khung thật đầu tiên khi đó chỉ trả thời gian suy luận, không phải
            // lần nạp model. Không bao giờ chặn core.start, không làm crash tiến trình.
            // Chỉ mode full — phiên preview không được gọi OCR (spec 006).
            if (full) WarmUpSidecar(rpc);
            return new JsonObject { ["running"] = true, ["mode"] = spec.ModeName };
        }
        catch
        {
            if (startingSession is not null)
            {
                startingSession.StopRequested = true;
                try
                {
                    startingSession.Cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // A loop may already have completed during rollback. Loop có thể đã kết thúc trong rollback.
                }
                EndSession(startingSession);
            }
            else if (preparedHook is not null)
            {
                try
                {
                    preparedHook.Dispose();
                }
                catch (Exception ex)
                {
                    _stderr.WriteLine($"warn: prepared hook dispose failed: {ex.Message}");
                }
            }
            throw;
        }
    }

    /// <summary>
    /// Stops the running session, if any (<c>core.stop</c>) — idempotent: stopping before any
    /// start simply reports <c>{"running": false}</c>. Dừng phiên đang chạy, nếu có
    /// (<c>core.stop</c>) — idempotent: dừng khi chưa start chỉ trả <c>{"running": false}</c>.
    /// </summary>
    /// <param name="@params">Unused; kept for the handler signature. Không dùng; giữ cho khớp signature handler.</param>
    /// <param name="ct">Token used to cancel the (bounded) wait for the loop. Token dùng hủy lượt chờ (có giới) loop.</param>
    /// <returns><c>{"running": false}</c>. Kết quả <c>{"running": false}</c>.</returns>
    public async Task<JsonNode?> StopAsync(JsonNode? @params, CancellationToken ct)
    {
        // core.stop cancels an in-flight explicit warmup too; a loading attempt reports idle.
        // A replacement (core.session.replace) deliberately does NOT cancel warmup — the loaded
        // models stay ready for the replacement session.
        // core.stop cũng hủy warmup tường minh đang chạy; attempt đang loading báo idle.
        // Một lần thay thế (core.session.replace) cố ý KHÔNG hủy warmup — model đã nạp vẫn
        // sẵn sàng cho phiên thay thế.
        CancelWarmup();

        Session? session;
        lock (_sync)
        {
            session = _session;
        }

        if (session is not null)
        {
            await StopSessionAsync(session, ct);
        }
        return new JsonObject { ["running"] = false };
    }

    /// <summary>
    /// Stops one session: marks it stop-requested (so the completion path stays silent), cancels
    /// its token, waits (bounded) for the OCR/preview loop and the annotation loop, disposes the
    /// capture source once and clears the slot. Used by <c>core.stop</c> and by
    /// <c>core.session.replace</c> for the old session.
    /// Dừng một phiên: đánh dấu yêu cầu dừng (đường kết thúc giữ im), hủy token, chờ (có giới
    /// hạn) loop OCR/preview và vòng ghi chú, dispose capture source đúng một lần và xóa slot.
    /// Được dùng bởi <c>core.stop</c> và bởi <c>core.session.replace</c> cho phiên cũ.
    /// </summary>
    /// <param name="session">The session to stop. Phiên cần dừng.</param>
    /// <param name="ct">Token used to cancel the bounded loop waits. Token hủy các lượt chờ loop có giới hạn.</param>
    private async Task StopSessionAsync(Session session, CancellationToken ct)
    {
        // Set before cancel (so the completion path stays silent). The cancel races
        // EndSession's Cts.Dispose benignly: a disposed CTS is caught below.
        // Đặt trước khi hủy (đường kết thúc giữ im). Việc hủy đua bất tử với Cts.Dispose của
        // EndSession: CTS đã dispose được bắt bên dưới.
        session.StopRequested = true;
        try
        {
            session.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // loop already ended and disposed its own CTS. loop đã kết thúc và tự dispose CTS.
        }

        if (session.Loop is Task loop)
        {
            try
            {
                await loop.WaitAsync(StopTimeout, ct);
            }
            catch (TimeoutException)
            {
                _stderr.WriteLine($"warn: pipeline loop did not stop within {StopTimeout.TotalSeconds:0}s.");
            }
            catch (OperationCanceledException)
            {
                // caller cancelled the wait — the stop itself is best-effort. caller hủy lượt chờ — stop vẫn best-effort.
            }
            catch (Exception ex)
            {
                _stderr.WriteLine($"warn: pipeline stop failed: {ex.Message}");
            }
        }

        if (session.AnnotLoop is Task annotLoop)
        {
            // The annotation loop exits within one tick after cancellation; bound the wait so
            // a stuck notify cannot hang core.stop. Vòng ghi chú thoát trong một tick sau khi
            // hủy; giới chờ để notify kẹt không thể treo core.stop.
            try
            {
                await annotLoop.WaitAsync(StopTimeout, ct);
            }
            catch (TimeoutException)
            {
                _stderr.WriteLine($"warn: annotation loop did not stop within {StopTimeout.TotalSeconds:0}s.");
            }
            catch (OperationCanceledException)
            {
                // caller cancelled the wait — the stop itself is best-effort. caller hủy lượt chờ — stop vẫn best-effort.
            }
            catch (Exception ex)
            {
                _stderr.WriteLine($"warn: annotation loop stop failed: {ex.Message}");
            }
        }

        DisposeSourceOnce(session);
        lock (_sync)
        {
            if (ReferenceEquals(_session, session)) _session = null;
        }
    }

    /// <summary>
    /// Replaces the running session in place (<c>core.session.replace</c>): acknowledges the old
    /// session's stop, then starts the replacement — the Core process, the sidecar and any loaded
    /// models stay alive. When the replacement fails, the previous session is recreated from its
    /// saved start spec (a NEW source instance — the old one is disposed) only when its effective
    /// state is reproducible: preview sessions and explicit ocr specs always are, while a session
    /// that relied on the sidecar's current OCR state is restored only if the failed replacement
    /// changed nothing on the sidecar; a hook session can never be recreated (single-use permit).
    /// Anything unrestorable is reported as one clear error. The original replacement error is
    /// rethrown after a successful rollback; a failed rollback reports both errors in one
    /// message.
    /// Thay phiên đang chạy tại chỗ (<c>core.session.replace</c>): xác nhận đã dừng phiên cũ,
    /// rồi chạy phiên thay thế — Core process, sidecar và model đã nạp vẫn sống. Khi replacement
    /// thất bại, phiên cũ được dựng lại từ start spec đã lưu (instance source MỚI — instance cũ
    /// đã bị dispose) chỉ khi trạng thái hiệu dụng của nó tái tạo được: phiên preview và spec ocr
    /// tường minh luôn tái tạo được, còn phiên dựa vào trạng thái OCR hiện tại của sidecar chỉ
    /// khôi phục khi replacement thất bại không đổi gì trên sidecar; phiên hook không bao giờ
    /// dựng lại được (permit dùng một lần). Thứ gì không tái tạo được đều báo trong một thông
    /// điệp rõ. Lỗi replacement gốc được ném lại sau khi rollback thành công; rollback thất bại
    /// báo cả hai lỗi trong một thông điệp.
    /// </summary>
    /// <param name="@params">The same object as <c>core.start</c> (including <c>mode</c>). Cùng
    /// object như <c>core.start</c> (kèm <c>mode</c>).</param>
    /// <param name="ct">Caller token. Token của caller.</param>
    /// <returns><c>{"running": true, "mode": ...}</c> for the replacement session. Cho phiên thay thế.</returns>
    /// <exception cref="RpcMethodException">
    /// -32602 on malformed params; -32600 when no session is running; -32603 when the replacement
    /// fails (and, when rollback also fails, reports that the previous session could not be
    /// restored).
    /// -32602 khi tham số sai; -32600 khi không có phiên nào đang chạy; -32603 khi replacement
    /// thất bại (và khi rollback cũng thất bại, báo rằng không khôi phục được phiên cũ).
    /// </exception>
    public async Task<JsonNode?> ReplaceAsync(JsonNode? @params, CancellationToken ct)
    {
        StartSpec spec = ParseStart(@params);

        Session previous;
        lock (_sync)
        {
            previous = _session ?? throw new RpcMethodException(RpcErrorCodes.InvalidRequest,
                "no pipeline session to replace (core.start first).");
        }

        // Records the OCR mutations the replacement attempt applies, so the rollback below can
        // judge whether the previous effective OCR state is still reproducible.
        // Ghi lại các mutation OCR mà attempt replacement áp, để rollback bên dưới đánh giá
        // trạng thái OCR hiệu dụng cũ còn tái tạo được hay không.
        var mutations = new OcrMutationLog();

        try
        {
            await StopSessionAsync(previous, ct);
            return await StartSessionAsync(spec, ct, mutations);
        }
        catch (Exception replaceEx)
        {
            // Rollback: recreate the previous session from its saved spec — never reuse the
            // disposed source instance (pre-flight ruling). Restoration is only possible when
            // the previous effective state is reproducible (OcrStateReproducible); a hook
            // session cannot be recreated without a fresh single-use permit.
            // Rollback: dựng lại phiên cũ từ spec đã lưu — không bao giờ dùng lại instance
            // source đã dispose (ruling pre-flight). Chỉ khôi phục được khi trạng thái hiệu
            // dụng cũ tái tạo được (OcrStateReproducible); phiên hook không dựng lại được
            // nếu không có permit mới dùng một lần.
            StartSpec? old = previous.Spec;
            string? unrestorable = null;
            if (old is null)
                unrestorable = ".";
            else if (old.Hook is not null)
                unrestorable = " (a hook session needs a fresh permit).";
            else if (!OcrStateReproducible(old, mutations))
                unrestorable = " (the failed replacement changed the sidecar's OCR state, which the previous session's spec cannot reproduce).";

            if (unrestorable is not null)
            {
                throw new RpcMethodException(RpcErrorCodes.InternalError,
                    $"session replace failed: {replaceEx.Message}; previous session could not be restored{unrestorable}");
            }

            try
            {
                await StartSessionAsync(old, ct);
            }
            catch (Exception rollbackEx)
            {
                throw new RpcMethodException(RpcErrorCodes.InternalError,
                    $"session replace failed: {replaceEx.Message}; "
                    + $"previous session could not be restored: {rollbackEx.Message}");
            }
            throw replaceEx; // Replacement failed, but the previous session runs again.
            // Replacement thất bại, nhưng phiên cũ đã chạy lại.
        }
    }

    /// <summary>
    /// Tells whether re-running the previous session's saved spec reproduces its effective OCR
    /// state after a failed replacement: a preview session never depends on the sidecar; an
    /// explicit pair is re-set and explicit params re-replace the whole override map on re-run
    /// (the sidecar's <c>ocr.config.set</c> replaces the entire map, it is not a patch); a spec
    /// that relied on the sidecar's current state is only safe when the failed replacement
    /// applied no OCR mutation at all.
    /// Cho biết việc chạy lại spec đã lưu của phiên cũ tái tạo được trạng thái OCR hiệu dụng
    /// sau một replacement thất bại hay không: phiên preview không phụ thuộc sidecar; cặp
    /// tường minh được set lại và params tường minh thay thế lại toàn bộ map override khi chạy
    /// lại (<c>ocr.config.set</c> của sidecar thay cả map, không phải vá từng key); spec dựa
    /// vào trạng thái hiện tại của sidecar chỉ an toàn khi replacement thất bại không áp bất
    /// kỳ mutation OCR nào.
    /// </summary>
    private static bool OcrStateReproducible(StartSpec old, OcrMutationLog mutations)
    {
        if (old.Mode == SessionMode.Preview) return true;
        // Pair axis: an explicit pair is re-set by the re-run; otherwise the sidecar's active
        // pair must be untouched by the failed replacement.
        // Trục cặp: cặp tường minh được set lại khi chạy lại; nếu không, cặp active của
        // sidecar không được replacement thất bại đụng tới.
        bool pair = old.DetModel is not null || !mutations.PairSet;
        // Config axis: explicit params re-replace the whole map; otherwise it must be untouched.
        // Trục cấu hình: params tường minh thay lại toàn bộ map; nếu không, map không được đụng tới.
        bool config = old.OcrParams is not null || !mutations.ConfigSet;
        return pair && config;
    }

    /// <summary>
    /// Proxies <c>ocr.models.list</c> to the sidecar: the model catalog with per-model
    /// <c>installed</c>/<c>inUse</c> flags plus the active det/rec pair. The sidecar ignores
    /// the params; they are forwarded verbatim anyway.
    /// Proxy <c>ocr.models.list</c> sang sidecar: catalog model kèm cờ
    /// <c>installed</c>/<c>inUse</c> từng mục cùng cặp det/rec đang hoạt động. Sidecar
    /// không dùng params; chúng vẫn được chuyển tiếp nguyên văn.
    /// </summary>
    /// <param name="params">Ignored by the sidecar; forwarded verbatim. Sidecar không dùng; chuyển tiếp nguyên văn.</param>
    /// <param name="ct">Token for the sidecar call. Token cho lời gọi sidecar.</param>
    /// <returns>The sidecar's <c>{catalog, active}</c> reply, unchanged. Phản hồi <c>{catalog, active}</c> của sidecar, nguyên trạng.</returns>
    /// <exception cref="RpcMethodException">-32603 when the sidecar is unavailable. -32603 khi sidecar không sẵn sàng.</exception>
    public Task<JsonNode?> ListOcrModelsAsync(JsonNode? @params, CancellationToken ct) =>
        ForwardToSidecarAsync("ocr.models.list", @params, ct);

    /// <summary>
    /// Proxies <c>ocr.models.download {name}</c> to the sidecar: starts a background
    /// download of one catalog model (never blocks <c>ocr.spot</c>).
    /// Proxy <c>ocr.models.download {name}</c> sang sidecar: bắt đầu tải nền một model
    /// trong catalog (không bao giờ chặn <c>ocr.spot</c>).
    /// </summary>
    /// <param name="params">Object <c>{name}</c> with the catalog model name; validated by the sidecar. Object <c>{name}</c> chứa tên model trong catalog; sidecar kiểm tra.</param>
    /// <param name="ct">Token for the sidecar call. Token cho lời gọi sidecar.</param>
    /// <returns>The sidecar's reply, unchanged. Phản hồi của sidecar, nguyên trạng.</returns>
    /// <exception cref="RpcMethodException">-32603 when the sidecar is unavailable. -32603 khi sidecar không sẵn sàng.</exception>
    public Task<JsonNode?> DownloadOcrModelAsync(JsonNode? @params, CancellationToken ct) =>
        ForwardToSidecarAsync("ocr.models.download", @params, ct);

    /// <summary>
    /// Proxies <c>ocr.models.delete {name}</c> to the sidecar: removes one model's files
    /// from the cache (refused while the model is in use or downloading).
    /// Proxy <c>ocr.models.delete {name}</c> sang sidecar: xoá file của một model khỏi
    /// cache (từ chối khi model đang dùng hoặc đang tải).
    /// </summary>
    /// <param name="params">Object <c>{name}</c> with the catalog model name; validated by the sidecar. Object <c>{name}</c> chứa tên model trong catalog; sidecar kiểm tra.</param>
    /// <param name="ct">Token for the sidecar call. Token cho lời gọi sidecar.</param>
    /// <returns>The sidecar's reply, unchanged. Phản hồi của sidecar, nguyên trạng.</returns>
    /// <exception cref="RpcMethodException">-32603 when the sidecar is unavailable. -32603 khi sidecar không sẵn sàng.</exception>
    public Task<JsonNode?> DeleteOcrModelAsync(JsonNode? @params, CancellationToken ct) =>
        ForwardToSidecarAsync("ocr.models.delete", @params, ct);

    /// <summary>
    /// Proxies <c>ocr.models.set {det, rec}</c> to the sidecar: switches the active det/rec
    /// pair — the engine rebuilds lazily on the next <c>ocr.spot</c>. The sidecar does not
    /// check <c>installed</c> here; <see cref="StartAsync"/> performs that explicit check
    /// for <c>core.start</c>.
    /// Proxy <c>ocr.models.set {det, rec}</c> sang sidecar: chuyển cặp det/rec đang hoạt
    /// động — engine dựng lại lười ở lần <c>ocr.spot</c> kế tiếp. Sidecar không kiểm tra
    /// <c>installed</c> ở đây; <see cref="StartAsync"/> là nơi làm bước kiểm tra tường minh
    /// đó cho <c>core.start</c>.
    /// </summary>
    /// <param name="params">Object <c>{det, rec}</c> with the catalog names; validated by the sidecar. Object <c>{det, rec}</c> chứa hai tên trong catalog; sidecar kiểm tra.</param>
    /// <param name="ct">Token for the sidecar call. Token cho lời gọi sidecar.</param>
    /// <returns>The sidecar's reply, unchanged. Phản hồi của sidecar, nguyên trạng.</returns>
    /// <exception cref="RpcMethodException">-32603 when the sidecar is unavailable. -32603 khi sidecar không sẵn sàng.</exception>
    public Task<JsonNode?> SetOcrModelPairAsync(JsonNode? @params, CancellationToken ct) =>
        ForwardToSidecarAsync("ocr.models.set", @params, ct);

    /// <summary>
    /// Proxies <c>ocr.models.recommend {src}</c> to the sidecar: the det/rec pair recommended
    /// for one source language, returned verbatim as <c>{det, rec}</c> — the first-run setup
    /// wizard preselects the pair without parsing the catalog itself. The params are forwarded
    /// verbatim; the sidecar validates them.
    /// Proxy <c>ocr.models.recommend {src}</c> sang sidecar: cặp det/rec được đề xuất cho một
    /// ngôn ngữ nguồn, trả nguyên văn dạng <c>{det, rec}</c> — wizard thiết lập lần chạy đầu
    /// chọn sẵn cặp model mà không phải tự đọc catalog. Params chuyển nguyên văn; sidecar kiểm tra.
    /// </summary>
    /// <param name="params">Object <c>{src}</c> with the language code; validated by the sidecar. Object <c>{src}</c> chứa mã ngôn ngữ; sidecar kiểm tra.</param>
    /// <param name="ct">Token for the sidecar call. Token cho lời gọi sidecar.</param>
    /// <returns>The sidecar's <c>{det, rec}</c> reply, unchanged. Phản hồi <c>{det, rec}</c> của sidecar, nguyên trạng.</returns>
    /// <exception cref="RpcMethodException">-32603 when the sidecar is unavailable. -32603 khi sidecar không sẵn sàng.</exception>
    public Task<JsonNode?> RecommendOcrModelsAsync(JsonNode? @params, CancellationToken ct) =>
        ForwardToSidecarAsync("ocr.models.recommend", @params, ct);

    /// <summary>
    /// Proxies <c>sidecar.ping</c> to the sidecar: forwards the verb verbatim and returns
    /// <c>"pong"</c> while the sidecar is alive — the setup wizard's liveness probe.
    /// Proxy <c>sidecar.ping</c> sang sidecar: chuyển tiếp verb nguyên văn và trả
    /// <c>"pong"</c> khi sidecar còn sống — phép thử sống của wizard thiết lập.
    /// </summary>
    /// <param name="params">Ignored by the sidecar; forwarded verbatim. Sidecar không dùng; chuyển tiếp nguyên văn.</param>
    /// <param name="ct">Token for the sidecar call. Token cho lời gọi sidecar.</param>
    /// <returns>The sidecar's <c>"pong"</c> reply, unchanged. Phản hồi <c>"pong"</c> của sidecar, nguyên trạng.</returns>
    /// <exception cref="RpcMethodException">-32603 when the sidecar is unavailable. -32603 khi sidecar không sẵn sàng.</exception>
    public Task<JsonNode?> SidecarPingAsync(JsonNode? @params, CancellationToken ct) =>
        ForwardToSidecarAsync("sidecar.ping", @params, ct);

    /// <summary>
    /// Proxies <c>sidecar.device</c> to the sidecar: the active device plus its GPU compute
    /// capability <c>{device, capability:[major,minor]}</c> — the setup wizard's CC gate probe.
    /// Proxy <c>sidecar.device</c> sang sidecar: thiết bị đang hoạt động kèm compute capability
    /// GPU <c>{device, capability:[major,minor]}</c> — phép dò cổng CC của wizard thiết lập.
    /// </summary>
    /// <param name="params">Ignored by the sidecar; forwarded verbatim. Sidecar không dùng; chuyển tiếp nguyên văn.</param>
    /// <param name="ct">Token for the sidecar call. Token cho lời gọi sidecar.</param>
    /// <returns>The sidecar's <c>{device, capability}</c> reply, unchanged. Phản hồi <c>{device, capability}</c> của sidecar, nguyên trạng.</returns>
    /// <exception cref="RpcMethodException">-32603 when the sidecar is unavailable. -32603 khi sidecar không sẵn sàng.</exception>
    public Task<JsonNode?> SidecarDeviceAsync(JsonNode? @params, CancellationToken ct) =>
        ForwardToSidecarAsync("sidecar.device", @params, ct);

    /// <summary>
    /// Tells whether a pipeline session currently occupies the slot (evaluated under the
    /// session lock, so it cannot race the start/stop state toggles).
    /// Cho biết slot hiện có phiên pipeline đang chạy hay không (đánh giá dưới lock phiên,
    /// nên không thể đua với các lần bật/tắt trạng thái của start/stop).
    /// </summary>
    private bool IsRunning
    {
        get
        {
            lock (_sync) return _session is not null;
        }
    }

    /// <summary>
    /// Proxies <c>ocr.config.schema</c> to the sidecar: the full engine-parameter schema the
    /// Settings UI renders, unchanged.
    /// Proxy <c>ocr.config.schema</c> sang sidecar: toàn bộ schema tham số engine mà UI
    /// Settings dựng, nguyên trạng.
    /// </summary>
    /// <param name="ct">Token for the sidecar call. Token cho lời gọi sidecar.</param>
    /// <returns>The sidecar's <c>{params: [...]}</c> reply, unchanged. Phản hồi <c>{params: [...]}</c> của sidecar, nguyên trạng.</returns>
    /// <exception cref="RpcMethodException">-32603 when the sidecar is unavailable. -32603 khi sidecar không sẵn sàng.</exception>
    public Task<JsonNode?> OcrConfigSchemaAsync(CancellationToken ct) =>
        ForwardToSidecarAsync("ocr.config.schema", null, ct);

    /// <summary>
    /// Proxies <c>ocr.config.set</c> to the sidecar with <c>deferReload</c> forced from
    /// <see cref="IsRunning"/> — a caller-supplied value is ignored. Reload-required params
    /// must never reset the predictor mid-session, while an idle host applies them at once.
    /// The caller's params node is never mutated or re-parented.
    /// Proxy <c>ocr.config.set</c> sang sidecar với <c>deferReload</c> bị ép theo
    /// <see cref="IsRunning"/> — giá trị caller gửi bị bỏ qua. Tham số cần nạp lại không bao
    /// giờ reset predictor giữa phiên, còn host rảnh thì áp ngay. Node params của caller
    /// không bao giờ bị sửa hay đổi parent.
    /// </summary>
    /// <param name="params">Object <c>{params: {...}}</c> with the full override map; validated by the sidecar. Object <c>{params: {...}}</c> chứa toàn bộ map override; sidecar kiểm tra.</param>
    /// <param name="ct">Token for the sidecar call. Token cho lời gọi sidecar.</param>
    /// <returns>The sidecar's <c>{live, deferred, reloadRequired}</c> reply, unchanged. Phản hồi <c>{live, deferred, reloadRequired}</c> của sidecar, nguyên trạng.</returns>
    /// <exception cref="RpcMethodException">-32603 when the sidecar is unavailable. -32603 khi sidecar không sẵn sàng.</exception>
    public Task<JsonNode?> SetOcrConfigAsync(JsonNode? @params, CancellationToken ct)
    {
        // Clone before adding deferReload: the caller's (server's) node must never be mutated,
        // and each value is deep-cloned so nothing is re-parented into the forwarded object.
        // Clone trước khi thêm deferReload: node của caller (server) không bao giờ bị sửa, và
        // từng giá trị được deep-clone để không bị đổi parent sang object chuyển tiếp.
        JsonNode? forwarded = @params is JsonObject o
            ? new JsonObject(o.Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone())))
            {
                ["deferReload"] = IsRunning,
            }
            : @params;
        return ForwardToSidecarAsync("ocr.config.set", forwarded, ct);
    }

    /// <summary>
    /// Fetches <c>ocr.config.schema</c> once per call and returns the set of param keys it
    /// exposes; the reply must carry a <c>params</c> array.
    /// Lấy <c>ocr.config.schema</c> mỗi lần gọi một lần và trả tập key tham số mà nó phơi ra;
    /// phản hồi bắt buộc phải có mảng <c>params</c>.
    /// </summary>
    /// <param name="rpc">Sidecar peer. Peer sidecar.</param>
    /// <param name="ct">Caller token, honored on the sidecar call. Token của caller, được tôn trọng trên lời gọi sidecar.</param>
    /// <returns>Allowed keys, compared ordinal. Các key được phép, so sánh ordinal.</returns>
    /// <exception cref="RpcMethodException">-32603 when the schema reply has no <c>params</c> array. -32603 khi phản hồi schema không có mảng <c>params</c>.</exception>
    private static async Task<HashSet<string>> LoadOcrSchemaKeysAsync(ISidecarRpc rpc, CancellationToken ct)
    {
        JsonNode? schema = await rpc.CallAsync("ocr.config.schema", null, ct);
        if (schema?["params"] is not JsonArray paramsArray)
            throw new RpcMethodException(RpcErrorCodes.InternalError, "ocr.config.schema: missing 'params'.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonNode? p in paramsArray)
            if (p?["key"]?.GetValue<string>() is { } key) keys.Add(key);
        return keys;
    }

    /// <summary>
    /// Shared body of the <c>ocr.models.*</c> and <c>ocr.config.*</c> proxies: forwards the
    /// method and a detached deep copy of the params to the sidecar, or throws -32603 when
    /// it never spawned. The copy is required because handlers receive their params node as
    /// a child of the parsed request envelope (<c>JsonRpcServer.DispatchRequestAsync</c>):
    /// handing that node to <see cref="ISidecarRpc.CallAsync"/> would re-parent it during
    /// request serialization and throw InvalidOperationException "The node already has a parent."
    /// (surfacing as -32603). Content stays verbatim.
    /// Thân chung của các proxy <c>ocr.models.*</c> và <c>ocr.config.*</c>: chuyển tiếp method
    /// và một bản deep copy đã tách rời của params sang sidecar, hoặc ném -32603 khi sidecar
    /// không khởi tạo được. Bản copy là bắt buộc vì handler nhận node params của nó như con của
    /// envelope request đã parse (<c>JsonRpcServer.DispatchRequestAsync</c>): đưa đúng
    /// node đó cho <see cref="ISidecarRpc.CallAsync"/> sẽ re-parent nó lúc serialize request và
    /// ném InvalidOperationException "The node already has a parent." (hiện thành -32603).
    /// Nội dung giữ nguyên văn.
    /// </summary>
    /// <exception cref="RpcMethodException">-32603 when <see cref="_rpc"/> is null. -32603 khi <see cref="_rpc"/> là null.</exception>
    private Task<JsonNode?> ForwardToSidecarAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        ISidecarRpc? rpc = _rpc;
        if (rpc is null)
            throw new RpcMethodException(RpcErrorCodes.InternalError,
                "sidecar not available (python/venv missing or spawn failed).");
        return rpc.CallAsync(method, @params?.DeepClone(), ct);
    }

    /// <summary>
    /// Lists capture sources for the UI dropdowns (<c>core.list_sources</c>).
    /// Liệt kê nguồn chụp cho dropdown của UI (<c>core.list_sources</c>).
    /// </summary>
    /// <param name="ct">Unused — enumeration is synchronous and fast. Không dùng — liệt kê đồng bộ và nhanh.</param>
    /// <returns>
    /// <c>{"monitors":[{id,name}], "windows":[{hwnd,title,process}]}</c> — <c>hwnd</c> is
    /// <c>0x</c>-hex, <c>process</c> is the lowercase owner process (<c>unknown</c> when unresolvable).
    /// <c>{"monitors":[{id,name}], "windows":[{hwnd,title,process}]}</c> — <c>hwnd</c> dạng
    /// hex <c>0x</c>, <c>process</c> là tên tiến trình chủ viết thường (<c>unknown</c> khi không tra được).
    /// </returns>
    /// <exception cref="InvalidOperationException">Thrown when monitor/window enumeration fails. Khi liệt kê monitor/cửa sổ thất bại.</exception>
    public Task<JsonNode?> ListSourcesAsync(CancellationToken ct)
    {
        var monitors = new JsonArray();
        foreach (MonitorInfo monitor in CaptureCatalog.ListMonitors())
            monitors.Add(new JsonObject { ["id"] = monitor.Index, ["name"] = monitor.DeviceName });

        var windows = new JsonArray();
        foreach (WindowInfo window in CaptureCatalog.ListWindows())
        {
            windows.Add(new JsonObject
            {
                ["hwnd"] = $"0x{window.Hwnd:X}",
                ["title"] = window.Title,
                ["process"] = ContextKey.FromHwnd(window.Hwnd),
            });
        }
        return Task.FromResult<JsonNode?>(new JsonObject
        {
            ["monitors"] = monitors,
            ["windows"] = windows,
        });
    }

    /// <summary>
    /// Stops any running session and releases it — called when serve mode exits.
    /// Dừng (nếu có) và giải phóng phiên đang chạy — gọi khi serve mode thoát.
    /// </summary>
    public async ValueTask DisposeAsync() => await StopAsync(null, CancellationToken.None);

    /// <summary>
    /// Parses <c>translate.llm</c> and builds the LLM translator through the injected factory —
    /// schema violations are -32602 here; a factory that rejects the local model or runtime
    /// surfaces its own -32603 (<c>llm-model-missing</c> / <c>llm-runtime-missing</c>).
    /// Parse <c>translate.llm</c> và dựng translator LLM qua factory được inject — vi phạm schema là
    /// -32602 ở đây; factory từ chối model/runtime local nổi lên -32603 của chính nó
    /// (<c>llm-model-missing</c> / <c>llm-runtime-missing</c>).
    /// </summary>
    /// <param name="translate">The <c>translate</c> object of core.start. Object <c>translate</c> của core.start.</param>
    /// <returns>The translator built by the factory. Translator do factory dựng.</returns>
    /// <exception cref="RpcMethodException">Thrown with -32602 on schema violations (spec 2026-11-14 D1). Ném -32602 khi vi phạm schema (spec 2026-11-14 D1).</exception>
    private ITranslator BuildLlmTranslator(JsonObject translate)
    {
        if (_llmFactory is null)
        {
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                "translate.provider \"llm\" is not available in this build.");
        }
        if (translate["llm"] is not JsonObject llm)
        {
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                "missing 'translate.llm' object ({mode: \"local\"|\"api\", ...}).");
        }

        string mode = RequiredString(llm, "translate.llm", "mode").ToLowerInvariant();
        if (mode is not ("local" or "api"))
        {
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                "'translate.llm.mode' must be \"local\" or \"api\".");
        }

        string? baseUrl = ReadString(llm, "baseUrl");
        if (mode == "api" && string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                "'translate.llm.baseUrl' is required when mode is \"api\".");
        }

        string? model = ReadString(llm, "model");
        if (mode == "local" && string.IsNullOrWhiteSpace(model))
        {
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                "'translate.llm.model' is required when mode is \"local\".");
        }

        string? userPrompt = ReadString(llm, "userPrompt");
        if (userPrompt is not null && !userPrompt.Contains("{source_text}", StringComparison.Ordinal))
        {
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                "'translate.llm.userPrompt' must contain the {source_text} placeholder.");
        }

        return _llmFactory(new LlmSettings(
            mode, baseUrl, ReadString(llm, "apiKey"), model,
            ReadString(llm, "systemPrompt"), userPrompt));
    }

    /// <summary>
    /// Validates one <c>core.start</c> payload in spec §3.1 order: params (-32602), then the
    /// caller checks state/sidecar/source (-32600/-32603).
    /// Kiểm tra một payload <c>core.start</c> theo đúng thứ tự spec §3.1: params (-32602), rồi
    /// phần state/sidecar/source (-32600/-32603).
    /// </summary>
    /// <param name="@params">Raw request params. Params thô của request.</param>
    /// <returns>The parsed, provider-resolved start spec. Start spec đã parse và đã resolve provider.</returns>
    /// <exception cref="RpcMethodException">Thrown with -32602 on any contract violation. Ném với -32602 khi vi phạm hợp đồng.</exception>
    private StartSpec ParseStart(JsonNode? @params)
    {
        if (@params is not JsonObject p)
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                "params must be an object ({source, translate, ocrFps?, captureFps?}).");

        if (p["source"] is not JsonObject source)
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                "missing 'source' object ({kind: \"screen\"|\"window\"|\"hook\", ...}).");

        string kind = RequiredString(source, "source", "kind");
        bool useWindow;
        int monitor = 0;
        nint hwnd = 0;
        HookTarget? hook = null;
        Guid? hookPermit = null;
        switch (kind)
        {
            case "screen":
                useWindow = false;
                if (source["monitor"] is JsonValue monitorValue
                    && (!monitorValue.TryGetValue<int>(out monitor) || monitor < 0))
                {
                    throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                        "'source.monitor' must be an integer >= 0.");
                }
                break;
            case "window":
            case "hook":
                useWindow = true;
                string? hwndText = ReadString(source, "hwnd");
                if (string.IsNullOrWhiteSpace(hwndText))
                    throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                        "'source.hwnd' must be a \"0x...\" or decimal string.");
                try
                {
                    hwnd = CaptureCommands.ParseHwnd(hwndText);
                }
                catch (FormatException ex)
                {
                    throw new RpcMethodException(RpcErrorCodes.InvalidParams, ex.Message);
                }
                if (kind == "hook")
                {
                    if (hwnd == 0)
                        throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                            "'source.hwnd' must be nonzero for hook capture.");
                    if (source["processId"] is not JsonValue processIdValue
                        || !processIdValue.TryGetValue<int>(out int processId)
                        || processId <= 0)
                    {
                        throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                            "'source.processId' must be an integer greater than zero.");
                    }
                    string? permitText = ReadString(source, "permit");
                    if (string.IsNullOrWhiteSpace(permitText)
                        || !Guid.TryParse(permitText, out Guid permit)
                        || permit == Guid.Empty)
                    {
                        throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                            "'source.permit' must be a nonzero GUID string.");
                    }
                    hook = new HookTarget(processId, hwnd);
                    hookPermit = permit;
                }
                break;
            default:
                throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                    $"unknown 'source.kind' \"{kind}\" (expected \"screen\", \"window\" or \"hook\").");
        }

        // Optional session mode (spec 006 Release 1): "full" (the default — the legacy
        // capture/OCR/translate session) or "preview" (capture + annotation only, no OCR).
        // JSON null counts as absent, like the other optional keys.
        // Mode phiên tùy chọn (spec 006 Release 1): "full" (mặc định — phiên
        // capture/OCR/dịch cũ) hoặc "preview" (chỉ capture + ghi chú, không OCR).
        // JSON null được tính là thiếu, như các key tùy chọn khác.
        SessionMode mode = SessionMode.Full;
        if (p.TryGetPropertyValue("mode", out JsonNode? modeNode) && modeNode is not null)
        {
            if (modeNode is not JsonValue modeValue || !modeValue.TryGetValue<string>(out string? modeText))
                throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                    "'mode' must be the string \"full\" or \"preview\".");
            mode = modeText switch
            {
                "full" => SessionMode.Full,
                "preview" => SessionMode.Preview,
                _ => throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                    $"unknown 'mode' \"{modeText}\" (expected \"full\" or \"preview\")."),
            };
        }

        if (p["translate"] is not JsonObject translate)
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                "missing 'translate' object ({provider, src, dst}).");
        string provider = RequiredString(translate, "translate", "provider");
        string src = RequiredString(translate, "translate", "src");
        string dst = RequiredString(translate, "translate", "dst");
        ITranslator translator = provider == "llm"
            ? BuildLlmTranslator(translate)
            : _registry.Get(provider)
                ?? throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                    $"unknown translate.provider \"{provider}\".");

        bool cornerTicks = true;
        OverlayAppearanceRequest appearanceRequest = new(OverlayAppearance.Off, null);
        if (p.TryGetPropertyValue("overlay", out JsonNode? overlayNode))
        {
            if (overlayNode is not JsonObject overlay)
                throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                    "'overlay' must be an object ({cornerTicks?, appearance?}).");
            appearanceRequest = OverlayAppearance.Parse(overlay["appearance"]);
            if (overlay.TryGetPropertyValue("cornerTicks", out JsonNode? cornerNode))
            {
                if (cornerNode is not JsonValue cornerValue
                    || !cornerValue.TryGetValue<bool>(out cornerTicks))
                {
                    throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                        "'overlay.cornerTicks' must be a boolean.");
                }
            }
        }

        bool resultGameStyle = false;
        if (p.TryGetPropertyValue("result", out JsonNode? resultNode) && resultNode is not null)
        {
            if (resultNode is not JsonObject result)
                throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                    "'result' must be an object ({gameStyle?}).");
            if (result.TryGetPropertyValue("gameStyle", out JsonNode? gameStyleNode) && gameStyleNode is not null)
            {
                if (gameStyleNode is not JsonValue gameStyleValue
                    || !gameStyleValue.TryGetValue<bool>(out resultGameStyle))
                {
                    throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                        "'result.gameStyle' must be a boolean.");
                }
            }
        }

        CoreConfig config = CoreConfig.LoadFrom(CoreConfig.DefaultPath);
        int ocrFps = config.OcrFps;
        if (p["ocrFps"] is JsonValue fpsValue
            && (!fpsValue.TryGetValue<int>(out ocrFps) || ocrFps is < 1 or > 60))
        {
            throw new RpcMethodException(RpcErrorCodes.InvalidParams, "'ocrFps' must be an integer 1..60.");
        }
        // captureFps feeds the capture source via ToOptions (spec §3.1). It changes only the
        // capture cadence: the annotation loop keeps ticking at _annotatorFps, fixed from
        // CoreConfig.CaptureFps at serve start. Capped at 1..60 like ocrFps — a deliberate
        // tightening of §3.1's literal ">= 1" so a hand-crafted core.start cannot drive the
        // capture loop past the performance budget (the config path is capped indirectly by the
        // annotatorFps constructor check).
        // captureFps được cấp vào capture source qua ToOptions (spec §3.1). Nó chỉ đổi nhịp
        // capture: vòng ghi chú vẫn tick theo _annotatorFps, cố định từ CoreConfig.CaptureFps
        // lúc serve start. Giới hạn 1..60 giống ocrFps — siết cố ý so với chữ ">= 1" của §3.1
        // để một core.start tự tay gửi không thể đẩy loop capture vượt ngân sách hiệu năng
        // (đường config đã bị chặn gián tiếp bởi check 1..60 của annotatorFps).
        int captureFps = config.CaptureFps;
        if (p["captureFps"] is JsonValue captureValue
            && (!captureValue.TryGetValue<int>(out captureFps) || captureFps is < 1 or > 60))
        {
            throw new RpcMethodException(RpcErrorCodes.InvalidParams, "'captureFps' must be an integer 1..60.");
        }

        // Optional OCR model pair (ocr: {det, rec}) and engine params (ocr.params). Absent ->
        // the sidecar keeps its current pair and config, and core.start makes no
        // ocr.models.*/ocr.config.set call; present -> both names must be non-empty strings
        // (-32602 here) and StartAsync verifies them against the sidecar catalog before
        // starting any loop.
        // Cặp model OCR tùy chọn (ocr: {det, rec}) và tham số engine (ocr.params). Thiếu ->
        // sidecar giữ cặp và cấu hình hiện tại, core.start không gọi ocr.models.*/
        // ocr.config.set; có -> hai tên phải là chuỗi khác rỗng (-32602 ở đây), và StartAsync
        // kiểm tra với catalog sidecar trước khi chạy loop.
        string? detModel = null;
        string? recModel = null;
        JsonObject? ocrParams = null;
        bool mergeLines = false;
        MergeThresholds merge = MergeThresholds.Default;
        if (p.TryGetPropertyValue("ocr", out JsonNode? ocrNode))
        {
            if (ocrNode is not JsonObject ocr)
                throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                    "'ocr' must be an object ({det, rec, params?}).");
            detModel = RequiredString(ocr, "ocr", "det");
            recModel = RequiredString(ocr, "ocr", "rec");
            // JSON null counts as absent: "keep the sidecar's current config" is the only
            // sane reading of an explicit null in a hand-edited settings file.
            // JSON null được tính là thiếu: "giữ cấu hình hiện tại của sidecar" là cách đọc
            // hợp lý duy nhất cho null tường minh trong file settings sửa tay.
            if (ocr.TryGetPropertyValue("params", out JsonNode? paramsNode) && paramsNode is not null)
            {
                ocrParams = paramsNode as JsonObject
                    ?? throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                        "'ocr.params' must be an object.");
            }
            // mergeLines: absent or JSON null -> false (grouping stays off); any other
            // non-boolean is a contract violation (-32602).
            // mergeLines: thiếu hoặc JSON null -> false (không gom dòng); giá trị không phải
            // boolean khác là vi phạm hợp đồng (-32602).
            if (ocr.TryGetPropertyValue("mergeLines", out JsonNode? mergeNode) && mergeNode is not null)
            {
                if (mergeNode is not JsonValue mergeValue || !mergeValue.TryGetValue<bool>(out mergeLines))
                    throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                        "'ocr.mergeLines' must be a boolean.");
            }
            // Merge thresholds (spec K2): absent or JSON null -> the shipped defaults, i.e. exactly
            // the behaviour from before these keys existed; a non-number or an out-of-range value is
            // a contract violation (-32602) naming the key and its range — thrown before any session
            // slot is claimed, so a rejected core.start never leaves a half-started pipeline.
            // Ngưỡng gộp (spec K2): thiếu hoặc JSON null -> mặc định gốc, tức đúng hành vi trước khi
            // các key này tồn tại; giá trị không phải số hoặc ngoài dải là vi phạm hợp đồng (-32602)
            // nêu tên key và dải của nó — ném trước khi slot phiên bị chiếm, nên core.start bị chặn
            // không để lại pipeline nửa vời.
            merge = new MergeThresholds(
                ParseRatio(ocr, "mergeGapRatio", MergeThresholds.Default.GapRatio,
                    MergeThresholds.GapRatioLow, MergeThresholds.GapRatioHigh),
                ParseRatio(ocr, "mergeHeightRatio", MergeThresholds.Default.HeightRatio,
                    MergeThresholds.HeightRatioLow, MergeThresholds.HeightRatioHigh),
                ParseRatio(ocr, "mergeOverlapRatio", MergeThresholds.Default.MinOverlapRatio,
                    MergeThresholds.OverlapRatioLow, MergeThresholds.OverlapRatioHigh));
        }

        return new StartSpec(useWindow, monitor, hwnd, provider, src, dst, translator, ocrFps,
            captureFps, detModel, recModel, ocrParams, mergeLines, merge, cornerTicks,
            appearanceRequest.Appearance, appearanceRequest.WallpaperPath, hook, hookPermit, mode,
            resultGameStyle);
    }

    /// <summary>
    /// Verifies the requested det/rec pair against the sidecar catalog
    /// (<c>ocr.models.list</c>) and switches the sidecar to it (<c>ocr.models.set</c>)
    /// only when both models are installed — the explicit installed check the sidecar's
    /// own <c>ocr.models.set</c> deliberately skips.
    /// Kiểm tra cặp det/rec yêu cầu với catalog sidecar (<c>ocr.models.list</c>) và
    /// chuyển sidecar sang cặp đó (<c>ocr.models.set</c>) chỉ khi cả hai model đã cài —
    /// bước kiểm tra installed tường minh mà <c>ocr.models.set</c> của sidecar cố ý bỏ qua.
    /// </summary>
    /// <param name="rpc">Sidecar peer. Peer sidecar.</param>
    /// <param name="det">Requested det model name. Tên model det được yêu cầu.</param>
    /// <param name="rec">Requested rec model name. Tên model rec được yêu cầu.</param>
    /// <param name="ct">Caller token, honored on both sidecar calls. Token của caller, được tôn trọng trên cả hai lời gọi sidecar.</param>
    /// <param name="log">Optional mutation log; marks <see cref="OcrMutationLog.PairSet"/> once
    /// <c>ocr.models.set</c> succeeded. Log mutation tùy chọn; đánh dấu
    /// <see cref="OcrMutationLog.PairSet"/> khi <c>ocr.models.set</c> thành công.</param>
    /// <exception cref="RpcMethodException">
    /// -32603 (<c>ocr-model-missing: {det}/{rec}</c>) when either name is absent from the
    /// catalog or reported as not installed — thrown before any loop starts.
    /// -32603 (<c>ocr-model-missing: {det}/{rec}</c>) khi một tên không có trong catalog
    /// hoặc được báo là chưa cài — ném trước khi loop nào chạy.
    /// </exception>
    private static async Task EnsureOcrPairInstalledAsync(
        ISidecarRpc rpc, string det, string rec, CancellationToken ct, OcrMutationLog? log = null)
    {
        JsonNode? listed = await rpc.CallAsync("ocr.models.list", null, ct);
        JsonNode? catalog = listed?["catalog"];
        if (!IsModelInstalledInCatalog(catalog, det) || !IsModelInstalledInCatalog(catalog, rec))
            throw new RpcMethodException(RpcErrorCodes.InternalError, $"ocr-model-missing: {det}/{rec}");
        await rpc.CallAsync("ocr.models.set", new JsonObject { ["det"] = det, ["rec"] = rec }, ct);
        log?.MarkPairSet();
    }

    /// <summary>
    /// Tells whether <paramref name="name"/> appears in the <c>ocr.models.list</c> catalog
    /// with <c>installed: true</c>. A missing entry counts as not installed.
    /// Cho biết <paramref name="name"/> có xuất hiện trong catalog của
    /// <c>ocr.models.list</c> với <c>installed: true</c> hay không. Thiếu mục được tính
    /// là chưa cài.
    /// </summary>
    /// <param name="catalog">The <c>catalog</c> array of the list reply (null-safe). Mảng <c>catalog</c> trong phản hồi list (an toàn với null).</param>
    /// <param name="name">Catalog model name to look up. Tên model trong catalog cần tra.</param>
    /// <returns>True when the model is listed and installed. True khi model có trong danh sách và đã cài.</returns>
    private static bool IsModelInstalledInCatalog(JsonNode? catalog, string name)
    {
        if (catalog is not JsonArray entries) return false;
        foreach (JsonNode? entry in entries)
        {
            if (entry is not JsonObject model) continue;
            if (model["name"] is not JsonValue nameValue
                || !nameValue.TryGetValue<string>(out string? entryName)
                || entryName != name) continue;
            return model["installed"] is JsonValue installed
                && installed.TryGetValue<bool>(out bool value) && value;
        }
        return false;
    }

    /// <summary>
    /// Tiny 32x8 white PNG (base64) used to warm the sidecar after <c>core.start</c>: the
    /// first real <c>ocr.spot</c> then pays only inference time, not the one-time paddle
    /// import + model load (~30s on cold start).
    /// PNG trắng 32x8 nhỏ (base64) dùng làm nóng sidecar sau <c>core.start</c>: khung
    /// <c>ocr.spot</c> thật đầu tiên khi đó chỉ tốn thời gian suy luận, không phải trả lần
    /// nạp paddle import + model (~30s khi lạnh).
    /// </summary>
    private const string WarmupImageBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAACAAAAAICAYAAACYhf2vAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAAYSURBVDhPY/g/wIABXYDeYNQBow4YdQAAbID8LhqQghcAAAAASUVORK5CYII=";

    /// <summary>
    /// Fires one background <c>ocr.spot</c> with a tiny PNG right after the loops start
    /// (and after <c>ocr.models.set</c>, when a pair was provided) so the model load
    /// happens before the user's first frame. Fire-and-forget: never blocks
    /// <c>core.start</c>, and any failure is logged and swallowed — the first real
    /// request still works, it just takes longer.
    /// Gửi nền một <c>ocr.spot</c> với ảnh PNG nhỏ ngay sau khi các loop chạy (và sau
    /// <c>ocr.models.set</c>, khi có cặp model) để việc nạp model diễn ra trước khung
    /// đầu tiên của người dùng. Fire-and-forget: không bao giờ chặn <c>core.start</c>;
    /// mọi lỗi đều được ghi lại và nuốt — yêu cầu thật đầu tiên vẫn chạy được, chỉ là
    /// chậm hơn.
    /// </summary>
    /// <param name="rpc">Sidecar peer. Peer sidecar.</param>
    private void WarmUpSidecar(ISidecarRpc rpc) => _ = Task.Run(() => WarmUpSidecarAsync(rpc));

    /// <summary>
    /// Warmup body: one tiny spot with a generous timeout (the first call also carries
    /// the one-time model load); failures land in the warnings sink.
    /// Thân warmup: một spot nhỏ với timeout rộng (lời gọi đầu còn gánh lần nạp model);
    /// lỗi rơi vào nơi ghi cảnh báo.
    /// </summary>
    private async Task WarmUpSidecarAsync(ISidecarRpc rpc)
    {
        try
        {
            using var cts = new CancellationTokenSource(WarmupTimeout);
            await rpc.CallAsync("ocr.spot", new JsonObject { ["image"] = WarmupImageBase64 }, cts.Token);
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"warn: sidecar warmup failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Starts an explicit OCR warmup (<c>core.warmup.start {det,rec}</c>): validates the pair
    /// against the sidecar catalog and switches to it, then fires the tiny-image warmup spot in
    /// the background. Idempotent for the pair that is already loading (same attempt, no second
    /// spot); every other start bumps the monotonic generation and supersedes the previous
    /// attempt. The legacy fire-and-forget warmup of <c>core.start</c> stays separate — this
    /// state machine only tracks explicit warmup requests (spec 006 Release 1).
    /// Khởi động warmup OCR tường minh (<c>core.warmup.start {det,rec}</c>): kiểm tra cặp model
    /// với catalog sidecar và chuyển sang, rồi bắn spot warmup ảnh nhỏ ở chế độ nền. Idempotent
    /// với cặp đang load (cùng attempt, không spot lần hai); mọi lần start khác tăng generation
    /// đơn điệu và thay thế attempt trước. Warmup fire-and-forget cũ của <c>core.start</c> vẫn
    /// tách riêng — machine trạng thái này chỉ theo dõi các yêu cầu warmup tường minh
    /// (spec 006 Release 1).
    /// </summary>
    /// <param name="@params">Object <c>{det, rec}</c> with the catalog model names. Object
    /// <c>{det, rec}</c> chứa hai tên model trong catalog.</param>
    /// <param name="ct">Caller token, honored on the validation calls. Token của caller, được
    /// tôn trọng trên các lời gọi kiểm tra.</param>
    /// <returns><c>{"accepted": true, "attempt": N}</c> — N is the monotonic generation; a
    /// <c>core.stop</c> that completed during the pair validation reports
    /// <c>{"accepted": false, "attempt": N}</c> and starts nothing (the caller may retry).
    /// Attempt là generation tăng đơn điệu; một <c>core.stop</c> hoàn tất trong lúc kiểm tra
    /// cặp model báo <c>{"accepted": false, "attempt": N}</c> và không start gì (caller có
    /// thể thử lại).</returns>
    /// <exception cref="RpcMethodException">
    /// -32602 on malformed params; -32603 when the sidecar is unavailable or the pair is not
    /// installed (<c>ocr-model-missing</c>).
    /// -32602 khi tham số sai; -32603 khi sidecar không sẵn sàng hoặc cặp model chưa được cài
    /// (<c>ocr-model-missing</c>).
    /// </exception>
    public async Task<JsonNode?> WarmupStartAsync(JsonNode? @params, CancellationToken ct)
    {
        if (@params is not JsonObject p)
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                "params must be an object ({det, rec}).");
        string det = RequiredString(p, "params", "det");
        string rec = RequiredString(p, "params", "rec");
        ISidecarRpc rpc = _rpc ?? throw new RpcMethodException(RpcErrorCodes.InternalError,
            "sidecar not available (python/venv missing or spawn failed).");

        string pairKey = det + "|" + rec;
        long stopGeneration;
        lock (_warmupSync)
        {
            // Capture the stop generation before any sidecar I/O (see the post-validation
            // check below). Ghi nhận generation lệnh dừng trước mọi I/O sidecar (xem phép
            // kiểm tra sau validation bên dưới).
            stopGeneration = _warmupStopGeneration;
            // Idempotent for the active (loading) pair: same attempt, no second spot.
            // Idempotent với cặp đang active (loading): cùng attempt, không spot lần hai.
            if (_warmupState == "loading" && string.Equals(_warmupPair, pairKey, StringComparison.Ordinal))
                return new JsonObject { ["accepted"] = true, ["attempt"] = _warmupAttempt };
        }

        // Validate the pair and switch the sidecar to it BEFORE the warmup spot (the sidecar's
        // ocr.models.set deliberately skips the installed check — same rule as core.start).
        // Kiểm tra cặp và chuyển sidecar sang nó TRƯỚC spot warmup (ocr.models.set của sidecar
        // cố ý bỏ qua check installed — cùng quy tắc với core.start).
        await EnsureOcrPairInstalledAsync(rpc, det, rec, ct);

        lock (_warmupSync)
        {
            // Re-check after the sidecar I/O: a concurrent warmup.start for the same pair may
            // have claimed the loading slot while this call awaited the catalog.
            // Kiểm tra lại sau I/O sidecar: một warmup.start đồng thời cho cùng cặp có thể đã
            // chiếm slot loading trong lúc lời gọi này chờ catalog.
            if (_warmupState == "loading" && string.Equals(_warmupPair, pairKey, StringComparison.Ordinal))
                return new JsonObject { ["accepted"] = true, ["attempt"] = _warmupAttempt };

            // A core.stop that completed during the validation above wins: do NOT reset the
            // stop flag and do NOT start an attempt after the stop — report the request as
            // not accepted so the caller can retry against the new runtime state.
            // Một core.stop hoàn tất trong lúc validation ở trên đã thắng: KHÔNG reset cờ
            // dừng và KHÔNG start attempt sau lệnh dừng — báo yêu cầu chưa được chấp nhận
            // để caller thử lại theo trạng thái runtime mới.
            if (_warmupStopGeneration != stopGeneration)
                return new JsonObject { ["accepted"] = false, ["attempt"] = _warmupAttempt };

            // Supersede any previous attempt; its completion is ignored by generation.
            // Thay thế attempt trước đó; completion của nó bị bỏ qua theo generation.
            _warmupStopFlag = false;
            try
            {
                _warmupCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The superseded attempt already finished and disposed its own CTS.
                // Attempt bị thay thế đã kết thúc và tự dispose CTS.
            }
            var cts = new CancellationTokenSource(WarmupTimeout);
            _warmupAttempt++;
            long attempt = _warmupAttempt;
            _warmupState = "loading";
            _warmupPair = pairKey;
            _warmupError = null;
            _warmupCts = cts;
            _ = Task.Run(() => RunWarmupAsync(rpc, attempt, cts));
            return new JsonObject { ["accepted"] = true, ["attempt"] = attempt };
        }
    }

    /// <summary>
    /// Reports the explicit-warmup state (<c>core.warmup.status</c>): <c>{state, attempt, error}</c>
    /// where <c>state</c> is <c>idle</c>/<c>loading</c>/<c>ready</c>/<c>error</c>, <c>attempt</c>
    /// is the monotonic generation (0 before any start), and <c>error</c> is the failure message
    /// when the state is <c>error</c>, otherwise <see langword="null"/>.
    /// Báo state warmup tường minh (<c>core.warmup.status</c>): <c>{state, attempt, error}</c>
    /// với <c>state</c> là <c>idle</c>/<c>loading</c>/<c>ready</c>/<c>error</c>, <c>attempt</c>
    /// là generation tăng đơn điệu (0 trước mọi lần start), và <c>error</c> là thông điệp lỗi
    /// khi state là <c>error</c>, ngược lại là <see langword="null"/>.
    /// </summary>
    /// <param name="ct">Unused — the reply is a pure state read. Không dùng — phản hồi chỉ đọc state.</param>
    /// <returns>The current warmup state object. Object state warmup hiện tại.</returns>
    public Task<JsonNode?> WarmupStatusAsync(CancellationToken ct)
    {
        lock (_warmupSync)
        {
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["state"] = _warmupState,
                ["attempt"] = _warmupAttempt,
                ["error"] = _warmupError,
            });
        }
    }

    /// <summary>
    /// Warmup body for one attempt: one tiny spot; success reports <c>ready</c>, a cancellation
    /// caused by <c>core.stop</c> reports <c>idle</c>, the attempt's own timeout reports
    /// <c>error</c>, and any other failure is logged and reports <c>error</c>. Completions of a
    /// superseded attempt are ignored by generation. Never throws.
    /// Thân warmup cho một attempt: một spot nhỏ; thành công báo <c>ready</c>, lệnh hủy do
    /// <c>core.stop</c> báo <c>idle</c>, timeout của chính attempt báo <c>error</c>, và mọi lỗi
    /// khác được ghi log rồi báo <c>error</c>. Completion của attempt bị thay thế bị bỏ qua theo
    /// generation. Không bao giờ ném.
    /// </summary>
    private async Task RunWarmupAsync(ISidecarRpc rpc, long attempt, CancellationTokenSource cts)
    {
        try
        {
            // Skip the sidecar entirely when the cancellation already landed before this
            // task started.
            // Bỏ qua sidecar hoàn toàn khi lệnh hủy đã rơi xuống trước khi task bắt đầu.
            cts.Token.ThrowIfCancellationRequested();
            await rpc.CallAsync("ocr.spot", new JsonObject { ["image"] = WarmupImageBase64 }, cts.Token);
            // Publication goes through CompleteWarmup, which re-checks cancellation under the
            // warmup lock: a completed spot can never report ready over the idle state that
            // core.stop already wrote (Task.WaitAsync's completed-task fast path would
            // otherwise mask a cancel landing between the call and the publication).
            // Việc công bố đi qua CompleteWarmup, kiểm tra lại lệnh hủy dưới lock warmup:
            // spot đã hoàn không bao giờ được báo ready đè lên state idle mà core.stop đã
            // ghi (đường tắt tác vụ đã hoàn của Task.WaitAsync sẽ che lệnh hủy rơi xuống
            // giữa lời gọi và lúc công bố).
            CompleteWarmup(attempt, cts, "ready", null);
        }
        catch (OperationCanceledException)
        {
            CompleteWarmup(attempt, cts, "idle", null);
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"warn: sidecar warmup failed: {ex.Message}");
            CompleteWarmup(attempt, cts, "error", ex.Message);
        }
        finally
        {
            cts.Dispose(); // The host catches ObjectDisposedException on later cancels.
            // Host bắt ObjectDisposedException nếu hủy muộn hơn.
        }
    }

    /// <summary>
    /// Publishes one attempt's outcome under the warmup lock, re-checking cancellation right
    /// there: publication is serialized with <see cref="CancelWarmup"/> and the supersede
    /// path, so a stop (or the attempt's own timeout) that landed before the publication wins,
    /// and a completed warmup can never write <c>ready</c> over the <c>idle</c> state
    /// core.stop already wrote. Completions of a superseded attempt are ignored by generation.
    /// Công bố kết quả một attempt dưới lock warmup, kiểm tra lại lệnh hủy ngay tại đó: việc
    /// công bố được tuần tự hoá với <see cref="CancelWarmup"/> và đường thay thế, nên lệnh
    /// dừng (hoặc timeout của chính attempt) rơi xuống trước lúc công bố sẽ thắng, và warmup
    /// đã hoàn không bao giờ ghi <c>ready</c> đè lên state <c>idle</c> mà core.stop đã ghi.
    /// Completion của attempt bị thay thế bị bỏ qua theo generation.
    /// </summary>
    private void CompleteWarmup(long attempt, CancellationTokenSource cts, string state, string? error)
    {
        lock (_warmupSync)
        {
            if (_warmupAttempt != attempt) return; // Superseded — ignore. / Bị thay thế — bỏ qua.
            if (cts.IsCancellationRequested)
            {
                // Cancellation won the race: core.stop → idle, the attempt's own timeout → error.
                // Lệnh hủy thắng cuộc đua: core.stop → idle, timeout của chính attempt → error.
                if (_warmupStopFlag)
                {
                    _warmupState = "idle";
                    _warmupError = null;
                }
                else
                {
                    _warmupState = "error";
                    _warmupError = $"warmup timed out after {WarmupTimeout.TotalSeconds:0} seconds.";
                }
                return;
            }
            _warmupState = state;
            _warmupError = error;
        }
    }

    /// <summary>
    /// Cancels the loading warmup attempt on <c>core.stop</c> and flips its state back to
    /// <c>idle</c>; terminal states (<c>ready</c>/<c>error</c>) describe the sidecar and survive
    /// the stop. Never throws.
    /// Hủy attempt warmup đang loading khi <c>core.stop</c> và đưa state về <c>idle</c>; state
    /// kết thúc (<c>ready</c>/<c>error</c>) mô tả sidecar và sống sót sau lệnh dừng. Không bao
    /// giờ ném.
    /// </summary>
    private void CancelWarmup()
    {
        lock (_warmupSync)
        {
            _warmupStopFlag = true;
            // Bump the stop generation so a warmup.start whose validation is still in flight
            // refuses to create an attempt (see WarmupStartAsync).
            // Tăng generation lệnh dừng để một warmup.start còn đang validation từ chối tạo
            // attempt (xem WarmupStartAsync).
            _warmupStopGeneration++;
            try
            {
                _warmupCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The attempt already finished and disposed its own CTS.
                // Attempt đã kết thúc và tự dispose CTS.
            }
            if (_warmupState == "loading")
            {
                _warmupState = "idle";
                _warmupError = null;
            }
        }
    }

    /// <summary>
    /// Background body of one session: runs the loop, guarantees at most one
    /// <c>pipeline.state</c> notification when the loop ends without a stop, then ends the session.
    /// Thân nền của một phiên: chạy loop, đảm bảo tối đa một thông báo <c>pipeline.state</c>
    /// khi loop kết thúc mà không do stop, rồi kết thúc phiên.
    /// </summary>
    private async Task RunSessionAsync(
        Session session, OcrLoopOptions options, OcrPipeline pipeline, ICycleSink sink,
        IResultFrameComposer composer)
    {
        try
        {
            await OcrLoop.RunAsync(options, session.Source, pipeline, sink, _stderr, session.Cts.Token,
                reason => NotifyStateOnce(session, reason), shmName: _ocrShmName ?? OcrShm.Name,
                composer: composer);
            if (!session.StopRequested)
                NotifyStateOnce(session, "capture-error"); // no onFatal: first call wins (a fatal reason was already sent, if any)
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"warn: pipeline loop ended unexpectedly: {ex.Message}");
            if (!session.StopRequested)
                NotifyStateOnce(session, "internal");
        }
        finally
        {
            // Cancel so the annotation loop also ends when the OcrLoop dies on its own (no stop).
            // Hủy để vòng ghi chú cũng kết thúc khi OcrLoop tự chết (không có stop).
            try
            {
                session.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // stop path already disposed the CTS — EndSession is a no-op slot clear. đường stop đã dispose CTS — EndSession chỉ dọn slot
            }
            EndSession(session);
        }
    }

    /// <summary>
    /// Background body of a preview session: starts the capture source and keeps the session —
    /// with its annotation loop publishing frames — alive until <c>core.stop</c> or a replacement
    /// cancels it, or a terminal capture failure cancels it (<see cref="OnCaptureFailed"/>). No
    /// OCR pipeline exists here, so a drain handler takes ownership of every frame after the
    /// annotation handler cloned what it needs and disposes it (frame ownership transfers to the
    /// event handlers). There is deliberately no first-frame timeout: a preview session with a
    /// silent source simply shows nothing until it is stopped or fails.
    /// Thân nền của phiên preview: chạy capture source và giữ phiên — cùng vòng ghi chú xuất
    /// bản khung — sống tới khi <c>core.stop</c> hoặc một lần thay thế hủy nó, hoặc lỗi capture
    /// terminal hủy nó (<see cref="OnCaptureFailed"/>). Ở đây không có OCR pipeline, nên một
    /// handler drain nhận quyền sở hữu mỗi khung sau khi handler ghi chú sao chép xong rồi
    /// dispose nó (quyền sở hữu frame chuyển cho các event handler). Cố ý không có timeout chờ
    /// khung đầu: phiên preview với source im lặng đơn giản là không hiển thị gì cho tới khi bị
    /// dừng hoặc lỗi.
    /// </summary>
    /// <param name="session">The preview session to run. Phiên preview cần chạy.</param>
    private async Task RunPreviewSessionAsync(Session session)
    {
        // Subscribed after the annotation handler (which the start path subscribed before
        // launching this task), so every frame is cloned for annotation before being disposed.
        // Được đăng ký sau handler ghi chú (được đường start đăng ký trước khi chạy task này),
        // nên mỗi khung được sao chép cho ghi chú trước khi bị dispose.
        EventHandler<FrameArrivedEventArgs> onPreviewFrame = (_, e) => e.Frame.Dispose();
        session.Source.FrameArrived += onPreviewFrame;
        try
        {
            session.Source.Start();
            await Task.Delay(Timeout.InfiniteTimeSpan, session.Cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Normal stop, or terminal capture failure (OnCaptureFailed notified + cancelled).
            // Dừng bình thường, hoặc lỗi capture terminal (OnCaptureFailed đã notify + hủy).
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"warn: preview session ended unexpectedly: {ex.Message}");
            if (!session.StopRequested) NotifyStateOnce(session, "internal");
        }
        finally
        {
            // Stop the source BEFORE unsubscribing the drain: FrameArrived is raised from the
            // capture thread and Stop() joins it, so once Stop returns no further frames can
            // arrive. The old order (unsubscribe → stop) orphaned any frame the still-running
            // thread emitted in between — ownership had already transferred to a handler that
            // was gone, leaking the frame. Each cleanup step stays individually guarded.
            // Dừng source TRƯỚC khi gỡ đăng ký drain: FrameArrived được phát từ luồng capture
            // và Stop() chờ luồng đó thoát, nên khi Stop trả về không còn khung nào phát
            // thêm. Thứ tự cũ (gỡ đăng ký → dừng) bỏ rơi mọi khung mà luồng vẫn đang chạy
            // phát trong giữa — quyền sở hữu đã chuyển cho một handler không còn tồn tại,
            // làm rò rỉ khung. Mỗi bước dọn vẫn được bảo vệ riêng lẻ.
            try
            {
                session.Source.Stop();
            }
            catch (InvalidOperationException)
            {
                // never started / already stopped. chưa từng chạy / đã dừng
            }
            try
            {
                session.Source.FrameArrived -= onPreviewFrame;
            }
            catch (Exception ex)
            {
                _stderr.WriteLine($"warn: preview frame unsubscribe failed: {ex.Message}");
            }
            // Cancel so the annotation loop also ends when the preview session ends on its own.
            // Hủy để vòng ghi chú cũng kết thúc khi phiên preview tự kết thúc.
            try
            {
                session.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // stop path already disposed the CTS — EndSession is a no-op slot clear.
                // đường stop đã dispose CTS — EndSession chỉ dọn slot
            }
            EndSession(session);
        }
    }

    /// <summary>
    /// Annotation loop: at <see cref="_annotatorFps"/>, takes the latest cloned frame, renders it
    /// through <paramref name="annotator"/>, writes the JPEG into the preview shared memory and then
    /// pushes the slim <c>frame.annotated {seq,w,h}</c> (seq restarts at 1 each session). A frame
    /// whose shared-memory write failed is dropped — without it the App would read a stale frame.
    /// Ends with the session token; never throws.
    /// Vòng ghi chú: theo <see cref="_annotatorFps"/>, lấy khung clone mới nhất, vẽ qua
    /// <paramref name="annotator"/>, ghi JPEG vào shared memory preview rồi đẩy thông báo gọn
    /// <c>frame.annotated {seq,w,h}</c> (seq bắt đầu lại từ 1 mỗi phiên). Khung ghi shared memory
    /// lỗi sẽ bị bỏ — nếu không App sẽ đọc phải khung cũ. Kết thúc theo token phiên; không bao giờ ném.
    /// </summary>
    private async Task AnnotateLoopAsync(Session session, IFrameAnnotator annotator, CancellationToken token)
    {
        long seq = 1;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000.0 / _annotatorFps));
            while (await timer.WaitForNextTickAsync(token))
            {
                if (session.AnnotBuffer is null) continue;
                if (!session.AnnotBuffer.TryTakeLatest(out Frame? frame) || frame is null) continue;
                try
                {
                    AnnotatedFrame annotated = annotator.Annotate(
                        frame, session.Snapshot.TryGet());
                    if (!TryPublishPreview(session, annotated)) continue;
                    await _server.NotifyAsync("frame.annotated", new JsonObject
                    {
                        ["seq"] = seq,
                        ["w"] = annotated.Width,
                        ["h"] = annotated.Height,
                    });
                    seq++;
                }
                catch (Exception ex)
                {
                    // A failed notify/annotate drops this frame only (same policy as pipeline.state).
                    // Notify/annotate lỗi chỉ bỏ khung này (cùng policy pipeline.state).
                    _stderr.WriteLine($"warn: frame.annotated notify failed: {ex.Message}");
                }
                finally
                {
                    frame.Dispose();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal stop/session end. dừng bình thường / phiên kết thúc
        }
        finally
        {
            if (session.AnnotHandler is { } handler) session.Source.FrameArrived -= handler;
        }
    }

    /// <summary>
    /// Creates the session's preview writer, or returns <see langword="null"/> (with a warning) when
    /// the shared memory cannot be created. Preview is best-effort: the capture/OCR loop keeps
    /// running either way. Tạo writer preview của phiên, hoặc trả <see langword="null"/> (kèm cảnh
    /// báo) khi không tạo được shared memory. Preview là best-effort: loop capture/OCR vẫn chạy.
    /// </summary>
    private PreviewChannelWriter? TryCreatePreviewWriter()
    {
        try
        {
            return new PreviewChannelWriter(_previewMapName);
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"warn: preview channel unavailable: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Publishes one annotated JPEG into the preview shared memory. Returns false when there is no
    /// channel or the write failed — in which case the caller drops the frame instead of notifying
    /// (a notification would make the App read a stale frame). Xuất bản một JPEG đã ghi chú vào
    /// shared memory preview. Trả false khi không có channel hoặc ghi lỗi — bên gọi bỏ khung thay
    /// vì notify (notify sẽ khiến App đọc phải khung cũ).
    /// </summary>
    /// <remarks>
    /// An oversize or otherwise failing write disables the channel for the rest of the session
    /// rather than retrying every tick; the loop itself never dies.
    /// Ghi quá cỡ hoặc lỗi sẽ tắt channel cho hết phiên thay vì thử lại mỗi tick; bản thân loop
    /// không bao giờ chết.
    /// </remarks>
    private bool TryPublishPreview(Session session, AnnotatedFrame annotated)
    {
        PreviewChannelWriter? writer = session.PreviewWriter;
        if (writer is null) return false;

        try
        {
            writer.Write(annotated.Width, annotated.Height, annotated.Jpeg);
            return true;
        }
        catch (ObjectDisposedException)
        {
            // The session is winding down and EndSession already released the section: drop quietly.
            // Phiên đang kết thúc và EndSession đã giải phóng vùng nhớ: bỏ khung, không báo lỗi.
            return false;
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"warn: preview channel write failed ({ex.Message}); disabling the preview channel.");
            session.PreviewWriter = null;
            try
            {
                writer.Dispose();
            }
            catch (Exception disposeEx)
            {
                _stderr.WriteLine($"warn: preview channel dispose failed: {disposeEx.Message}");
            }
            return false;
        }
    }

    /// <summary>
    /// Publishes a terminal source failure once and cancels both session loops; disposal races are benign.
    /// Publish lỗi terminal của source đúng một lần và hủy cả hai loop phiên; race lúc dispose không gây lỗi.
    /// </summary>
    private void OnCaptureFailed(Session session, CaptureFailedEventArgs e)
    {
        _stderr.WriteLine($"warn: capture source failed ({e.Reason}): {e.Message}");
        if (!session.StopRequested) NotifyStateOnce(session, "capture-error:" + e.Reason);
        try
        {
            session.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The session completed between the event and cancellation. Phiên đã kết thúc giữa event và lúc hủy.
        }
    }

    /// <summary>
    /// Sends <c>pipeline.state {running:false, reason}</c> exactly once per session; suppressed
    /// when the session is stopping normally. Gửi <c>pipeline.state {running:false, reason}</c>
    /// đúng một lần mỗi phiên; bị chặn khi phiên đang dừng bình thường.
    /// </summary>
    private void NotifyStateOnce(Session session, string reason)
    {
        if (session.StopRequested) return;
        if (Interlocked.Exchange(ref session.StateNotified, 1) != 0) return;
        _ = NotifyStateSafeAsync(reason);
    }

    /// <summary>
    /// Fire-and-forget sender: a notify failure must never crash the loop's completion path.
    /// Người gửi fire-and-forget: lỗi notify không bao giờ được làm crash đường kết thúc của loop.
    /// </summary>
    private async Task NotifyStateSafeAsync(string reason)
    {
        try
        {
            await _server.NotifyAsync("pipeline.state", new JsonObject
            {
                ["running"] = false,
                ["reason"] = reason,
            });
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"warn: pipeline.state notify failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Clears the session slot (only when it is still the current one), disposes the annotation
    /// frame buffer, the preview writer and the capture source once, and disposes the session token
    /// source. Xóa slot phiên (chỉ khi vẫn là phiên hiện tại), dispose buffer khung ghi chú, writer
    /// preview và capture source đúng một lần, và dispose token source của phiên.
    /// </summary>
    private void EndSession(Session session)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_session, session)) _session = null;
            session.Cts.Dispose(); // under the lock: serialized against StopAsync's Cancel
        }
        session.AnnotBuffer?.Dispose();

        // The writer's own lock serializes this against an in-flight annotate write, so tearing the
        // section down here cannot pull the mapping out from under it.
        // Lock của writer tuần tự hoá việc này với lần ghi đang chạy của vòng ghi chú, nên dỡ vùng
        // nhớ ở đây không thể rút mapping khỏi tay nó.
        PreviewChannelWriter? previewWriter = session.PreviewWriter;
        session.PreviewWriter = null;
        try
        {
            previewWriter?.Dispose();
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"warn: preview channel dispose failed: {ex.Message}");
        }

        DisposeSourceOnce(session);
    }

    /// <summary>
    /// Unsubscribes terminal failure and disposes the session's capture source exactly once
    /// (stop, loop end, and timeout may race). Gỡ đăng ký lỗi terminal và dispose capture source
    /// của phiên đúng một lần (stop, loop kết thúc và timeout có thể đua nhau).
    /// </summary>
    private void DisposeSourceOnce(Session session)
    {
        if (Interlocked.Exchange(ref session.SourceDisposed, 1) != 0) return;
        if (session.Source is ICaptureFailureSource failureSource
            && session.FailureHandler is { } failureHandler)
        {
            try
            {
                failureSource.Failed -= failureHandler;
            }
            catch (Exception ex)
            {
                _stderr.WriteLine($"warn: capture failure unsubscribe failed: {ex.Message}");
            }
            session.FailureHandler = null;
        }
        try
        {
            session.Source.Dispose();
        }
        catch (Exception ex)
        {
            _stderr.WriteLine($"warn: capture source dispose failed: {ex.Message}");
        }
    }

    /// <summary>Reads a required non-empty string field, or throws -32602. Đọc field bắt buộc là chuỗi khác rỗng, hoặc ném -32602.</summary>
    private static string RequiredString(JsonObject obj, string owner, string key) =>
        ReadString(obj, key) is string value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                $"'{owner}.{key}' must be a non-empty string.");

    /// <summary>Reads a string field, yielding <see langword="null"/> for missing/non-string. Đọc field chuỗi, trả <see langword="null"/> khi thiếu/không phải chuỗi.</summary>
    private static string? ReadString(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue<string>(out string? text) ? text : null;

    /// <summary>
    /// Reads one optional numeric ratio field of the <c>ocr</c> object: missing or JSON <see langword="null"/>
    /// yields <paramref name="fallback"/>; anything that is not a JSON number, or a number outside
    /// <paramref name="lo"/>..<paramref name="hi"/> (inclusive), is a contract violation (-32602) whose
    /// message names the key and the allowed range.
    /// Đọc một field số tùy chọn của object <c>ocr</c>: thiếu hoặc JSON <see langword="null"/> trả
    /// <paramref name="fallback"/>; mọi giá trị không phải số JSON, hoặc số ngoài
    /// <paramref name="lo"/>..<paramref name="hi"/> (bao gồm biên), là vi phạm hợp đồng (-32602) với
    /// message nêu tên key và dải cho phép.
    /// </summary>
    /// <remarks>
    /// A quoted number ("0.25") is rejected on purpose: in a hand-edited settings.json it is a typo,
    /// and quietly coercing it would hide the mistake.
    /// Chuỗi có dấu nháy ("0.25") bị chặn có chủ ý: trong settings.json sửa tay đó là lỗi gõ, và âm
    /// thầm ép kiểu sẽ giấu sai sót đó.
    /// </remarks>
    private static double ParseRatio(JsonObject ocr, string key, double fallback, double lo, double hi)
    {
        if (!ocr.TryGetPropertyValue(key, out JsonNode? node) || node is null)
            return fallback;
        if (node is not JsonValue value || !TryToDouble(value, out double parsed)
            || !double.IsFinite(parsed) || parsed < lo || parsed > hi)
        {
            throw new RpcMethodException(RpcErrorCodes.InvalidParams,
                $"'ocr.{key}' must be a number between "
                + $"{lo.ToString("0.0##", CultureInfo.InvariantCulture)} and {hi.ToString("0.0##", CultureInfo.InvariantCulture)}.");
        }
        return parsed;
    }

    /// <summary>
    /// Reads a <see cref="JsonValue"/> as a double, accepting integral JSON numbers as well, but never
    /// a JSON string or boolean.
    /// Đọc <see cref="JsonValue"/> thành double, chấp nhận cả số JSON nguyên, nhưng không bao giờ chấp
    /// nhận chuỗi hoặc boolean JSON.
    /// </summary>
    private static bool TryToDouble(JsonValue value, out double result)
    {
        result = 0;
        if (value.TryGetValue(out double d)) { result = d; return true; }
        if (value.TryGetValue(out int i)) { result = i; return true; }
        if (value.TryGetValue(out long l)) { result = l; return true; }
        if (value.TryGetValue(out float f)) { result = f; return true; }
        return false;
    }

    /// <summary>
    /// Records which sidecar OCR mutations a start attempt applied, so
    /// <c>core.session.replace</c> can decide whether a failed replacement still lets the
    /// previous session's effective OCR state be reproduced. Only ReplaceAsync supplies one;
    /// it is written by the starting call before the failure surfaces and read right after.
    /// Ghi lại những mutation OCR sidecar mà một lần start đã áp, để
    /// <c>core.session.replace</c> quyết định replacement thất bại còn cho phép tái tạo
    /// trạng thái OCR hiệu dụng của phiên cũ hay không. Chỉ ReplaceAsync cấp một log; nó được
    /// phía lần start ghi trước khi lỗi xuất hiện và được đọc ngay sau đó.
    /// </summary>
    private sealed class OcrMutationLog
    {
        /// <summary>An <c>ocr.config.set</c> call succeeded — the sidecar's override map was
        /// replaced. Một lời gọi <c>ocr.config.set</c> đã thành công — map override của
        /// sidecar bị thay thế.</summary>
        public bool ConfigSet { get; private set; }

        /// <summary>An <c>ocr.models.set</c> call succeeded — the active pair changed.
        /// Một lời gọi <c>ocr.models.set</c> đã thành công — cặp active đã đổi.</summary>
        public bool PairSet { get; private set; }

        public void MarkConfigSet() => ConfigSet = true;

        public void MarkPairSet() => PairSet = true;
    }

    /// <summary>
    /// Pipeline session mode of a start/replace request (spec 006 Release 1).
    /// Mode phiên pipeline của một yêu cầu start/replace (spec 006 Release 1).
    /// </summary>
    private enum SessionMode
    {
        /// <summary>Capture + OCR + translation (the legacy behaviour). Capture + OCR + dịch (hành vi cũ).</summary>
        Full,
        /// <summary>Capture + annotation only; no OCR is ever invoked. Chỉ capture + ghi chú; không bao giờ gọi OCR.</summary>
        Preview,
    }

    /// <summary>Parsed and validated <c>core.start</c> params (spec §3.1). Tham số <c>core.start</c> đã parse và kiểm tra (spec §3.1).</summary>
    /// <param name="MergeLines">
    /// Group multi-line OCR spots before translation (<c>ocr.mergeLines</c>; absent/null = off).
    /// Gom spot OCR đa dòng trước khi dịch (<c>ocr.mergeLines</c>; thiếu/null = tắt).
    /// </param>
    /// <param name="Merge">
    /// Line-merge caps from <c>ocr.mergeGapRatio</c>/<c>mergeHeightRatio</c>/<c>mergeOverlapRatio</c>;
    /// already range-validated by <c>ParseStart</c>, and equal to <see cref="MergeThresholds.Default"/>
    /// when the keys are absent.
    /// Ngưỡng gộp dòng lấy từ <c>ocr.mergeGapRatio</c>/<c>mergeHeightRatio</c>/<c>mergeOverlapRatio</c>;
    /// đã được <c>ParseStart</c> kiểm tra dải, và đúng bằng <see cref="MergeThresholds.Default"/> khi
    /// thiếu các key.
    /// </param>
    /// <param name="CornerTicks">
    /// Whether this session requests four corner ticks around translated text boxes.
    /// Phiên này có yêu cầu bốn tick góc quanh các hộp văn bản đã dịch hay không.
    /// </param>
    /// <param name="Appearance">Parsed immutable appearance metadata, or <see langword="null"/> for compatibility defaults. Metadata appearance bất biến đã parse, hoặc <see langword="null"/> cho default tương thích.</param>
    /// <param name="WallpaperPath">Read-only App session-copy input used only for pre-loop decode validation. Input session-copy read-only của App, chỉ dùng để validate decode trước loop.</param>
    /// <param name="Hook">Authorized process/window target, or <see langword="null"/> for Screen/Window. Target process/cửa sổ được cấp phép, hoặc <see langword="null"/> cho Screen/Window.</param>
    /// <param name="HookPermit">Single-use permit bound before OCR mutation. Permit dùng một lần được bind trước OCR mutation.</param>
    /// <param name="Mode">
    /// Session mode (<c>mode</c>; absent/null = <see cref="SessionMode.Full"/>). Preview sessions
    /// skip every OCR step. Mode phiên (<c>mode</c>; thiếu/null = <see cref="SessionMode.Full"/>).
    /// Phiên preview bỏ qua mọi bước OCR.
    /// </param>
    private sealed record StartSpec(
        bool UseWindow,
        int Monitor,
        nint Hwnd,
        string Provider,
        string Src,
        string Dst,
        ITranslator Translator,
        int OcrFps,
        int CaptureFps,
        string? DetModel,
        string? RecModel,
        JsonObject? OcrParams,
        bool MergeLines,
        MergeThresholds Merge,
        bool CornerTicks = true,
        OverlayAppearance? Appearance = null,
        string? WallpaperPath = null,
        HookTarget? Hook = null,
        Guid? HookPermit = null,
        SessionMode Mode = SessionMode.Full,
        bool ResultGameStyle = false)
    {
        /// <summary>
        /// Builds the loop options; <see cref="StartSpec.CaptureFps"/> only cadences the capture
        /// source — the annotation loop keeps its serve-start <c>annotatorFps</c>.
        /// Tạo tùy chọn loop; <see cref="StartSpec.CaptureFps"/> chỉ nhịp capture source — vòng ghi
        /// chú giữ <c>annotatorFps</c> từ lúc serve start.
        /// </summary>
        public OcrLoopOptions ToOptions() => new(
            UseWindow, Monitor, Hwnd, OcrFps, 0, CaptureFps, MergeLines, Merge,
            new ResultCompositionOptions(ResultGameStyle));

        /// <summary>
        /// Wire name of the mode reported in the start/replace response.
        /// Tên trên wire của mode được báo trong phản hồi start/replace.
        /// </summary>
        public string ModeName => Mode == SessionMode.Preview ? "preview" : "full";
    }

    /// <summary>Per-start state: source, loop token, background task, and once-flags. Trạng thái mỗi lần start: source, token loop, task nền và cờ once.</summary>
    private sealed class Session
    {
        public Session(ICaptureSource source, AnnotationSnapshot snapshot, bool trackAnnotatedFrames)
        {
            Source = source;
            Cts = new CancellationTokenSource();
            Snapshot = snapshot;
            AnnotBuffer = trackAnnotatedFrames ? new LatestFrameBuffer() : null;
            PixelPool = trackAnnotatedFrames ? new BgraPool() : null;
        }

        public ICaptureSource Source { get; }
        public CancellationTokenSource Cts { get; }

        /// <summary>Latest box list published by the translation cycle. Dan sách box mới nhất do luồng dịch đăng.</summary>
        public AnnotationSnapshot Snapshot { get; }

        /// <summary>Cloned-frame buffer feeding the annotation loop; <see langword="null"/> when annotation is off. Buffer khung clone nuôi vòng ghi chú; <see langword="null"/> khi tắt ghi chú.</summary>
        public LatestFrameBuffer? AnnotBuffer { get; }

        /// <summary>Pool reusing the BGRA annotate buffers; <see langword="null"/> when annotation is off. Pool tái sử dụng buffer BGRA cho ghi chú; <see langword="null"/> khi tắt ghi chú.</summary>
        public IPixelPool? PixelPool { get; }

        /// <summary>
        /// Preview shared-memory writer feeding the App; <see langword="null"/> when annotation is
        /// off, creation failed, or the channel was disabled by a failed write.
        /// Writer shared memory preview cấp dữ liệu cho App; <see langword="null"/> khi tắt ghi chú,
        /// khi tạo lỗi, hoặc khi channel bị tắt do ghi lỗi.
        /// </summary>
        public PreviewChannelWriter? PreviewWriter { get; set; }

        /// <summary>Annotation loop task (null when annotation is off). Task vòng ghi chú (null khi tắt ghi chú).</summary>
        public Task? AnnotLoop { get; set; }

        /// <summary>FrameArrived handler to unsubscribe when the loop ends. Handler FrameArrived cần hủy đăng khi loop kết thúc.</summary>
        public EventHandler<FrameArrivedEventArgs>? AnnotHandler { get; set; }

        /// <summary>Terminal-failure handler removed by the single source-disposal path. Handler lỗi terminal được gỡ ở đường dispose source duy nhất.</summary>
        public EventHandler<CaptureFailedEventArgs>? FailureHandler { get; set; }

        /// <summary>
        /// The start spec this session was launched with; kept so <c>core.session.replace</c>
        /// can recreate the previous session on rollback (a NEW source, never the disposed one).
        /// Spec start mà phiên này được chạy cùng; được giữ để <c>core.session.replace</c> có
        /// thể dựng lại phiên cũ khi rollback (source MỚI, không phải instance đã dispose).
        /// </summary>
        public StartSpec? Spec { get; set; }

        public Task? Loop { get; set; }
        public volatile bool StopRequested;
        public int StateNotified;
        public int SourceDisposed;
    }
}
