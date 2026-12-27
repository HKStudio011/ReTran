using System.Drawing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReTran_App.Core;
using ReTran_App.Services;
using ReTran_App.Services.Appearance;
using ReTran_App.Services.FloatingMenu;
using ReTran_App.Services.OverlayWindow;
using ReTran_App.Services.Tray;
using Color = System.Drawing.Color;

public class FloatingMenuServiceTests
{
    /// <summary>
    /// Host fake recording every window call so tests can assert the show/hide/draw sequence and
    /// the bitmap sizes pushed. Fake host ghi log mọi lời gọi window để test assert chuỗi
    /// show/hide/draw và kích thước bitmap đã đẩy.
    /// </summary>
    private sealed class FakeMenuHost : IMenuWindowHost
    {
        public int CreateMenuCalls { get; private set; }
        public List<(int X, int Y, int W, int H)> ShowCalls { get; } = new();
        public int HideCalls { get; private set; }
        public List<Bitmap> DrawnBitmaps { get; } = new();
        public Action<Bitmap>? OnDrawMenu { get; set; }

        public bool MenuCreated => CreateMenuCalls > 0 && !MenuCreationFails;
        public nint MenuHwnd => 0;

        /// <summary>Simulates the host failing to create the "ReTranMenu" window (worker fault or ≤5 s timeout). Mô phỏng host không tạo được cửa sổ menu.</summary>
        public bool MenuCreationFails { get; set; }

        public void CreateMenu() => CreateMenuCalls++;
        public void ShowMenu(int x, int y, int width, int height) => ShowCalls.Add((x, y, width, height));
        public void HideMenu() => HideCalls++;
        public void DrawMenu(Bitmap bitmap)
        {
            DrawnBitmaps.Add(bitmap);
            OnDrawMenu?.Invoke(bitmap);
        }

        // Real accessors so the service's two host-event subscriptions are actually exercised: the
        // add/remove counts back the subscribe-at-ctor / unsubscribe-at-Dispose assertions, and the
        // Raise* helpers fire the events exactly the way Win32OverlayHost does. Accessor thật để hai
        // đăng ký event host của service được chạy thực sự: số đếm add/remove phục vụ assert
        // subscribe-khi-dựng / unsubscribe-khi-Dispose; Raise* phát event đúng như Win32OverlayHost.
        public int PanelClickedAdds { get; private set; }
        public int PanelClickedRemoves { get; private set; }
        public int DragFinishedAdds { get; private set; }
        public int DragFinishedRemoves { get; private set; }

        private Action<int, int>? _panelClicked;
        private Action<int, int>? _dragFinished;

        public event Action<int, int>? PanelClicked
        {
            add { _panelClicked += value; PanelClickedAdds++; }
            remove { _panelClicked -= value; PanelClickedRemoves++; }
        }

        public event Action<int, int>? DragFinished
        {
            add { _dragFinished += value; DragFinishedAdds++; }
            remove { _dragFinished -= value; DragFinishedRemoves++; }
        }

        /// <summary>Fires PanelClicked as the host does on a click (panel coordinates). Phát PanelClicked như host khi click (toạ độ panel).</summary>
        public void RaisePanelClicked(int x, int y) => _panelClicked?.Invoke(x, y);

        /// <summary>Fires DragFinished as the host does after a drag (desktop coordinates). Phát DragFinished như host sau khi kéo (toạ độ desktop).</summary>
        public void RaiseDragFinished(int x, int y) => _dragFinished?.Invoke(x, y);
    }

    /// <summary>Overlay toggle fake: records calls and mirrors the enabled state. Fake công tắc overlay: ghi log và phản chiếu trạng thái.</summary>
    private sealed class FakeOverlay : IOverlayToggle
    {
        public bool IsEnabled { get; set; }
        public List<bool> Calls { get; } = new();

        /// <summary>Optional hook run inside SetEnabled — lets the lock-discipline test block the caller while probing the menu gate. Hook tùy chọn chạy trong SetEnabled — để test kỷ luật khoá chặn bên gọi trong lúc thăm dò gate menu.</summary>
        public Action? OnSetEnabled { get; set; }

        public void SetEnabled(bool on) { OnSetEnabled?.Invoke(); Calls.Add(on); IsEnabled = on; }
    }

    /// <summary>
    /// Pipeline fake backed by one mutable runtime snapshot. It records lifecycle calls and raises
    /// nothing automatically, so tests stay in control of state transitions.
    /// Fake pipeline dựa trên một snapshot runtime có thể đổi. Nó ghi log các lời gọi vòng đời và
    /// không tự phát event để test kiểm soát các chuyển trạng thái.
    /// </summary>
    private sealed class FakePipeline : IPipelineControl
    {
        private PipelineRuntimePhase _phase = PipelineRuntimePhase.Stopped;

        public PipelineRuntimePhase Phase
        {
            get => _phase;
            set => _phase = value;
        }

        public bool IsBusy { get; set; }
        public bool IsRunning
        {
            get => Phase == PipelineRuntimePhase.Running;
            set => Phase = value ? PipelineRuntimePhase.Running : PipelineRuntimePhase.Stopped;
        }

        public SourceSelection? ActiveSource { get; set; }
        public string? Error { get; set; }
        public Exception? RuntimeException { get; set; }
        public PipelineRuntimeSnapshot Runtime
        {
            get
            {
                if (RuntimeException is not null) throw RuntimeException;
                return new(Phase, IsBusy, ActiveSource, ActiveSource, Error);
            }
        }
        public List<SourceSelection> Started { get; } = new();
        public List<SourceSelection> Replaced { get; } = new();
        public List<AppSettings> SettingsAtReplace { get; } = new();
        public TaskCompletionSource? ReplaceStarted { get; set; }
        public TaskCompletionSource? ReplaceRelease { get; set; }
        private int _activeReplaces;
        public int ActiveReplaces => _activeReplaces;
        public int MaxConcurrentReplaces { get; private set; }
        public int RunCalls { get; private set; }
        public int PauseCalls { get; private set; }
        public int RestartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int ListSourcesCalls { get; private set; }
        public (IReadOnlyList<MonitorInfo> Monitors, IReadOnlyList<WindowInfo> Windows) SourcesResult { get; set; } =
            (Array.Empty<MonitorInfo>(), Array.Empty<WindowInfo>());
        public Exception? StartException { get; set; }
        public Exception? ReplaceException { get; set; }
        public Exception? StopException { get; set; }
        public Func<AppSettings>? SettingsReader { get; set; }

        public Task StartAsync(SourceSelection source, CancellationToken ct)
        {
            Started.Add(source);
            if (StartException is not null) return Task.FromException(StartException);
            Phase = PipelineRuntimePhase.Running;
            ActiveSource = source;
            return Task.CompletedTask;
        }

        public Task StartCoreAsync(SourceSelection source, CancellationToken ct)
        {
            Started.Add(source);
            if (StartException is not null) return Task.FromException(StartException);
            Phase = PipelineRuntimePhase.Ready;
            ActiveSource = source;
            return Task.CompletedTask;
        }

        public Task RunAsync(CancellationToken ct)
        {
            RunCalls++;
            if (StartException is not null) return Task.FromException(StartException);
            Phase = PipelineRuntimePhase.Running;
            return Task.CompletedTask;
        }

        public Task PauseAsync(CancellationToken ct)
        {
            PauseCalls++;
            if (StartException is not null) return Task.FromException(StartException);
            Phase = PipelineRuntimePhase.Paused;
            return Task.CompletedTask;
        }

        public Task RestartAsync(CancellationToken ct)
        {
            RestartCalls++;
            if (StartException is not null) return Task.FromException(StartException);
            return Task.CompletedTask;
        }

        public async Task ReplaceSourceAsync(SourceSelection source, CancellationToken ct)
        {
            Replaced.Add(source);
            SettingsAtReplace.Add(SettingsReader?.Invoke() ?? throw new InvalidOperationException("settings reader is not configured"));
            int active = System.Threading.Interlocked.Increment(ref _activeReplaces);
            MaxConcurrentReplaces = Math.Max(MaxConcurrentReplaces, active);
            try
            {
                ReplaceStarted?.TrySetResult();
                if (ReplaceRelease is { } release) await release.Task;
                if (ReplaceException is not null) throw ReplaceException;
                ActiveSource = source;
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref _activeReplaces);
            }
        }

        public Task StopAsync(CancellationToken ct)
        {
            StopCalls++;
            if (StopException is not null) return Task.FromException(StopException);
            Phase = PipelineRuntimePhase.Stopped;
            ActiveSource = null;
            return Task.CompletedTask;
        }

        public Task<(IReadOnlyList<MonitorInfo> Monitors, IReadOnlyList<WindowInfo> Windows)> ListSourcesAsync(
            CancellationToken ct)
        {
            ListSourcesCalls++;
            return Task.FromResult(SourcesResult);
        }

        // Real accessors so subscriptions are exercised and add/remove counts prove wiring and teardown.
        // Accessor thật để các đăng ký được chạy và số đếm add/remove chứng minh việc nối/ngắt event.
        public int StateChangedAdds { get; private set; }
        public int StateChangedRemoves { get; private set; }
        public int RuntimeChangedAdds { get; private set; }
        public int RuntimeChangedRemoves { get; private set; }
        public int PipelineStateChangedAdds { get; private set; }
        public int PipelineStateChangedRemoves { get; private set; }

        private Action? _stateChanged;
        private Action? _runtimeChanged;
        private Action<bool, string?>? _pipelineStateChanged;

        public event Action? StateChanged
        {
            add { _stateChanged += value; StateChangedAdds++; }
            remove { _stateChanged -= value; StateChangedRemoves++; }
        }

        public event Action? RuntimeChanged
        {
            add { _runtimeChanged += value; RuntimeChangedAdds++; }
            remove { _runtimeChanged -= value; RuntimeChangedRemoves++; }
        }

        public event Action<bool, string?>? PipelineStateChanged
        {
            add { _pipelineStateChanged += value; PipelineStateChangedAdds++; }
            remove { _pipelineStateChanged -= value; PipelineStateChangedRemoves++; }
        }

        public void RaiseStateChanged() => _stateChanged?.Invoke();
        public void RaiseRuntimeChanged() => _runtimeChanged?.Invoke();
        public void RaisePipelineStateChanged(bool running, string? reason) => _pipelineStateChanged?.Invoke(running, reason);
    }

    /// <summary>Tray fake catching balloons — same pattern as the Plan-1 AppNotifier tests. Fake tray bắt balloon — cùng pattern với test AppNotifier của Plan 1.</summary>
    private sealed class FakeTray : ITrayHost
    {
        public List<(string Title, string Text, BalloonIcon Icon)> Balloons { get; } = new();
        public TaskCompletionSource<(string Title, string Text, BalloonIcon Icon)>? BalloonShown { get; set; }
        public bool IsCreated => true;
        public void Create(nint iconHandle, string tooltip, Func<IReadOnlyList<TrayCommand>> menuProvider) { }
        public void Remove() { }
        public void ShowBalloon(string title, string text, BalloonIcon icon)
        {
            Balloons.Add((title, text, icon));
            BalloonShown?.TrySetResult((title, text, icon));
        }
        // Accessor rỗng: fake không bao giờ bắn event — tránh CS0067 mà vẫn đúng hợp đồng ITrayHost.
        public event Action<TrayCommandId>? CommandSelected { add { } remove { } }
        public void Dispose() { }
    }

    /// <summary>
    /// Real settings at a temp path, real RunStats over real PreviewState/OverlayState with an
    /// injected clock, real AppNotifier behind a FakeTray (window hidden → balloon path), fake
    /// host/pipeline/overlay. The service's redraw clock is virtual so tests control the 66 ms
    /// leading-edge window deterministically.
    /// Settings thật tại đường dẫn tạm, RunStats thật trên PreviewState/OverlayState thật với đồng hồ
    /// inject, AppNotifier thật sau FakeTray (cửa sổ ẩn → nhánh balloon), host/pipeline/overlay fake.
    /// Đồng hồ redraw của service là ảo để test kiểm soát cửa sổ leading-edge 66 ms một cách quyết định.
    /// </summary>
    private sealed class Fixture : IDisposable
    {
        private readonly string _dir;
        private long _drawMs;     // virtual clock for the service's leading-edge throttle
        private long _statsTick;  // injected RunStats clock (frozen until advanced)

        public FakeMenuHost Host { get; } = new();
        public AppSettingsService Settings { get; }
        public FakePipeline Pipeline { get; } = new();
        public FakeOverlay OverlayToggle { get; } = new();
        public PreviewState Preview { get; } = new();
        public OverlayState Overlay { get; } = new();
        public RunStats Stats { get; }
        public ToastService Toast { get; } = new();
        public FakeTray Tray { get; } = new();
        public AppNotifier Notifier { get; }
        public I18nService L { get; }
        public RecordingLogger<FloatingMenuService> Log { get; } = new();
        public FloatingMenuService Service { get; }
        public IWallpaperStore? WallpaperStore { get; }

        private Fixture(string dir, TimeSpan? redrawInterval, IWallpaperStore? wallpaperStore,
            Func<string, string>? readText)
        {
            _dir = dir;
            WallpaperStore = wallpaperStore;
            string path = Path.Combine(dir, "settings.json");
            Settings = readText is null
                ? new AppSettingsService(path)
                : new AppSettingsService(path, File.Exists, readText);
            // Pin vi: the default follows the machine's UI culture and tests must not depend on it — CI
            // runners are en-US, where an unpinned service would label monitors "Monitor N" and break
            // assertions written against the Vietnamese defaults.
            // Ghim vi: mặc định theo UI culture của máy và test không được phụ thuộc vào nó — runner CI là
            // en-US, nơi service chưa ghim sẽ đặt label monitor thành "Monitor N" và phá assertion viết
            // theo mặc định tiếng Việt.
            L = new I18nService();
            L.Set("vi");
            Stats = new RunStats(Preview, Overlay, Pipeline, now: () => _statsTick);
            Pipeline.SettingsReader = () => Settings.Load();
            Notifier = new AppNotifier(Toast, Tray, () => false, () => false, NullLogger<AppNotifier>.Instance);
            Service = new FloatingMenuService(Settings, new SourceSelectionCoordinator(Settings),
                OverlayToggle, Pipeline, Host, Notifier, Stats, L,
                Log, redrawInterval, wallpaperStore: wallpaperStore,
                wallpaperLog: NullLogger<WallpaperRenderCache>.Instance);
            Service.DrawClock = () => DateTime.UnixEpoch.AddMilliseconds(_drawMs);
        }

        public static Fixture Create(TimeSpan? redrawInterval = null, bool withWallpaperStore = false,
            IWallpaperStore? wallpaperStore = null, Func<string, string>? readText = null)
        {
            string dir = Path.Combine(Path.GetTempPath(), "retran-menu-tests", Guid.NewGuid().ToString("N"));
            IWallpaperStore? store = wallpaperStore ?? (withWallpaperStore
                ? new AppWallpaperStore(Path.Combine(dir, "appearance"))
                : null);
            return new Fixture(dir, redrawInterval, store, readText);
        }

        /// <summary>Advances the virtual redraw clock past the default 66 ms window. Đẩy đồng hồ redraw ảo qua cửa sổ 66 ms mặc định.</summary>
        public void Advance(int ms = 100) => _drawMs += ms;

        /// <summary>Injected RunStats clock in milliseconds — advance before TickForTest to elapse the fps window. Đồng hồ inject của RunStats (ms) — đẩy lên trước TickForTest để trôi cửa sổ fps.</summary>
        public long StatsTick { get => _statsTick; set => _statsTick = value; }

        /// <summary>Persists settings through the real service (fires Changed like production). Lưu cài đặt qua service thật (phát Changed như production).</summary>
        public void Save(AppSettings s) => Settings.Save(s);

        public string SettingsPath => Path.Combine(_dir, "settings.json");

        public void Dispose()
        {
            Service.Dispose();
            Stats.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch { /* temp cleanup is best effort */ }
        }
    }

    [Fact]
    public async Task Start_MonitorSource_StartsPipelineWithPersistedTriple()
    {
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "vi", null, SourceUseWindow: false, SourceMonitor: 1));
        fx.Service.Start();

        await fx.Service.PrimaryActionAsync();

        Assert.Equal(new SourceSelection(false, 1, null), fx.Pipeline.Started.Single());
    }

    [Fact]
    public async Task Start_WindowSourceWithoutHwnd_ErrorsAndDoesNotStartOrMutateSettings()
    {
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "vi", null, SourceUseWindow: true, SourceMonitor: 0, SourceHwnd: null));
        fx.Service.Start();
        string before = File.ReadAllText(fx.SettingsPath);
        fx.Advance();

        await fx.Service.PrimaryActionAsync();

        Assert.Empty(fx.Pipeline.Started);                        // D10: StartAsync không được gọi
        Assert.Equal(before, File.ReadAllText(fx.SettingsPath));  // settings giữ nguyên
        MenuState state = fx.Service.LastDrawnState!;
        Assert.Equal(fx.L["menu.error.noWindow"], state.ErrorLine);      // Task 21: chuỗi đã có trong bảng i18n
        var balloon = fx.Tray.Balloons.Single();
        Assert.Equal(fx.L["menu.error.noWindow"], balloon.Text);
        Assert.Equal(BalloonIcon.Error, balloon.Icon);
    }

    [Fact]
    public async Task Start_RpcError_SetsErrorLineAndNotifies()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.StartException = new RpcException(-32000, "ocr-model-missing: PP-OCRv6_small_det");
        fx.Service.Start();
        fx.Advance();

        await fx.Service.PrimaryActionAsync();

        MenuState state = fx.Service.LastDrawnState!;
        Assert.NotNull(state.ErrorLine);
        // Task 21: chuỗi đã có trong bảng i18n; chi tiết thiếu model vẫn hardcode (chờ i18n riêng).
        Assert.Equal(fx.L.Fmt("menu.error.startFailed", "model OCR chưa được cài"), state.ErrorLine);
        var balloon = fx.Tray.Balloons.Single();
        Assert.Equal(state.ErrorLine, balloon.Text);
        Assert.Equal(BalloonIcon.Error, balloon.Icon);
    }

    [Fact]
    public async Task PrimaryAction_Stopped_CallsStartCoreWithPersistedSource()
    {
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "vi", null, SourceUseWindow: false, SourceMonitor: 1));
        fx.Service.Start();

        await fx.Service.PrimaryActionAsync();

        Assert.Equal(new SourceSelection(false, 1, null), fx.Pipeline.Started.Single());
        Assert.Equal(PipelineRuntimePhase.Ready, fx.Pipeline.Phase);
    }

    [Fact]
    public async Task PrimaryAction_Ready_CallsRun()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.Phase = PipelineRuntimePhase.Ready;
        fx.Pipeline.ActiveSource = new SourceSelection(false, 0, null);
        fx.Service.Start();

        await fx.Service.PrimaryActionAsync();

        Assert.Equal(1, fx.Pipeline.RunCalls);
        Assert.Equal(PipelineRuntimePhase.Running, fx.Pipeline.Phase);
    }

    [Fact]
    public async Task PrimaryAction_Running_CallsPause()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = new SourceSelection(false, 0, null);
        fx.Service.Start();

        await fx.Service.PrimaryActionAsync();

        Assert.Equal(1, fx.Pipeline.PauseCalls);
        Assert.Equal(PipelineRuntimePhase.Paused, fx.Pipeline.Phase);
    }

    [Fact]
    public async Task PrimaryAction_Transitioning_DoesNotCallController()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.Phase = PipelineRuntimePhase.Starting;
        fx.Pipeline.IsBusy = true;
        fx.Service.Start();

        await fx.Service.PrimaryActionAsync();

        Assert.Empty(fx.Pipeline.Started);
        Assert.Equal(0, fx.Pipeline.RunCalls);
        Assert.Equal(0, fx.Pipeline.PauseCalls);
    }

    [Fact]
    public async Task RestartAction_CallsControllerRestart()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.Phase = PipelineRuntimePhase.Ready;
        fx.Pipeline.ActiveSource = new SourceSelection(false, 0, null);
        fx.Service.Start();

        await fx.Service.RestartActionAsync();

        Assert.Equal(1, fx.Pipeline.RestartCalls);
    }

    [Fact]
    public async Task StopAction_CallsControllerStop()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = new SourceSelection(false, 0, null);
        fx.Service.Start();

        await fx.Service.StopActionAsync();

        Assert.Equal(1, fx.Pipeline.StopCalls);
        Assert.Equal(PipelineRuntimePhase.Stopped, fx.Pipeline.Phase);
    }

    [Fact]
    public async Task StopAction_UnacknowledgedFailure_ReportsErrorLineAndNotifier()
    {
        using var fx = Fixture.Create();
        SourceSelection committed = new(false, 0, null);
        string message = "core.stop was not acknowledged; the pipeline state was preserved. Retry Stop.";
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = committed;
        fx.Pipeline.StopException = new InvalidOperationException(message);
        fx.Service.Start();
        fx.Advance();

        await fx.Service.StopActionAsync();

        Assert.Equal(1, fx.Pipeline.StopCalls);
        Assert.Equal(PipelineRuntimePhase.Running, fx.Pipeline.Phase);
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        string error = fx.L.Fmt("deck.error.stop", message);
        Assert.Equal(error, fx.Service.LastDrawnState!.ErrorLine);
        Assert.Equal(error, fx.Tray.Balloons.Single().Text);
        Assert.Contains("Pipeline stop failed.", fx.Log.Warnings.Single());
    }

    [Fact]
    public void RuntimeRowClicks_UseSeparatePrimaryRestartStopZones()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.Phase = PipelineRuntimePhase.Ready;
        fx.Pipeline.ActiveSource = new SourceSelection(false, 0, null);
        fx.Service.Start();

        // OnPanelClicked takes panel coordinates; the 72 px zones start at window x=112.
        fx.Service.OnPanelClicked(124, 58); // primary
        fx.Service.OnPanelClicked(196, 58); // restart
        fx.Service.OnPanelClicked(268, 58); // stop

        Assert.Equal(1, fx.Pipeline.RunCalls);
        Assert.Equal(1, fx.Pipeline.RestartCalls);
        Assert.Equal(1, fx.Pipeline.StopCalls);
    }

    [Fact]
    public void Start_MenuWindowCreationFails_LogsWarningAndDoesNotThrow()
    {
        using var fx = Fixture.Create();
        fx.Host.MenuCreationFails = true; // worker fault / ≤5 s timeout — MenuCreated stays false

        // Must not throw (the host swallows the failure); a warning must reach the app log.
        // Không được ném lỗi (host nuốt lỗi); phải có warning trong log app.
        fx.Service.Start();

        Assert.Single(fx.Log.Warnings);
        Assert.Contains("ReTranMenu", fx.Log.Warnings[0]);
    }

    [Fact]
    public void ToggleOverlay_WhileRunning_TogglesService()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.IsRunning = true;
        fx.Service.Start();

        fx.Service.ToggleOverlay();
        Assert.True(fx.OverlayToggle.IsEnabled);
        Assert.Equal([true], fx.OverlayToggle.Calls);

        fx.Service.ToggleOverlay();
        Assert.False(fx.OverlayToggle.IsEnabled);
        Assert.Equal([true, false], fx.OverlayToggle.Calls);
        Assert.Empty(fx.Pipeline.Replaced);
    }

    [Fact]
    public void FloatingMenuToggle_OwnerServiceDoesNotReplaceSession()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = new SourceSelection(false, 0, null);
        fx.Service.Start();

        fx.Service.SetEnabled(false);

        Assert.False(fx.Service.IsVisible);
        Assert.False(fx.Settings.Load().FloatingMenuOn);
        Assert.Empty(fx.Pipeline.Replaced);
        Assert.Empty(fx.OverlayToggle.Calls);
    }

    [Fact]
    public void SettingsChanged_ExternalValueRedrawsMenuWithoutAnotherWrite()
    {
        using var fx = Fixture.Create();
        fx.Service.Start();
        fx.Advance();
        int changes = 0;
        void CountChanged() => changes++;
        fx.Settings.Changed += CountChanged;
        try
        {
            fx.Save(new AppSettings("google", "auto", "ja", null, OcrFps: 7));
        }
        finally
        {
            fx.Settings.Changed -= CountChanged;
        }

        Assert.Equal(1, changes); // store phát một lần; menu chỉ redraw, không ghi giá trị trùng
        Assert.Equal("ja", fx.Settings.Load().Dst);
        Assert.Equal(7, fx.Settings.Load().OcrFps);
        Assert.Equal("ja", fx.Service.LastDrawnState!.Dst);
        Assert.Equal(7, fx.Service.LastDrawnState.OcrFps);
    }

    // T23e lock-discipline regression (reviewer, task 23d): the Overlay row must dispatch
    // ToggleOverlay OUTSIDE _gate. ToggleOverlay chains into the overlay service's gate and its
    // save fires settings.Changed synchronously back into RequestRedraw (needs OUR gate) — calling
    // it under the gate is the menu-gate ↔ overlay-gate ABBA pair. Proof: while a click's
    // SetEnabled call is blocked mid-flight, another thread must still acquire the menu gate.
    // Regression kỷ luật khoá (reviewer, task 23d): row Lớp phủ phải dispatch ToggleOverlay NGOÀI
    // _gate. ToggleOverlay nối vào gate của service overlay và lần lưu của nó phát settings.Changed
    // đồng bộ trở lại RequestRedraw (cần gate CỦA TA) — gọi nó dưới gate là cặp ABBA gate menu ↔
    // gate overlay. Chốt: khi lời gọi SetEnabled của một cú click đang bị chặn giữa chừng, một
    // thread khác vẫn phải lấy được gate menu.
    [Fact]
    public async Task OnPanelClicked_OverlayRow_DoesNotHoldTheGateAcrossSetEnabled()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.IsRunning = true; // ToggleOverlay is a no-op while stopped (spec §7.1)
        fx.Service.Start();

        CancellationToken ct = TestContext.Current.CancellationToken;
        using var inSetEnabled = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        fx.OverlayToggle.OnSetEnabled = () => { inSetEnabled.Set(); release.Wait(TimeSpan.FromSeconds(5), ct); };

        // Centre of the Overlay row in panel coords (header 36, rows 44 px: StartStop, Source, Overlay).
        Task click = Task.Run(() => fx.Service.OnPanelClicked(160, 146), ct);
        Assert.True(inSetEnabled.Wait(TimeSpan.FromSeconds(5), ct), "the click never reached the overlay toggle");

        // With ToggleOverlay called under the gate this second intent hangs until release; dispatched
        // outside the gate it must complete immediately. Always release before asserting, so the
        // click task can never outlive the events it is blocked on.
        Task other = Task.Run(() => fx.Service.ToggleStats(), ct);
        bool gateFree = await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(2), ct)) == other;
        release.Set();
        Assert.True(gateFree, "the menu gate was held across SetEnabled — menu-gate ↔ overlay-gate ABBA pair");

        Assert.Same(click, await Task.WhenAny(click, Task.Delay(TimeSpan.FromSeconds(5), ct)));
        Assert.Equal([true], fx.OverlayToggle.Calls);
    }

    [Fact]
    public void ToggleOverlay_WhileStopped_IsNoOp()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.IsRunning = false;
        fx.Service.Start();

        fx.Service.ToggleOverlay();

        Assert.Empty(fx.OverlayToggle.Calls);  // spec §7.1: control disabled khi pipeline chưa chạy
        Assert.False(fx.OverlayToggle.IsEnabled);
    }

    [Theory]
    [InlineData("dst")]
    [InlineData("src")]
    [InlineData("ocrFps")]
    [InlineData("captureFps")]
    [InlineData("mergeLines")]
    public async Task QuickSetting_Session_PersistsThenReplacesSameActiveSource(string setting)
    {
        using var fx = Fixture.Create();
        SourceSelection committed = new(false, 1, null);
        fx.Save(new AppSettings("google", "auto", "vi", null,
            OcrFps: 3, CaptureFps: 10, OcrMergeLines: true,
            SourceUseWindow: false, SourceMonitor: 1));
        fx.Pipeline.Phase = PipelineRuntimePhase.Ready;
        fx.Pipeline.ActiveSource = committed;
        fx.Service.Start();

        switch (setting)
        {
            case "dst": await fx.Service.CycleDst(true); break;
            case "src": await fx.Service.CycleSrc(true); break;
            case "ocrFps": await fx.Service.StepOcrFps(+1); break;
            case "captureFps": await fx.Service.StepCaptureFps(-1); break;
            case "mergeLines": await fx.Service.ToggleMergeLines(); break;
            default: throw new ArgumentOutOfRangeException(nameof(setting), setting, null);
        }

        AppSettings persisted = fx.Settings.Load();
        AppSettings expected = setting switch
        {
            "dst" => persisted with { Dst = "en" },
            "src" => persisted with { Src = "en" },
            "ocrFps" => persisted with { OcrFps = 4 },
            "captureFps" => persisted with { CaptureFps = 9 },
            _ => persisted with { OcrMergeLines = false },
        };
        Assert.Equal(expected.Dst, persisted.Dst);
        Assert.Equal(expected.Src, persisted.Src);
        Assert.Equal(expected.OcrFps, persisted.OcrFps);
        Assert.Equal(expected.CaptureFps, persisted.CaptureFps);
        Assert.Equal(expected.OcrMergeLines, persisted.OcrMergeLines);
        Assert.Equal(new SourceSelection(false, 1, null), fx.Pipeline.Replaced.Single());
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        Assert.Equal(setting switch
        {
            "dst" => "en",
            "src" => "en",
            "ocrFps" => 4,
            "captureFps" => 9,
            _ => false,
        }, setting switch
        {
            "dst" => (object)fx.Pipeline.SettingsAtReplace.Single().Dst,
            "src" => fx.Pipeline.SettingsAtReplace.Single().Src,
            "ocrFps" => fx.Pipeline.SettingsAtReplace.Single().OcrFps,
            "captureFps" => fx.Pipeline.SettingsAtReplace.Single().CaptureFps,
            _ => fx.Pipeline.SettingsAtReplace.Single().OcrMergeLines,
        });
        Assert.Empty(fx.Pipeline.Started);
        Assert.Equal(0, fx.Pipeline.RunCalls);
        Assert.Equal(0, fx.Pipeline.PauseCalls);
        Assert.Equal(0, fx.Pipeline.RestartCalls);
        Assert.Equal(0, fx.Pipeline.StopCalls);
    }

    [Fact]
    public async Task QuickSetting_ReplaceFailure_RestoresCommittedValueAndReportsError()
    {
        using var fx = Fixture.Create();
        SourceSelection committed = new(false, 0, null);
        fx.Save(new AppSettings("google", "auto", "vi", null));
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = committed;
        fx.Pipeline.ReplaceException = new RpcException(-32000, "replace failed");
        fx.Service.Start();
        fx.Advance();

        await fx.Service.CycleDst(true);

        Assert.Equal("vi", fx.Settings.Load().Dst);
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        string error = fx.L.Fmt("deck.error.replaceSource", "replace failed");
        Assert.Equal(error, fx.Service.LastDrawnState!.ErrorLine);
        Assert.Equal("vi", fx.Service.LastDrawnState.Dst);
        Assert.Equal(error, fx.Tray.Balloons.Single().Text);
    }

    [Fact]
    public async Task QuickSetting_ReplaceCancelled_RestoresCommittedValueAndDraw()
    {
        using var fx = Fixture.Create();
        SourceSelection committed = new(false, 0, null);
        fx.Save(new AppSettings("google", "auto", "vi", null));
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = committed;
        fx.Pipeline.ReplaceException = new OperationCanceledException();
        fx.Service.Start();
        fx.Advance();

        await fx.Service.CycleDst(true);

        Assert.Equal("vi", fx.Settings.Load().Dst);
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        Assert.Null(fx.Service.LastDrawnState!.ErrorLine);
        Assert.Equal("vi", fx.Service.LastDrawnState.Dst);
        Assert.Empty(fx.Tray.Balloons);
    }

    [Fact]
    public async Task QuickSetting_NewerChangeDuringReplacement_IsNotOverwritten()
    {
        using var fx = Fixture.Create();
        SourceSelection committed = new(false, 0, null);
        AppSettings initial = new("google", "auto", "vi", null);
        fx.Save(initial);
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = committed;
        fx.Pipeline.ReplaceException = new RpcException(-32000, "replace failed");
        fx.Pipeline.ReplaceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.ReplaceRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Service.Start();
        fx.Advance();

        Task apply = fx.Service.CycleDst(true);
        await fx.Pipeline.ReplaceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        fx.Save(initial with { Dst = "ko" });
        fx.Pipeline.ReplaceRelease.TrySetResult();
        await apply;

        Assert.Equal("ko", fx.Settings.Load().Dst);
        Assert.Equal("ko", fx.Service.LastDrawnState!.Dst);
        Assert.Contains("replace failed", fx.Service.LastDrawnState.ErrorLine!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QuickSetting_CapturesPreviousAtomically_AgainstCrossSurfaceWrite()
    {
        int reads = 0;
        int readsAtReplace = -1;
        bool replacementStarted = false;
        string newerJson = string.Empty;
        using var fx = Fixture.Create(readText: path =>
        {
            int read = Interlocked.Increment(ref reads);
            // The legacy Load-then-Update path exposes a second read before the replacement starts.
            // A second surface writes there; the atomic path has no such gap and reaches rollback only
            // after replacementStarted is true.
            if (read == 2 && !replacementStarted)
            {
                File.WriteAllText(path, newerJson);
                return File.ReadAllText(path);
            }

            return File.ReadAllText(path);
        });
        AppSettings initial = new("google", "auto", "vi", null);
        fx.Save(initial);
        string initialJson = File.ReadAllText(fx.SettingsPath);
        fx.Save(initial with { Dst = "ja" });
        newerJson = File.ReadAllText(fx.SettingsPath);
        File.WriteAllText(fx.SettingsPath, initialJson);

        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = new SourceSelection(false, 0, null);
        fx.Pipeline.ReplaceException = new RpcException(-32000, "replace failed");
        fx.Pipeline.SettingsReader = () =>
        {
            readsAtReplace = Volatile.Read(ref reads);
            replacementStarted = true;
            return fx.Settings.Load();
        };

        // Keep the menu hidden so the only reads are the quick-update path and its rollback.
        await fx.Service.CycleDst(true);

        Assert.Equal(1, readsAtReplace);
        Assert.Equal("en", fx.Pipeline.SettingsAtReplace.Single().Dst);
        Assert.Equal("vi", fx.Settings.Load().Dst);
    }

    [Fact]
    public async Task QuickSetting_ReplaceFailure_RollbackPersistenceFailureIsReported()
    {
        using var fx = Fixture.Create();
        SourceSelection committed = new(false, 0, null);
        fx.Save(new AppSettings("google", "auto", "vi", null));
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = committed;
        fx.Pipeline.ReplaceException = new RpcException(-32000, "replace failed");
        fx.Pipeline.ReplaceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.ReplaceRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Service.Start();
        fx.Advance();

        Task apply = fx.Service.CycleDst(true);
        await fx.Pipeline.ReplaceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        File.SetAttributes(fx.SettingsPath, FileAttributes.ReadOnly);
        try
        {
            fx.Pipeline.ReplaceRelease.TrySetResult();
            await apply;
        }
        finally
        {
            File.SetAttributes(fx.SettingsPath, FileAttributes.Normal);
        }

        Assert.Equal("en", fx.Settings.Load().Dst);
        string error = fx.Service.LastDrawnState!.ErrorLine!;
        Assert.Contains("replace failed", error, StringComparison.Ordinal);
        Assert.Contains(fx.L["settings.status.saveFailed"], error, StringComparison.Ordinal);
        Assert.Equal("en", fx.Service.LastDrawnState.Dst);
        Assert.Contains(fx.L["settings.status.saveFailed"], fx.Tray.Balloons.Single().Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QuickSetting_ReplaceCancelled_RollbackPersistenceFailureIsReported()
    {
        using var fx = Fixture.Create();
        SourceSelection committed = new(false, 0, null);
        fx.Save(new AppSettings("google", "auto", "vi", null));
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = committed;
        fx.Pipeline.ReplaceException = new OperationCanceledException();
        fx.Pipeline.ReplaceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.ReplaceRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Service.Start();
        fx.Advance();

        Task apply = fx.Service.CycleDst(true);
        await fx.Pipeline.ReplaceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        File.SetAttributes(fx.SettingsPath, FileAttributes.ReadOnly);
        try
        {
            fx.Pipeline.ReplaceRelease.TrySetResult();
            await apply;
        }
        finally
        {
            File.SetAttributes(fx.SettingsPath, FileAttributes.Normal);
        }

        Assert.Equal("en", fx.Settings.Load().Dst);
        string saveFailed = fx.L["settings.status.saveFailed"];
        Assert.Equal(saveFailed, fx.Service.LastDrawnState!.ErrorLine);
        Assert.Equal("en", fx.Service.LastDrawnState.Dst);
        Assert.Equal(saveFailed, fx.Tray.Balloons.Single().Text);
    }

    [Fact]
    public async Task QuickSetting_FireAndForgetRuntimeFailure_IsObservedAndReported()
    {
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "vi", null));
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = new SourceSelection(false, 0, null);
        fx.Tray.BalloonShown = new TaskCompletionSource<(string, string, BalloonIcon)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Service.Start();
        fx.Advance();

        try
        {
            fx.Pipeline.RuntimeException = new InvalidOperationException("runtime failed");
            fx.Host.RaisePanelClicked(160, 190); // Dst row.
            var balloon = await fx.Tray.BalloonShown.Task.WaitAsync(
                TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(fx.L.Fmt("menu.error.quickSettingFailed", "runtime failed"), balloon.Item2);
            Assert.Contains("Floating-menu quick setting failed.", fx.Log.Warnings);
        }
        finally
        {
            fx.Pipeline.RuntimeException = null;
        }
    }

    [Fact]
    public async Task QuickSetting_FireAndForgetRedrawFailure_IsObservedAndReported()
    {
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "vi", null));
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = new SourceSelection(false, 0, null);
        fx.Pipeline.ReplaceException = new OperationCanceledException();
        int draws = 0;
        TaskCompletionSource redrawFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Tray.BalloonShown = new TaskCompletionSource<(string, string, BalloonIcon)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Service.Start();
        fx.Advance();
        fx.Host.OnDrawMenu = _ =>
        {
            if (Interlocked.Increment(ref draws) == 2)
            {
                redrawFailed.TrySetResult();
                throw new InvalidOperationException("draw failed");
            }
        };

        fx.Host.RaisePanelClicked(160, 190); // Dst row.
        await redrawFailed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var balloon = await fx.Tray.BalloonShown.Task.WaitAsync(
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(fx.L.Fmt("menu.error.quickSettingFailed", "draw failed"), balloon.Item2);
        Assert.Contains("Floating-menu quick setting failed.", fx.Log.Warnings);
    }

    [Fact]
    public async Task QuickSteps_SecondWaitsForFirstAndKeepsLastIntendedValue()
    {
        using var fx = Fixture.Create();
        fx.Pipeline.Phase = PipelineRuntimePhase.Ready;
        fx.Pipeline.ActiveSource = new SourceSelection(false, 0, null);
        fx.Pipeline.ReplaceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Pipeline.ReplaceRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Service.Start();

        Task first = fx.Service.StepOcrFps(+1);
        await fx.Pipeline.ReplaceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(4, fx.Settings.Load().OcrFps);

        Task second = fx.Service.StepOcrFps(+1);
        Assert.False(second.IsCompleted);
        Assert.Equal(4, fx.Settings.Load().OcrFps);
        Assert.Single(fx.Pipeline.Replaced);

        fx.Pipeline.ReplaceRelease.TrySetResult();
        await first;
        await second;

        Assert.Equal(5, fx.Settings.Load().OcrFps);
        Assert.Equal(2, fx.Pipeline.Replaced.Count);
        Assert.Equal(1, fx.Pipeline.MaxConcurrentReplaces);
        Assert.Equal(new[] { 4, 5 }, fx.Pipeline.SettingsAtReplace.Select(s => s.OcrFps).ToArray());
    }

    [Fact]
    public async Task CycleDst_WrapsAndPersistsImmediately()
    {
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "es", null));  // mã cuối của DstCodes
        fx.Service.Start();

        await fx.Service.CycleDst(true);   // es → vi (vòng về đầu)
        Assert.Equal("vi", fx.Settings.Load().Dst);

        await fx.Service.CycleDst(false);  // vi → es (vòng về cuối)
        Assert.Equal("es", fx.Settings.Load().Dst);
    }

    [Fact]
    public async Task StepFps_ClampsAtBounds()
    {
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "vi", null, OcrFps: 60, CaptureFps: 1));
        fx.Service.Start();

        await fx.Service.StepOcrFps(+1);     // 60 + 1 → kẹp về 60
        Assert.Equal(60, fx.Settings.Load().OcrFps);

        await fx.Service.StepCaptureFps(-1); // 1 − 1 → kẹp về 1
        Assert.Equal(1, fx.Settings.Load().CaptureFps);

        await fx.Service.StepOcrFps(-5);     // 60 − 5 = 55 (bước thường, không dính biên)
        Assert.Equal(55, fx.Settings.Load().OcrFps);
    }

    [Fact]
    public async Task OpenSourceList_CallsListSourcesOnce_AndBuildsItems()
    {
        using var fx = Fixture.Create();
        IReadOnlyList<MonitorInfo> monitors = [new MonitorInfo(0, "M1"), new MonitorInfo(1, "M2")];
        IReadOnlyList<WindowInfo> windows = [new WindowInfo("0x1", "Game", "game.exe")];
        fx.Pipeline.SourcesResult = (monitors, windows);
        fx.Service.Start();
        fx.Advance();

        await fx.Service.OpenSourceListAsync();

        Assert.Equal(1, fx.Pipeline.ListSourcesCalls);  // spec D11: chỉ gọi khi mở list
        MenuState state = fx.Service.LastDrawnState!;
        Assert.True(state.SourceListOpen);
        Assert.Equal(FloatingMenuLayout.BuildSources(monitors, windows), state.Sources);
    }

    [Fact]
    public async Task SelectSource_WithoutSession_PersistsPendingSourceWithoutReplacing()
    {
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "vi", null, SourceUseWindow: false, SourceMonitor: 0));
        fx.Service.Start();

        await fx.Service.SelectSourceAsync(new SourceItem(false, -1, "game.exe — Game", "0xABC"));

        AppSettings s = fx.Settings.Load();
        Assert.True(s.SourceUseWindow);
        Assert.Equal("0xABC", s.SourceHwnd);
        Assert.Empty(fx.Pipeline.Replaced);
        Assert.Equal(0, fx.Pipeline.StopCalls);

        await fx.Service.SelectSourceAsync(new SourceItem(true, 1, "Màn hình 2", null));
        s = fx.Settings.Load();
        Assert.False(s.SourceUseWindow);
        Assert.Equal(1, s.SourceMonitor);
        Assert.Empty(fx.Pipeline.Replaced);
    }

    [Fact]
    public async Task SelectSource_Session_PersistsBeforeReplaceSource()
    {
        using var fx = Fixture.Create();
        SourceSelection committed = new(false, 0, null);
        fx.Save(new AppSettings("google", "auto", "vi", null, SourceUseWindow: false, SourceMonitor: 0));
        fx.Pipeline.Phase = PipelineRuntimePhase.Ready;
        fx.Pipeline.ActiveSource = committed;
        fx.Service.Start();

        await fx.Service.SelectSourceAsync(new SourceItem(false, -1, "game.exe — Game", "0xABC"));

        AppSettings persisted = fx.Settings.Load();
        Assert.True(persisted.SourceUseWindow);
        Assert.Equal("0xABC", persisted.SourceHwnd);
        Assert.Equal(new SourceSelection(true, 0, "0xABC"), fx.Pipeline.Replaced.Single());
        Assert.True(fx.Pipeline.SettingsAtReplace.Single().SourceUseWindow);
        Assert.Equal("0xABC", fx.Pipeline.SettingsAtReplace.Single().SourceHwnd);
        Assert.Equal(new SourceSelection(true, 0, "0xABC"), fx.Pipeline.ActiveSource);
    }

    [Fact]
    public async Task SelectSource_ReplaceFailure_RestoresCommittedSourceAndReportsError()
    {
        using var fx = Fixture.Create();
        SourceSelection committed = new(false, 0, null);
        fx.Save(new AppSettings("google", "auto", "vi", null, SourceUseWindow: false, SourceMonitor: 0));
        fx.Pipeline.Phase = PipelineRuntimePhase.Ready;
        fx.Pipeline.ActiveSource = committed;
        fx.Pipeline.ReplaceException = new RpcException(-32000, "replace failed");
        fx.Service.Start();
        fx.Advance();

        await fx.Service.SelectSourceAsync(new SourceItem(false, -1, "game.exe — Game", "0xABC"));

        AppSettings restored = fx.Settings.Load();
        Assert.False(restored.SourceUseWindow);
        Assert.Equal(0, restored.SourceMonitor);
        Assert.Null(restored.SourceHwnd);
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        string error = fx.L.Fmt("deck.error.replaceSource", "replace failed");
        Assert.Equal(error, fx.Service.LastDrawnState!.ErrorLine);
        Assert.Equal(error, fx.Tray.Balloons.Single().Text);
    }

    [Fact]
    public async Task SelectSource_ReplaceCancelled_RestoresCommittedSourceWithoutError()
    {
        using var fx = Fixture.Create();
        SourceSelection committed = new(false, 0, null);
        fx.Save(new AppSettings("google", "auto", "vi", null, SourceUseWindow: false, SourceMonitor: 0));
        fx.Pipeline.Phase = PipelineRuntimePhase.Running;
        fx.Pipeline.ActiveSource = committed;
        fx.Pipeline.ReplaceException = new OperationCanceledException();
        fx.Service.Start();
        fx.Advance();

        await fx.Service.SelectSourceAsync(new SourceItem(true, 1, "Màn hình 2", null));

        AppSettings restored = fx.Settings.Load();
        Assert.False(restored.SourceUseWindow);
        Assert.Equal(0, restored.SourceMonitor);
        Assert.Null(restored.SourceHwnd);
        Assert.Equal(committed, fx.Pipeline.ActiveSource);
        Assert.Null(fx.Service.LastDrawnState!.ErrorLine);
        Assert.Empty(fx.Tray.Balloons);
    }

    [Fact]
    public void SourceLabel_MonitorSource_MatchesLocalizedListLabel()
    {
        // Fixture is pinned to vi; default triple is monitor 0 — the drawn row must read exactly what
        // the source list shows for that monitor ("Màn hình 1").
        // Fixture ghim vi; bộ ba mặc định là monitor 0 — dòng đã vẽ phải đọc đúng những gì danh sách
        // nguồn hiển thị cho màn hình đó ("Màn hình 1").
        using var fx = Fixture.Create();
        fx.Service.Start();

        Assert.Equal("Màn hình 1", fx.Service.LastDrawnState!.SourceLabel);
    }

    [Fact]
    public void SourceLabel_MonitorSource_EnglishWhenLanguageIsEn()
    {
        // Switch to en before the first draw: the label is formatted from the live table at draw time,
        // so monitor 0 must read "Monitor 1" — identical to the list's menu.source.monitor entry.
        // Đổi sang en trước lần vẽ đầu: label được định dạng từ bảng hiện tại lúc draw, nên monitor 0
        // phải đọc "Monitor 1" — giống hệt mục menu.source.monitor của danh sách.
        using var fx = Fixture.Create();
        fx.L.Set("en");
        fx.Service.Start();

        Assert.Equal("Monitor 1", fx.Service.LastDrawnState!.SourceLabel);
    }

    [Fact]
    public void CloseMenu_HidesAndPersistsOff()
    {
        using var fx = Fixture.Create();
        fx.Service.Start();
        Assert.True(fx.Service.IsVisible);

        fx.Service.CloseMenu();

        Assert.False(fx.Service.IsVisible);
        Assert.Equal(1, fx.Host.HideCalls);
        Assert.False(fx.Settings.Load().FloatingMenuOn);
    }

    [Fact]
    public async Task RapidStateChanges_DrawnAtMostEveryInterval()
    {
        using var fx = Fixture.Create(redrawInterval: TimeSpan.FromHours(1));  // cửa sổ throttle khổng lồ
        fx.Service.Start();  // vẽ ban đầu (bypass throttle — window vừa hiện không được để trống)

        await Task.WhenAll(
            fx.Service.CycleDst(true),
            fx.Service.CycleSrc(true),
            fx.Service.StepOcrFps(+1),
            fx.Service.StepCaptureFps(+1),
            fx.Service.ToggleMergeLines());  // 5 intent dồn dập, cùng mili-giây ảo

        Assert.True(fx.Host.DrawnBitmaps.Count <= 2,
            $"expected at most 2 draws in the throttle window, got {fx.Host.DrawnBitmaps.Count}");
    }

    [Fact]
    public void OnPanelClicked_Chip_ExpandsAndPersists()
    {
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "vi", null, FloatingMenuCollapsed: true));
        fx.Service.Start();  // window cỡ chip
        (int x0, int y0, int w0, int h0) = fx.Host.ShowCalls.Single();
        Assert.Equal(FloatingMenuLayout.ChipSize + 2 * FloatingMenuLayout.ShadowMargin, w0);
        fx.Advance();

        fx.Service.OnPanelClicked(20, 20);  // giữa chip (toạ độ PANEL — host đã trừ shadow)

        Assert.False(fx.Settings.Load().FloatingMenuCollapsed);
        MenuState state = fx.Service.LastDrawnState!;
        Assert.False(state.Collapsed);
        var last = fx.Host.ShowCalls[^1];
        Assert.True(last.W > w0, "expanding must resize the window to the full panel");
    }

    [Fact]
    public void StatsFromRunStats_LandInDrawnMenuState()
    {
        using var fx = Fixture.Create();
        fx.Service.Start();  // vẽ ban đầu @ t=0 (mọi số thống kê bằng 0)
        fx.Advance();        // mở cửa sổ leading-edge 66 ms

        fx.Pipeline.IsRunning = true;
        fx.Overlay.Publish(new OverlayFrame(1920, 1080, DateTime.UtcNow,
            [new OverlayBox(0, 0, 1, 1, "a", "b"), new OverlayBox(0, 0, 1, 1, "c", "")]));  // 2 box, 1 dòng dịch
        for (int i = 0; i < 5; i++) fx.Preview.Publish(new PreviewFrame(i + 1, 1920, 1080, ""));
        fx.StatsTick += 1000;   // cửa sổ fps 1 s trôi qua
        fx.Stats.TickForTest(); // fps = 5 khung / 1 s → stats.Changed (bị throttle cùng mili-giây ảo)
        fx.Advance();           // mở cửa sổ redraw cho intent kế tiếp

        fx.Service.ToggleStats();  // intent thành công → dựng MenuState mới kèm số RunStats trực tiếp

        MenuState state = fx.Service.LastDrawnState!;
        Assert.True(state.StatsOpen);
        Assert.Equal(5.0, state.Fps, 2);
        Assert.Equal(2, state.BoxCount);
        Assert.Equal(1, state.TranslatedLineCount);
    }

    [Fact]
    public async Task StartRpcError_ErrorLineSurvivesPassiveRedraw()
    {
        // I1 / D12: the ~1 s RunStats tick raises stats.Changed with new numbers — the passive
        // repaint must STILL carry the error line, not silently drop it (and its +18 px row).
        using var fx = Fixture.Create();
        fx.Pipeline.StartException = new RpcException(-32000, "ocr-model-missing: PP-OCRv6_small_det");
        fx.Service.Start();
        fx.Advance();

        await fx.Service.PrimaryActionAsync();
        string errorLine = fx.L.Fmt("menu.error.startFailed", "model OCR chưa được cài"); // Task 21: chuỗi i18n thật
        Assert.Equal(errorLine, fx.Service.LastDrawnState!.ErrorLine);  // drawn on the failure

        fx.Pipeline.IsRunning = true;
        for (int i = 0; i < 3; i++) fx.Preview.Publish(new PreviewFrame(i + 1, 1920, 1080, ""));
        fx.StatsTick += 1000;
        fx.Advance();               // let the tick's redraw pass the throttle → a real repaint happens
        fx.Stats.TickForTest();     // fps = 3/1 s → stats.Changed → passive RequestRedraw

        MenuState state = fx.Service.LastDrawnState!;
        Assert.Equal(3.0, state.Fps, 2);                          // the passive repaint really occurred
        Assert.Equal(errorLine, state.ErrorLine);                 // and the error line survived it
    }

    [Fact]
    public async Task OnPanelClicked_HitTestsTheDrawnState_WhenTheOpenedListFrameWasThrottled()
    {
        // I2: clicks must be interpreted against what the user can SEE. Huge throttle window:
        // OpenSourceListAsync opens the list internally but its frame is throttled away → the screen
        // still shows the OLD panel (Overlay row at visible index 2, list rows not painted).
        using var fx = Fixture.Create(redrawInterval: TimeSpan.FromHours(1));
        IReadOnlyList<MonitorInfo> monitors = [];
        IReadOnlyList<WindowInfo> windows = [new WindowInfo("0x1", "Game", "game.exe")];
        fx.Pipeline.SourcesResult = (monitors, windows);
        fx.Pipeline.IsRunning = true;
        fx.Service.Start();

        await fx.Service.OpenSourceListAsync();  // internal state opens the list; the drawn frame does not

        // Centre of the OLD panel's Overlay row in panel coords: header 36, then rows
        // StartStop [36,80), Source [80,124), Overlay [124,168) → centre (160, 146).
        fx.Service.OnPanelClicked(160, 146);

        Assert.Equal([true], fx.OverlayToggle.Calls);   // toggled the row the user actually sees
        Assert.False(fx.Settings.Load().SourceUseWindow); // did NOT select an unpainted list row
    }

    [Fact]
    public void OnDragFinished_ClampsAgainstInjectedWorkAreas()
    {
        using var fx = Fixture.Create();
        // Primary 2560×1440 first (as the query returns it), a left monitor with negative coords after.
        // Màn hình chính 2560×1440 trước (như truy vấn trả về), màn hình trái toạ độ âm sau đó.
        fx.Service.WorkAreasOverride = [(0, 0, 2560, 1440), (-1280, 0, 0, 1440)];
        fx.Service.Start();

        var (x0, y0, _, _) = fx.Host.ShowCalls.Single();
        Assert.Equal(2560 - 16 - 336, x0); // default top-right of the REAL primary area, not the fallback's 1568
        Assert.Equal(16, y0);

        // Inside the primary area: no clamp, no re-show. Trong vùng chính: không kẹp, không hiện lại.
        fx.Service.OnDragFinished(2000, 300);
        AppSettings s = fx.Settings.Load();
        Assert.Equal(2000, s.FloatingMenuX);
        Assert.Equal(300, s.FloatingMenuY);
        int shows = fx.Host.ShowCalls.Count;

        // Overshoot right: clamped to area.Right − windowW and the window is re-positioned.
        // Vượt mép phải: kẹp về Right − rộng window và cửa sổ được đặt lại.
        fx.Service.OnDragFinished(2500, 300);
        s = fx.Settings.Load();
        Assert.Equal(2560 - 336, s.FloatingMenuX); // 2224 — not the fallback area's 1584
        Assert.Equal(300, s.FloatingMenuY);
        Assert.Equal(shows + 1, fx.Host.ShowCalls.Count);

        // Left monitor (negative coords): reachable and NOT clamped to x ≥ 0.
        // Màn hình trái (toạ độ âm): với tới được và KHÔNG bị kẹp về x ≥ 0.
        fx.Service.OnDragFinished(-1000, 300);
        s = fx.Settings.Load();
        Assert.Equal(-1000, s.FloatingMenuX);
        Assert.Equal(300, s.FloatingMenuY);
    }

    [Fact]
    public void Ctor_SubscribesHostClickAndDragEvents()
    {
        using var fx = Fixture.Create();

        Assert.Equal(1, fx.Host.PanelClickedAdds);
        Assert.Equal(1, fx.Host.DragFinishedAdds);
    }

    [Fact]
    public void RaisePanelClicked_ViaHostEvent_ExpandsChipAndPersists()
    {
        // Production-bug guard: the chip is expanded by a click RAISED THROUGH the host event — a
        // service that never subscribed leaves the chip collapsed and the settings untouched.
        // Chốt bug production: chip được mở bằng click PHÁT QUA event host — service không đăng ký
        // sẽ để chip thu gọn và cài đặt nguyên vẹn.
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "vi", null, FloatingMenuCollapsed: true));
        fx.Service.Start();  // window cỡ chip
        (int x0, int y0, int w0, int h0) = fx.Host.ShowCalls.Single();
        Assert.Equal(FloatingMenuLayout.ChipSize + 2 * FloatingMenuLayout.ShadowMargin, w0);
        fx.Advance();

        fx.Host.RaisePanelClicked(20, 20);  // giữa chip (toạ độ PANEL — host đã trừ shadow)

        Assert.False(fx.Settings.Load().FloatingMenuCollapsed);
        MenuState state = fx.Service.LastDrawnState!;
        Assert.False(state.Collapsed);
        var last = fx.Host.ShowCalls[^1];
        Assert.True(last.W > w0, "expanding must resize the window to the full panel");
    }

    [Fact]
    public void RaiseDragFinished_ViaHostEvent_ClampsAndPersists()
    {
        // Mirror of OnDragFinished_ClampsAgainstInjectedWorkAreas, raised through the host event: a
        // missing subscription means no persisted position and no clamp re-show.
        // Gương của OnDragFinished_ClampsAgainstInjectedWorkAreas nhưng phát qua event host: thiếu
        // đăng ký thì vị trí không được lưu và không có lần đặt-lại-cửa-sổ khi kẹp.
        using var fx = Fixture.Create();
        fx.Service.WorkAreasOverride = [(0, 0, 2560, 1440), (-1280, 0, 0, 1440)];
        fx.Service.Start();

        // Inside the primary area: no clamp, no re-show. Trong vùng chính: không kẹp, không hiện lại.
        fx.Host.RaiseDragFinished(2000, 300);
        AppSettings s = fx.Settings.Load();
        Assert.Equal(2000, s.FloatingMenuX);
        Assert.Equal(300, s.FloatingMenuY);
        int shows = fx.Host.ShowCalls.Count;

        // Overshoot right: clamped to area.Right − windowW and the window is re-positioned.
        // Vượt mép phải: kẹp về Right − rộng window và cửa sổ được đặt lại.
        fx.Host.RaiseDragFinished(2500, 300);
        s = fx.Settings.Load();
        Assert.Equal(2560 - 336, s.FloatingMenuX); // 2224 — not the fallback area's 1584
        Assert.Equal(300, s.FloatingMenuY);
        Assert.Equal(shows + 1, fx.Host.ShowCalls.Count);
    }

    [Fact]
    public void Dispose_UnsubscribesAndRaisingAfterDispose_IsSafe()
    {
        using var fx = Fixture.Create();
        fx.Save(new AppSettings("google", "auto", "vi", null, FloatingMenuCollapsed: true));
        fx.Service.Start();
        fx.Advance();

        fx.Service.Dispose();

        Assert.Equal(fx.Host.PanelClickedAdds, fx.Host.PanelClickedRemoves); // unsubscribe at Dispose
        Assert.Equal(fx.Host.DragFinishedAdds, fx.Host.DragFinishedRemoves);

        // Raises after Dispose must be safe no-ops and must not touch the settings file.
        // Raise sau Dispose phải là no-op an toàn và không đụng file cài đặt.
        string before = File.ReadAllText(fx.SettingsPath);
        fx.Host.RaisePanelClicked(20, 20);
        fx.Host.RaiseDragFinished(2000, 300);
        Assert.Equal(before, File.ReadAllText(fx.SettingsPath));
    }

    [Fact]
    public void ToggleVisible_FlipsStateShowHideAndPersists()
    {
        using var fx = Fixture.Create();
        fx.Service.Start(); // FloatingMenuOn defaults to true → shown
        Assert.True(fx.Service.IsVisible);
        int shows = fx.Host.ShowCalls.Count;

        bool now = fx.Service.ToggleVisible(); // hide
        Assert.False(now);
        Assert.False(fx.Service.IsVisible);
        Assert.Equal(1, fx.Host.HideCalls);
        Assert.False(fx.Settings.Load().FloatingMenuOn);

        // Re-showing must work even though the persisted flag just read off.
        // Hiện lại phải hoạt động dù cờ vừa lưu đang off.
        now = fx.Service.ToggleVisible();
        Assert.True(now);
        Assert.True(fx.Service.IsVisible);
        Assert.Equal(shows + 1, fx.Host.ShowCalls.Count);
        Assert.True(fx.Settings.Load().FloatingMenuOn);
    }

    [Fact]
    public async Task PipelineEvents_SubscribedAtCtor_RedrawOnRaise_UnsubscribedAtDispose()
    {
        using var fx = Fixture.Create();
        // RunStats keeps the legacy state event; the menu mirrors the shared runtime event instead.
        // RunStats giữ event state cũ; menu phản chiếu event runtime dùng chung.
        Assert.Equal(1, fx.Pipeline.StateChangedAdds);
        Assert.Equal(1, fx.Pipeline.RuntimeChangedAdds);
        Assert.Equal(2, fx.Pipeline.PipelineStateChangedAdds);

        fx.Service.Start();
        int draws = fx.Host.DrawnBitmaps.Count;
        fx.Advance(); // open the leading-edge window

        fx.Pipeline.Phase = PipelineRuntimePhase.Ready; // an observable shared-state change
        fx.Pipeline.RaiseRuntimeChanged();              // must redraw from Pipeline.Runtime
        Assert.Equal(draws + 1, fx.Host.DrawnBitmaps.Count);
        Assert.Equal(PipelineRuntimePhase.Ready, fx.Service.LastDrawnState!.Runtime.Phase);

        fx.Service.Dispose();
        Assert.Equal(0, fx.Pipeline.StateChangedRemoves); // RunStats still owns its legacy subscription.
        Assert.Equal(1, fx.Pipeline.RuntimeChangedRemoves);
        Assert.Equal(1, fx.Pipeline.PipelineStateChangedRemoves);

        // Post-dispose: events and intents are safe no-ops — no draw, no persist, no re-create.
        // Sau Dispose: event và intent là no-op an toàn — không vẽ, không lưu, không tạo lại window.
        int shows = fx.Host.ShowCalls.Count;
        fx.Pipeline.Phase = PipelineRuntimePhase.Stopped;
        fx.Pipeline.RaiseRuntimeChanged();
        fx.Pipeline.RaisePipelineStateChanged(false, "test");
        fx.Save(new AppSettings("google", "auto", "vi", null)); // settings.Changed — already unsubscribed
        fx.StatsTick += 1000;
        fx.Stats.TickForTest();                                   // stats.Changed — already unsubscribed
        fx.Advance();
        await fx.Service.PrimaryActionAsync();
        fx.Service.ToggleStats();
        await fx.Service.CycleDst(true);
        Assert.Equal("vi", fx.Settings.Load().Dst);                 // post-dispose intent: no mutation
        await fx.Service.SelectSourceAsync(new SourceItem(false, -1, "game.exe — Game", "0xABC"));
        Assert.False(fx.Settings.Load().SourceUseWindow);
        fx.Service.OnPanelClicked(20, 20);
        fx.Service.OnDragFinished(100, 100);
        fx.Service.CloseMenu();

        Assert.Equal(draws + 1, fx.Host.DrawnBitmaps.Count); // nothing new was drawn
        Assert.Equal(shows, fx.Host.ShowCalls.Count);
        Assert.Equal(1, fx.Host.CreateMenuCalls);            // no re-create after dispose
    }

    [Fact]
    public async Task AppearanceWallpaper_ServiceLoadsPreparedMaterialWithoutChangingGeometryOrThrottle()
    {
        using var fx = Fixture.Create(withWallpaperStore: true);
        using (var bitmap = new Bitmap(8, 4))
        using (var png = new MemoryStream())
        {
            using (Graphics g = Graphics.FromImage(bitmap)) g.Clear(Color.Red);
            bitmap.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            png.Position = 0;
            WallpaperAssetInfo asset = await fx.WallpaperStore!.ImportAsync(png, "red.png",
                TestContext.Current.CancellationToken);
            fx.Save(AppSettings.Default with
            {
                FloatingMenuCollapsed = true,
                WallpaperAssetId = asset.Id,
                WallpaperFit = "stretch",
                WallpaperOpacity = 50,
                WallpaperBlur = 0,
                WallpaperFade = false,
                AppearanceRevision = 1,
            });
        }

        fx.Service.Start();
        Assert.Single(fx.Host.DrawnBitmaps); // immediate base paint; prepared wallpaper completes asynchronously
        var (x, y, w, h) = fx.Host.ShowCalls.Single();
        Assert.Equal(FloatingMenuLayout.ChipSize + 2 * FloatingMenuLayout.ShadowMargin, w);
        Assert.Equal(h, w);

        for (int attempt = 0; attempt < 100 && fx.Host.DrawnBitmaps.Count < 2; attempt++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            fx.Advance();
            fx.Pipeline.RaiseRuntimeChanged();
        }

        Assert.Equal(2, fx.Host.DrawnBitmaps.Count);
        Bitmap ready = fx.Host.DrawnBitmaps[^1];
        Color blended = ready.GetPixel(FloatingMenuLayout.ShadowMargin + 2,
            FloatingMenuLayout.ShadowMargin + 22);
        Assert.True(blended.R > 100 && blended.G < 30 && blended.B < 30,
            $"service did not push the prepared wallpaper material: {blended}");
        Assert.Single(fx.Host.ShowCalls); // material readiness must not resize/reposition the chip

        // Ready completion may open the throttle between loop iterations, so prime one revision first.
        fx.Save(fx.Settings.Load() with { WallpaperOpacity = 80, AppearanceRevision = 2 });
        int completedDraws = fx.Host.DrawnBitmaps.Count;
        fx.Save(fx.Settings.Load() with { WallpaperOpacity = 90, AppearanceRevision = 3 });
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal(completedDraws, fx.Host.DrawnBitmaps.Count); // same timestamp: leading edge stays closed
    }

    [Fact]
    public async Task AppearanceWallpaper_NewerRevisionSupersedesBlockedPreparation()
    {
        var store = new DeferredWallpaperStore();
        using var fx = Fixture.Create(wallpaperStore: store);
        AppSettings first = AppSettings.Default with
        {
            FloatingMenuCollapsed = true,
            WallpaperAssetId = Guid.NewGuid().ToString("N"),
            WallpaperFit = "stretch",
            WallpaperOpacity = 100,
            WallpaperFade = false,
            AppearanceRevision = 1,
        };
        fx.Save(first);
        fx.Service.Start();
        await store.FirstOpened.WaitAsync(TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);

        fx.Advance();
        fx.Save(first with { AppearanceRevision = 2 });
        Assert.Equal(2, fx.Host.DrawnBitmaps.Count); // base paint for each revision
        Assert.Equal(1, store.OpenCalls); // the first prepared stream is still blocked

        store.ReleaseFirst();
        for (int attempt = 0; attempt < 100 &&
            (store.OpenCalls < 2 || fx.Host.DrawnBitmaps.Count < 3); attempt++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
            fx.Advance();
            fx.Pipeline.RaiseRuntimeChanged();
        }

        Assert.Equal(2, store.OpenCalls);
        Assert.True(fx.Host.DrawnBitmaps.Count >= 3,
            $"newest revision never produced a ready frame; draws={fx.Host.DrawnBitmaps.Count}");
        Color ready = fx.Host.DrawnBitmaps[^1].GetPixel(
            FloatingMenuLayout.ShadowMargin + 5, FloatingMenuLayout.ShadowMargin + 22);
        Assert.True(ready.B > 100 && ready.R < 30 && ready.G < 30,
            $"stale revision-1 red surface won over revision-2 blue: {ready}");
    }

    [Fact]
    public async Task SameKeyRedraws_DoNotStarveInflightWallpaperPreparation()
    {
        var store = new DeferredWallpaperStore();
        using var fx = Fixture.Create(wallpaperStore: store);
        var wallpaperFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fx.Host.OnDrawMenu = bitmap =>
        {
            Color pixel = bitmap.GetPixel(FloatingMenuLayout.ShadowMargin + 5,
                FloatingMenuLayout.ShadowMargin + 22);
            if (pixel.R > 100 && pixel.G < 30 && pixel.B < 30) wallpaperFrame.TrySetResult();
        };
        fx.Save(AppSettings.Default with
        {
            FloatingMenuCollapsed = true,
            WallpaperAssetId = Guid.NewGuid().ToString("N"),
            WallpaperFit = "stretch",
            WallpaperOpacity = 100,
            WallpaperFade = false,
            AppearanceRevision = 1,
        });
        fx.Service.Start();
        await store.FirstOpened.WaitAsync(TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);

        // Ordinary state redraws keep B's revision/size key unchanged while its first stream is blocked.
        for (int i = 0; i < 3; i++)
        {
            fx.Pipeline.IsRunning = i % 2 == 0;
            fx.Advance();
            fx.Pipeline.RaiseRuntimeChanged();
        }
        Assert.True(fx.Host.DrawnBitmaps.Count >= 3);
        Assert.Equal(1, store.OpenCalls);

        store.ReleaseFirst();
        fx.Advance();
        fx.Pipeline.RaiseStateChanged(); // opens the existing throttle; does not change state or force a reload
        await wallpaperFrame.Task.WaitAsync(TimeSpan.FromSeconds(2),
            TestContext.Current.CancellationToken);

        Assert.Equal(1, store.OpenCalls); // one publication, not a forced reload after starvation
        Color ready = fx.Host.DrawnBitmaps[^1].GetPixel(
            FloatingMenuLayout.ShadowMargin + 5, FloatingMenuLayout.ShadowMargin + 22);
        Assert.True(ready.R > 100 && ready.G < 30 && ready.B < 30,
            $"same-key load never produced wallpaper: {ready}");
    }

    private sealed class DeferredWallpaperStore : IWallpaperStore
    {
        private readonly TaskCompletionSource<Stream> _firstRelease =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstOpened =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _openCalls;

        public Task FirstOpened => _firstOpened.Task;
        public int OpenCalls => _openCalls;

        public Task<Stream> OpenReadAsync(string assetId, int blur, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref _openCalls);
            if (call == 1)
            {
                _firstOpened.TrySetResult();
                return _firstRelease.Task;
            }
            return Task.FromResult<Stream>(SolidPng(Color.Blue));
        }

        public void ReleaseFirst() => _firstRelease.TrySetResult(SolidPng(Color.Red));

        public Task<WallpaperAssetInfo> ImportAsync(Stream input, string fileName,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteAsync(string assetId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        private static MemoryStream SolidPng(Color color)
        {
            using var bitmap = new Bitmap(8, 4);
            using (Graphics g = Graphics.FromImage(bitmap)) g.Clear(color);
            var stream = new MemoryStream();
            bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
            stream.Position = 0;
            return stream;
        }
    }

    /// <summary>ILogger ghi lại message ≥ Warning để xác nhận Start() log khi window menu không được tạo. Records warning+ messages to confirm Start() logs when the menu window is not created.</summary>
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
