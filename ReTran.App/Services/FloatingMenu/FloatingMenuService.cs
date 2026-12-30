using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.Appearance;
using ReTran_App.Services.OverlayWindow;
using ReTran_App.Services.Tray;
using SD = System.Drawing;
using SDD = System.Drawing.Drawing2D;
using SDI = System.Drawing.Imaging;
using SDT = System.Drawing.Text;

namespace ReTran_App.Services.FloatingMenu;

/// <summary>
/// Wires the floating menu's intents and window events to settings, the overlay toggle and the
/// shared pipeline runtime: quick language/rhythm changes persist and replace an existing session
/// in place, source changes do the same, and lifecycle actions go through the controller.
/// The menu rebuilds its state from Pipeline.Runtime and live RunStats, renders through
/// <see cref="FloatingMenuRenderer"/> and pushes the bitmap to the host. Redraws are leading-edge
/// throttled (default 66 ms ≈ 15 fps) and only happen on real state change — no timer, no new thread.
/// Nối các intent và sự kiện cửa sổ của menu nổi với cài đặt, công tắc lớp phủ và runtime pipeline
/// dùng chung: thay đổi ngôn ngữ/nhịp nhanh được lưu và thay thế tại chỗ phiên hiện có, thay đổi
/// nguồn cũng thay thế tại chỗ phiên hiện có, còn các action vòng đời đi qua controller. Menu dựng state từ
/// Pipeline.Runtime và RunStats trực tiếp, render qua FloatingMenuRenderer và đẩy bitmap cho host.
/// Redraw được throttle leading-edge (mặc định 66 ms ≈ 15 fps) và chỉ xảy ra khi state đổi thật —
/// không timer, không thread mới.
/// </summary>
/// <remarks>
/// Threading: the service is not bound to a UI thread. Host events arrive on the overlay worker
/// thread; pipeline events on the peer read-loop thread; stats events on RunStats' timer or frame
/// threads; settings.Changed on whichever thread saved. Every state mutation and draw is serialized
/// by one lock (re-entrant per thread, so a save's Changed handler re-entering RequestRedraw is
/// safe); under it the service only does bounded work — small JSON file I/O, one GDI+ panel render,
/// non-blocking host enqueues, one notifier call. Async intents await RPC OUTSIDE the lock and
/// commit their result under it. Never take another service's gate while holding ours: the overlay
/// service's IsEnabled getter and SetEnabled both take theirs, and its save fires settings.Changed
/// synchronously back into our handler — so read what is needed under our gate and act on the outside.
/// <see cref="OnPanelClicked"/>'s Overlay row follows the same discipline: it raises an intent flag
/// under the gate and calls <see cref="ToggleOverlay"/> only after releasing it.
/// Rendered bitmaps are cached per window size and handed to the host,
/// which consumes them asynchronously on its worker thread — they are therefore kept alive (and
/// reused) until <see cref="Dispose"/>, never disposed per draw.
/// Threading: service không gắn với UI thread. Event host đến trên worker thread của overlay; event
/// pipeline trên thread read-loop peer; event stats trên timer hoặc thread khung hình của RunStats;
/// settings.Changed trên thread nào lưu file. Mọi thay đổi state và mọi lần vẽ được serialize bởi
/// một lock (re-entrant theo thread, nên handler Changed của một lần save gọi lại RequestRedraw vẫn
/// an toàn); dưới lock service chỉ làm việc có giới hạn — I/O JSON nhỏ, render GDI+ một panel,
/// enqueue host không chặn, một lần gọi notifier. Intent async await RPC NGOÀI lock rồi commit kết
/// quả DƯỚI lock. Không bao giờ lấy gate của service khác khi đang giữ gate của mình: cả getter
/// IsEnabled lẫn SetEnabled của service overlay đều lấy gate riêng của chúng, và lần lưu của nó phát
/// settings.Changed đồng bộ trở lại handler của ta — nên đọc những gì cần dưới gate của mình rồi
/// hành động ở bên ngoài; row Lớp phủ của <see cref="OnPanelClicked"/> theo đúng kỷ luật đó — dựng cờ
/// intent dưới gate rồi chỉ gọi <see cref="ToggleOverlay"/> sau khi nhả gate.
/// Bitmap render được cache theo cỡ window và đưa cho host — host tiêu thụ
/// chúng bất đồng bộ trên worker thread — nên chúng được giữ sống (và tái sử dụng) đến Dispose,
/// không dispose sau mỗi lần vẽ.
/// </remarks>
public sealed class FloatingMenuService : IDisposable, IFloatingMenuControl
{
    /// <summary>Default redraw throttle: 66 ms (≈15 fps), same as OverlayWindowService.DefaultRedrawInterval. Throttle redraw mặc định: 66 ms (≈15 fps), như DefaultRedrawInterval của OverlayWindowService.</summary>
    private static readonly TimeSpan DefaultRedrawInterval = TimeSpan.FromMilliseconds(66);

    /// <summary>Cycle list for the source language — mirrors SettingsPanel.razor's SrcCodes, pinned here to avoid parsing Razor. Danh sách cycle ngôn ngữ nguồn — gương SrcCodes trong SettingsPanel.razor, ghim ở đây để tránh parse Razor.</summary>
    private static readonly string[] SrcCodes = ["auto", "en", "ja", "ko", "zh", "ru", "fr", "de", "es"];

    /// <summary>Cycle list for the destination language — mirrors SettingsPanel.razor's DstCodes, pinned here to avoid parsing Razor. Danh sách cycle ngôn ngữ đích — gương DstCodes trong SettingsPanel.razor, ghim ở đây để tránh parse Razor.</summary>
    private static readonly string[] DstCodes = ["vi", "en", "ja", "ko", "zh", "ru", "fr", "de", "es"];

    // Real monitor work areas (rcWork), queried once at Start() — ReTran.App has no Forms reference
    // and Win32AnchorTracker's enumeration is private (and returns rcMonitor, not rcWork). Until the
    // query runs — and whenever it fails — the layout fallback stands in.
    // Các work area thật của các monitor (rcWork), truy vấn một lần tại Start() — ReTran.App không tham
    // chiếu Forms và phép liệt kê của Win32AnchorTracker là private (lại trả rcMonitor, không phải
    // rcWork). Trước khi truy vấn chạy — và mỗi khi nó lỗi — vùng dự phòng của layout đứng vào.
    private (int Left, int Top, int Right, int Bottom)[] _workAreas = [FloatingMenuLayout.FallbackWorkArea];

    private readonly AppSettingsService _settings;
    private readonly SourceSelectionCoordinator _sourceSelections;
    private readonly IOverlayToggle _overlay;
    private readonly IPipelineControl _pipeline;
    private readonly IMenuWindowHost _host;
    private readonly AppNotifier _notifier;
    private readonly RunStats _stats;
    private readonly I18nService _L;
    private readonly ILogger<FloatingMenuService> _log;
    private readonly TimeSpan _redrawInterval;
    private readonly WallpaperRenderCache? _wallpaperCache;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _quickSettingGate = new(1, 1);

    private int _posX, _posY;
    private int _windowW, _windowH;
    private DateTime _lastDrawUtc = DateTime.MinValue;
    private bool _visible;
    private bool _statsOpen;
    private bool _sourceListOpen;
    private string? _errorLine;
    private IReadOnlyList<SourceItem> _sources = Array.Empty<SourceItem>();
    // Two alternating render surfaces per window size — the worker reads the previous one
    // asynchronously (GetHbitmap), so a single shared surface could be drawn while read.
    // Hai bề mặt render luân phiên cho mỗi cỡ window — worker đọc bề mặt trước đó bất đồng bộ
    // (GetHbitmap), nên một bề mặt dùng chung có thể bị vẽ trong lúc đang đọc.
    private readonly Dictionary<(int W, int H), SD.Bitmap[]> _surfaces = new();
    private int _surfaceFlip;
    private AppSettings? _lastDrawnAppearance;
    // Appearance only changes through in-app settings updates (AppSettingsService has no file
    // watcher), so RequestRedraw reloads the file only after a Changed event or on the first
    // draw; idle stats ticks reuse the last sanitized snapshot instead of reading settings.json.
    // Appearance chỉ đổi qua update settings trong app (AppSettingsService không có file
    // watcher), nên RequestRedraw chỉ đọc lại file sau event Changed hoặc lần vẽ đầu; tick
    // thống kê nhàn rỗi tái dùng snapshot đã sanitize thay vì đọc settings.json.
    private bool _appearanceStale = true;
    private (int W, int H) _lastDrawnContentSize;
    private bool _wallpaperDrawn;
    private (int Revision, int Width, int Height, string Glass, int Blur)? _wallpaperLoadKey;
    private bool _disposed;

    /// <summary>
    /// Creates the service and subscribes to the pipeline, settings and stats change events plus
    /// the host's two window intents (<see cref="IMenuWindowHost.PanelClicked"/> and
    /// <see cref="IMenuWindowHost.DragFinished"/>).
    /// Tạo service và đăng ký event thay đổi của pipeline, cài đặt và thống kê cùng hai intent cửa
    /// sổ của host (<see cref="IMenuWindowHost.PanelClicked"/> và <see cref="IMenuWindowHost.DragFinished"/>).
    /// </summary>
    /// <param name="settings">Settings store — every intent persists through it immediately. Nơi lưu cài đặt — mỗi intent lưu qua nó ngay.</param>
    /// <param name="sourceSelections">Coordinator that serializes source apply and rollback across surfaces. Điều phối viên nối tiếp việc áp dụng và rollback nguồn giữa các bề mặt.</param>
    /// <param name="overlay">Overlay toggle surface (the local game overlay window). Bề mặt bật/tắt lớp phủ (cửa sổ overlay game local).</param>
    /// <param name="pipeline">Pipeline control surface. Bề mặt điều khiển pipeline.</param>
    /// <param name="host">Menu window host (layered, non-activating). Host cửa sổ menu (layered, không kích hoạt).</param>
    /// <param name="notifier">Shared error-notification route (in-app toast or tray balloon). Đường thông báo lỗi dùng chung (toast trong app hoặc balloon tray).</param>
    /// <param name="stats">Shared run statistics feeding the stats block. Thống kê chạy dùng chung cho vùng thống kê.</param>
    /// <param name="L">Localized string table. Bảng chuỗi đã dịch.</param>
    /// <param name="log">Logger. Bộ ghi log.</param>
    /// <param name="redrawInterval">Minimum gap between two draws (leading edge); null selects 66 ms. Khoảng tối thiểu giữa hai lần vẽ (leading-edge); null chọn 66 ms.</param>
    /// <param name="wallpaperStore">Optional prepared wallpaper store used by the native material cache; null keeps base-only tests and hosts. Store wallpaper đã chuẩn bị cho cache vật liệu native; null giữ host/test chỉ vẽ nền.</param>
    /// <param name="wallpaperLog">Logger for the owned wallpaper cache. Logger cho wallpaper cache thuộc sở hữu service.</param>
    public FloatingMenuService(AppSettingsService settings, SourceSelectionCoordinator sourceSelections,
        IOverlayToggle overlay, IPipelineControl pipeline,
        IMenuWindowHost host, AppNotifier notifier, RunStats stats, I18nService L,
        ILogger<FloatingMenuService> log, TimeSpan? redrawInterval = null,
        IWallpaperStore? wallpaperStore = null, ILogger<WallpaperRenderCache>? wallpaperLog = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(sourceSelections);
        ArgumentNullException.ThrowIfNull(overlay);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(notifier);
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(L);
        ArgumentNullException.ThrowIfNull(log);

        _settings = settings;
        _sourceSelections = sourceSelections;
        _overlay = overlay;
        _pipeline = pipeline;
        _host = host;
        _notifier = notifier;
        _stats = stats;
        _L = L;
        _log = log;
        _redrawInterval = redrawInterval ?? DefaultRedrawInterval;
        if (wallpaperStore is not null)
        {
            _wallpaperCache = new WallpaperRenderCache(wallpaperStore,
                wallpaperLog ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<WallpaperRenderCache>.Instance);
        }

        _pipeline.RuntimeChanged += OnRuntimeChanged;
        _pipeline.PipelineStateChanged += OnPipelineLoopChanged;
        _settings.Changed += OnSettingsChanged;
        _stats.Changed += OnStatsChanged;
        // Host click/drag intents arrive on the overlay worker thread; without these two lines every
        // menu click and drag fell into the void (the host raised, nobody listened).
        // Intent click/kéo từ host đến trên worker thread overlay; thiếu hai dòng này mọi click và
        // thao tác kéo menu rơi vào hư không (host phát, không ai nghe).
        _host.PanelClicked += OnPanelClicked;
        _host.DragFinished += OnDragFinished;
    }

    /// <summary>Whether the menu window is currently shown (not merely created). Cửa sổ menu đang được hiện hay không (chưa phải chỉ đã tạo).</summary>
    public bool IsVisible { get { lock (_gate) return _visible; } }

    /// <summary>
    /// The MenuState snapshot of the most recent draw, or null before the first one (test seam).
    /// Snapshot MenuState của lần vẽ gần nhất, hoặc null trước lần đầu (điểm cho test).
    /// </summary>
    internal MenuState? LastDrawnState { get; private set; }

    /// <summary>
    /// The redraw clock the leading-edge throttle reads; tests replace it with a virtual one.
    /// Production uses UtcNow. Đồng hồ mà throttle leading-edge đọc; test thay bằng đồng hồ ảo.
    /// Production dùng UtcNow.
    /// </summary>
    internal Func<DateTime> DrawClock { get; set; } = () => DateTime.UtcNow;

    /// <summary>
    /// Test seam for the monitor work areas: when non-null, Start() uses these instead of querying
    /// user32. Production leaves it null. Điểm cho test các work area của monitor: khi khác null,
    /// Start() dùng chúng thay vì truy vấn user32. Production để null.
    /// </summary>
    internal (int Left, int Top, int Right, int Bottom)[]? WorkAreasOverride { get; set; }

    /// <summary>
    /// Start-up hook: creates the menu window (idempotent) and shows it at the persisted position —
    /// or the default top-right spot when none is stored — whenever FloatingMenuOn is set.
    /// Hook khởi động: tạo cửa sổ menu (idempotent) và hiện nó tại vị trí đã lưu — hoặc vị trí mặc
    /// định góc trên phải khi chưa có — khi FloatingMenuOn đang bật.
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _workAreas = WorkAreasOverride ?? QueryMonitorWorkAreas(); // real areas once at start-up
            _host.CreateMenu(); // the window exists even when the menu starts hidden (idempotent)
            // Win32OverlayHost never throws out of CreateMenu — a worker-thread fault or the ≤5 s wait
            // timing out is swallowed into its Debug.WriteLine — and ShowMenu then no-ops on a 0 hwnd, so
            // without this check the menu would silently never appear with nothing in the app log.
            // Win32OverlayHost không bao giờ ném ra khỏi CreateMenu — lỗi worker thread hay lần chờ ≤5 s
            // bị nuốt vào Debug.WriteLine của host — và ShowMenu sau đó no-op khi hwnd = 0, nên nếu không
            // có check này menu sẽ im lặng không hiện mà log app trống trơn.
            if (!_host.MenuCreated)
            {
                _log.LogWarning(
                    "Floating menu window not created: the overlay worker thread \"ReTranOverlayHost\" did not create the \"ReTranMenu\" window within its 5 s wait (CreateMenu never throws); the menu will stay invisible — see Debug output for the host failure. Cửa sổ menu nổi không được tạo: worker thread overlay \"ReTranOverlayHost\" đã không tạo cửa sổ \"ReTranMenu\" trong lần chờ 5 giây (CreateMenu không bao giờ ném lỗi); menu sẽ không hiện — xem output Debug để biết lỗi của host.");
            }
            if (_settings.Load().FloatingMenuOn) ShowLocked(); // show only when the switch is on
        }
    }

    /// <summary>
    /// Shows or hides the floating menu, persisting FloatingMenuOn either way. Used by both the app
    /// switch and the tray item.
    /// Hiện hoặc ẩn menu nổi, lưu FloatingMenuOn trong cả hai trường hợp. Dùng chung bởi switch app
    /// và mục tray.
    /// </summary>
    /// <param name="on">Desired visibility. Trạng thái hiện mong muốn.</param>
    public void SetEnabled(bool on)
    {
        lock (_gate)
        {
            if (_disposed || _visible == on) return;
            if (on) ShowLocked(); else HideLocked();
            Persist(s => s with { FloatingMenuOn = on });
        }
    }

    /// <summary>
    /// Toggles the menu's visibility (tray "Show/hide floating menu").
    /// Bật/tắt việc hiện menu nổi (mục tray "Hiện/ẩn menu nổi").
    /// </summary>
    /// <returns>The new visibility state. Trạng thái hiện mới.</returns>
    public bool ToggleVisible()
    {
        lock (_gate)
        {
            if (_disposed) return _visible;
            if (_visible) HideLocked(); else ShowLocked();
            Persist(s => s with { FloatingMenuOn = _visible });
            return _visible;
        }
    }

    /// <summary>
    /// Runs the phase-driven primary runtime action: start Core for a stopped or failed runtime, run
    /// the preview session when ready or paused, or pause the full session when running.
    /// Thực hiện thao tác runtime chính theo phase: khởi động Core khi đã dừng hoặc lỗi, chạy phiên
    /// preview khi đã sẵn sàng hoặc tạm dừng, hoặc tạm dừng phiên đầy đủ khi đang chạy.
    /// </summary>
    /// <returns>A task that completes when the action finishes or reports a handled failure. Task hoàn tất khi thao tác kết thúc hoặc báo lỗi đã xử lý.</returns>
    internal async Task PrimaryActionAsync()
    {
        PipelineRuntimePhase phase;
        string? refuse = null;
        SourceSelection? selection = null;
        lock (_gate)
        {
            if (_disposed) return;
            PipelineRuntimeSnapshot runtime = _pipeline.Runtime;
            phase = runtime.Phase;
            if (runtime.IsBusy || phase is PipelineRuntimePhase.Starting or PipelineRuntimePhase.Stopping) return;
            if (phase is not (PipelineRuntimePhase.Ready or PipelineRuntimePhase.Running or PipelineRuntimePhase.Paused))
            {
                AppSettings s = _settings.Load();
                if (s.SourceUseWindow && string.IsNullOrWhiteSpace(s.SourceHwnd))
                {
                    // D10: a stale window source must never silently fall back to monitor 0.
                    // D10: nguồn cửa sổ cũ không được âm thầm rơi về màn hình 0.
                    refuse = _L["menu.error.noWindow"];
                }
                else
                {
                    selection = new SourceSelection(s.SourceUseWindow, s.SourceMonitor,
                        s.SourceUseWindow ? s.SourceHwnd : null);
                }
            }
        }

        if (refuse is not null)
        {
            lock (_gate) { if (!_disposed) SetError(refuse); }
            return;
        }

        try
        {
            if (phase is PipelineRuntimePhase.Ready or PipelineRuntimePhase.Paused)
                await _pipeline.RunAsync(CancellationToken.None).ConfigureAwait(false);
            else if (phase == PipelineRuntimePhase.Running)
                await _pipeline.PauseAsync(CancellationToken.None).ConfigureAwait(false);
            else
                await _pipeline.StartCoreAsync(selection!, CancellationToken.None).ConfigureAwait(false);
        }
        catch (RpcException ex) when (!PipelineController.IsOcrModelMissing(ex))
        {
            // A failed action keeps the error line drawn — only the success path below clears it.
            // Thao tác thất bại giữ dòng lỗi trên panel — chỉ nhánh thành công bên dưới mới xóa nó.
            lock (_gate) { if (!_disposed) SetError(_L.Fmt("menu.error.startFailed", ex.Message)); }
            return;
        }
        catch (RpcException ex) when (PipelineController.IsOcrModelMissing(ex))
        {
            // Friendly detail: the pinned key set has no dedicated model-missing string yet, so the
            // placeholder value is a hardcoded Vietnamese sentence until the post-Task-21 i18n pass.
            // Chi tiết thân thiện: bộ key ghim chưa có chuỗi riêng cho thiếu model nên giá trị chỗ đặt
            // là câu tiếng Việt hardcode đến lượt i18n sau Task 21.
            lock (_gate) { if (!_disposed) SetError(_L.Fmt("menu.error.startFailed", "model OCR chưa được cài")); }
            return;
        }
        catch (OperationCanceledException)
        {
            // Cancelled action (shutdown, user cancel): no error line, no notification.
            // Thao tác bị hủy (app thoát, người dùng hủy): không dòng lỗi, không thông báo.
            return;
        }
        catch (Exception ex)
        {
            // A menu click must never take the worker thread down with an unobserved task exception.
            // Một cú click menu không được kéo sập worker thread bằng task exception không quan sát.
            _log.LogWarning(ex, "Pipeline primary action failed.");
            lock (_gate) { if (!_disposed) SetError(_L.Fmt("menu.error.startFailed", ex.Message)); }
            return;
        }

        lock (_gate)
        {
            if (_disposed) return;
            _errorLine = null; // reached only on success — a successful intent clears the previous error line
            RequestRedraw();
        }
    }

    /// <summary>
    /// Restarts the current session in place through the shared controller.
    /// Khởi động lại phiên hiện tại tại chỗ thông qua controller dùng chung.
    /// </summary>
    /// <returns>A task that completes when the restart finishes or reports a handled failure. Task hoàn tất khi việc khởi động lại kết thúc hoặc báo lỗi đã xử lý.</returns>
    internal async Task RestartActionAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            PipelineRuntimeSnapshot runtime = _pipeline.Runtime;
            if (runtime.IsBusy || runtime.Phase is PipelineRuntimePhase.Starting or PipelineRuntimePhase.Stopping) return;
        }

        try
        {
            await _pipeline.RestartAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Pipeline restart failed.");
            lock (_gate) { if (!_disposed) SetError(_L.Fmt("menu.error.startFailed", ex.Message)); }
            return;
        }

        lock (_gate)
        {
            if (_disposed) return;
            _errorLine = null;
            RequestRedraw();
        }
    }

    /// <summary>
    /// Stops the current session and Core through the shared controller. Failures are logged and
    /// surfaced through the menu error line and shared notifier; the runtime snapshot remains the
    /// source of truth for the next draw.
    /// Dừng phiên hiện tại và Core thông qua controller dùng chung. Lỗi được log và đưa lên dòng lỗi
    /// của menu cùng đường thông báo dùng chung; ảnh chụp runtime vẫn là nguồn sự thật cho lần vẽ kế tiếp.
    /// </summary>
    /// <returns>A task that completes when the stop attempt finishes. Task hoàn tất khi nỗ lực dừng kết thúc.</returns>
    internal async Task StopActionAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            PipelineRuntimeSnapshot runtime = _pipeline.Runtime;
            if (runtime.IsBusy || runtime.Phase == PipelineRuntimePhase.Stopping) return;
        }

        bool ok = false;
        string? error = null;
        try
        {
            await _pipeline.StopAsync(CancellationToken.None).ConfigureAwait(false);
            ok = true;
        }
        catch (RpcException ex)
        {
            _log.LogWarning(ex, "Pipeline stop RPC failed.");
            error = _L.Fmt("deck.error.stop", ex.Message);
        }
        catch (OperationCanceledException)
        {
            ok = true; // cancellation is not a failure
        }
        catch (Exception ex)
        {
            // PipelineController wraps an unacknowledged core.stop as InvalidOperationException; this
            // fire-and-forget action must observe it instead of escaping into the host event pump.
            // PipelineController bọc core.stop không được xác nhận thành InvalidOperationException;
            // action fire-and-forget này phải quan sát được lỗi thay vì thoát vào host event pump.
            _log.LogWarning(ex, "Pipeline stop failed.");
            error = _L.Fmt("deck.error.stop", ex.Message);
        }

        lock (_gate)
        {
            if (_disposed) return;
            if (ok) _errorLine = null;
            else if (error is not null) SetError(error);
            RequestRedraw();
        }
    }

    /// <summary>
    /// Toggles the local game overlay through the overlay service. No-op (no error) while the
    /// pipeline is not running — the control is disabled per spec §7.1.
    /// Bật/tắt lớp phủ game local qua service overlay. No-op (không báo lỗi) khi pipeline chưa chạy —
    /// control bị vô hiệu theo spec §7.1.
    /// </summary>
    public void ToggleOverlay()
    {
        bool running;
        lock (_gate)
        {
            if (_disposed) return;
            running = _pipeline.Runtime.Phase == PipelineRuntimePhase.Running;
        }
        if (!running) return;

        // Deliberately OUTSIDE the gate: IsEnabled's getter and SetEnabled both take the overlay service's
        // own gate, and its save fires settings.Changed synchronously back into our RequestRedraw —
        // holding ours across that call would form an ABBA lock pair (menu gate ↔ overlay gate).
        // Cố ý NGOÀI gate: cả getter IsEnabled lẫn SetEnabled đều lấy gate riêng của service overlay, và
        // lần lưu của nó phát settings.Changed đồng bộ trở lại RequestRedraw của chúng ta — giữ gate của
        // mình xuyên suốt lời gọi ấy sẽ tạo cặp khóa ABBA (gate menu ↔ gate overlay).
        _overlay.SetEnabled(!_overlay.IsEnabled);
    }

    /// <summary>
    /// Cycles the destination language through the pinned list, persists the choice and replaces an
    /// existing session in place.
    /// Quay vòng ngôn ngữ đích qua danh sách ghim, lưu lựa chọn và thay thế tại chỗ phiên hiện có.
    /// </summary>
    /// <param name="forward">True for the next code, false for the previous (wrapping at both ends). True cho mã kế tiếp, false cho mã trước (vòng lại ở cả hai đầu).</param>
    /// <returns>A task that completes after persistence and any in-place replacement finish. Task hoàn tất sau khi lưu và thay thế tại chỗ (nếu có).</returns>
    public Task CycleDst(bool forward) => ApplyQuickSettingAsync(QuickSetting.Dst, forward ? 1 : -1);

    /// <summary>
    /// Cycles the source language through the pinned list, persists the choice and replaces an
    /// existing session in place.
    /// Quay vòng ngôn ngữ nguồn qua danh sách ghim, lưu lựa chọn và thay thế tại chỗ phiên hiện có.
    /// </summary>
    /// <param name="forward">True for the next code, false for the previous (wrapping at both ends). True cho mã kế tiếp, false cho mã trước (vòng lại ở cả hai đầu).</param>
    /// <returns>A task that completes after persistence and any in-place replacement finish. Task hoàn tất sau khi lưu và thay thế tại chỗ (nếu có).</returns>
    public Task CycleSrc(bool forward) => ApplyQuickSettingAsync(QuickSetting.Src, forward ? 1 : -1);

    /// <summary>
    /// Steps the OCR cadence by <paramref name="delta"/> clamped to 1..60, persists the value and
    /// replaces an existing session in place.
    /// Bước nhịp OCR theo delta, kẹp 1..60, lưu giá trị và thay thế tại chỗ phiên hiện có.
    /// </summary>
    /// <param name="delta">Change in frames per second (positive or negative). Thay đổi khung/giây (dương hoặc âm).</param>
    /// <returns>A task that completes after persistence and any in-place replacement finish. Task hoàn tất sau khi lưu và thay thế tại chỗ (nếu có).</returns>
    public Task StepOcrFps(int delta) => ApplyQuickSettingAsync(QuickSetting.OcrFps, delta);

    /// <summary>
    /// Steps the capture cadence by <paramref name="delta"/> clamped to 1..60, persists the value and
    /// replaces an existing session in place.
    /// Bước nhịp chụp theo delta, kẹp 1..60, lưu giá trị và thay thế tại chỗ phiên hiện có.
    /// </summary>
    /// <param name="delta">Change in frames per second (positive or negative). Thay đổi khung/giây (dương hoặc âm).</param>
    /// <returns>A task that completes after persistence and any in-place replacement finish. Task hoàn tất sau khi lưu và thay thế tại chỗ (nếu có).</returns>
    public Task StepCaptureFps(int delta) => ApplyQuickSettingAsync(QuickSetting.CaptureFps, delta);

    /// <summary>
    /// Toggles multi-line OCR merging, persists the choice and replaces an existing session in place.
    /// Bật/tắt gộp nhiều dòng OCR, lưu lựa chọn và thay thế tại chỗ phiên hiện có.
    /// </summary>
    /// <returns>A task that completes after persistence and any in-place replacement finish. Task hoàn tất sau khi lưu và thay thế tại chỗ (nếu có).</returns>
    public Task ToggleMergeLines() => ApplyQuickSettingAsync(QuickSetting.MergeLines);

    /// <summary>
    /// Opens or closes the stats number block under the Stats row (session-only, not persisted).
    /// Mở/đóng vùng số thống kê dưới row Thống kê (chỉ trong phiên, không lưu file).
    /// </summary>
    public void ToggleStats()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _errorLine = null;
            _statsOpen = !_statsOpen;
            RequestRedraw();
        }
    }

    private enum QuickSetting
    {
        Dst,
        Src,
        OcrFps,
        CaptureFps,
        MergeLines
    }

    private async Task ApplyQuickSettingAsync(QuickSetting setting, int amount = 0)
    {
        await _quickSettingGate.WaitAsync().ConfigureAwait(false);
        try
        {
            try
            {
                AppSettings? previous = null;
                AppSettings updated;
                bool hasSession;
                SourceSelection? activeSource = null;
                lock (_gate)
                {
                    if (_disposed) return;
                    _errorLine = null;
                    try
                    {
                        updated = _settings.Update(current =>
                        {
                            previous = current;
                            return BuildQuickSetting(setting, amount, current);
                        });
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "Could not persist floating-menu quick setting.");
                        SetError(_L["settings.status.saveFailed"]);
                        return;
                    }

                    PipelineRuntimeSnapshot runtime = _pipeline.Runtime;
                    hasSession = runtime.ActiveSource is not null
                        && runtime.Phase is PipelineRuntimePhase.Ready
                            or PipelineRuntimePhase.Running
                            or PipelineRuntimePhase.Paused;
                    activeSource = runtime.ActiveSource;
                }

                if (!hasSession)
                {
                    lock (_gate)
                    {
                        if (_disposed) return;
                        _errorLine = null;
                        RequestRedraw();
                    }
                    return;
                }

                try
                {
                    await _pipeline.ReplaceSourceAsync(activeSource!, CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    lock (_gate)
                    {
                        if (_disposed) return;
                        bool rollbackPersisted = RestoreQuickSetting(setting, previous!, updated);
                        if (rollbackPersisted) _errorLine = null;
                        else SetError(_L["settings.status.saveFailed"]);
                        RequestRedraw(force: true);
                    }
                    return;
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Pipeline quick-setting replacement failed.");
                    lock (_gate)
                    {
                        if (_disposed) return;
                        bool rollbackPersisted = RestoreQuickSetting(setting, previous!, updated);
                        string detail = ex.Message;
                        if (!rollbackPersisted) detail += " " + _L["settings.status.saveFailed"];
                        SetError(_L.Fmt("deck.error.replaceSource", detail));
                    }
                    return;
                }

                lock (_gate)
                {
                    if (_disposed) return;
                    _errorLine = null;
                    RequestRedraw();
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Floating-menu quick setting failed.");
                ReportQuickSettingFailure(ex);
            }
        }
        finally
        {
            _quickSettingGate.Release();
        }
    }

    private static AppSettings BuildQuickSetting(QuickSetting setting, int amount, AppSettings current) => setting switch
    {
        QuickSetting.Dst => current with
        {
            Dst = DstCodes[FloatingMenuLayout.CycleIndex(DstCodes, current.Dst, amount > 0)]
        },
        QuickSetting.Src => current with
        {
            Src = SrcCodes[FloatingMenuLayout.CycleIndex(SrcCodes, current.Src, amount > 0)]
        },
        QuickSetting.OcrFps => current with
        {
            OcrFps = FloatingMenuLayout.ClampFps(current.OcrFps + amount)
        },
        QuickSetting.CaptureFps => current with
        {
            CaptureFps = FloatingMenuLayout.ClampFps(current.CaptureFps + amount)
        },
        QuickSetting.MergeLines => current with { OcrMergeLines = !current.OcrMergeLines },
        _ => throw new ArgumentOutOfRangeException(nameof(setting), setting, null)
    };

    private bool RestoreQuickSetting(QuickSetting setting, AppSettings previous, AppSettings requested)
    {
        try
        {
            _settings.Update(current => setting switch
            {
                QuickSetting.Dst when current.Dst == requested.Dst => current with { Dst = previous.Dst },
                QuickSetting.Src when current.Src == requested.Src => current with { Src = previous.Src },
                QuickSetting.OcrFps when current.OcrFps == requested.OcrFps => current with { OcrFps = previous.OcrFps },
                QuickSetting.CaptureFps when current.CaptureFps == requested.CaptureFps => current with { CaptureFps = previous.CaptureFps },
                QuickSetting.MergeLines when current.OcrMergeLines == requested.OcrMergeLines => current with { OcrMergeLines = previous.OcrMergeLines },
                _ => current
            });
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not restore the committed floating-menu quick setting.");
            return false;
        }
    }

    private void ReportQuickSettingFailure(Exception exception)
    {
        try
        {
            // SetError's contract is "caller holds _gate" — every other caller does; the
            // outer-catch path arrives from a background task without it.
            // Contract của SetError là "caller giữ _gate" — mọi caller khác đều giữ; đường
            // outer-catch này đến từ background task nên không giữ.
            lock (_gate)
            {
                if (!_disposed) SetError(_L.Fmt("menu.error.quickSettingFailed", exception.Message));
            }
        }
        catch (Exception reportException)
        {
            _log.LogWarning(reportException, "Floating-menu quick-setting error report failed.");
        }
    }

    /// <summary>
    /// Fetches the capturable sources (the ONLY caller of ListSourcesAsync within the menu — spec D11;
    /// Home.razor also calls it once at page load), builds the menu list and opens it under the Source row.
    /// Lấy các nguồn có thể capture (caller duy nhất của ListSourcesAsync TRONG MENU — spec D11;
    /// Home.razor cũng gọi một lần khi tải trang), dựng danh sách và mở nó dưới row Nguồn.
    /// </summary>
    public async Task OpenSourceListAsync()
    {
        try
        {
            var (monitors, windows) = await _pipeline.ListSourcesAsync(CancellationToken.None).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed) return;
                _errorLine = null;
                // Monitor labels go through i18n (menu.source.monitor) so the list matches the active
                // language; window labels are built by the layout and never localized.
                // Label màn hình qua i18n (menu.source.monitor) để danh sách khớp ngôn ngữ hiện tại; label
                // cửa sổ do layout dựng và không bao giờ được dịch.
                _sources = FloatingMenuLayout.BuildSources(monitors, windows, i => _L.Fmt("menu.source.monitor", i + 1));
                _sourceListOpen = true;
                RequestRedraw();
            }
        }
        catch (RpcException ex)
        {
            // Interim: the pinned key set has no list-failure string yet — the start-failure line
            // carries the wire message until the post-Task-21 i18n pass.
            // Tạm thời: bộ key ghim chưa có chuỗi lỗi-liệt kê nên dùng dòng lỗi-start kèm thông điệp
            // trên wire đến lượt i18n sau Task 21.
            _log.LogWarning(ex, "ListSources failed.");
            lock (_gate) { if (!_disposed) SetError(_L.Fmt("menu.error.startFailed", ex.Message)); }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Selects a capture source from the open list. The source triple is persisted first; when a Core
    /// session exists the controller replaces the session in place, otherwise the persisted value is
    /// the pending source for the next start. Failure or cancellation restores the committed source.
    /// Chọn nguồn capture từ danh sách đang mở. Bộ ba nguồn được lưu trước; khi đã có phiên Core,
    /// controller thay phiên tại chỗ, nếu không giá trị đã lưu là nguồn chờ cho lần start kế tiếp.
    /// Thất bại hoặc hủy sẽ khôi phục nguồn đã commit.
    /// </summary>
    /// <param name="item">The chosen source item. Mục nguồn được chọn.</param>
    /// <returns>A task that completes when persistence and any in-place replacement finish. Task hoàn tất khi việc lưu và thay thế tại chỗ (nếu có) kết thúc.</returns>
    internal async Task SelectSourceAsync(SourceItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        await _sourceSelections.RunExclusiveAsync(async () =>
        {
            SourceSelection requested;
            AppSettings snapshot;
            bool hasSession;
            lock (_gate)
            {
                if (_disposed) return;
                if (_pipeline.Runtime.IsBusy)
                {
                    // Another lifecycle action owns the session gate; keep the list open for a later try.
                    RequestRedraw();
                    return;
                }
                snapshot = _settings.Load();
                PipelineRuntimeSnapshot runtime = _pipeline.Runtime;
                hasSession = runtime.ActiveSource is not null
                    && (runtime.Phase is PipelineRuntimePhase.Ready
                        or PipelineRuntimePhase.Running
                        or PipelineRuntimePhase.Paused);
                requested = item.IsMonitor
                    ? new SourceSelection(false, item.Id, null)
                    : new SourceSelection(true, 0, item.HwndHex);
                _errorLine = null;
                _sourceListOpen = false;

                try
                {
                    _sourceSelections.Persist(requested);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.LogWarning(ex, "Could not persist floating-menu source selection.");
                    SetError(_L["settings.status.saveFailed"]);
                    return;
                }
            }

            if (!hasSession) return;

            try
            {
                await _pipeline.ReplaceSourceAsync(requested, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    if (_disposed) return;
                    SourceSelectionRestoreResult restore = RestoreSourceSettings(snapshot, requested);
                    if (restore == SourceSelectionRestoreResult.Failed)
                        SetError(_L["settings.status.saveFailed"]);
                    else
                        _errorLine = null;
                    RequestRedraw(force: true);
                }
                return;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Pipeline source replacement failed.");
                lock (_gate)
                {
                    if (_disposed) return;
                    SourceSelectionRestoreResult restore = RestoreSourceSettings(snapshot, requested);
                    string detail = ex.Message;
                    if (restore == SourceSelectionRestoreResult.Failed)
                        detail += " " + _L["settings.status.saveFailed"];
                    SetError(_L.Fmt("deck.error.replaceSource", detail));
                }
                return;
            }

            lock (_gate)
            {
                if (_disposed) return;
                _errorLine = null;
                RequestRedraw();
            }
        });
    }

    /// <summary>Restores the committed source triple only when no newer source selection won. Chỉ khôi phục bộ ba nguồn đã commit khi không có lựa chọn mới hơn.</summary>
    /// <param name="snapshot">Settings read before the optimistic source write. Cài đặt đọc trước khi ghi nguồn lạc quan.</param>
    /// <param name="written">Source persisted by this operation. Nguồn đã được thao tác này lưu.</param>
    /// <returns>The compare-and-restore outcome. Kết quả so sánh và khôi phục.</returns>
    private SourceSelectionRestoreResult RestoreSourceSettings(AppSettings snapshot, SourceSelection written) // caller holds _gate
    {
        SourceSelectionRestoreResult result = _sourceSelections.RestoreIfUnchanged(snapshot, written);
        if (result == SourceSelectionRestoreResult.Failed)
            _log.LogWarning("Could not restore the committed floating-menu source after replacement failure.");
        return result;
    }

    /// <summary>
    /// "Turn off floating menu" row: hides the window and persists FloatingMenuOn=false.
    /// Row "Tắt menu nổi": ẩn cửa sổ và lưu FloatingMenuOn=false.
    /// </summary>
    public void CloseMenu() => SetEnabled(false);

    /// <summary>
    /// Handles a click inside the panel (host event, PANEL coordinates): converts to window
    /// coordinates by adding the shadow margin, hit-tests and dispatches the matching intent. A chip
    /// click expands and persists; null hits (inert zones) are ignored.
    /// Xử lý click trong panel (event host, TOẠ ĐỘ PANEL): đổi sang toạ độ window bằng cách cộng viền
    /// shadow, hit-test và dispatch intent khớp. Click chip thì mở rộng và lưu; hit null (vùng trơ) bị bỏ qua.
    /// </summary>
    /// <param name="x">Click X in panel coordinates (origin = panel top-left). Toạ độ X click trong hệ panel (gốc = góc trên trái panel).</param>
    /// <param name="y">Click Y in panel coordinates. Toạ độ Y click trong hệ panel.</param>
    public void OnPanelClicked(int x, int y)
    {
        // The Overlay row is dispatched AFTER the gate (flag → call below): ToggleOverlay chains into
        // the overlay service's gate and its save fires settings.Changed synchronously back into
        // RequestRedraw, which needs our gate — calling it while we hold ours would form the ABBA
        // pair (menu gate ↔ overlay gate) with whichever thread is mid-save in the overlay service.
        // Row Lớp phủ được dispatch SAU gate (cờ → gọi bên dưới): ToggleOverlay nối vào gate của
        // service overlay và lần lưu của nó phát settings.Changed đồng bộ trở lại RequestRedraw cần
        // gate của ta — gọi nó trong lúc ta đang giữ gate sẽ tạo cặp ABBA (gate menu ↔ gate overlay)
        // với bất kỳ thread nào đang lưu giữa chừng trong service overlay.
        bool toggleOverlay = false;
        Func<Task>? quickSetting = null;
        lock (_gate)
        {
            if (_disposed || !_visible) return;
            // Interpret the click against what the user can SEE: a throttled draw may leave the painted
            // panel behind the internal state (e.g. an opened source list whose frame was dropped), and
            // hit-testing fresh state would dispatch to rows that were never painted.
            // Đọc cú click theo đúng thứ NGƯỜI DÙNG THẤY: một lần vẽ bị throttle có thể để panel đã vẽ
            // tụt sau state nội bộ (vd danh sách nguồn mở mà khung hình bị bỏ), và hit-test state mới sẽ
            // dispatch vào các row chưa từng được vẽ.
            MenuState state = LastDrawnState ?? BuildState();
            MenuHit? hit = FloatingMenuLayout.HitTest(x + FloatingMenuLayout.ShadowMargin,
                y + FloatingMenuLayout.ShadowMargin, state);
            if (hit is null) return;

            switch (hit.Value.RowId)
            {
                case FloatingMenuLayout.Chip:
                    _errorLine = null;
                    Persist(s => s with { FloatingMenuCollapsed = false });
                    break;

                case FloatingMenuLayout.CollapseButton:
                    _errorLine = null;
                    Persist(s => s with { FloatingMenuCollapsed = true });
                    break;

                case FloatingMenuLayout.RowRuntime:
                    // Fire-and-forget on the worker thread: every action catches its own failures,
                    // so no exception escapes into the host's event dispatch.
                    // Gọi lửa-rồi-để trên worker thread: mọi action tự bắt lỗi của mình nên không
                    // exception nào thoát ra ngoài dispatch event của host.
                    _ = hit.Value.Zone switch
                    {
                        MenuZone.Primary => PrimaryActionAsync(),
                        MenuZone.Restart => RestartActionAsync(),
                        MenuZone.Stop => StopActionAsync(),
                        _ => Task.CompletedTask,
                    };
                    break;

                case FloatingMenuLayout.RowSource:
                    _ = OpenSourceListAsync();
                    break;

                case FloatingMenuLayout.RowOverlay:
                    toggleOverlay = true; // dispatched below, outside _gate — see the method's first remark
                    break;

                case FloatingMenuLayout.RowDst:
                    quickSetting = () => CycleDst(true);
                    break;

                case FloatingMenuLayout.RowSrc:
                    quickSetting = () => CycleSrc(true);
                    break;

                case FloatingMenuLayout.RowOcrFps:
                    if (hit.Value.Zone == MenuZone.Left) quickSetting = () => StepOcrFps(-1);
                    else if (hit.Value.Zone == MenuZone.Right) quickSetting = () => StepOcrFps(+1);
                    break;

                case FloatingMenuLayout.RowCaptureFps:
                    if (hit.Value.Zone == MenuZone.Left) quickSetting = () => StepCaptureFps(-1);
                    else if (hit.Value.Zone == MenuZone.Right) quickSetting = () => StepCaptureFps(+1);
                    break;

                case FloatingMenuLayout.RowMergeLines:
                    quickSetting = ToggleMergeLines;
                    break;

                case FloatingMenuLayout.RowStats:
                    ToggleStats();
                    break;

                case FloatingMenuLayout.RowCloseMenu:
                    CloseMenu();
                    break;

                default:
                    if (hit.Value.RowId >= FloatingMenuLayout.SourceItemBase)
                    {
                        int index = hit.Value.RowId - FloatingMenuLayout.SourceItemBase;
                        if (index < state.Sources.Count) _ = SelectSourceAsync(state.Sources[index]);
                    }
                    break;
            }
        }

        if (toggleOverlay) ToggleOverlay(); // outside _gate — the ABBA pair with the overlay service
        if (quickSetting is not null) _ = quickSetting(); // quick replacement also awaits RPC outside _gate
    }

    /// <summary>
    /// Handles the end of a drag (host event): clamps the new window position into the work area,
    /// persists FloatingMenuX/Y and repositions the window when the clamp moved it.
    /// Xử lý kết thúc kéo (event host): kẹp vị trí window mới vào work area, lưu FloatingMenuX/Y và
    /// đặt lại cửa sổ khi phép kẹp làm nó dịch chuyển.
    /// </summary>
    /// <param name="x">New window left edge in desktop physical pixels. Mép trái mới của window theo pixel vật lý desktop.</param>
    /// <param name="y">New window top edge in desktop physical pixels. Mép trên mới của window theo pixel vật lý desktop.</param>
    public void OnDragFinished(int x, int y)
    {
        lock (_gate)
        {
            if (_disposed || !_visible) return;
            // Re-query instead of trusting the Start() snapshot: a monitor plugged in after
            // start would clamp the drag back to the old monitor forever. WorkAreasOverride
            // (test seam) still wins. EnumDisplayMonitors is microseconds, not a hot path.
            // Truy vấn lại thay vì tin snapshot lúc Start(): cắm monitor sau khi khởi động sẽ
            // khiến drag bị kẹp ngược về monitor cũ mãi. WorkAreasOverride (đường test) vẫn
            // ưu tiên. EnumDisplayMonitors tốn microgiây, không phải hot path.
            (int cx, int cy) = FloatingMenuLayout.ClampPosition(
                x, y, _windowW, _windowH, WorkAreasOverride ?? QueryMonitorWorkAreas());
            _posX = cx;
            _posY = cy;
            Persist(s => s with { FloatingMenuX = cx, FloatingMenuY = cy });
            if (cx != x || cy != y)
                _host.ShowMenu(cx, cy, _windowW, _windowH); // the drag overshot the work area — clamp back
        }
    }

    /// <summary>
    /// Unsubscribes all change events and disposes the cached render surfaces. Idempotent.
    /// Hủy đăng ký mọi event thay đổi và dispose các bề mặt render đã cache. Idempotent.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _pipeline.RuntimeChanged -= OnRuntimeChanged;
            _pipeline.PipelineStateChanged -= OnPipelineLoopChanged;
            _settings.Changed -= OnSettingsChanged;
            _stats.Changed -= OnStatsChanged;
            _host.PanelClicked -= OnPanelClicked;
            _host.DragFinished -= OnDragFinished;
            foreach (SD.Bitmap[] pair in _surfaces.Values)
            {
                foreach (SD.Bitmap surface in pair) surface.Dispose();
            }
            _surfaces.Clear();
            _wallpaperCache?.Dispose();
        }
    }

    // All four change sources funnel into the same leading-edge-throttled redraw — none may bypass
    // it, that is the whole point of Review Focus #6 (redraw storm). Each handler isolates its own
    // failures: RunStats raises from a timer callback where an unobserved exception kills the process,
    // and a throwing subscriber on any source must not take down that source's pump.
    // Cả bốn nguồn thay đổi đều đổ về một đường redraw throttle leading-edge duy nhất — không nguồn
    // nào được phép bỏ qua nó, đó chính là ý của Review Focus #6 (bão redraw). Mỗi handler tự cách ly
    // lỗi của mình: RunStats phát từ callback timer, nơi exception không quan sát sẽ giết tiến trình,
    // và một subscriber ném lỗi trên bất kỳ nguồn nào cũng không được kéo sập vòng chạy của nguồn đó.
    private void OnRuntimeChanged() => SafeRequestRedraw("pipeline runtime change");
    private void OnPipelineLoopChanged(bool running, string? reason) => SafeRequestRedraw("pipeline loop change");
    private void OnSettingsChanged()
    {
        _appearanceStale = true;
        SafeRequestRedraw("settings change");
    }
    private void OnStatsChanged() => SafeRequestRedraw("stats change");

    /// <summary>
    /// Passive redraw with isolation: a throwing subscriber on any of the four change sources must not
    /// take down its pump (RunStats raises from a timer callback, where an exception kills the process).
    /// Redraw thụ động có cách ly: một subscriber ném lỗi trên bất kỳ nguồn đổi nào cũng không được kéo
    /// sập vòng chạy của nó (RunStats phát từ callback timer, nơi exception sẽ giết tiến trình).
    /// </summary>
    /// <param name="source">Name of the change source, for the log line. Tên nguồn thay đổi, để ghi log.</param>
    private void SafeRequestRedraw(string source)
    {
        try
        {
            RequestRedraw();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Passive floating-menu redraw skipped ({Source}).", source);
        }
    }

    /// <summary>
    /// Shows the menu at the persisted position (clamped into the work area) or the default spot —
    /// top-right of the primary monitor — sized to the current state, and paints the initial frame.
    /// The caller decides whether showing is wanted: Start() gates on FloatingMenuOn, SetEnabled and
    /// ToggleVisible have already made the call (re-showing after a hide must work even though the
    /// persisted flag still reads off).
    /// Hiện menu tại vị trí đã lưu (kẹp vào work area) hoặc vị trí mặc định — góc trên phải màn hình
    /// chính — đúng cỡ trạng thái hiện tại, và vẽ khung hình đầu tiên. Caller quyết định có nên hiện
    /// hay không: Start() tự kiểm tra FloatingMenuOn, SetEnabled và ToggleVisible đã tự quyết (hiện lại
    /// sau khi ẩn phải hoạt động dù cờ đã lưu vẫn đang off).
    /// </summary>
    private void ShowLocked() // caller holds _gate — the caller has already decided to show
    {
        if (_visible) return;
        AppSettings s = _settings.Load();

        MenuState state = BuildState(s);
        var (w, h) = FloatingMenuLayout.WindowSize(state);
        var (x, y) = s.FloatingMenuX is int px && s.FloatingMenuY is int py
            ? FloatingMenuLayout.ClampPosition(px, py, w, h, _workAreas)
            : FloatingMenuLayout.DefaultPosition(w, h, _workAreas[0]); // primary monitor first

        _visible = true;
        _posX = x;
        _posY = y;
        _windowW = w; // ShowMenu below already sized the window — DrawLocked must not re-issue it
        _windowH = h;
        _host.ShowMenu(x, y, w, h);
        DrawLocked(state, s); // a just-shown window must not be blank — bypasses the throttle
    }

    /// <summary>Hides the menu window without destroying it. Ẩn cửa sổ menu mà không hủy nó.</summary>
    private void HideLocked() // caller holds _gate
    {
        if (!_visible) return;
        _visible = false;
        _host.HideMenu();
    }

    /// <summary>
    /// Leading-edge throttle: the first event after a draw paints immediately; every event inside
    /// <see cref="_redrawInterval"/> of it is dropped. No trailing timer exists — if state changes
    /// again later, that change's own event redraws. A fresh snapshot identical to the last DRAWN one
    /// is skipped without painting or moving the throttle anchor, so a per-second stats tick with
    /// unchanged numbers costs a record comparison, not a GDI+ render plus host push. The explicit
    /// error path may force its final frame because losing that user-facing result is worse than one
    /// extra draw.
    /// Throttle leading-edge: sự kiện đầu sau một lần vẽ vẽ ngay; mọi sự kiện nằm trong cửa sổ
    /// _redrawInterval kế đó bị bỏ. Không có trailing timer — nếu state đổi lại sau đó, chính sự kiện
    /// của lần đổi ấy sẽ vẽ. Snapshot mới trùng snapshot đã vẽ gần nhất bị bỏ qua mà không vẽ và không
    /// dời mốc throttle, nên tick thống kê mỗi giây với số không đổi chỉ tốn một phép so record chứ
    /// không tốn render GDI+ cộng đẩy host. Đường lỗi rõ ràng có thể ép frame cuối vì bỏ mất kết quả
    /// quan trọng với người dùng tệ hơn một lần vẽ thêm.
    /// </summary>
    /// <param name="force">Bypass the leading-edge window for a mandatory final frame. Bỏ qua cửa sổ leading-edge cho frame cuối bắt buộc.</param>
    private void RequestRedraw(bool force = false)
    {
        lock (_gate)
        {
            if (_disposed || !_visible) return;
            DateTime now = DrawClock();
            if (!force && now - _lastDrawUtc < _redrawInterval) return;
            AppSettings appearance;
            if (_appearanceStale || _lastDrawnAppearance is null)
            {
                appearance = AppearanceRules.SanitizeAppearance(_settings.Load());
                _appearanceStale = false;
            }
            else
            {
                // shortcut: external hand-edits of settings.json surface on the next settings
                // event or any state change, not on unchanged idle ticks — no file watcher.
                // shortcut: sửa settings.json từ ngoài chỉ được nhận ở event settings kế hoặc
                // lần đổi state kế, không nhận trên tick nhàn rỗi — không có file watcher.
                appearance = _lastDrawnAppearance;
            }
            MenuState state = BuildState(appearance);
            var (_, _, contentW, contentH) = FloatingMenuLayout.PanelRect(state);
            bool materialChanged = _lastDrawnAppearance is null
                || _lastDrawnAppearance.AppearanceRevision != appearance.AppearanceRevision
                || !AppearanceRules.IsAppearanceEqual(_lastDrawnAppearance, appearance)
                || _lastDrawnContentSize != (contentW, contentH);
            bool needsWallpaper = WallpaperRenderCache.RequiresWallpaper(appearance);
            bool wallpaperReady = !needsWallpaper || _wallpaperCache is null
                || _wallpaperCache.IsReady(appearance, contentW, contentH);
            bool readinessChanged = needsWallpaper && wallpaperReady && !_wallpaperDrawn;
            if (state == LastDrawnState && !materialChanged && !readinessChanged) return;
            DrawLocked(state, appearance);
        }
    }

    /// <summary>
    /// Renders the state into a cached per-size surface and pushes it to the host, resizing the
    /// window in place when the state's size changed (stats block open/close, error line appearing).
    /// Vẽ state vào bề mặt cache theo cỡ và đẩy cho host, đổi cỡ window tại chỗ khi cỡ của state thay
    /// đổi (mở/đóng vùng thống kê, dòng lỗi xuất hiện).
    /// </summary>
    private void DrawLocked(MenuState state, AppSettings settings) // caller holds _gate
    {
        _lastDrawUtc = DrawClock(); // a real draw — anchor the throttle window here (initial paint included)
        AppSettings appearance = AppearanceRules.SanitizeAppearance(settings);
        var (w, h) = FloatingMenuLayout.WindowSize(state);
        if (w != _windowW || h != _windowH)
        {
            _windowW = w;
            _windowH = h;
            _host.ShowMenu(_posX, _posY, w, h);
        }

        var (_, _, contentW, contentH) = FloatingMenuLayout.PanelRect(state);
        bool needsWallpaper = WallpaperRenderCache.RequiresWallpaper(appearance);
        if (!needsWallpaper && _lastDrawnAppearance?.WallpaperAssetId is not null)
            _wallpaperCache?.Clear();
        using WallpaperRenderLease? wallpaper = needsWallpaper && _wallpaperCache is not null
            ? _wallpaperCache.Acquire(appearance, contentW, contentH)
            : null;
        bool wallpaperReady = !needsWallpaper || _wallpaperCache is null
            || _wallpaperCache.IsReady(appearance, contentW, contentH);
        if (needsWallpaper && !wallpaperReady) BeginWallpaperLoad(appearance, contentW, contentH);

        SD.Bitmap surface = GetSurface(w, h);
        using (SD.Graphics g = SD.Graphics.FromImage(surface))
        {
            g.SmoothingMode = SDD.SmoothingMode.AntiAlias;
            g.TextRenderingHint = SDT.TextRenderingHint.AntiAlias;
            g.Clear(SD.Color.Transparent);
            FloatingMenuRenderer.DrawMenu(g, state, w, h, _L, appearance, wallpaper?.Bitmap);
        }

        _host.DrawMenu(surface);
        LastDrawnState = state;
        _lastDrawnAppearance = appearance;
        _lastDrawnContentSize = (contentW, contentH);
        _wallpaperDrawn = needsWallpaper && wallpaperReady;
    }

    // De-duplicates only the exact cache key. A newer key gets its own queued request so the cache can
    // invalidate the older generation; the semaphore still permits only one decode/replacement surface.
    // The cache yields before store/decode work and completion re-enters the existing throttle.
    // Chỉ loại trùng đúng cache key. Request có key mới được queue để cache vô hiệu hóa generation cũ;
    // semaphore vẫn chỉ cho một decode/replacement surface. Cache yield trước store/decode và completion
    // quay lại throttle hiện có.
    private void BeginWallpaperLoad(AppSettings appearance, int contentW, int contentH)
    {
        if (_wallpaperCache is null) return;
        var key = (appearance.AppearanceRevision, contentW, contentH, appearance.AppearanceGlass,
            appearance.AppearanceGlass == "frosted" ? appearance.WallpaperBlur : 0);
        if (_wallpaperLoadKey == key) return;
        _wallpaperLoadKey = key;
        _ = PrepareWallpaperAsync(appearance, contentW, contentH, key);
    }

    private async Task PrepareWallpaperAsync(AppSettings appearance, int contentW, int contentH,
        (int Revision, int Width, int Height, string Glass, int Blur) key)
    {
        try
        {
            WallpaperRenderLease? prepared = await _wallpaperCache!.GetOrCreateAsync(
                appearance, contentW, contentH, CancellationToken.None).ConfigureAwait(false);
            // Readiness is signalled below; no background lease may block the next replacement.
            // Readiness được báo bên dưới; không có lease nền nào được chặn replacement kế tiếp.
            prepared?.Dispose();
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (OperationCanceledException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex,
                "Native floating-menu wallpaper preparation failed for revision {Revision}.",
                appearance.AppearanceRevision);
        }
        finally
        {
            lock (_gate)
            {
                if (_wallpaperLoadKey == key) _wallpaperLoadKey = null;
                if (!_disposed) SafeRequestRedraw("wallpaper preparation");
            }
        }
    }

    /// <summary>
    /// The host consumes bitmaps asynchronously on its worker thread, so a per-draw bitmap would be
    /// disposed before it was pushed (or leak if never disposed). Two alternating surfaces per
    /// window size are reused for the service's lifetime — the worker may still read the previous
    /// draw while the next one renders; at most a few sizes exist at once, so this costs a few
    /// hundred KB.
    /// Host tiêu thụ bitmap bất đồng bộ trên worker thread, nên bitmap vẽ-mỗi-lần sẽ bị dispose trước
    /// khi kịp đẩy (hoặc rò rỉ nếu không dispose). Hai bề mặt luân phiên cho mỗi cỡ window được tái
    /// sử dụng suốt tuổi thọ service — worker có thể vẫn đang đọc lần vẽ trước trong khi lần kế vẽ;
    /// số cỡ tồn tại cùng lúc chỉ vài cái nên chi phí chừng vài trăm KB.
    /// </summary>
    private SD.Bitmap GetSurface(int w, int h) // caller holds _gate
    {
        if (!_surfaces.TryGetValue((w, h), out var pair))
        {
            pair =
            [
                new SD.Bitmap(w, h, SDI.PixelFormat.Format32bppPArgb),
                new SD.Bitmap(w, h, SDI.PixelFormat.Format32bppPArgb),
            ];
            _surfaces[(w, h)] = pair;
        }

        // Alternate buffers so two draws in a row never touch the surface the worker may
        // still be reading (SetError's force path / drag backlog); a third draw inside one
        // worker lag can still collide — accepted, self-recovers as one skipped frame.
        // Luân phiên hai buffer để hai lần vẽ liền kề không chạm bề mặt worker có thể đang
        // đọc (đường force của SetError / backlog khi kéo); lần vẽ thứ ba trong một lag của
        // worker vẫn có thể va nhau — chấp nhận, tự phục hồi như bỏ một frame.
        return pair[_surfaceFlip ^= 1];
    }

    /// <summary>
    /// Fresh snapshot from the persisted settings (including the overlay switch — the overlay service
    /// persists OverlayOnGame on every toggle) and the live pipeline state and RunStats.
    /// Snapshot mới từ cài đặt đã lưu (kể cả công tắc lớp phủ — service overlay persist OverlayOnGame ở
    /// mỗi lần bật/tắt) cùng trạng thái pipeline đang chạy và RunStats.
    /// </summary>
    private MenuState BuildState() => BuildState(_settings.Load());

    private MenuState BuildState(AppSettings s) // caller holds _gate
    {
        return new MenuState(
            Collapsed: s.FloatingMenuCollapsed,
            Runtime: _pipeline.Runtime,
            SourceLabel: SourceLabelFor(s),
            OverlayOn: s.OverlayOnGame, // persisted per toggle — reading _overlay.IsEnabled here would cross into its gate
            Dst: s.Dst,
            Src: s.Src,
            OcrFps: s.OcrFps,
            CaptureFps: s.CaptureFps,
            MergeLines: s.OcrMergeLines,
            StatsOpen: _statsOpen,
            SourceListOpen: _sourceListOpen,
            Sources: _sources,
            ErrorLine: _errorLine,
            Fps: _stats.Fps,
            BoxCount: _stats.BoxCount,
            TranslatedLineCount: _stats.TranslatedLineCount);
    }

    /// <summary>
    /// The source label for the menu: the live session's source when one is active, otherwise the
    /// persisted triple. A window source shows its list label ("{Process} — {Title}") when the last
    /// fetched source list still knows it, else the raw handle; a monitor goes through the same i18n
    /// key as the source list (menu.source.monitor) so the row always matches what the list shows.
    /// Nhãn nguồn cho menu: nguồn của phiên đang chạy nếu có, ngược lại là bộ ba đã lưu. Nguồn cửa sổ
    /// hiện label trong danh sách ("{Process} — {Title}") khi danh sách nguồn gần nhất còn biết nó,
    /// nếu không thì handle thô; màn hình đi qua cùng key i18n với danh sách nguồn (menu.source.monitor)
    /// để dòng này luôn khớp đúng những gì danh sách hiển thị.
    /// </summary>
    private string SourceLabelFor(AppSettings s) // caller holds _gate
    {
        SourceSelection? active = _pipeline.Runtime.ActiveSource;
        bool useWindow = active is not null ? active.UseWindow : s.SourceUseWindow;
        if (useWindow)
        {
            string? hwnd = active?.HwndHex ?? s.SourceHwnd;
            if (string.IsNullOrWhiteSpace(hwnd)) return "(chưa chọn cửa sổ)";
            foreach (SourceItem item in _sources)
                if (!item.IsMonitor && string.Equals(item.HwndHex, hwnd, StringComparison.Ordinal))
                    return item.Label;
            return $"Cửa sổ {hwnd}";
        }

        int monitor = active?.Monitor ?? s.SourceMonitor;
        // Same key and index semantics as the list factory in OpenSourceListAsync (zero-based id → Id+1).
        // Cùng key và ngữ nghĩa chỉ số với factory danh sách trong OpenSourceListAsync (id từ 0 → Id+1).
        return _L.Fmt("menu.source.monitor", monitor + 1);
    }

    /// <summary>
    /// Read-modify-write through the settings store's per-path lock so concurrent savers cannot lose
    /// updates; a failed save is logged, not thrown — an intent must not die because the disk refused
    /// (same pattern as OverlayWindowService.Persist).
    /// Đọc-sửa-ghi qua lock theo đường dẫn của settings store để các thread lưu song song không mất
    /// cập nhật; lỗi ghi được log chứ không ném — intent không được chết chỉ vì đĩa từ chối (cùng
    /// pattern như Persist của OverlayWindowService).
    /// </summary>
    private void Persist(Func<AppSettings, AppSettings> update) // caller holds _gate
    {
        try
        {
            _settings.Update(update);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not persist floating-menu settings.");
        }
    }

    /// <summary>
    /// Sets the panel's short error line and routes the same message through the shared notifier
    /// (toast when the app is focused, tray balloon otherwise) — spec D12.
    /// Đặt dòng lỗi ngắn của panel và đưa cùng thông điệp qua đường thông báo chung (toast khi app
    /// đang focus, balloon tray ngược lại) — spec D12.
    /// </summary>
    private void SetError(string message) // caller holds _gate
    {
        _errorLine = message;
        try
        {
            _notifier.Notify(message, ToastSeverity.Error);
        }
        catch (Exception ex)
        {
            // The toast branch is NOT isolated (AppNotifier documents it): a throwing subscriber must
            // not kill the intent's redraw bookkeeping.
            // Nhánh toast KHÔNG được cách ly (AppNotifier ghi rõ): một subscriber ném lỗi không được
            // kéo sập phần ghi sổ redraw của intent.
            _log.LogWarning(ex, "Floating-menu error notification failed.");
        }
        RequestRedraw(force: true);
    }

    /// <summary>
    /// Queries user32 for the work area (rcWork) of every monitor, primary monitor first; returns the
    /// layout fallback when the query yields nothing. Classic DllImport is used (not LibraryImport) —
    /// same convention as Win32AnchorTracker and ReTran.Core.Capture.NativeMethods.
    /// Truy vấn user32 lấy work area (rcWork) của mọi monitor, màn hình chính trước; trả về vùng dự
    /// phòng của layout khi truy vấn không về gì. Dùng DllImport cổ điển (không phải LibraryImport) —
    /// cùng quy ước với Win32AnchorTracker và ReTran.Core.Capture.NativeMethods.
    /// </summary>
    private static (int Left, int Top, int Right, int Bottom)[] QueryMonitorWorkAreas()
    {
        var primary = new List<(int Left, int Top, int Right, int Bottom)>();
        var others = new List<(int Left, int Top, int Right, int Bottom)>();
        List<(int Left, int Top, int Right, int Bottom)> TargetOf(bool isPrimary) => isPrimary ? primary : others;

        NativeMethods.MonitorEnumProc callback = (nint monitor, nint _, ref NativeMethods.RECT __, nint _) =>
        {
            var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (NativeMethods.GetMonitorInfoW(monitor, ref info))
                TargetOf((info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0)
                    .Add((info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom));
            return true; // keep enumerating — every monitor counts
        };

        bool ok = NativeMethods.EnumDisplayMonitors(nint.Zero, nint.Zero, callback, nint.Zero);
        GC.KeepAlive(callback); // the delegate must stay alive across the P/Invoke call

        if (!ok || primary.Count + others.Count == 0) return [FloatingMenuLayout.FallbackWorkArea];

        var areas = new List<(int Left, int Top, int Right, int Bottom)>(primary.Count + others.Count);
        areas.AddRange(primary); // primary monitor first
        areas.AddRange(others);
        return [.. areas];
    }

    /// <summary>
    /// user32 entry points for the work-area query (internal only). ReTran.App has no Forms reference,
    /// so Screen.AllScreens is not an option; Win32AnchorTracker's own enumeration is private and
    /// reports rcMonitor instead of rcWork.
    /// Các hàm user32 cho truy vấn work area (chỉ nội bộ). ReTran.App không tham chiếu Forms nên
    /// Screen.AllScreens không phải lựa chọn; phép liệt kê của Win32AnchorTracker là private và trả
    /// rcMonitor chứ không phải rcWork.
    /// </summary>
    private static class NativeMethods
    {
        internal const int MONITORINFOF_PRIMARY = 1;

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT
        {
            internal int Left;
            internal int Top;
            internal int Right;
            internal int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MONITORINFO
        {
            internal int cbSize;
            internal RECT rcMonitor;
            internal RECT rcWork;
            internal int dwFlags;
        }

        internal delegate bool MonitorEnumProc(nint hMonitor, nint hdc, ref RECT rect, nint data);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc callback, nint data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO info);
    }
}
