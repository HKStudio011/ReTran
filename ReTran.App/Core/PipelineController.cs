using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ReTran_App.Services;
using ReTran_App.Services.Appearance;
using ReTran_App.Services.OverlayWindow;
using ReTran_App.Services.Preview;

namespace ReTran_App.Core;

/// <summary>
/// App-side orchestrator over <see cref="ICorePeer"/>: starts/stops the Core pipeline
/// (<c>core.start</c>/<c>core.stop</c>/<c>core.list_sources</c>), answers Core's cache
/// requests from the SQLite translation cache, and turns Core notifications into
/// <see cref="OverlayState"/> frames and <see cref="PipelineStateChanged"/>.
/// Bộ điều phối phía App trên <see cref="ICorePeer"/>: start/dừng pipeline của Core
/// (<c>core.start</c>/<c>core.stop</c>/<c>core.list_sources</c>), trả lời yêu cầu cache của Core
/// từ cache dịch thuật SQLite, và biến thông báo của Core thành khung <see cref="OverlayState"/>
/// cùng <see cref="PipelineStateChanged"/>. Implements <see cref="IPipelineControl"/> and
/// <see cref="IPipelineUi"/> so UI surfaces can depend on contracts instead of this concrete type.
/// Implement <see cref="IPipelineControl"/> và <see cref="IPipelineUi"/> để các bề mặt UI phụ thuộc
/// vào contract thay vì type cụ thể này.
/// </summary>
public sealed class PipelineController : IPipelineControl, IPipelineUi
{
    /// <summary>Stop reason relayed when the core process ends on its own. Lý do dừng khi tiến trình core tự kết thúc.</summary>
    public const string CoreExitedReason = IPipelineUi.CoreExitedReason;

    private readonly ICorePeer _peer;
    private readonly AppSettingsService _settings;
    private readonly TranslationCache _cache;
    private readonly HookAllowlist? _hookAllowlist;
    private readonly OverlayState _overlay;
    private readonly PreviewState? _preview;
    private readonly ILogger<PipelineController> _log;
    private readonly string _previewMapName;
    private readonly AppWallpaperStore? _wallpaperStore;
    private OverlayAppearanceSnapshot? _sessionAppearance;
    private SessionWallpaperCopy? _sessionWallpaper;
    private bool _appearanceMismatchLogged;
    private readonly object _runtimeGate = new();
    private PipelineRuntimeSnapshot _runtime = new(PipelineRuntimePhase.Stopped, false, null, null, null);
    private long _runtimeGeneration;
    private readonly SemaphoreSlim _cacheGate = new(1, 1);
    private readonly object _startupGate = new();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly object _hookGate = new();
    private HookStartState? _pendingHook;
    private HookStartState? _activeHook;
    private CancellationTokenSource? _startupCts;
    private TaskCompletionSource<Exception?>? _startupCompletion;
    private LlmStartupInfo? _llmStartup;
    private long _startupGeneration;
    private static readonly TimeSpan LlmStatusPollInterval = TimeSpan.FromMilliseconds(500);
    // Giữ handler trong bounds của read-loop: gate wait + truy cập DB tối đa 2 s (lookup và put).
    private static readonly TimeSpan CacheGateTimeout = TimeSpan.FromSeconds(2);

    /// <summary>How long to wait before retrying a preview section that Core has not created yet. Thời gian chờ trước khi thử lại vùng preview mà Core chưa tạo.</summary>
    private static readonly TimeSpan PreviewOpenRetry = TimeSpan.FromSeconds(1);

    private PreviewChannelReader? _previewReader;
    private DateTime _nextPreviewOpenUtc;
    // Guard chống phát lại: seq thông báo đã xử lý (reset mỗi phiên — Core restart từ 1), và seq
    // seqlock của vùng nhớ đã đọc (không reset — writer gieo bộ đếm từ vùng nhớ nên seq liên tục
    // giữa các thế hệ writer).
    private long _lastPreviewSeq;
    private long _lastMmfSeq;
    private bool _handlersWired;

    /// <summary>
    /// Creates a controller bound to the given peer, settings store, cache and overlay.
    /// Tạo bộ điều phối gắn với peer, kho cài đặt, cache và overlay đã cho.
    /// </summary>
    /// <param name="peer">Core connection used for every RPC. Kết nối Core dùng cho mọi RPC.</param>
    /// <param name="settings">Settings store read on every start. Kho cài đặt đọc mỗi lần start.</param>
    /// <param name="cache">Translation cache backing <c>translate.request_cache</c>/<c>translate.put</c>. Cache dịch thuật chống lưng <c>translate.request_cache</c>/<c>translate.put</c>.</param>
    /// <param name="overlay">Overlay state published from <c>frame.translated</c>. Trạng thái overlay được xuất bản từ <c>frame.translated</c>.</param>
    /// <param name="log">Logger for best-effort failures. Logger cho các lỗi best-effort.</param>
    /// <param name="preview">
    /// Optional preview state published from <c>frame.annotated</c>; <see langword="null"/>
    /// disables preview publishing (old tests keep passing). Trạng thái preview tùy chọn được
    /// xuất bản từ <c>frame.annotated</c>; <see langword="null"/> tắt xuất bản preview (test cũ
    /// không vỡ).
    /// </param>
    /// <param name="previewMapName">
    /// Shared-memory name of the preview channel Core writes; tests pass a unique name to stay
    /// isolated. Tên shared memory của channel preview mà Core ghi; test truyền tên riêng để không
    /// đụng nhau.
    /// </param>
    /// <param name="wallpaperStore">Optional App-owned immutable session-copy store; <see langword="null"/> disables wallpaper for legacy tests. Store session copy bất biến do App sở hữu; <see langword="null"/> tắt wallpaper cho test cũ.</param>
    /// <param name="hookAllowlist">Optional durable hook consent store; <see langword="null"/> denies hook starts. Kho consent hook bền vững tùy chọn; <see langword="null"/> từ chối start hook.</param>
    /// <exception cref="ArgumentNullException">Thrown when any required reference parameter is null. Ném khi tham số tham chiếu bắt buộc nào đó là null.</exception>
    public PipelineController(
        ICorePeer peer,
        AppSettingsService settings,
        TranslationCache cache,
        OverlayState overlay,
        ILogger<PipelineController> log,
        PreviewState? preview = null,
        string previewMapName = PreviewProtocol.MapName,
        AppWallpaperStore? wallpaperStore = null,
        HookAllowlist? hookAllowlist = null)
    {
        _peer = peer ?? throw new ArgumentNullException(nameof(peer));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _hookAllowlist = hookAllowlist;
        _overlay = overlay ?? throw new ArgumentNullException(nameof(overlay));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _preview = preview;
        _previewMapName = string.IsNullOrWhiteSpace(previewMapName) ? PreviewProtocol.MapName : previewMapName;
        _wallpaperStore = wallpaperStore;
    }

    /// <summary>
    /// Raised when Core pushes <c>pipeline.state</c> after the loop stops unexpectedly
    /// (sidecar died, capture error, internal error). Start/stop results do not raise it.
    /// Ném lên khi Core đẩy <c>pipeline.state</c> sau khi loop dừng đột xuất (sidecar chết, lỗi
    /// capture, lỗi nội bộ). Kết quả start/dừng bình thường không kích hoạt event này.
    /// </summary>
    /// <param name="running">Whether the pipeline is still running. Pipeline còn đang chạy hay không.</param>
    /// <param name="reason">Short stop reason code (e.g. <c>sidecar-exited</c>), or <see langword="null"/>. Mã lý do dừng ngắn (ví dụ <c>sidecar-exited</c>), hoặc <see langword="null"/>.</param>
    public event Action<bool, string?>? PipelineStateChanged;

    /// <summary>
    /// Raised whenever <see cref="IsRunning"/> or <see cref="ActiveSource"/> changes, including a
    /// user-initiated start/stop (which does not raise <see cref="PipelineStateChanged"/>) and an
    /// unexpected pipeline stop. UI shells subscribe here to keep status badges in sync.
    /// Được phát mỗi khi <see cref="IsRunning"/> hoặc <see cref="ActiveSource"/> thay đổi, kể cả
    /// start/stop do người dùng bấm (không phát <see cref="PipelineStateChanged"/>) và khi pipeline
    /// dừng đột xuất. Vỏ UI đăng ký event này để giữ badge trạng thái đồng bộ.
    /// </summary>
    public event Action? StateChanged;

    /// <summary>
    /// Raised after every shared runtime snapshot transition.
    /// Được phát sau mỗi lần chuyển ảnh chụp runtime dùng chung.
    /// </summary>
    public event Action? RuntimeChanged;

    /// <summary>
    /// Raised when the local LLM startup snapshot appears, changes, or closes.
    /// Được phát khi snapshot khởi động LLM local xuất hiện, thay đổi hoặc đóng.
    /// </summary>
    public event Action? LlmStartupChanged;

    /// <summary>
    /// Current local LLM startup popup state, or null when no popup should be shown.
    /// Trạng thái popup khởi động LLM local hiện tại, hoặc null khi không cần hiển thị.
    /// </summary>
    public LlmStartupInfo? LlmStartup
    {
        get { lock (_startupGate) return _llmStartup; }
    }

    /// <summary>
    /// Whether the full pipeline is currently running. Read by a page on its first render so
    /// navigating back to the control page shows the real badge instead of a stale "stopped".
    /// Pipeline đầy đủ có đang chạy hay không. Trang đọc ở render đầu để quay lại trang điều khiển
    /// thấy badge đúng thay vì "stopped" cũ.
    /// </summary>
    public bool IsRunning => Runtime.Phase == PipelineRuntimePhase.Running;

    /// <summary>
    /// The capture source of the current session, or <see langword="null"/> when no session is active.
    /// Nguồn capture của phiên hiện tại, hoặc <see langword="null"/> khi không có phiên đang chạy.
    /// </summary>
    public SourceSelection? ActiveSource => Runtime.ActiveSource;

    /// <inheritdoc/>
    public PipelineRuntimeSnapshot Runtime
    {
        get { lock (_runtimeGate) return _runtime; }
    }

    /// <summary>
    /// Ensures the core is running, wires the Core→App handlers once, then sends
    /// <c>core.start</c> built from the persisted settings (via <see cref="AppSettingsService.Load"/>)
    /// and the given source: OCR/capture rhythm (<c>ocrFps</c>/<c>captureFps</c>) and the
    /// configured det/rec pair — which Core verifies against the sidecar catalog before any
    /// loop starts — plus the persisted engine overrides as <c>ocr.params</c> whenever any are
    /// set (Core drops unknown keys). The persisted corner-tick choice is captured as
    /// <c>overlay.cornerTicks</c> for this session.
    /// Đảm bảo core đang chạy, gắn handler Core→App một lần, rồi gửi <c>core.start</c> dựng từ
    /// cài đặt đã lưu (qua <see cref="AppSettingsService.Load"/>) và nguồn đã cho: nhịp
    /// OCR/capture (<c>ocrFps</c>/<c>captureFps</c>) và cặp det/rec đã cấu hình — Core kiểm tra
    /// cặp này với catalog sidecar trước khi loop nào chạy — kèm các tham số engine đã lưu dưới
    /// dạng <c>ocr.params</c> khi có ghi đè (khóa lạ bị Core bỏ). Tùy chọn tick góc đã lưu được
    /// chụp vào <c>overlay.cornerTicks</c> cho phiên này.
    /// </summary>
    /// <remarks>
    /// Starting a session clears the wire-seq guard before <c>core.start</c> is sent, because Core
    /// restarts its <c>frame.annotated</c> seq at 1 for every session. The shared-memory seqlock
    /// guard is not reset: the writer seeds its counter from the section, so the MMF seq stays
    /// continuous across writer generations.
    /// Mỗi lần start phiên sẽ xoá guard seq trên wire trước khi gửi <c>core.start</c>, vì Core
    /// khởi động lại seq <c>frame.annotated</c> từ 1 cho mỗi phiên. Guard seqlock của vùng nhớ
    /// không bị reset: writer gieo bộ đếm từ vùng nhớ nên seq MMF chạy liên tục giữa các thế hệ
    /// writer. Local LLM starts send <c>llm.models.set</c>, prewarm through <c>llm.server.start</c>,
    /// and wait for a matching ready attempt before <c>core.start</c>; only one Start may be active.
    /// Lần start LLM local gửi <c>llm.models.set</c>, prewarm qua <c>llm.server.start</c> và chờ
    /// đúng attempt ready trước <c>core.start</c>; chỉ một Start được chạy tại một thởi điểm.
    /// </remarks>
    /// <param name="source">Capture source for the session. Nguồn capture cho phiên.</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>A task that completes once Core acknowledges the start. Task hoàn tất khi Core xác nhận start.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="source"/> is null. Ném khi <paramref name="source"/> là null.</exception>
    /// <exception cref="InvalidOperationException">Thrown when already running, for a concurrent Start, a failed/superseded local server attempt, or unacknowledged cleanup. Ném khi pipeline đã chạy, có Start đồng thởi, attempt server local fail/bị thay thế, hoặc cleanup không được xác nhận.</exception>
    /// <exception cref="RpcException">
    /// Propagated unchanged from Core for invalid params, unknown provider, a session already
    /// running, or a requested OCR model that is not installed (<c>ocr-model-missing</c> — see
    /// <see cref="IsOcrModelMissing"/>), so the UI can show the exact error.
    /// Được đẩy ra nguyên vẹn từ Core khi tham số sai, provider lạ, phiên đang chạy, hoặc model
    /// OCR yêu cầu chưa được cài (<c>ocr-model-missing</c> — xem <see cref="IsOcrModelMissing"/>),
    /// để UI hiển thị lỗi chính xác.
    /// </exception>
    public async Task StartAsync(SourceSelection source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_sessionGate.Wait(0, ct))
            throw new InvalidOperationException("pipeline start is already in progress");
        long operation = 0;
        try
        {
            EnsureStartAllowed();
            operation = BeginRuntimeOperation(
                PipelineRuntimePhase.Starting, Runtime.ActiveSource, source);
            await StartAcceptedAsync(source, ct, "full", waitForWarmup: false, operation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            PublishStartCanceled(operation);
            throw;
        }
        catch (Exception ex)
        {
            PublishStartFailure(operation, ex.Message);
            throw;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task StartCoreAsync(SourceSelection source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_sessionGate.Wait(0, ct))
            throw new InvalidOperationException("pipeline start is already in progress");
        long operation = 0;
        try
        {
            EnsureStartAllowed();
            operation = BeginRuntimeOperation(
                PipelineRuntimePhase.Starting, Runtime.ActiveSource, source);
            await StartAcceptedAsync(source, ct, "preview", waitForWarmup: true, operation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            PublishStartCanceled(operation);
            throw;
        }
        catch (Exception ex)
        {
            PublishStartFailure(operation, ex.Message);
            throw;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task StartAcceptedAsync(
        SourceSelection source,
        CancellationToken ct,
        string mode,
        bool waitForWarmup,
        long operation)
    {
        AppSettings settings = _settings.Load();
        bool localLlm = string.Equals(settings.Provider, "llm", StringComparison.OrdinalIgnoreCase)
            && string.Equals(settings.LlmMode, "local", StringComparison.OrdinalIgnoreCase);
        CancellationTokenSource startupCts;
        TaskCompletionSource<Exception?> completion;
        long generation;
        lock (_startupGate)
        {
            if (_startupCts is not null)
                throw new InvalidOperationException("pipeline start is already in progress");
            startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            completion = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _startupCts = startupCts;
            _startupCompletion = completion;
            generation = ++_startupGeneration;
            if (localLlm)
            {
                _llmStartup = new LlmStartupInfo(
                    0, settings.LlmActiveModel ?? string.Empty, "loading",
                    null, null, null, false, null)
                {
                    Generation = generation,
                };
            }
        }

        Exception? completionError = null;
        try
        {
            // This event is deliberately before the first await: pre-accept failures and cancellation
            // need a visible local generation even when Core never allocates an attempt.
            if (localLlm) LlmStartupChanged?.Invoke();
            await StartFlowAsync(
                source, settings, localLlm, startupCts.Token, generation, mode, waitForWarmup, operation)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            completionError = ex is OperationCanceledException ? null : ex;
            throw;
        }
        finally
        {
            lock (_startupGate)
            {
                if (generation == _startupGeneration)
                {
                    _startupCts = null;
                    _startupCompletion = null;
                }
            }
            startupCts.Dispose();
            completion.TrySetResult(completionError);
        }
    }

    /// <summary>
    /// Cancels the active start and completes only after its server/session rollback has finished.
    /// Hủy lượt start đang chạy và chỉ hoàn tất sau khi rollback server/session đã xong.
    /// </summary>
    /// <param name="ct">Token used to cancel waiting for cleanup, not the cleanup itself. Token hủy việc chờ cleanup, không hủy chính cleanup.</param>
    /// <returns>A task that completes after rollback, or immediately when no start is active. Task hoàn tất sau rollback, hoặc ngay khi không có start đang chạy.</returns>
    public Task CancelLlmStartupAsync(CancellationToken ct)
    {
        long? generation;
        lock (_startupGate) generation = _startupCts is null ? null : _startupGeneration;
        return generation is long current
            ? CancelLlmStartupAsync(current, ct)
            : Task.CompletedTask;
    }

    /// <summary>
    /// Cancels only the specified local startup generation; a stale popup cannot cancel a newer Start.
    /// Chỉ hủy generation khởi động local được chỉ định; popup cũ không thể hủy Start mới hơn.
    /// </summary>
    /// <param name="generation">Generation captured from <see cref="LlmStartupInfo.Generation"/>. Generation đọc từ <see cref="LlmStartupInfo.Generation"/>.</param>
    /// <param name="ct">Token used to cancel waiting for cleanup, not the cleanup itself. Token hủy việc chờ cleanup, không hủy chính cleanup.</param>
    /// <returns>A task that completes after acknowledged rollback, or immediately for a stale generation. Task hoàn tất sau rollback được xác nhận, hoặc ngay nếu generation đã cũ.</returns>
    public async Task CancelLlmStartupAsync(long generation, CancellationToken ct)
    {
        Task<Exception?>? completion;
        bool changed = false;
        lock (_startupGate)
        {
            if (_startupCts is null || generation != _startupGeneration) return;
            _startupCts.Cancel();
            completion = _startupCompletion?.Task;
            if (_llmStartup is not null && _llmStartup.Phase != "error")
            {
                _llmStartup = _llmStartup with { Phase = "cancelling" };
                changed = true;
            }
        }
        if (changed) LlmStartupChanged?.Invoke();
        if (completion is not null)
        {
            Exception? error = await completion.WaitAsync(ct).ConfigureAwait(false);
            if (error is not null) throw error;
        }
    }

    /// <summary>
    /// Inspects a game identity without granting consent, issuing a permit, starting capture, or creating hook state.
    /// Inspect danh tính game mà không grant consent, cấp permit, start capture hoặc tạo state hook.
    /// </summary>
    /// <param name="source">Selected hook source with a target HWND. Nguồn hook đã chọn có HWND đích.</param>
    /// <param name="ct">Token used to cancel inspection. Token hủy inspect.</param>
    /// <returns>The validated current process and executable identity. Danh tính process và executable hiện tại đã validate.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="source"/> is null. Ném khi <paramref name="source"/> là null.</exception>
    /// <exception cref="RpcException">Thrown when inspection fails or returns an invalid identity. Ném khi inspect lỗi hoặc trả danh tính không hợp lệ.</exception>
    public async Task<HookIdentityInfo> InspectHookAsync(SourceSelection source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        HookInspection inspected = await InspectHookIdentityAsync(source, ct).ConfigureAwait(false);
        return new HookIdentityInfo(
            inspected.ProcessId, inspected.HwndHex, inspected.ExecutablePath,
            inspected.Sha256, inspected.DisplayName);
    }

    /// <summary>
    /// Revokes the permit and cancels or stops only the hook session matching the normalized executable path.
    /// Thu hồi permit và hủy hoặc dừng chỉ session hook khớp path executable đã chuẩn hóa.
    /// </summary>
    /// <param name="executablePath">Executable path whose consent was durably revoked. Path executable có consent vừa bị thu hồi bền vững.</param>
    /// <param name="ct">Token used to cancel waiting for cleanup, not permit revocation. Token hủy việc chờ cleanup, không hủy thu hồi permit.</param>
    /// <returns>A task that completes after matching-session cleanup. Task hoàn tất sau cleanup của session khớp.</returns>
    /// <exception cref="InvalidOperationException">Thrown when permit revocation or matching-session cleanup fails. Ném khi thu hồi permit hoặc cleanup session khớp thất bại.</exception>
    public async Task RevokeHookAsync(string executablePath, CancellationToken ct)
    {
        string pathKey = Path.GetFullPath(executablePath).ToUpperInvariant();
        HookStartState? pending;
        HookStartState? active;
        Guid permit;
        CancellationTokenSource? operationCancellation;
        lock (_hookGate)
        {
            pending = _pendingHook is { } p && p.PathKey == pathKey ? p : null;
            active = _activeHook is { } a && a.PathKey == pathKey ? a : null;
            HookStartState? matching = pending ?? active;
            if (matching is null) return;
            matching.Revoked = true;
            permit = matching.Permit;
            operationCancellation = matching.OperationCancellation;
        }

        var errors = new List<Exception>();
        if (permit != Guid.Empty)
        {
            try
            {
                await _peer.CallAsync("hook.revoke",
                    new JsonObject { ["permit"] = permit.ToString() }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }

        try
        {
            if (pending is not null)
            {
                if (operationCancellation is not null) CancelHookOperation(operationCancellation);
                else await CancelLlmStartupAsync(pending.Generation, ct).ConfigureAwait(false);
            }
            else if (active is not null)
                await StopActiveHookAsync(active, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            errors.Add(ex);
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                $"Hook cleanup failed ({string.Join("; ", errors.Select(ex => ex.Message))}).",
                new AggregateException(errors));
        }
    }

    private static void CancelHookOperation(CancellationTokenSource cancellation)
    {
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) { /* The replacement already finished and disposed its operation. */ }
    }

    private async Task StopActiveHookAsync(HookStartState expected, CancellationToken ct)
    {
        await _sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_hookGate)
            {
                if (!ReferenceEquals(_activeHook, expected)) return;
            }
            // Start/replacement uses this same gate through Core acknowledgement, so no replacement
            // can commit between this identity check and the matching core.stop.
            await StopCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task StartFlowAsync(
        SourceSelection source,
        AppSettings settings,
        bool localLlm,
        CancellationToken ct,
        long generation,
        string mode,
        bool waitForWarmup,
        long operation)
    {
        bool llmStopNeeded = false;
        bool coreStartSent = false;
        bool warmupRequested = false;
        Guid hookPermit = Guid.Empty;
        HookStartState? hookState = null;
        long attempt = 0;
        string model = settings.LlmActiveModel ?? string.Empty;
        AppSettings appearanceSettings = AppearanceRules.SanitizeAppearance(settings);
        OverlayAppearanceSnapshot sessionAppearance = OverlayAppearanceSnapshot.FromSettings(appearanceSettings);
        SessionWallpaperCopy? preparedWallpaper = null;
        try
        {
            await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
            EnsureHandlersWired();

            (source, hookState) = await PrepareHookSourceAsync(source, ct, generation).ConfigureAwait(false);
            preparedWallpaper = await PrepareWallpaperAsync(settings, sessionAppearance, ct).ConfigureAwait(false);
            var @params = BuildStartParams(source, settings, sessionAppearance, preparedWallpaper, mode);
            _lastPreviewSeq = 0;

            if (localLlm)
            {
                try
                {
                    await _peer.CallAsync("llm.models.set",
                        new JsonObject { ["name"] = settings.LlmActiveModel }, ct).ConfigureAwait(false);
                }
                catch (RpcException ex) when (ex.Message.StartsWith("model is not installed:", StringComparison.Ordinal))
                {
                    throw new RpcException(-32603, $"llm-model-missing: {settings.LlmActiveModel}");
                }

                llmStopNeeded = true;
                JsonNode? acceptedNode = await _peer.CallAsync("llm.server.start",
                    new JsonObject { ["name"] = settings.LlmActiveModel }, ct).ConfigureAwait(false);
                if (acceptedNode is not JsonObject accepted
                    || accepted["accepted"] is not JsonValue acceptedValue
                    || !acceptedValue.TryGetValue(out bool isAccepted) || !isAccepted)
                {
                    throw new InvalidOperationException("llm-server start was not accepted.");
                }
                attempt = ReadLong(accepted, "attempt");
                if (attempt <= 0) throw new InvalidOperationException("llm-server start returned an invalid attempt.");
                model = ReadNullableString(accepted, "model") ?? model;
                PublishLlmStartup(generation, new LlmStartupInfo(
                    attempt, model, "loading", null, null, null, false, null)
                {
                    Generation = generation,
                });

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    JsonNode? statusNode = await _peer.CallAsync("llm.server.status", null, ct).ConfigureAwait(false);
                    LlmServerStatusInfo status = ParseLlmServerStatus(statusNode);
                    if (status.Attempt != attempt)
                    {
                        throw new InvalidOperationException(
                            $"llm-server startup attempt {attempt} was superseded by attempt {status.Attempt}.");
                    }
                    PublishLlmStartup(generation, new LlmStartupInfo(
                        attempt, model, status.Phase, status.BytesLoaded, status.BytesTotal,
                        status.BytesPerSec, status.ProgressAvailable, status.Error)
                    {
                        Generation = generation,
                    });
                    if (status.State == "ready") break;
                    if (status.State == "error")
                        throw new InvalidOperationException(status.Error ?? "llm-server startup failed.");
                    if (status.State == "stopped")
                        throw new InvalidOperationException("llm-server startup stopped before becoming ready.");
                    await Task.Delay(LlmStatusPollInterval, ct).ConfigureAwait(false);
                }
            }

            if (hookState is not null)
            {
                await RequireHookAllowedAsync(hookState.ExecutablePath, hookState.Sha256, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                // Once sent, wait for the permit even after cancellation so rollback can revoke it.
                hookPermit = await AuthorizeHookAsync(source, CancellationToken.None).ConfigureAwait(false);
                lock (_hookGate) hookState.Permit = hookPermit;
                @params["source"] = new JsonObject
                {
                    ["kind"] = "hook",
                    ["processId"] = source.ProcessId,
                    ["hwnd"] = source.HwndHex,
                    ["permit"] = hookPermit.ToString(),
                };
            }

            if (waitForWarmup)
            {
                // Core owns the warmup CTS; core.stop is the only App-visible cancellation path.
                warmupRequested = true;
                await StartOcrWarmupAsync(settings, ct).ConfigureAwait(false);
                EnsureRuntimeGeneration(operation);
            }

            // Once sent, wait for the sequential RPC even after cancellation; core.stop must run
            // afterwards so a session that just opened cannot survive the cancelled Start.
            ct.ThrowIfCancellationRequested();
            EnsureRuntimeGeneration(operation);
            coreStartSent = true;
            await _peer.CallAsync("core.start", @params, CancellationToken.None).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            EnsureRuntimeGeneration(operation);
            PipelineRuntimePhase successPhase = waitForWarmup
                ? PipelineRuntimePhase.Ready
                : PipelineRuntimePhase.Running;
            if (hookState is not null)
            {
                lock (_hookGate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (hookState.Revoked) throw new OperationCanceledException(ct);
                    _activeHook = hookState;
                    if (ReferenceEquals(_pendingHook, hookState)) _pendingHook = null;
                    preparedWallpaper?.CompleteStart();
                    _sessionWallpaper = preparedWallpaper;
                    _sessionAppearance = sessionAppearance;
                    _appearanceMismatchLogged = false;
                    preparedWallpaper = null;
                }
                if (!TryPublishRuntime(operation, successPhase, source, source, null))
                    throw new InvalidOperationException("pipeline runtime state changed during the current operation.");
                if (localLlm) PublishLlmStartup(generation, null);
            }
            else
            {
                if (!TryPublishRuntime(operation, successPhase, source, source, null))
                    throw new InvalidOperationException("pipeline runtime state changed during the current operation.");
                if (localLlm) PublishLlmStartup(generation, null);
                // Commit last: any earlier Start failure leaves retention untouched and disposes the
                // unowned copy. Commit cuối: mọi lỗi Start trước đó giữ nguyên retention và dọn copy unowned.
                preparedWallpaper?.CompleteStart();
                _sessionWallpaper = preparedWallpaper;
                _sessionAppearance = sessionAppearance;
                _appearanceMismatchLogged = false;
                // The immutable session now owns the copy lease. Phiên bất biến giờ sở hữu copy lease.
                preparedWallpaper = null;
            }
        }
        catch (OperationCanceledException)
        {
            InvalidOperationException? cleanupError = await RollbackStartAsync(
                coreStartSent || warmupRequested, llmStopNeeded, hookPermit, hookState).ConfigureAwait(false);
            if (cleanupError is not null)
            {
                if (localLlm) PublishLlmStartupError(generation, attempt, model, cleanupError.Message);
                throw cleanupError;
            }
            if (localLlm) PublishLlmStartup(generation, null);
            throw;
        }
        catch (Exception ex) when (IsPipelineAlreadyRunning(ex))
        {
            // The other Core session and its LLM host stay untouched; only this attempt's permit is ours.
            string? revokeFailure = await RevokeHookPermitAsync(hookPermit).ConfigureAwait(false);
            ClearHookState(hookState);
            if (revokeFailure is not null)
            {
                var combined = new InvalidOperationException(
                    $"{ex.Message} {revokeFailure}", new AggregateException(ex,
                        new InvalidOperationException(revokeFailure)));
                if (localLlm) PublishLlmStartupError(generation, attempt, model, combined.Message);
                throw combined;
            }
            if (localLlm) PublishLlmStartupError(generation, attempt, model, ex.Message);
            throw;
        }
        catch (Exception ex)
        {
            InvalidOperationException? cleanupError = await RollbackStartAsync(
                coreStartSent || warmupRequested, llmStopNeeded, hookPermit, hookState).ConfigureAwait(false);
            if (cleanupError is not null)
            {
                var combined = new InvalidOperationException(
                    $"{ex.Message} {cleanupError.Message}", new AggregateException(ex, cleanupError));
                if (localLlm) PublishLlmStartupError(generation, attempt, model, combined.Message);
                throw combined;
            }
            if (localLlm) PublishLlmStartupError(generation, attempt, model, ex.Message);
            throw;
        }
        finally
        {
            // Only an untransferred copy is cleaned here; committed copies are released by Stop/exit.
            // Chỉ copy chưa chuyển ownership được dọn ở đây; copy đã commit do Stop/exit giải phóng.
            preparedWallpaper?.Dispose();
        }
    }

    private async Task<InvalidOperationException?> RollbackStartAsync(
        bool stopCoreNeeded, bool llmStopNeeded, Guid hookPermit, HookStartState? hookState)
    {
        var failures = new List<string>();
        if (stopCoreNeeded)
        {
            try { await _peer.CallAsync("core.stop", null, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex)
            {
                failures.Add($"core.stop: {ex.Message}");
                _log.LogWarning(ex, "core.stop rollback after Start failure was not acknowledged.");
            }
        }
        if (await RevokeHookPermitAsync(hookPermit).ConfigureAwait(false) is string revokeFailure)
            failures.Add(revokeFailure);
        if (llmStopNeeded)
        {
            try { await _peer.CallAsync("llm.server.stop", null, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex)
            {
                failures.Add($"llm.server.stop: {ex.Message}");
                _log.LogWarning(ex, "llm.server.stop rollback after Start failure was not acknowledged.");
            }
        }
        if (failures.Count > 0)
        {
            return new InvalidOperationException(
                $"Cleanup was not acknowledged ({string.Join(", ", failures)}). " +
                "Pipeline state was preserved; retry Stop or cancel.");
        }

        ClearHookState(hookState);
        ClearOverlayFrames();
        return null;
    }

    private async Task<string?> RevokeHookPermitAsync(Guid permit)
    {
        if (permit == Guid.Empty) return null;
        try
        {
            await _peer.CallAsync("hook.revoke",
                new JsonObject { ["permit"] = permit.ToString() }, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "hook.revoke rollback after Start failure was not acknowledged.");
            return $"hook.revoke: {ex.Message}";
        }
    }

    private void ClearHookState(HookStartState? state)
    {
        if (state is null) return;
        lock (_hookGate)
        {
            if (ReferenceEquals(_pendingHook, state)) _pendingHook = null;
            if (ReferenceEquals(_activeHook, state)) _activeHook = null;
        }
    }

    private async Task<HookInspection> InspectHookIdentityAsync(
        SourceSelection source, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(source.HwndHex))
            throw HookConsentDenied("a target HWND is required.");
        nint requestedHwnd = ParseHookHwnd(source.HwndHex);
        if (requestedHwnd == 0) throw HookConsentDenied("the target HWND must be nonzero.");
        JsonNode? result = await _peer.CallAsync("hook.inspect",
            new JsonObject { ["hwnd"] = source.HwndHex }, ct).ConfigureAwait(false);
        if (result is not JsonObject identity)
            throw HookConsentDenied("hook.inspect returned a malformed identity.");

        int processId = ReadInt(identity, "processId");
        string hwnd = ReadString(identity, "hwnd");
        string path = ReadString(identity, "path");
        string sha256 = ReadString(identity, "sha256");
        string displayName = ReadString(identity, "displayName");
        if (processId <= 0 || string.IsNullOrWhiteSpace(hwnd))
            throw HookConsentDenied("hook.inspect returned an invalid PID/HWND.");
        nint inspectedHwnd = ParseHookHwnd(hwnd);
        if (inspectedHwnd == 0 || inspectedHwnd != requestedHwnd)
            throw HookConsentDenied("hook.inspect returned a zero or mismatched HWND.");
        if (sha256 is not { Length: 64 }
            || sha256.Any(c => c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))))
        {
            throw HookConsentDenied("hook.inspect returned an invalid executable hash.");
        }

        string fullPath;
        try
        {
            if (!Path.IsPathFullyQualified(path))
                throw HookConsentDenied("hook.inspect returned a relative executable path.");
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw HookConsentDenied($"hook.inspect returned an invalid executable path: {ex.Message}");
        }
        if (string.IsNullOrWhiteSpace(displayName))
            throw HookConsentDenied("hook.inspect returned an empty display name.");
        return new HookInspection(processId, hwnd, fullPath, sha256, displayName);
    }

    private async Task RequireHookAllowedAsync(
        string executablePath, string sha256, CancellationToken ct)
    {
        if (_hookAllowlist is null
            || !await _hookAllowlist.IsAllowedAsync(executablePath, sha256, ct).ConfigureAwait(false))
        {
            throw HookConsentDenied("the current executable path/hash is not in the enabled allowlist.");
        }
    }

    private async Task EnsureHookStillAllowedAsync(HookStartState state, CancellationToken ct)
    {
        EnsureHookNotRevoked(state, ct);
        await RequireHookAllowedAsync(state.ExecutablePath, state.Sha256, ct).ConfigureAwait(false);
        EnsureHookNotRevoked(state, ct);
    }

    private void EnsureHookNotRevoked(HookStartState state, CancellationToken ct)
    {
        lock (_hookGate)
        {
            if (state.Revoked) throw new OperationCanceledException(ct);
        }
    }

    private static Guid ReadHookPermit(JsonNode? authorized)
    {
        if (authorized is JsonObject obj
            && obj["permit"] is JsonValue value
            && value.GetValueKind() == JsonValueKind.String
            && value.TryGetValue(out string? text)
            && Guid.TryParse(text, out Guid permit)
            && permit != Guid.Empty)
        {
            return permit;
        }
        throw HookConsentDenied("hook.authorize returned a missing or malformed permit.");
    }

    private static nint ParseHookHwnd(string text)
    {
        string value = text.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(value.AsSpan(2), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out long hex))
        {
            return (nint)hex;
        }
        if (!value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(value, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out long decimalValue))
        {
            return (nint)decimalValue;
        }
        throw HookConsentDenied($"invalid HWND value '{text}'. Expected 0xHEX or decimal.");
    }

    private static RpcException HookConsentDenied(string message) =>
        new(-32603, $"capture-error:consent-denied: {message}");

    private sealed record HookInspection(
        int ProcessId, string HwndHex, string ExecutablePath, string Sha256, string DisplayName);

    private sealed class HookStartState(string executablePath, string sha256, long generation)
    {
        public string ExecutablePath { get; } = executablePath;
        public string Sha256 { get; } = sha256;
        public string PathKey { get; } = Path.GetFullPath(executablePath).ToUpperInvariant();
        public long Generation { get; } = generation;
        public Guid Permit { get; set; }
        public bool Revoked { get; set; }
        public CancellationTokenSource? OperationCancellation { get; set; }
    }

    private void PublishLlmStartupError(long generation, long attempt, string model, string error)
    {
        LlmStartupInfo? current;
        lock (_startupGate) current = _llmStartup;
        PublishLlmStartup(generation, (current ?? new LlmStartupInfo(
            attempt, model, "error", null, null, null, false, null)) with
        {
            Generation = generation,
            Phase = "error",
            Error = error,
        });
    }

    private static bool IsPipelineAlreadyRunning(Exception ex) =>
        ex is RpcException && ex.Message.StartsWith("pipeline already running", StringComparison.Ordinal);

    private static bool IsWallpaperPreparationFailure(Exception ex) =>
        ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException
            or InvalidOperationException or System.Runtime.InteropServices.ExternalException;

    private void PublishLlmStartup(long generation, LlmStartupInfo? info)
    {
        lock (_startupGate)
        {
            if (generation != _startupGeneration) return;
            _llmStartup = info;
        }
        LlmStartupChanged?.Invoke();
    }

    /// <summary>
    /// Sends <c>core.stop</c> to end the current session; Core treats it as idempotent (Core sends
    /// no <c>pipeline.state</c> for a normal stop). Also clears the overlay feed, since a session
    /// that ended must not keep serving its text to a subscriber that connects later.
    /// Gửi <c>core.stop</c> để kết thúc phiên hiện tại; Core coi lệnh này là idempotent (Core
    /// không gửi <c>pipeline.state</c> khi dừng bình thường). Đồng thời xóa feed overlay, vì một
    /// phiên đã dừng không được tiếp tục phục vụ chữ của nó cho subscriber kết nối sau.
    /// </summary>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>A task that completes once Core acknowledges the stop. Task hoàn tất khi Core xác nhận dừng.</returns>
    /// <exception cref="InvalidOperationException">Thrown when stop is not acknowledged; running/source state is preserved and Stop must be retried. Ném khi stop không được xác nhận; trạng thái running/source được giữ và phải thử Stop lại.</exception>
    public async Task StopAsync(CancellationToken ct)
    {
        if (!_sessionGate.Wait(0, ct))
            throw new InvalidOperationException("pipeline stop is already in progress");
        try
        {
            await StopCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken ct)
    {
        PipelineRuntimeSnapshot previous = Runtime;
        long operation = BeginRuntimeOperation(
            PipelineRuntimePhase.Stopping, previous.ActiveSource, previous.PendingSource, previous.Error);
        try
        {
            await _peer.CallAsync("core.stop", null, ct).ConfigureAwait(false);
            EnsureRuntimeGeneration(operation);
            ClearOverlayFrames();
            if (!TryPublishRuntime(operation, PipelineRuntimePhase.Stopped, null, previous.PendingSource, null))
                throw new InvalidOperationException("pipeline runtime state changed during the current operation.");
        }
        catch (Exception ex)
        {
            TryPublishRuntime(operation, previous.Phase, previous.ActiveSource, previous.PendingSource, previous.Error);
            if (ex is InvalidOperationException) throw;
            throw new InvalidOperationException(
                "core.stop was not acknowledged; the pipeline state was preserved. Retry Stop.", ex);
        }
    }

    /// <inheritdoc/>
    public Task RunAsync(CancellationToken ct) => ReplaceSessionPhaseAsync(
        PipelineRuntimePhase.Running, "full", ct);

    /// <inheritdoc/>
    public Task PauseAsync(CancellationToken ct) => ReplaceSessionPhaseAsync(
        PipelineRuntimePhase.Paused, "preview", ct);

    /// <inheritdoc/>
    public async Task RestartAsync(CancellationToken ct)
    {
        if (!_sessionGate.Wait(0, ct))
            throw new InvalidOperationException("pipeline restart is already in progress");

        PipelineRuntimeSnapshot current = Runtime;
        SourceSelection? fallbackSource = null;
        try
        {
            current = Runtime;
            if (current.ActiveSource is { } source && HasSessionPhase(current.Phase))
            {
                string mode = current.Phase == PipelineRuntimePhase.Running ? "full" : "preview";
                await ReplaceSessionCoreAsync(source, mode, current.Phase, current, ct).ConfigureAwait(false);
                return;
            }

            AppSettings settings = _settings.Load();
            fallbackSource = current.PendingSource ?? new SourceSelection(
                settings.SourceUseWindow, settings.SourceMonitor,
                settings.SourceUseWindow ? settings.SourceHwnd : null);
        }
        finally
        {
            _sessionGate.Release();
        }

        await StartCoreAsync(fallbackSource!, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task ReplaceSourceAsync(SourceSelection source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!_sessionGate.Wait(0, ct))
            throw new InvalidOperationException("pipeline replacement is already in progress");
        try
        {
            PipelineRuntimeSnapshot current = Runtime;
            RequireSession(current);
            string mode = current.Phase == PipelineRuntimePhase.Running ? "full" : "preview";
            await ReplaceSessionCoreAsync(source, mode, current.Phase, current, ct).ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task ReplaceSessionPhaseAsync(
        PipelineRuntimePhase targetPhase, string mode, CancellationToken ct)
    {
        if (!_sessionGate.Wait(0, ct))
            throw new InvalidOperationException("pipeline replacement is already in progress");
        try
        {
            PipelineRuntimeSnapshot current = Runtime;
            RequireSession(current);
            if (current.Phase == targetPhase) return;
            await ReplaceSessionCoreAsync(current.ActiveSource!, mode, targetPhase, current, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private static bool HasSessionPhase(PipelineRuntimePhase phase) =>
        phase is PipelineRuntimePhase.Ready or PipelineRuntimePhase.Running or PipelineRuntimePhase.Paused;

    private static void RequireSession(PipelineRuntimeSnapshot snapshot)
    {
        if (snapshot.ActiveSource is null || !HasSessionPhase(snapshot.Phase))
            throw new InvalidOperationException("no pipeline session to replace");
    }

    private async Task ReplaceSessionCoreAsync(
        SourceSelection source,
        string mode,
        PipelineRuntimePhase successPhase,
        PipelineRuntimeSnapshot previous,
        CancellationToken ct)
    {
        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        long operation = BeginRuntimeOperation(
            previous.Phase, previous.ActiveSource, source, previous.Error);
        SessionWallpaperCopy? preparedWallpaper = null;
        Guid hookPermit = Guid.Empty;
        HookStartState? hookState = null;
        bool replaceSent = false;
        try
        {
            AppSettings settings = _settings.Load();
            (source, hookState) = await PrepareHookSourceAsync(
                source, operationCts.Token, Interlocked.Increment(ref _startupGeneration)).ConfigureAwait(false);
            if (hookState is not null)
            {
                lock (_hookGate)
                {
                    if (hookState.Revoked) throw new OperationCanceledException(operationCts.Token);
                    hookState.OperationCancellation = operationCts;
                }
            }

            OverlayAppearanceSnapshot sessionAppearance = OverlayAppearanceSnapshot.FromSettings(
                AppearanceRules.SanitizeAppearance(settings));
            preparedWallpaper = await PrepareWallpaperAsync(
                settings, sessionAppearance, operationCts.Token).ConfigureAwait(false);
            JsonObject @params = BuildStartParams(source, settings, sessionAppearance, preparedWallpaper, mode);
            if (hookState is not null)
            {
                await EnsureHookStillAllowedAsync(hookState, operationCts.Token).ConfigureAwait(false);
                hookPermit = await AuthorizeHookAsync(source, operationCts.Token).ConfigureAwait(false);
                lock (_hookGate)
                {
                    if (hookState.Revoked) throw new OperationCanceledException(operationCts.Token);
                    hookState.Permit = hookPermit;
                }
                @params["source"] = new JsonObject
                {
                    ["kind"] = "hook",
                    ["processId"] = source.ProcessId,
                    ["hwnd"] = source.HwndHex,
                    ["permit"] = hookPermit.ToString(),
                };
                await EnsureHookStillAllowedAsync(hookState, operationCts.Token).ConfigureAwait(false);
            }

            _lastPreviewSeq = 0;
            EnsureRuntimeGeneration(operation);
            replaceSent = true;
            await _peer.CallAsync("core.session.replace", @params, operationCts.Token).ConfigureAwait(false);
            EnsureRuntimeGeneration(operation);
            lock (_hookGate)
            {
                if (hookState is not null)
                {
                    if (hookState.Revoked) throw new OperationCanceledException(operationCts.Token);
                    hookState.OperationCancellation = null;
                    _activeHook = hookState;
                    if (ReferenceEquals(_pendingHook, hookState)) _pendingHook = null;
                }
                else
                {
                    _activeHook = null;
                }
            }
            preparedWallpaper?.CompleteStart();
            SessionWallpaperCopy? oldWallpaper = _sessionWallpaper;
            _sessionWallpaper = preparedWallpaper;
            oldWallpaper?.Dispose();
            _sessionAppearance = sessionAppearance;
            _appearanceMismatchLogged = false;
            preparedWallpaper = null;
            if (!TryPublishRuntime(operation, successPhase, source, source, null))
                throw new InvalidOperationException("pipeline runtime state changed during the current operation.");
            _overlay.Clear();
        }
        catch (Exception ex)
        {
            bool unrestorable = ex is RpcException rpc &&
                IsSessionReplaceRollbackRefused(rpc);
            bool outcomeUnknown = replaceSent && ex is not RpcException;
            string? revokeFailure = await RevokeHookPermitAsync(hookPermit).ConfigureAwait(false);
            ClearHookState(hookState);
            preparedWallpaper?.Dispose();
            if (unrestorable || outcomeUnknown || revokeFailure is not null)
            {
                string? stopFailure = null;
                if (outcomeUnknown)
                {
                    try { await _peer.CallAsync("core.stop", null, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception stopEx)
                    {
                        stopFailure = stopEx.Message;
                        _log.LogWarning(stopEx, "core.stop cleanup after uncertain session replacement failed.");
                    }
                }
                string error = ex.Message;
                if (revokeFailure is not null) error += $" {revokeFailure}";
                if (stopFailure is not null) error += $" core.stop: {stopFailure}";
                bool published = TryPublishRuntime(
                    operation, PipelineRuntimePhase.Error, null, source, error);
                ClearOverlayFrames();
                if (!published || (unrestorable && revokeFailure is null)) throw;
                throw new InvalidOperationException(error, ex);
            }
            else
            {
                TryPublishRuntime(operation, previous.Phase, previous.ActiveSource, previous.PendingSource, previous.Error);
            }
            throw;
        }
    }

    private async Task<(SourceSelection Source, HookStartState? HookState)> PrepareHookSourceAsync(
        SourceSelection source,
        CancellationToken ct,
        long generation)
    {
        if (!source.UseHook) return (source, null);
        HookInspection inspected = await InspectHookIdentityAsync(source, ct).ConfigureAwait(false);
        await RequireHookAllowedAsync(inspected.ExecutablePath, inspected.Sha256, ct).ConfigureAwait(false);
        source = source with
        {
            UseWindow = true,
            HwndHex = inspected.HwndHex,
            ProcessId = inspected.ProcessId,
        };
        HookStartState state = new(inspected.ExecutablePath, inspected.Sha256, generation);
        lock (_hookGate) _pendingHook = state;
        return (source, state);
    }

    private async Task<SessionWallpaperCopy?> PrepareWallpaperAsync(
        AppSettings settings, OverlayAppearanceSnapshot appearance, CancellationToken ct)
    {
        if (_wallpaperStore is null || settings.WallpaperAssetId is not string assetId)
            return null;
        try
        {
            return await _wallpaperStore.PrepareSessionCopyAsync(
                assetId, appearance.Blur, appearance.Revision, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsWallpaperPreparationFailure(ex))
        {
            _log.LogWarning(ex,
                "Wallpaper preparation failed for appearance revision {Revision}; capture continues without wallpaper.",
                appearance.Revision);
            return null;
        }
    }

    private JsonObject BuildStartParams(
        SourceSelection source,
        AppSettings settings,
        OverlayAppearanceSnapshot sessionAppearance,
        SessionWallpaperCopy? preparedWallpaper,
        string mode)
    {
        var ocr = new JsonObject { ["det"] = settings.OcrDet, ["rec"] = settings.OcrRec };
        ocr["mergeLines"] = settings.OcrMergeLines;
        ocr["mergeGapRatio"] = settings.OcrMergeGap;
        ocr["mergeHeightRatio"] = settings.OcrMergeHeight;
        ocr["mergeOverlapRatio"] = settings.OcrMergeOverlap;
        JsonObject? ocrParams = BuildOcrParams(settings.OcrEngine ?? new Dictionary<string, JsonNode?>());
        if (ocrParams is not null) ocr["params"] = ocrParams;

        var translate = new JsonObject
        {
            ["provider"] = settings.Provider,
            ["src"] = settings.Src,
            ["dst"] = settings.Dst,
        };
        if (string.Equals(settings.Provider, "llm", StringComparison.OrdinalIgnoreCase))
        {
            var llm = new JsonObject { ["mode"] = settings.LlmMode };
            if (string.Equals(settings.LlmMode, "api", StringComparison.OrdinalIgnoreCase))
            {
                llm["baseUrl"] = settings.LlmBaseUrl;
                llm["apiKey"] = settings.LlmApiKey;
                llm["model"] = settings.LlmApiModel;
            }
            else
            {
                llm["model"] = settings.LlmActiveModel;
            }
            if (!string.IsNullOrWhiteSpace(settings.LlmSystemPrompt)) llm["systemPrompt"] = settings.LlmSystemPrompt;
            if (!string.IsNullOrWhiteSpace(settings.LlmUserPrompt)) llm["userPrompt"] = settings.LlmUserPrompt;
            translate["llm"] = llm;
        }

        var appearance = new JsonObject
        {
            ["revision"] = sessionAppearance.Revision,
            ["glass"] = sessionAppearance.Glass,
            ["strength"] = sessionAppearance.Strength,
            ["fit"] = sessionAppearance.Fit,
            ["opacity"] = sessionAppearance.Opacity,
            ["blur"] = sessionAppearance.Blur,
            ["fade"] = sessionAppearance.Fade,
            ["wallpaperPath"] = preparedWallpaper?.Path,
        };
        return new JsonObject
        {
            ["mode"] = mode,
            ["source"] = source.UseWindow
                ? new JsonObject { ["kind"] = "window", ["hwnd"] = source.HwndHex ?? string.Empty }
                : new JsonObject { ["kind"] = "screen", ["monitor"] = source.Monitor },
            ["translate"] = translate,
            ["ocr"] = ocr,
            ["overlay"] = new JsonObject
            {
                ["cornerTicks"] = settings.OverlayCornerTicks,
                ["appearance"] = appearance,
            },
            ["result"] = new JsonObject
            {
                ["gameStyle"] = settings.ResultGameStyle,
            },
            ["ocrFps"] = settings.OcrFps,
            ["captureFps"] = settings.CaptureFps,
        };
    }

    private async Task<Guid> AuthorizeHookAsync(SourceSelection source, CancellationToken ct)
    {
        JsonNode? authorized = await _peer.CallAsync("hook.authorize", new JsonObject
        {
            ["processId"] = source.ProcessId,
            ["hwnd"] = source.HwndHex,
        }, ct).ConfigureAwait(false);
        return ReadHookPermit(authorized);
    }

    private async Task StartOcrWarmupAsync(AppSettings settings, CancellationToken ct)
    {
        JsonNode? acceptedNode = await _peer.CallAsync("core.warmup.start", new JsonObject
        {
            ["det"] = settings.OcrDet,
            ["rec"] = settings.OcrRec,
        }, ct).ConfigureAwait(false);
        if (acceptedNode is not JsonObject accepted
            || accepted["accepted"] is not JsonValue acceptedValue
            || !acceptedValue.TryGetValue(out bool isAccepted)
            || !isAccepted)
            throw new InvalidOperationException("OCR warmup was not accepted; retry Start.");

        long attempt = ReadLong(accepted, "attempt");
        if (attempt <= 0) throw new InvalidOperationException("OCR warmup returned an invalid attempt.");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            JsonNode? statusNode = await _peer.CallAsync("core.warmup.status", null, ct).ConfigureAwait(false);
            if (statusNode is not JsonObject status)
                throw new InvalidOperationException("OCR warmup status was malformed.");
            long statusAttempt = ReadLong(status, "attempt");
            if (statusAttempt != attempt)
                throw new InvalidOperationException(
                    $"OCR warmup attempt {attempt} was superseded by attempt {statusAttempt}.");
            string state = ReadNullableString(status, "state") ?? "idle";
            if (state == "ready") return;
            if (state == "error")
                throw new InvalidOperationException(ReadNullableString(status, "error") ?? "OCR warmup failed.");
            if (state == "idle")
                throw new InvalidOperationException("OCR warmup stopped before becoming ready; retry Start.");
            if (state != "loading")
                throw new InvalidOperationException($"OCR warmup returned unknown state '{state}'.");
            await Task.Delay(LlmStatusPollInterval, ct).ConfigureAwait(false);
        }
    }

    private long BeginRuntimeOperation(
        PipelineRuntimePhase phase,
        SourceSelection? activeSource,
        SourceSelection? pendingSource,
        string? error = null)
    {
        long generation;
        lock (_runtimeGate)
        {
            generation = ++_runtimeGeneration;
            _runtime = new PipelineRuntimeSnapshot(
                phase,
                true,
                activeSource,
                pendingSource,
                error);
        }
        RuntimeChanged?.Invoke();
        StateChanged?.Invoke();
        return generation;
    }

    private void PublishRuntime(
        PipelineRuntimePhase phase,
        SourceSelection? activeSource,
        SourceSelection? pendingSource,
        string? error)
    {
        lock (_runtimeGate)
        {
            _runtime = new PipelineRuntimeSnapshot(
                phase,
                false,
                activeSource,
                pendingSource,
                error);
        }
        RuntimeChanged?.Invoke();
        StateChanged?.Invoke();
    }

    private bool TryPublishRuntime(
        long operation,
        PipelineRuntimePhase phase,
        SourceSelection? activeSource,
        SourceSelection? pendingSource,
        string? error)
    {
        lock (_runtimeGate)
        {
            if (operation != _runtimeGeneration) return false;
            _runtime = new PipelineRuntimeSnapshot(
                phase,
                false,
                activeSource,
                pendingSource,
                error);
        }
        RuntimeChanged?.Invoke();
        StateChanged?.Invoke();
        return true;
    }

    private void EnsureStartAllowed()
    {
        if (Runtime.Phase is PipelineRuntimePhase.Ready
            or PipelineRuntimePhase.Running
            or PipelineRuntimePhase.Paused)
            throw new InvalidOperationException("pipeline already running");
    }

    private void PublishStartFailure(long operation, string error)
    {
        lock (_runtimeGate)
        {
            if (operation != _runtimeGeneration) return;
            _runtime = _runtime with
            {
                Phase = PipelineRuntimePhase.Error,
                IsBusy = false,
                Error = error,
                ActiveSource = null,
            };
        }
        RuntimeChanged?.Invoke();
        StateChanged?.Invoke();
    }

    private void PublishStartCanceled(long operation)
    {
        lock (_runtimeGate)
        {
            if (operation != _runtimeGeneration) return;
            _runtime = _runtime with
            {
                Phase = PipelineRuntimePhase.Stopped,
                IsBusy = false,
                Error = null,
                ActiveSource = null,
            };
        }
        RuntimeChanged?.Invoke();
        StateChanged?.Invoke();
    }

    private void EnsureRuntimeGeneration(long operation)
    {
        lock (_runtimeGate)
        {
            if (operation == _runtimeGeneration) return;
        }
        throw new InvalidOperationException("pipeline runtime state changed during the current operation.");
    }

    private static bool IsSessionReplaceRollbackRefused(RpcException ex) =>
        ex.Message.Contains("could not be restored", StringComparison.Ordinal);

    /// <summary>
    /// Ensures the core <b>process</b> is running (spawning it when needed — this starts the
    /// process only, never the pipeline: <c>core.start</c> is sent exclusively by
    /// <see cref="StartAsync"/> on the user's command), wires the Core→App handlers once, then
    /// asks Core for the capturable monitors and windows (<c>core.list_sources</c>).
    /// Đảm bảo <b>tiến trình</b> core đang chạy (tự khởi tạo nếu cần — method này chỉ khởi động
    /// tiến trình, KHÔNG khởi động pipeline: <c>core.start</c> chỉ do <see cref="StartAsync"/> gửi
    /// khi người dùng bấm), gắn handler Core→App một lần, rồi hỏi Core về các màn hình và cửa sổ
    /// có thể capture (<c>core.list_sources</c>).
    /// </summary>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>The monitors and windows reported by Core. Các màn hình và cửa sổ do Core báo lại.</returns>
    public async Task<(IReadOnlyList<MonitorInfo> Monitors, IReadOnlyList<WindowInfo> Windows)> ListSourcesAsync(
        CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();

        JsonNode? result = await _peer.CallAsync("core.list_sources", null, ct).ConfigureAwait(false);
        var monitors = new List<MonitorInfo>();
        var windows = new List<WindowInfo>();
        if (result?["monitors"] is JsonArray monitorArray)
        {
            foreach (JsonNode? node in monitorArray)
            {
                if (node is JsonObject monitor)
                {
                    monitors.Add(new MonitorInfo(
                        ReadInt(monitor, "id", -1),
                        ReadString(monitor, "name")));
                }
            }
        }
        if (result?["windows"] is JsonArray windowArray)
        {
            foreach (JsonNode? node in windowArray)
            {
                if (node is JsonObject window)
                {
                    windows.Add(new WindowInfo(
                        ReadString(window, "hwnd"),
                        ReadString(window, "title"),
                        ReadString(window, "process")));
                }
            }
        }
        return (monitors, windows);
    }

    /// <summary>
    /// Tells whether an exception thrown by <see cref="StartAsync"/> is Core's
    /// <c>ocr-model-missing</c> rejection — the requested det/rec pair is not installed. The UI
    /// uses this to guide the user to the settings sheet's OCR section instead of showing a raw
    /// error.
    /// Cho biết exception do <see cref="StartAsync"/> ném có phải lỗi <c>ocr-model-missing</c>
    /// của Core — cặp det/rec yêu cầu chưa được cài — hay không. UI dùng nó để dẫn người dùng
    /// tới mục OCR trong bảng cài đặt thay vì hiện lỗi thô.
    /// </summary>
    /// <param name="ex">The caught exception, or <see langword="null"/>. Exception vừa bắt, hoặc <see langword="null"/>.</param>
    /// <returns>True when Core rejected the start because the model pair is missing. True khi Core từ chối start vì thiếu cặp model.</returns>
    public static bool IsOcrModelMissing(Exception? ex) =>
        ex is RpcException && ex.Message.Contains("ocr-model-missing", StringComparison.Ordinal);

    /// <inheritdoc/>
    bool IPipelineUi.IsOcrModelMissing(Exception? ex) => IsOcrModelMissing(ex);

    /// <summary>
    /// Ensures the core process is running, then asks the sidecar (via Core's
    /// <c>ocr.models.list</c> proxy) for the model catalog with per-model installed/in-use
    /// flags. The active pair is the two entries with <see cref="OcrModelInfo.InUse"/> set.
    /// Đảm bảo tiến trình core đang chạy, rồi hỏi sidecar (qua proxy <c>ocr.models.list</c>
    /// của Core) lấy catalog model kèm cờ installed/in-use. Cặp đang dùng là hai mục có
    /// <see cref="OcrModelInfo.InUse"/> bật.
    /// </summary>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>The catalog entries in sidecar order. Các mục catalog theo thứ tự sidecar.</returns>
    public async Task<IReadOnlyList<OcrModelInfo>> ListOcrModelsAsync(CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();

        JsonNode? result = await _peer.CallAsync("ocr.models.list", null, ct).ConfigureAwait(false);
        var models = new List<OcrModelInfo>();
        if (result?["catalog"] is JsonArray catalog)
        {
            foreach (JsonNode? node in catalog)
            {
                if (node is not JsonObject model) continue;
                var langs = new List<string>();
                if (model["langs"] is JsonArray langArray)
                {
                    foreach (JsonNode? lang in langArray)
                    {
                        if (lang is JsonValue langValue
                            && langValue.GetValueKind() == JsonValueKind.String)
                        {
                            langs.Add(langValue.GetValue<string>());
                        }
                    }
                }
                models.Add(new OcrModelInfo(
                    ReadString(model, "name"),
                    ReadString(model, "kind"),
                    langs,
                    ReadDouble(model, "sizeMb"),
                    ReadBool(model, "installed"),
                    ReadBool(model, "inUse"),
                    ReadNullableString(model, "sourceUrl"),
                    ReadNullableString(model, "license"))
                {
                    Progress = ReadProgress(model),
                    Downloading = ReadBool(model, "downloading"),
                    DownloadError = ReadNullableString(model, "downloadError"),
                });
            }
        }
        return models;
    }

    /// <summary>
    /// Tells whether an exception thrown by <see cref="StartAsync"/> is Core's
    /// <c>llm-model-missing</c>/<c>llm-runtime-missing</c> rejection for the local LLM mode.
    /// Cho biết exception do <see cref="StartAsync"/> ném có phải lỗi <c>llm-model-missing</c>/
    /// <c>llm-runtime-missing</c> của Core cho chế độ LLM local hay không.
    /// </summary>
    /// <param name="ex">The caught exception, or <see langword="null"/>. Exception vừa bắt, hoặc <see langword="null"/>.</param>
    /// <returns>True when Core rejected the start because the LLM model or runtime is missing. True khi Core từ chối start vì thiếu model hoặc runtime LLM.</returns>
    public static bool IsLlmComponentMissing(Exception? ex) =>
        ex is RpcException
        && (ex.Message.Contains("llm-model-missing", StringComparison.Ordinal)
            || ex.Message.Contains("llm-runtime-missing", StringComparison.Ordinal));

    /// <inheritdoc/>
    bool IPipelineUi.IsLlmComponentMissing(Exception? ex) => IsLlmComponentMissing(ex);

    /// <summary>
    /// The optional <c>progress</c> object of one catalog entry (<c>receivedBytes</c>/<c>totalBytes</c>/
    /// <c>bytesPerSec</c>); <see langword="null"/> when the entry carries none.
    /// Object <c>progress</c> tuỳ chọn của một entry catalog; <see langword="null"/> khi entry không có.
    /// </summary>
    private static ReTran_App.Services.Setup.DownloadProgress? ReadProgress(JsonObject model) =>
        model["progress"] is JsonObject p
            ? new ReTran_App.Services.Setup.DownloadProgress(
                ReadLong(p, "receivedBytes"), ReadLong(p, "totalBytes"), ReadDouble(p, "bytesPerSec"))
            : null;

    /// <summary>
    /// Lists the GGUF catalog with per-model state via Core's <c>llm.models.list</c>.
    /// Liệt kê catalog GGUF kèm trạng thái từng model qua <c>llm.models.list</c> của Core.
    /// </summary>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>The catalog in declaration order. Catalog theo thứ tự khai báo.</returns>
    public async Task<IReadOnlyList<LlmModelInfo>> ListLlmModelsAsync(CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();

        JsonNode? result = await _peer.CallAsync("llm.models.list", null, ct).ConfigureAwait(false);
        var models = new List<LlmModelInfo>();
        if (result is JsonArray catalog)
        {
            foreach (JsonNode? node in catalog)
            {
                if (node is not JsonObject model) continue;
                models.Add(new LlmModelInfo(
                    ReadString(model, "name"),
                    ReadString(model, "quant"),
                    ReadString(model, "sizeClass"),
                    ReadLong(model, "sizeBytes"),
                    ReadBool(model, "installed"),
                    ReadBool(model, "inUse"),
                    ReadBool(model, "downloading"))
                {
                    Progress = ReadProgress(model),
                    DownloadError = ReadNullableString(model, "downloadError"),
                });
            }
        }
        return models;
    }

    /// <summary>
    /// Starts a background GGUF download via <c>llm.models.download</c>; poll
    /// <see cref="ListLlmModelsAsync"/> for progress. Bắt đầu tải GGUF nền qua
    /// <c>llm.models.download</c>; poll <see cref="ListLlmModelsAsync"/> để theo dõi.
    /// </summary>
    /// <param name="name">Catalog model name. Tên model trong catalog.</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <exception cref="RpcException">Propagated from Core for unknown names. Đẩy ra từ Core với tên lạ.</exception>
    public async Task DownloadLlmModelAsync(string name, CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        await _peer.CallAsync("llm.models.download",
            new JsonObject { ["name"] = name }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes one GGUF via <c>llm.models.delete</c>; Core refuses the active or downloading model.
    /// Xoá một GGUF qua <c>llm.models.delete</c>; Core từ chối model đang dùng hoặc đang tải.
    /// </summary>
    /// <param name="name">Catalog model name. Tên model trong catalog.</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <exception cref="RpcException">Propagated from Core for unknown/active/downloading names. Đẩy ra từ Core với tên lạ/đang dùng/đang tải.</exception>
    public async Task DeleteLlmModelAsync(string name, CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        await _peer.CallAsync("llm.models.delete",
            new JsonObject { ["name"] = name }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Marks an installed GGUF active for local mode via <c>llm.models.set</c>; persist it in
    /// <see cref="AppSettings.LlmActiveModel"/> too or the next start falls back.
    /// Đánh dấu một GGUF đã cài là active cho chế độ local qua <c>llm.models.set</c>; lưu nó vào
    /// <see cref="AppSettings.LlmActiveModel"/> nữa, không thì lần start kế quay lại giá trị cũ.
    /// </summary>
    /// <param name="name">Catalog model name (must be installed). Tên model trong catalog (phải đã cài).</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <exception cref="RpcException">Propagated from Core for unknown or not-installed names. Đẩy ra từ Core với tên lạ hoặc chưa cài.</exception>
    public async Task SetLlmModelAsync(string name, CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        await _peer.CallAsync("llm.models.set",
            new JsonObject { ["name"] = name }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the lazy local llama.cpp server state via <c>llm.server.status</c>.
    /// Đọc trạng thái server llama.cpp local khởi động lười qua <c>llm.server.status</c>.
    /// </summary>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>The server lifecycle state. Trạng thái vòng đời server.</returns>
    public async Task<LlmServerStatusInfo> GetLlmServerStatusAsync(CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        JsonNode? result = await _peer.CallAsync("llm.server.status", null, ct).ConfigureAwait(false);
        return ParseLlmServerStatus(result);
    }

    private static LlmServerStatusInfo ParseLlmServerStatus(JsonNode? result)
    {
        JsonObject? obj = result as JsonObject;
        return new LlmServerStatusInfo(
            obj is null ? "stopped" : ReadNullableString(obj, "state") ?? "stopped",
            obj is null ? null : ReadNullableString(obj, "model"),
            obj is null ? null : ReadNullableString(obj, "error"),
            obj is null ? 0 : ReadLong(obj, "attempt"),
            obj is null ? "stopped" : ReadNullableString(obj, "phase") ?? "loading",
            obj is null ? null : ReadNullableLong(obj, "bytesLoaded"),
            obj is null ? null : ReadNullableLong(obj, "bytesTotal"),
            obj is null ? null : ReadNullableDouble(obj, "bytesPerSec"),
            obj is not null && ReadBool(obj, "progressAvailable"));
    }

    /// <summary>
    /// Reads the llama.cpp runtime state via <c>llm.runtime.status</c>.
    /// Đọc trạng thái runtime llama.cpp qua <c>llm.runtime.status</c>.
    /// </summary>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <param name="flavor">Optional flavor selection (<c>cuda</c>/<c>cpu</c>). Flavor tuỳ chọn cần kiểm tra (<c>cuda</c>/<c>cpu</c>).</param>
    /// <returns>The runtime status. Trạng thái runtime.</returns>
    public async Task<LlmRuntimeStatusInfo> GetLlmRuntimeStatusAsync(CancellationToken ct, string? flavor = null)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        JsonObject? request = flavor is null ? null : new JsonObject { ["flavor"] = flavor };
        JsonNode? result = await _peer.CallAsync("llm.runtime.status", request, ct).ConfigureAwait(false);
        string? tag = result is JsonObject obj ? ReadNullableString(obj, "tag") : null;
        bool installed = result is JsonObject o2 && ReadBool(o2, "installed");
        string? serverPath = result is JsonObject o3 ? ReadNullableString(o3, "serverPath") : null;
        return new LlmRuntimeStatusInfo(tag, installed, serverPath)
        {
            Progress = result is JsonObject o4 ? ReadProgress(o4) : null,
            DownloadFailed = result is JsonObject o5 && ReadBool(o5, "downloadFailed"),
            DownloadError = result is JsonObject o5b ? ReadNullableString(o5b, "downloadError") : null,
            Downloading = result is JsonObject o6 && ReadBool(o6, "downloading"),
            Attempt = result is JsonObject o7 ? ReadLong(o7, "attempt") : 0,
            Flavor = result is JsonObject o8 ? ReadNullableString(o8, "flavor") : null,
            AttemptState = result is JsonObject o9
                ? ReadLlmRuntimeAttemptState(o9)
                : LlmRuntimeAttemptState.None,
        };
    }

    /// <summary>
    /// Compares the installed llama.cpp runtime with the newest GitHub release asset via
    /// <c>llm.runtime.check</c>. So sánh runtime llama.cpp đã cài với asset release mới nhất trên
    /// GitHub qua <c>llm.runtime.check</c>.
    /// </summary>
    /// <param name="flavor"><c>cuda</c> or <c>cpu</c>. <c>cuda</c> hoặc <c>cpu</c>.</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>Installed and latest tags. Tag đã cài và tag mới nhất.</returns>
    /// <exception cref="RpcException">Propagated from Core for an unknown flavor. Đẩy ra từ Core khi flavor lạ.</exception>
    public async Task<LlmRuntimeCheckInfo> CheckLlmRuntimeAsync(string flavor, CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        JsonNode? result = await _peer.CallAsync("llm.runtime.check",
            new JsonObject { ["flavor"] = flavor }, ct).ConfigureAwait(false);
        string? current = result is JsonObject obj ? ReadNullableString(obj, "current") : null;
        string? latest = result is JsonObject o2 ? ReadNullableString(o2, "latest") : null;
        return new LlmRuntimeCheckInfo(current, latest);
    }

    /// <summary>
    /// Starts a background llama.cpp runtime download via <c>llm.runtime.download</c>; poll
    /// <see cref="GetLlmRuntimeStatusAsync"/> until installed. Bắt đầu tải runtime llama.cpp nền
    /// qua <c>llm.runtime.download</c>; poll <see cref="GetLlmRuntimeStatusAsync"/> tới khi cài xong.
    /// </summary>
    /// <param name="flavor"><c>cuda</c> or <c>cpu</c>. <c>cuda</c> hoặc <c>cpu</c>.</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>The accepted attempt ID, or 0 for an older Core. ID attempt được chấp nhận, hoặc 0 với Core cũ.</returns>
    /// <exception cref="RpcException">Propagated from Core for an unknown flavor. Đẩy ra từ Core khi flavor lạ.</exception>
    public async Task<long> DownloadLlmRuntimeAsync(string flavor, CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        JsonNode? result = await _peer.CallAsync("llm.runtime.download",
            new JsonObject { ["flavor"] = flavor }, ct).ConfigureAwait(false);
        return result is JsonObject obj ? ReadLong(obj, "attempt") : 0;
    }

    /// <summary>
    /// Starts downloading one model on the sidecar via <c>ocr.models.download</c>. The call
    /// returns as soon as the download is accepted — it continues on a background thread, so
    /// <see cref="ListOcrModelsAsync"/> keeps reporting the model as not installed until it
    /// finishes.
    /// Bắt đầu tải một model trên sidecar qua <c>ocr.models.download</c>. Lời gọi trả về ngay
    /// khi được chấp nhận — việc tải chạy nền, nên <see cref="ListOcrModelsAsync"/> vẫn báo
    /// model chưa cài cho tới khi tải xong.
    /// </summary>
    /// <param name="name">Catalog model name. Tên model trong catalog.</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>A task that completes once the sidecar accepts the download. Task hoàn tất khi sidecar chấp nhận tải.</returns>
    /// <exception cref="RpcException">Propagated from Core when the model is unknown. Đẩy ra từ Core khi model không có trong catalog.</exception>
    public async Task DownloadOcrModelAsync(string name, CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        await _peer.CallAsync("ocr.models.download",
            new JsonObject { ["name"] = name }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes one model's files from the cache via <c>ocr.models.delete</c>. The sidecar
    /// refuses to delete a model of the active pair or one that is still downloading.
    /// Xoá file của một model khỏi cache qua <c>ocr.models.delete</c>. Sidecar từ chối xoá
    /// model thuộc cặp đang dùng hoặc đang tải.
    /// </summary>
    /// <param name="name">Catalog model name. Tên model trong catalog.</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>A task that completes once the sidecar acknowledges the delete. Task hoàn tất khi sidecar xác nhận xoá.</returns>
    /// <exception cref="RpcException">Propagated from Core when the model is unknown, in use, or downloading. Đẩy ra từ Core khi model lạ, đang dùng, hoặc đang tải.</exception>
    public async Task DeleteOcrModelAsync(string name, CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        await _peer.CallAsync("ocr.models.delete",
            new JsonObject { ["name"] = name }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Switches the sidecar's active det/rec pair via <c>ocr.models.set</c>. The models do not
    /// need to be installed yet — a missing model surfaces as an <c>ocr-model-missing</c> start
    /// failure instead (see <see cref="IsOcrModelMissing"/>). Persist the chosen pair in
    /// <see cref="AppSettings"/> too, or the next <c>core.start</c> switches back.
    /// Chuyển cặp det/rec đang dùng của sidecar qua <c>ocr.models.set</c>. Model chưa cần cài —
    /// thiếu model sẽ lộ ra thành lỗi start <c>ocr-model-missing</c> (xem
    /// <see cref="IsOcrModelMissing"/>). Cần lưu cặp đã chọn vào <see cref="AppSettings"/> nữa,
    /// không thì lần <c>core.start</c> kế tiếp sẽ chuyển lại cặp cũ.
    /// </summary>
    /// <param name="det">Catalog det model name. Tên model det trong catalog.</param>
    /// <param name="rec">Catalog rec model name. Tên model rec trong catalog.</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>A task that completes once the sidecar accepts the new pair. Task hoàn tất khi sidecar chấp nhận cặp mới.</returns>
    /// <exception cref="RpcException">Propagated from Core when a name is unknown or has the wrong kind. Đẩy ra từ Core khi tên lạ hoặc sai loại model.</exception>
    public async Task SetOcrModelPairAsync(string det, string rec, CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        await _peer.CallAsync("ocr.models.set",
            new JsonObject { ["det"] = det, ["rec"] = rec }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies a new det/rec pair only while no pipeline session is active (spec C8): switching
    /// the sidecar's models mid-session would drop its cached predictor and cost a full model
    /// reload (worst measured 27.1 s), so the change is deferred to the next start instead.
    /// When a Ready, Running or Paused session exists the call returns <see langword="false"/>
    /// without sending any RPC — callers persist the pair in settings (which the next
    /// <c>core.start</c> sends) and hint that it applies after Stop.
    /// Chỉ áp dụng cặp det/rec mới khi không có phiên pipeline nào đang hoạt động (spec C8): đổi
    /// model giữa phiên làm mất predictor đã nạp của sidecar và tốn một lần nạp lại cả model (đo
    /// được tối đa 27,1 s), nên thay đổi được hoãn tới lần start kế tiếp. Khi có phiên ở trạng
    /// thái Ready, Running hoặc Paused, lời gọi trả <see langword="false"/> và không gửi RPC nào
    /// — bên gọi lưu cặp vào settings (lần <c>core.start</c> kế sẽ gửi nó) và gợi ý rằng cặp mới
    /// áp dụng sau khi Dừng.
    /// </summary>
    /// <param name="det">Catalog det model name. Tên model det trong catalog.</param>
    /// <param name="rec">Catalog rec model name. Tên model rec trong catalog.</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>
    /// True when the pipeline was idle and <c>ocr.models.set</c> was sent; false when a session
    /// is running and the switch was skipped (no RPC went out).
    /// True khi pipeline đang idle và đã gửi <c>ocr.models.set</c>; false khi có phiên đang
    /// chạy và lượt chuyển bị bỏ qua (không RPC nào đi).
    /// </returns>
    /// <exception cref="RpcException">Propagated from Core when a name is unknown or has the wrong kind. Đẩy ra từ Core khi tên lạ hoặc sai loại model.</exception>
    public async Task<bool> ApplyOcrPairIfIdleAsync(string det, string rec, CancellationToken ct)
    {
        if (HasSessionPhase(Runtime.Phase))
        {
            return false;
        }
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();
        await _peer.CallAsync("ocr.models.set",
            new JsonObject { ["det"] = det, ["rec"] = rec }, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Ensures the core process is running, then asks the sidecar (through Core's
    /// <c>ocr.config.schema</c> proxy) for the full engine-parameter schema the settings UI
    /// renders. Missing optional fields come back as empty/null instead of throwing.
    /// Đảm bảo tiến trình core đang chạy, rồi hỏi sidecar (qua proxy <c>ocr.config.schema</c>
    /// của Core) toàn bộ schema tham số engine mà UI cài đặt dựng. Trường tùy chọn thiếu trả về
    /// rỗng/null thay vì ném.
    /// </summary>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>The schema entries in sidecar order. Các mục schema theo thứ tự sidecar.</returns>
    /// <exception cref="RpcException">Propagated when the sidecar is unavailable, or raised for a malformed/empty schema (-32603). Đẩy ra khi sidecar không sẵn sàng hoặc schema hỏng/rỗng (-32603).</exception>
    public async Task<IReadOnlyList<OcrParamSpec>> GetOcrConfigSchemaAsync(CancellationToken ct)
    {
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();

        JsonNode? result = await _peer.CallAsync("ocr.config.schema", null, ct).ConfigureAwait(false);
        if (result is not JsonObject root || root["params"] is not JsonArray paramArray || paramArray.Count == 0)
        {
            throw InvalidOcrSchema();
        }
        var specs = new List<OcrParamSpec>();
        foreach (JsonNode? node in paramArray)
        {
            if (node is not JsonObject param) throw InvalidOcrSchema();
            specs.Add(new OcrParamSpec(
                ReadString(param, "key"),
                ReadString(param, "group"),
                ReadString(param, "type"),
                param["default"],
                ReadBool(param, "reloadRequired"),
                ReadStringArray(param["values"]),
                ReadNullableDouble(param, "min"),
                ReadNullableDouble(param, "max"),
                ReadNullableDouble(param, "step"),
                ReadNullableString(param, "placeholder")));
        }
        return specs;
    }

    private static RpcException InvalidOcrSchema() =>
        new(-32603, "ocr-config-schema-invalid: expected a non-empty 'params' array of objects.");

    /// <summary>
    /// Ensures the core process is running, then replaces the sidecar's engine override map
    /// through Core's <c>ocr.config.set</c> proxy. The map is the whole desired override map
    /// (replace semantics): keys absent from it fall back to their schema default, and an
    /// empty map restores every default. Values are deep-cloned onto the wire, so the caller's
    /// nodes can be reused across calls. <c>deferReload</c> is not sent — Core forces it from
    /// its run state.
    /// Đảm bảo tiến trình core đang chạy, rồi thay thế map ghi đè tham số engine của sidecar
    /// qua proxy <c>ocr.config.set</c> của Core. Map là toàn bộ map ghi đè mong muốn (ngữ nghĩa
    /// thay thế): khóa vắng mặt quay về mặc định schema, và map rỗng khôi phục mọi mặc định.
    /// Giá trị được deep-clone lên wire, nên node của bên gọi dùng lại được qua nhiều lần gọi.
    /// Không gửi <c>deferReload</c> — Core tự ép theo trạng thái chạy của nó.
    /// </summary>
    /// <param name="values">Override map: param key → JSON value; <see langword="null"/> means "use the default". Map ghi đè: khóa tham số → giá trị JSON; <see langword="null"/> nghĩa là dùng mặc định.</param>
    /// <param name="ct">Token used to cancel the call. Token dùng để hủy lời gọi.</param>
    /// <returns>Which keys applied live, which were deferred, and whether a reload is required. Các khóa áp ngay, các khóa bị hoãn, và liệu có cần nạp lại model hay không.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="values"/> is null. Ném khi <paramref name="values"/> là null.</exception>
    /// <exception cref="RpcException">Propagated unchanged from Core when the sidecar is unavailable (-32603) or rejects a value (-32602). Đẩy ra nguyên vẹn từ Core khi sidecar không sẵn sàng (-32603) hoặc từ chối giá trị (-32602).</exception>
    public async Task<OcrConfigSetResult> SetOcrConfigAsync(
        IReadOnlyDictionary<string, JsonNode?> values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(values);
        await EnsureCoreStartedAsync(ct).ConfigureAwait(false);
        EnsureHandlersWired();

        // DeepClone từng giá trị: node của caller (settings/UI) không bao giờ bị đổi parent,
        // nên cùng map dùng lại được cho lần gọi sau.
        var overrides = new JsonObject();
        foreach ((string key, JsonNode? value) in values) overrides[key] = value?.DeepClone();

        JsonNode? result = await _peer.CallAsync("ocr.config.set",
            new JsonObject { ["params"] = overrides }, ct).ConfigureAwait(false);

        return new OcrConfigSetResult(
            ReadStringArray(result?["live"]),
            ReadStringArray(result?["deferred"]),
            result is JsonObject resultObj && ReadBool(resultObj, "reloadRequired"));
    }

    /// <summary>
    /// Builds the <c>ocr.params</c> object for <c>core.start</c> from persisted overrides.
    /// Returns <see langword="null"/> when there is nothing to send (no overrides, or every
    /// value null), so callers omit the property entirely — Core then keeps the sidecar's
    /// current configuration. Each value is deep-cloned before being attached.
    /// Dựng object <c>ocr.params</c> cho <c>core.start</c> từ các ghi đè đã lưu. Trả
    /// <see langword="null"/> khi không có gì để gửi (không ghi đè, hoặc mọi giá trị đều null),
    /// để bên gọi bỏ hẳn thuộc tính — Core khi đó giữ cấu hình hiện tại của sidecar. Mỗi giá trị
    /// được deep-clone trước khi gắn vào object.
    /// </summary>
    /// <param name="overrides">Persisted param key → JSON value map. Map khóa tham số → giá trị JSON đã lưu.</param>
    /// <returns>The params object, or <see langword="null"/> when nothing should be sent. Object params, hoặc <see langword="null"/> khi không nên gửi gì.</returns>
    internal static JsonObject? BuildOcrParams(Dictionary<string, JsonNode?> overrides)
    {
        if (overrides.Count == 0) return null;
        var o = new JsonObject();
        foreach ((string key, JsonNode? value) in overrides)
        {
            if (value is not null) o[key] = value.DeepClone(); // tách parent trước khi attach
        }
        return o.Count == 0 ? null : o;
    }

    private async Task EnsureCoreStartedAsync(CancellationToken ct)
    {
        if (!_peer.IsStarted) await _peer.StartCoreAsync(ct).ConfigureAwait(false);
    }

    private void EnsureHandlersWired()
    {
        if (_handlersWired) return;
        _peer.SetRequestHandler(HandleRequestAsync);
        _peer.NotificationReceived += HandleNotification;
        _peer.HandlerError += HandlePeerHandlerError;
        _peer.Exited += HandleCoreExited;
        _handlersWired = true;
    }

    private void HandlePeerHandlerError(Exception ex)
        => _log.LogWarning(ex, "Core->App message handler failed.");

    // Chỉ relay signal — không tự restart core; UI quyết định báo lỗi rồi người dùng bấm lại.
    private void HandleCoreExited(int exitCode)
    {
        _log.LogWarning("Core process exited with code {ExitCode}; the pipeline is gone.", exitCode);
        lock (_runtimeGate) _runtimeGeneration++;
        PublishRuntime(PipelineRuntimePhase.Error, null, Runtime.PendingSource, CoreExitedReason);
        ClearOverlayFrames();
        PipelineStateChanged?.Invoke(false, CoreExitedReason);
    }

    // Mọi đường chuyển sang không-chạy (StopAsync, core exit, notification running:false) đều xóa
    // feed overlay: OBS Browser Source kết nối muộn phải thấy snapshot rỗng, không dựng lại chữ
    // của phiên đã tắt. Clear idempotent nên các đường dừng chồng nhau (exit ngay sau Stop) chỉ nổ
    // một payload rỗng. Không gọi khi Start — preview/overlay của phiên mới bắt đầu bằng khung mới.
    private void ClearOverlayFrames()
    {
        lock (_hookGate) _activeHook = null;
        _sessionWallpaper?.Dispose();
        _sessionWallpaper = null;
        _sessionAppearance = null;
        _appearanceMismatchLogged = false;
        _overlay.Clear();
    }

    private async Task<JsonNode?> HandleRequestAsync(string method, JsonNode? @params)
    {
        if (method != "translate.request_cache")
        {
            throw new InvalidOperationException($"Unsupported request from core: {method}");
        }
        if (@params is not JsonObject p)
        {
            throw new InvalidOperationException("translate.request_cache params must be an object.");
        }

        string context = ReadString(p, "context");
        string src = ReadString(p, "src");
        string dst = ReadString(p, "dst");
        var texts = new List<string>();
        if (p["texts"] is JsonArray textArray)
        {
            foreach (JsonNode? node in textArray)
            {
                if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String)
                {
                    texts.Add(value.GetValue<string>());
                }
            }
        }

        using var timeoutCts = new CancellationTokenSource(CacheGateTimeout);
        try
        {
            await _cacheGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _log.LogWarning(
                "translate.request_cache could not take the cache gate within {Timeout}; returning every text as a miss.",
                CacheGateTimeout);
            return AllMisses(texts);
        }

        try
        {
            CacheLookupResult result =
                await _cache.LookupAsync(context, src, dst, texts, timeoutCts.Token).ConfigureAwait(false);
            var hits = new JsonObject();
            foreach ((string text, string translated) in result.Hits) hits[text] = translated;
            var misses = new JsonArray();
            foreach (string text in result.Misses) misses.Add(text);
            return new JsonObject { ["hits"] = hits, ["misses"] = misses };
        }
        catch (OperationCanceledException)
        {
            _log.LogWarning(
                "translate.request_cache gave up after {Timeout}; returning every text as a miss.",
                CacheGateTimeout);
            return AllMisses(texts);
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    private static JsonNode AllMisses(IReadOnlyList<string> texts)
    {
        var misses = new JsonArray();
        foreach (string text in texts) misses.Add(text);
        return new JsonObject { ["hits"] = new JsonObject(), ["misses"] = misses };
    }

    private void HandleNotification(string method, JsonNode? @params)
    {
        switch (method)
        {
            case "frame.translated":
                HandleFrameTranslated(@params);
                break;
            case "frame.annotated":
                HandleFrameAnnotated(@params);
                break;
            case "pipeline.state":
                HandlePipelineState(@params);
                break;
            case "translate.put":
                HandleTranslatePut(@params);
                break;
        }
    }

    /// <summary>
    /// Turns one slim <c>frame.annotated {seq,w,h}</c> notification into a preview frame by
    /// reading the JPEG out of the preview shared memory. Notifications never throw: an absent
    /// section, a torn read or an out-of-order seq simply drops the frame.
    /// Biến một thông báo gọn <c>frame.annotated {seq,w,h}</c> thành khung preview bằng cách đọc
    /// JPEG từ shared memory preview. Thông báo không bao giờ ném: thiếu vùng nhớ, đọc bị xé, hay
    /// seq sai thứ tự đều chỉ bỏ khung đó.
    /// </summary>
    private void HandleFrameAnnotated(JsonNode? @params)
    {
        if (@params is not JsonObject p) return;

        long seq = ReadLong(p, "seq");
        // Core may replay a notification for a frame the App already handled; a repeated or older
        // seq must not re-publish. Core có thể phát lại thông báo của khung App đã xử lý; seq lặp
        // hoặc cũ hơn không được xuất bản lại.
        if (seq <= _lastPreviewSeq) return;

        // No preview consumer (test-only setups): skip the shared-memory read entirely — nothing
        // consumes it.
        // Không có preview (chỉ gặp trong cấu hình test): bỏ hẳn bước đọc shared memory — không
        // có ai tiêu thụ.
        if (_preview is null) return;

        PreviewChannelReader? reader = EnsurePreviewChannel();
        if (reader is null || !reader.TryRead(out PreviewChannelFrame frame)) return;
        // Two notifications can describe the same write (Core notifies once per write, but the App
        // may drain them out of step); the seqlock counter tells them apart.
        // Hai thông báo có thể nói về cùng một lần ghi; bộ đếm seqlock giúp phân biệt.
        if (frame.Seq <= _lastMmfSeq) return;

        _lastMmfSeq = frame.Seq;
        _lastPreviewSeq = seq;

        // The bytes and the dimensions must come from the same snapshot, so both are taken from
        // the shared memory frame; only the seq (which restarts per session) comes from the wire.
        // Byte và kích thước phải đến từ cùng một ảnh chụp, nên cả hai lấy từ khung trong shared
        // memory; chỉ seq (khởi động lại mỗi phiên) lấy từ wire.
        _preview?.Publish(new PreviewFrame(
            seq, frame.Width, frame.Height, Convert.ToBase64String(frame.Jpeg)));
    }

    /// <summary>
    /// Returns the open preview reader, opening it at most once per second while Core has not
    /// created the section yet (Core may still be starting, or may have restarted).
    /// Trả reader preview đang mở, hoặc thử mở tối đa một lần mỗi giây khi Core chưa tạo vùng nhớ
    /// (Core có thể đang khởi động, hoặc đã khởi động lại).
    /// </summary>
    /// <returns>The reader, or <see langword="null"/> when the section is not available yet. Reader, hoặc <see langword="null"/> khi vùng nhớ chưa sẵn sàng.</returns>
    private PreviewChannelReader? EnsurePreviewChannel()
    {
        PreviewChannelReader? reader = _previewReader;
        if (reader is not null) return reader;

        if (DateTime.UtcNow < _nextPreviewOpenUtc) return null;

        if (!PreviewChannelReader.TryOpen(_previewMapName, out reader) || reader is null)
        {
            _nextPreviewOpenUtc = DateTime.UtcNow.Add(PreviewOpenRetry);
            return null;
        }

        _previewReader = reader;
        return reader;
    }

    private void HandleFrameTranslated(JsonNode? @params)
    {
        if (@params is not JsonObject p) return;
        var boxes = new List<OverlayBox>();
        if (p["boxes"] is JsonArray boxArray)
        {
            foreach (JsonNode? node in boxArray)
            {
                if (node is not JsonObject box) continue;
                string text = ReadString(box, "text");
                string translated = ReadString(box, "translated", text);
                // Core gộp nhiều dòng thành một khối sẽ đánh dấu "paragraph":true; key vắng → false.
                bool paragraph = box["paragraph"] is JsonValue pv && pv.GetValueKind() == JsonValueKind.True;
                string? backgroundColor = ReadNullableString(box, "backgroundColor");
                string? textColor = ReadNullableString(box, "textColor");
                bool hasColors = BoxAnnotationStyle.IsValidColor(backgroundColor)
                    && BoxAnnotationStyle.IsValidColor(textColor);
                boxes.Add(new OverlayBox(
                    ReadDouble(box, "x"),
                    ReadDouble(box, "y"),
                    ReadDouble(box, "w"),
                    ReadDouble(box, "h"),
                    text,
                    translated,
                    paragraph,
                    hasColors ? backgroundColor : null,
                    hasColors ? textColor : null));
            }
        }
        _overlay.Publish(new OverlayFrame(
            ReadInt(p, "w"),
            ReadInt(p, "h"),
            DateTime.UtcNow,
            boxes,
            ReadBool(p, "cornerTicks", fallback: true),
            ReadEffectiveAppearance(p)));
    }

    private OverlayAppearanceSnapshot ReadEffectiveAppearance(JsonObject payload)
    {
        if (_sessionAppearance is not { } expected
            || payload["appearance"] is not JsonObject wire)
        {
            return OverlayAppearanceSnapshot.Off;
        }

        int revision = ReadInt(wire, "revision", fallback: -1);
        if (revision != expected.Revision)
        {
            if (!_appearanceMismatchLogged)
            {
                _appearanceMismatchLogged = true;
                _log.LogWarning(
                    "Ignoring Core appearance revision {ActualRevision}; expected session revision {ExpectedRevision}.",
                    revision, expected.Revision);
            }
            return OverlayAppearanceSnapshot.Off;
        }

        // App is the only join between Core's effective flag and the App-owned copy lease.
        // App là nơi duy nhất ghép cờ effective của Core với copy lease do App sở hữu.
        bool hasWallpaper = ReadBool(wire, "hasWallpaper")
            && _sessionWallpaper is { IsValid: true };
        return OverlayAppearanceSnapshot.Sanitize(
            ReadString(wire, "glass", "off"),
            ReadInt(wire, "strength", 60),
            ReadString(wire, "fit", "fill"),
            ReadInt(wire, "opacity", 25),
            ReadInt(wire, "blur", 8),
            ReadBool(wire, "fade", fallback: true),
            revision,
            hasWallpaper);
    }

    private void HandlePipelineState(JsonNode? @params)
    {
        if (@params is not JsonObject p) return;
        bool running = p["running"] is JsonValue value && value.GetValueKind() == JsonValueKind.True;
        string? reason = p["reason"] is JsonValue reasonValue
            && reasonValue.GetValueKind() == JsonValueKind.String
            ? reasonValue.GetValue<string>()
            : null;
        if (running)
        {
            PublishRuntime(PipelineRuntimePhase.Running, Runtime.ActiveSource, Runtime.PendingSource, null);
        }
        else
        {
            lock (_runtimeGate) _runtimeGeneration++;
            PublishRuntime(PipelineRuntimePhase.Error, null, Runtime.PendingSource,
                reason ?? "pipeline stopped");
            ClearOverlayFrames();
        }
        PipelineStateChanged?.Invoke(running, reason);
    }

    private void HandleTranslatePut(JsonNode? @params)
    {
        if (@params is not JsonObject p)
        {
            _log.LogWarning("translate.put ignored: params must be an object.");
            return;
        }

        string context = ReadString(p, "context");
        string src = ReadString(p, "src");
        string dst = ReadString(p, "dst");
        var entries = new List<(string Text, string Translated)>();
        if (p["entries"] is JsonArray entryArray)
        {
            foreach (JsonNode? node in entryArray)
            {
                if (node is not JsonObject entry) continue;
                string text = ReadString(entry, "text");
                if (text.Length == 0) continue;
                entries.Add((text, ReadString(entry, "translated")));
            }
        }

        _ = PutAsync(context, src, dst, entries);
    }

    // Best-effort: chờ gate cũng có timeout để SQLite kẹt không làm mọi lookup sau đó all-miss 30 s.
    private async Task PutAsync(
        string context, string src, string dst, IReadOnlyList<(string Text, string Translated)> entries)
    {
        using var timeoutCts = new CancellationTokenSource(CacheGateTimeout);
        try
        {
            await _cacheGate.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _log.LogWarning(
                "translate.put skipped: cache gate still busy after {Timeout}.", CacheGateTimeout);
            return;
        }

        try
        {
            await _cache.PutAsync(context, src, dst, entries, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _log.LogWarning(
                "translate.put gave up after {Timeout}; the cache write was skipped.", CacheGateTimeout);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "translate.put failed; the cache write was skipped.");
        }
        finally
        {
            _cacheGate.Release();
        }
    }

    private static string ReadString(JsonObject o, string key, string fallback = "")
        => o[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>() ?? fallback
            : fallback;

    private static int ReadInt(JsonObject o, string key, int fallback = 0)
        => o[key] is JsonValue value
            && value.GetValueKind() == JsonValueKind.Number
            && value.TryGetValue<int>(out int parsed)
            ? parsed
            : fallback;

    // Long (seq) đọc qua JSON literal: TryGetValue<long> chỉ sốc đúng kiểu backing — JsonNode
    // tự dựng (int) hay parse từ wire (JsonElement) đều phải đọc được.
    private static long ReadLong(JsonObject o, string key, long fallback = 0)
    {
        if (o[key] is not JsonValue value || value.GetValueKind() != JsonValueKind.Number)
            return fallback;
        return long.TryParse(
            value.ToJsonString(),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out long parsed)
            ? parsed
            : fallback;
    }

    private static long? ReadNullableLong(JsonObject o, string key) =>
        o[key] is JsonValue value && value.GetValueKind() == JsonValueKind.Number
            ? ReadLong(o, key)
            : null;

    private static double ReadDouble(JsonObject o, string key, double fallback = 0)
        => o[key] is JsonValue value
            && value.GetValueKind() == JsonValueKind.Number
            && value.TryGetValue<double>(out double parsed)
            ? parsed
            : fallback;

    // Các trường tùy chọn của schema (placeholder, min/max/step): thiếu hoặc JSON null → null.
    private static string? ReadNullableString(JsonObject o, string key)
        => o[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>()
            : null;

    private static LlmRuntimeAttemptState ReadLlmRuntimeAttemptState(JsonObject o) =>
        Enum.TryParse(ReadNullableString(o, "attemptState"), ignoreCase: true, out LlmRuntimeAttemptState state)
            ? state
            : LlmRuntimeAttemptState.None;

    private static double? ReadNullableDouble(JsonObject o, string key)
        => o[key] is JsonValue value
            && value.GetValueKind() == JsonValueKind.Number
            && value.TryGetValue<double>(out double parsed)
            ? parsed
            : null;

    // Mảng chuỗi (values của schema, live/deferred của set); thiếu hoặc không phải mảng → rỗng.
    private static List<string> ReadStringArray(JsonNode? node)
    {
        var items = new List<string>();
        if (node is not JsonArray array) return items;
        foreach (JsonNode? item in array)
        {
            if (item is JsonValue value && value.GetValueKind() == JsonValueKind.String)
            {
                items.Add(value.GetValue<string>());
            }
        }
        return items;
    }

    // installed/inUse đến từ wire dưới dạng JsonElement (parse từ chuỗi JSON) hoặc bool dựng sẵn
    // trong test — TryGetValue<bool> đọc được cả hai backing, không cần vòng giải mã như ReadLong.
    private static bool ReadBool(JsonObject o, string key, bool fallback = false)
        => o[key] is JsonValue value
            && value.TryGetValue<bool>(out bool parsed)
            ? parsed
            : fallback;
}
