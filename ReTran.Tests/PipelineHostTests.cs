using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ReTran.Core.Capture;
using ReTran.Core.Capture.Hook;
using ReTran.Core.Cli;
using ReTran.Core.Config;
using ReTran.Core.JsonRpc;
using ReTran.Core.OcrClient;
using ReTran.Core.Serve;
using ReTran.Core.Translate;
using Xunit;
using AppPreview = ReTran_App.Services.Preview;
using Color = System.Drawing.Color;
using ImageFormat = System.Drawing.Imaging.ImageFormat;
using Frame = ReTran.Core.Capture.Frame;

namespace RetranCore.Tests;

public class PipelineHostTests
{
    private sealed class FakeSidecarRpc : ISidecarRpc
    {
        public JsonNode? NextResult { get; set; }
        public Exception? Throw { get; set; }

        /// <summary>
        /// Per-method result overrides, consulted before <see cref="NextResult"/>; lets one fake
        /// answer <c>ocr.models.list</c> with a catalog while spots return a spot result.
        /// Kết quả ghi đè theo method, tra trước <see cref="NextResult"/>; cho phép một fake
        /// trả <c>ocr.models.list</c> bằng catalog trong khi spot trả kết quả spot.
        /// </summary>
        public Dictionary<string, JsonNode?> ResultsByMethod { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Per-method exceptions thrown after the call is recorded; lets a test fail only
        /// <c>ocr.spot</c> (the warmup) without breaking the rest.
        /// Ngoại lệ theo method, ném sau khi call đã được ghi; cho test hỏng riêng
        /// <c>ocr.spot</c> (warmup) mà không ảnh hưởng phần còn lại.
        /// </summary>
        public Dictionary<string, Exception> ThrowByMethod { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Optional per-method gates a call must pass before answering; lets a test hold a
        /// warmup in <c>loading</c>, hold a validation call mid-flight, and observe
        /// cancellations.
        /// Kệ theo method mà lời gọi phải đi qua trước khi trả lời; cho test giữ warmup ở
        /// trạng thái <c>loading</c>, giữ một lời gọi validation đang bay, và quan sát các
        /// lệnh hủy.
        /// </summary>
        public Dictionary<string, TaskCompletionSource> GateByMethod { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Every call in arrival order (method + params), written from the loop, the warmup and
        /// the test thread, read while they run.
        /// Mọi lời gọi theo thứ tự đến (method + params), ghi từ loop, warmup và luồng
        /// test, đọc trong khi chúng chạy.
        /// </summary>
        public ConcurrentQueue<(string Method, JsonNode? Params)> Calls { get; } = new();

        public Action<string>? Called { get; set; }

        public async Task<JsonNode?> CallAsync(string method, JsonNode? @params, CancellationToken ct)
        {
            Calls.Enqueue((method, @params));
            Called?.Invoke(method);
            if (GateByMethod.TryGetValue(method, out TaskCompletionSource? gate))
            {
                // Model the real transport faithfully: SidecarProcess.CallAsync throws on a
                // pre-cancelled token (its _writeLock.WaitAsync(ct)) and cancels a waiting
                // call — Task.WaitAsync's completed-task fast path must never mask a cancel.
                // Mô phỏng trung thực transport thật: SidecarProcess.CallAsync ném với token
                // đã hủy sẵn (qua _writeLock.WaitAsync(ct)) và hủy lời gọi đang chờ — đường
                // tắt tác vụ đã hoàn của Task.WaitAsync không được che lệnh hủy.
                ct.ThrowIfCancellationRequested();
                await gate.Task.WaitAsync(ct);
            }
            if (ThrowByMethod.TryGetValue(method, out Exception? perMethod)) throw perMethod;
            if (Throw is not null) throw Throw;
            return ResultsByMethod.TryGetValue(method, out JsonNode? result) ? result : NextResult;
        }
    }

    /// <summary>
    /// Capture source with stop/dispose counters, so replace tests can assert the old session's
    /// source was stopped and disposed exactly once (and that rollback builds a NEW instance
    /// instead of reusing the disposed one).
    /// Capture source kèm bộ đếm stop/dispose, để test replace assert được source của phiên cũ
    /// đã dừng và dispose đúng một lần (và rollback phải dựng instance MỚI thay vì dùng lại
    /// instance đã dispose).
    /// </summary>
    private sealed class CountingCaptureSource : ICaptureSource
    {
        private readonly Queue<Frame> _pending = new();
        private int _disposeCount;

        public CaptureTarget Target { get; } = new ScreenTarget(0);
        public event EventHandler<FrameArrivedEventArgs>? FrameArrived;
        public bool IsRunning { get; private set; }
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public int StopCount { get; private set; }

        public void Start()
        {
            IsRunning = true;
            while (_pending.Count > 0)
                FrameArrived?.Invoke(this, new FrameArrivedEventArgs(_pending.Dequeue()));
        }

        public void Stop()
        {
            IsRunning = false;
            StopCount++;
        }

        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposeCount) != 1) return;
            IsRunning = false;
            while (_pending.Count > 0) _pending.Dequeue().Dispose();
        }

        /// <summary>Queues (pre-Start) or raises a frame. Xếp hàng (trước Start) hoặc phát frame.</summary>
        public void Raise(Frame frame)
        {
            if (IsRunning) FrameArrived?.Invoke(this, new FrameArrivedEventArgs(frame));
            else _pending.Enqueue(frame);
        }
    }

    /// <summary>Translator stub counting calls per session (Name matches the registry key used by core.start).</summary>
    private sealed class CountingTranslator : ITranslator
    {
        private int _calls;

        public string Name => "google";
        public int Calls => Volatile.Read(ref _calls);
        public void Reset() => Interlocked.Exchange(ref _calls, 0);

        public Task<string> TranslateAsync(string text, string src, string dst, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult("vi:" + text);
        }
    }

    /// <summary>Annotator stub returning fixed JPEG bytes so tests can assert the exact payload.</summary>
    private sealed class FakeAnnotator : IFrameAnnotator
    {
        private int _calls;

        public byte[] Result { get; set; } = [1, 2, 3];

        /// <summary>Output size the fake reports; defaults to TinyFrame's 2×2. Kích thước fake báo ra; mặc định 2×2 như TinyFrame.</summary>
        public int Width { get; set; } = 2;
        public int Height { get; set; } = 2;

        public int Calls => Volatile.Read(ref _calls);
        public ConcurrentQueue<AnnotSnapshot> Snapshots { get; } = new();

        public AnnotatedFrame Annotate(Frame frame, AnnotSnapshot? snapshot)
        {
            Interlocked.Increment(ref _calls);
            if (snapshot is not null) Snapshots.Enqueue(snapshot);
            return new AnnotatedFrame(Result, Width, Height);
        }
    }

    private sealed class PreparedHookSource : ICaptureSource, ICaptureFailureSource
    {
        private readonly Queue<Frame> _pending = new();
        private int _disposeCount;

        public PreparedHookSource(HookTarget target, bool queueFirstFrame = true)
        {
            Target = target;
            if (queueFirstFrame) _pending.Enqueue(TinyFrame());
        }

        public CaptureTarget Target { get; }
        public event EventHandler<FrameArrivedEventArgs>? FrameArrived;
        public event EventHandler<CaptureFailedEventArgs>? Failed;
        public Exception? StartException { get; set; }
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public int ReleaseCount { get; private set; }
        public int StartCount { get; private set; }
        public bool IsRunning { get; private set; }
        public bool HasFrameSubscribers => FrameArrived is not null;
        public bool HasFailureSubscribers => Failed is not null;

        public void Start()
        {
            StartCount++;
            if (StartException is not null) throw StartException;
            IsRunning = true;
            while (_pending.Count > 0)
                FrameArrived?.Invoke(this, new FrameArrivedEventArgs(_pending.Dequeue()));
        }

        public void Stop() => IsRunning = false;

        public void Dispose()
        {
            if (Interlocked.Increment(ref _disposeCount) != 1) return;
            IsRunning = false;
            ReleaseCount++;
            while (_pending.Count > 0) _pending.Dequeue().Dispose();
        }

        public void Raise(Frame frame)
        {
            if (IsRunning) FrameArrived?.Invoke(this, new FrameArrivedEventArgs(frame));
            else _pending.Enqueue(frame);
        }

        public void Fail(string reason = "device-lost", string message = "device was lost") =>
            Failed?.Invoke(this, new CaptureFailedEventArgs(reason, message));
    }

    private sealed class NoHeartbeatHookSource : ICaptureSource, ICaptureFailureSource, ICaptureFirstFrameTimeoutSource
    {
        public NoHeartbeatHookSource(HookTarget target) => Target = target;

        public CaptureTarget Target { get; }
        public TimeSpan FirstFrameTimeout => TimeSpan.FromSeconds(30);
        public event EventHandler<FrameArrivedEventArgs>? FrameArrived { add { } remove { } }
        public event EventHandler<CaptureFailedEventArgs>? Failed;
        public bool IsRunning { get; private set; }

        public void Start()
        {
            IsRunning = true;
            var timeout = new Thread(() =>
            {
                Thread.Sleep(5500);
                Failed?.Invoke(this, new CaptureFailedEventArgs(
                    "hook-timeout", "native hook did not publish a heartbeat during bootstrap."));
            }) { IsBackground = true };
            timeout.Start();
        }

        public void Stop() => IsRunning = false;
        public void Dispose() => IsRunning = false;
    }

    /// <summary>
    /// Long-lived JSON-RPC transport: blocking read channel, captured writes, and an auto-responder
    /// that answers translate.request_cache with an all-miss result (no real App in tests).
    /// Transport JSON-RPC dài hạn: kênh đọc blocking, ghi có capture, và auto-responder trả
    /// translate.request_cache dạng all-miss (test không cần App thật).
    /// </summary>
    private sealed class PeerTransport : IJsonRpcTransport
    {
        private readonly Channel<string> _in = Channel.CreateUnbounded<string>();
        private readonly ConcurrentQueue<string> _out = new();

        public string[] OutSnapshot() => [.. _out];

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            while (await _in.Reader.WaitToReadAsync(ct))
            {
                if (_in.Reader.TryRead(out string? line)) return line;
            }
            return null;
        }

        public Task WriteLineAsync(string line, CancellationToken ct)
        {
            _out.Enqueue(line);
            AutoRespond(line);
            return Task.CompletedTask;
        }

        public void Complete() => _in.Writer.TryComplete();

        private void AutoRespond(string line)
        {
            JsonNode? node = JsonRpc.ParseLine(line);
            if (node?["id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out string? id))
                return; // notification (no id) -> nothing to answer
            if (node?["method"] is not JsonValue methodValue || !methodValue.TryGetValue<string>(out string? method))
                return; // a response line, not a request

            if (method == "translate.request_cache")
            {
                var result = new JsonObject
                {
                    ["hits"] = new JsonObject(),
                    ["misses"] = node!["params"]?["texts"] is JsonArray texts
                        ? texts.DeepClone()
                        : new JsonArray(),
                };
                _in.Writer.TryWrite(JsonRpc.SerializeResponse(new JsonRpcResponse(id, result, null)));
            }
            else
            {
                _in.Writer.TryWrite(JsonRpc.SerializeResponse(new JsonRpcResponse(id, null,
                    new JsonRpcError(RpcErrorCodes.MethodNotFound, $"Method not found: {method}"))));
            }
        }
    }

    private sealed class Peer : IAsyncDisposable
    {
        public PeerTransport Transport { get; } = new();
        public JsonRpcServer Server { get; } = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _run;

        public Peer() => _run = Server.RunAsync(Transport, _cts.Token);

        public async ValueTask DisposeAsync()
        {
            Transport.Complete();
            try { await _run.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch { /* read loop may fault on cancellation — test end */ }
            _cts.Dispose();
        }
    }

    private static JsonObject StartParams(
        string kind = "screen",
        int monitor = 0,
        string? hwnd = null,
        string provider = "google",
        string src = "auto",
        string dst = "vi")
    {
        var source = new JsonObject { ["kind"] = kind };
        if (hwnd is not null) source["hwnd"] = hwnd;
        else source["monitor"] = monitor;
        return new JsonObject
        {
            ["source"] = source,
            ["translate"] = new JsonObject { ["provider"] = provider, ["src"] = src, ["dst"] = dst },
            ["ocrFps"] = 10,
            ["captureFps"] = 10,
        };
    }

    private static JsonObject HookStartParams(int processId = 123, nint hwnd = 0x123, Guid? permit = null)
    {
        JsonObject parameters = StartParams(kind: "hook", hwnd: $"0x{hwnd:X}");
        JsonObject source = parameters["source"]!.AsObject();
        source["processId"] = processId;
        source["permit"] = (permit ?? Guid.NewGuid()).ToString();
        return parameters;
    }

    private static TranslatorRegistry RegistryWith(ITranslator translator)
    {
        var registry = new TranslatorRegistry();
        registry.Register(translator);
        return registry;
    }

    /// <summary>Fresh preview shared-memory name per test so parallel runs never collide. Tên shared memory preview mới cho mỗi test để chạy song song không đụng nhau.</summary>
    private static string UniquePreviewMapName(string stem) => $@"Local\ReTran.Preview.Test.{stem}.{Guid.NewGuid():N}";

    private static Frame TinyFrame() => Frame.FromBgra(2, 2, new byte[16]);

    private static Frame StyleFrame()
    {
        byte[] pixels = new byte[100 * 100 * 4];
        for (int y = 0; y < 100; y++)
        {
            for (int x = 0; x < 100; x++)
            {
                bool inside = x is >= 20 and < 60 && y is >= 20 and < 60;
                byte value = (byte)(inside ? 0 : 255);
                int offset = (y * 100 + x) * 4;
                pixels[offset] = value;
                pixels[offset + 1] = value;
                pixels[offset + 2] = value;
                pixels[offset + 3] = 255;
            }
        }

        return Frame.FromBgra(100, 100, pixels);
    }

    private static string CreatePngFile(string root)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "session.png");
        using var bitmap = new Bitmap(3, 2);
        using (Graphics graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.DarkOrange);
        bitmap.Save(path, ImageFormat.Png);
        return path;
    }

    private static JsonObject SpotResult(params string[] texts)
    {
        var spots = new JsonArray();
        foreach (string t in texts)
        {
            spots.Add(new JsonObject
            {
                ["box"] = new JsonArray(
                    new JsonArray(0, 0), new JsonArray(1, 0),
                    new JsonArray(1, 1), new JsonArray(0, 1)),
                ["text"] = t,
                ["score"] = 0.9,
            });
        }
        return new JsonObject { ["spots"] = spots, ["elapsed_ms"] = 5 };
    }

    private static JsonObject StyleSpotResult() => new()
    {
        ["spots"] = new JsonArray(new JsonObject
        {
            ["box"] = new JsonArray(
                new JsonArray(20d, 20d), new JsonArray(60d, 20d),
                new JsonArray(60d, 60d), new JsonArray(20d, 60d)),
            ["text"] = "X",
            ["score"] = 0.9,
        }),
        ["elapsed_ms"] = 5,
    };

    /// <summary>
    /// Builds an <c>ocr.models.list</c> reply with one catalog entry per model (only the
    /// <c>name</c>/<c>installed</c> fields the core's installed check reads).
    /// Dựng phản hồi <c>ocr.models.list</c> với một mục catalog mỗi model (chỉ các field
    /// <c>name</c>/<c>installed</c> mà bước kiểm tra installed của core đọc).
    /// </summary>
    private static JsonObject CatalogResult(params (string Name, bool Installed)[] models)
    {
        var catalog = new JsonArray();
        foreach ((string name, bool installed) in models)
        {
            catalog.Add(new JsonObject
            {
                ["name"] = name,
                ["kind"] = name.StartsWith("det", StringComparison.Ordinal) ? "det" : "rec",
                ["installed"] = installed,
                ["inUse"] = false,
            });
        }
        return new JsonObject { ["catalog"] = catalog };
    }

    /// <summary>
    /// Builds a host; when <paramref name="sources"/> is given, every start opens a fresh fake
    /// source with one frame queued (flushed at Start, consumed by the first-frame wait).
    /// Tạo host; khi truyền <paramref name="sources"/>, mỗi lần start mở source giả mới với 1 frame
    /// xếp hàng sẵn (phát lúc Start, được bước chờ frame đầu tiêu thụ).
    /// </summary>
    private static PipelineHost CreateHost(
        ISidecarRpc? rpc,
        TranslatorRegistry registry,
        JsonRpcServer server,
        List<FakeCaptureSource>? sources = null,
        TextWriter? stderr = null,
        Func<OcrLoopOptions, ICaptureSource>? sourceFactory = null,
        IFrameAnnotator? annotator = null,
        string? previewMapName = null,
        Func<ReTran.Core.Llm.LlmSettings, ITranslator>? llmFactory = null,
        Func<HookTarget, Guid, int, CancellationToken, Task<ICaptureSource>>? preparedHookFactory = null,
        string? ocrShmName = null)
    {
        Func<OcrLoopOptions, ICaptureSource>? factory = sourceFactory;
        if (factory is null && sources is not null)
        {
            factory = _ =>
            {
                var source = new FakeCaptureSource();
                source.Raise(TinyFrame());
                sources.Add(source);
                return source;
            };
        }
        return new PipelineHost(rpc, registry, server, stderr ?? new StringWriter(), factory, annotator,
            previewMapName: previewMapName, llmFactory: llmFactory, preparedHookFactory: preparedHookFactory,
            ocrShmName: ocrShmName ?? $@"Local\ReTran.Ocr.Test.{Guid.NewGuid():N}");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"timed out waiting for {what}");
    }

    private static async Task<JsonNode?> WaitForNotificationAsync(Peer peer, string method)
    {
        JsonNode? found = null;
        await WaitUntilAsync(() =>
        {
            foreach (string line in peer.Transport.OutSnapshot())
            {
                JsonNode? node = JsonRpc.ParseLine(line);
                if (node?["id"] is null
                    && node?["method"] is JsonValue methodValue
                    && methodValue.TryGetValue<string>(out string? m)
                    && m == method)
                {
                    found = node["params"];
                    return true;
                }
            }
            return false;
        }, $"notification {method}");
        return found;
    }

    /// <summary>
    /// Collects every <paramref name="method"/> notification currently on the wire (counting all,
    /// not just the first) so "exactly once" / "none" can be asserted.
    /// Thu mọi thông báo <paramref name="method"/> đang có trên wire (đếm tất cả, không chỉ cái
    /// đầu) để assert được "đúng 1 lần" / "không có".
    /// </summary>
    private static List<JsonNode?> NotificationsOf(Peer peer, string method)
    {
        var found = new List<JsonNode?>();
        foreach (string line in peer.Transport.OutSnapshot())
        {
            JsonNode? node = JsonRpc.ParseLine(line);
            if (node?["id"] is null
                && node?["method"] is JsonValue methodValue
                && methodValue.TryGetValue<string>(out string? m)
                && m == method)
            {
                found.Add(node["params"]);
            }
        }
        return found;
    }

    private static void AssertCornerTicks(JsonNode? payload, bool expected)
    {
        Assert.NotNull(payload);
        Assert.Equal(expected, payload["cornerTicks"]?.GetValue<bool>());
    }

    [Fact]
    public async Task Start_InvalidSourceKind_InvalidParams()
    {
        await using var host = CreateHost(new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer());
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(StartParams(kind: "bogus"), CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
    }

    [Fact]
    public async Task Start_UnknownProvider_InvalidParams()
    {
        await using var host = CreateHost(new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer());
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(StartParams(provider: "deepl"), CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_OverlayCornerTicksMissing_DefaultsTrue(bool includeOverlay)
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources);

        JsonObject parameters = StartParams();
        if (includeOverlay) parameters["overlay"] = new JsonObject();
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());

        JsonNode? frame = await WaitForNotificationAsync(peer, "frame.translated");
        AssertCornerTicks(frame, true);
    }

    [Fact]
    public async Task Start_OverlayCornerTicksFalse_UsesSameFlagForSnapshotAndWire()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var annotator = new FakeAnnotator();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources,
            annotator: annotator, previewMapName: UniquePreviewMapName("corner-ticks"));

        JsonObject parameters = StartParams();
        parameters["overlay"] = new JsonObject { ["cornerTicks"] = false };
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());

        JsonNode? frame = await WaitForNotificationAsync(peer, "frame.translated");
        // A later frame lets the annotation loop observe the snapshot published by the first cycle.
        sources[^1].Raise(TinyFrame());
        await WaitUntilAsync(() => !annotator.Snapshots.IsEmpty, "annotation snapshot");

        (bool? Wire, bool? Snapshot) expected = (false, false);
        (bool? Wire, bool? Snapshot) actual = (
            frame?["cornerTicks"]?.GetValue<bool>(),
            annotator.Snapshots.Last().CornerTicks);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Start_OverlayCornerTicksChange_AppliesOnlyToNextSession()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources);

        JsonObject parameters = StartParams();
        parameters["overlay"] = new JsonObject { ["cornerTicks"] = false };
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        JsonNode? firstPayload = await WaitForNotificationAsync(peer, "frame.translated");
        AssertCornerTicks(firstPayload, false);

        // Mutating the input object for a later start must not change the active session.
        parameters["overlay"]!["cornerTicks"] = true;
        int beforeCurrent = NotificationsOf(peer, "frame.translated").Count;
        sources[^1].Raise(TinyFrame());
        await WaitUntilAsync(() => NotificationsOf(peer, "frame.translated").Count > beforeCurrent,
            "current-session frame after overlay input change");
        JsonNode? currentPayload = NotificationsOf(peer, "frame.translated")[beforeCurrent];
        AssertCornerTicks(currentPayload, false);
        AssertCornerTicks(firstPayload, false);

        await host.StopAsync(null, CancellationToken.None);
        int beforeNext = NotificationsOf(peer, "frame.translated").Count;
        started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        await WaitUntilAsync(() => NotificationsOf(peer, "frame.translated").Count > beforeNext,
            "next-session frame with changed overlay input");

        JsonNode? nextPayload = NotificationsOf(peer, "frame.translated")[beforeNext];
        AssertCornerTicks(nextPayload, true);
        AssertCornerTicks(firstPayload, false);
        AssertCornerTicks(currentPayload, false);
    }

    [Fact]
    public async Task Start_OverlayCornerTicksNonBoolean_InvalidParams()
    {
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => new FakeCaptureSource());

        JsonObject parameters = StartParams();
        parameters["overlay"] = new JsonObject { ["cornerTicks"] = "false" };
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));

        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
        Assert.Contains("overlay.cornerTicks", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_ResultGameStyleTrue_SampledColorsReachFrameTranslated()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = StyleSpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources);

        JsonObject parameters = StartParams();
        parameters["result"] = new JsonObject { ["gameStyle"] = true };
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(StyleFrame());

        JsonNode? frame = await WaitForNotificationAsync(peer, "frame.translated");
        JsonObject box = Assert.Single(frame!["boxes"]!.AsArray())!.AsObject();
        Assert.Equal("#FFFFFF", box["backgroundColor"]!.GetValue<string>());
        Assert.Equal("#000000", box["textColor"]!.GetValue<string>());
    }

    [Fact]
    public async Task Start_ResultGameStyleNonBoolean_InvalidParams()
    {
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => new FakeCaptureSource());

        JsonObject parameters = StartParams();
        parameters["result"] = new JsonObject { ["gameStyle"] = "true" };
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));

        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
        Assert.Contains("result.gameStyle", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_Appearance_SanitizesValidatesAndHandsOffEffectiveSnapshotWithoutPath()
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-core-appearance-{Guid.NewGuid():N}");
        string wallpaperPath = CreatePngFile(root);
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var annotator = new FakeAnnotator();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources,
            annotator: annotator, previewMapName: UniquePreviewMapName("appearance"));
        JsonObject parameters = StartParams();
        parameters["overlay"] = new JsonObject
        {
            ["cornerTicks"] = false,
            ["appearance"] = new JsonObject
            {
                ["revision"] = 7,
                ["glass"] = "frosted",
                ["strength"] = 160,
                ["fit"] = "cover",
                ["opacity"] = -8,
                ["blur"] = 99,
                ["fade"] = false,
                ["wallpaperPath"] = wallpaperPath,
                ["assetId"] = "must-not-be-relayed",
            },
        };

        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        File.Delete(wallpaperPath); // A retained GDI+/file lock would make this fail on Windows.
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        JsonNode? frame = await WaitForNotificationAsync(peer, "frame.translated");
        sources[^1].Raise(TinyFrame());
        await WaitUntilAsync(() => !annotator.Snapshots.IsEmpty, "appearance annotation snapshot");

        JsonObject? appearance = frame?["appearance"]?.AsObject();
        Assert.NotNull(appearance);
        Assert.Equal(7, appearance["revision"]!.GetValue<int>());
        Assert.Equal("frosted", appearance["glass"]!.GetValue<string>());
        Assert.Equal(100, appearance["strength"]!.GetValue<int>());
        Assert.Equal("fill", appearance["fit"]!.GetValue<string>());
        Assert.Equal(0, appearance["opacity"]!.GetValue<int>());
        Assert.Equal(24, appearance["blur"]!.GetValue<int>());
        Assert.False(appearance["fade"]!.GetValue<bool>());
        Assert.True(appearance["hasWallpaper"]!.GetValue<bool>());
        Assert.DoesNotContain("wallpaperPath", frame!.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("assetId", frame.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(wallpaperPath, frame.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        OverlayAppearance? snapshot = annotator.Snapshots.Last().Appearance;
        Assert.NotNull(snapshot);
        Assert.Equal(appearance["revision"]!.GetValue<int>(), snapshot.Revision);
        Assert.True(snapshot.HasWallpaper);
        Assert.False(annotator.Snapshots.Last().CornerTicks);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    public async Task Start_MissingOrCorruptWallpaper_FallsBackWithoutFailingStart(string kind)
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-core-appearance-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string wallpaperPath = Path.Combine(root, "broken.png");
        if (kind == "corrupt") await File.WriteAllBytesAsync(wallpaperPath, [1, 2, 3, 4]);
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var stderr = new StringWriter();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources, stderr);
        JsonObject parameters = StartParams();
        parameters["overlay"] = new JsonObject
        {
            ["appearance"] = new JsonObject
            {
                ["revision"] = 3,
                ["glass"] = "transparent",
                ["strength"] = 45,
                ["fit"] = "stretch",
                ["opacity"] = 20,
                ["blur"] = 2,
                ["fade"] = true,
                ["wallpaperPath"] = wallpaperPath,
            },
        };

        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);

        Assert.True(started!["running"]!.GetValue<bool>());
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        JsonNode? frame = await WaitForNotificationAsync(peer, "frame.translated");
        Assert.Equal(3, frame!["appearance"]!["revision"]!.GetValue<int>());
        Assert.Equal("transparent", frame["appearance"]!["glass"]!.GetValue<string>());
        Assert.False(frame["appearance"]!["hasWallpaper"]!.GetValue<bool>());
        Assert.DoesNotContain("wallpaperPath", frame.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("wallpaper", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_MissingAppearance_EmitsOffDefaults()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources);
        JsonObject parameters = StartParams();
        parameters["overlay"] = new JsonObject { ["cornerTicks"] = false };

        await host.StartAsync(parameters, CancellationToken.None);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        JsonNode? frame = await WaitForNotificationAsync(peer, "frame.translated");

        JsonObject? appearance = frame?["appearance"]?.AsObject();
        Assert.NotNull(appearance);
        Assert.Equal("off", appearance["glass"]!.GetValue<string>());
        Assert.Equal(60, appearance["strength"]!.GetValue<int>());
        Assert.Equal("fill", appearance["fit"]!.GetValue<string>());
        Assert.Equal(25, appearance["opacity"]!.GetValue<int>());
        Assert.Equal(8, appearance["blur"]!.GetValue<int>());
        Assert.True(appearance["fade"]!.GetValue<bool>());
        Assert.Equal(0, appearance["revision"]!.GetValue<int>());
        Assert.False(appearance["hasWallpaper"]!.GetValue<bool>());
        Assert.False(frame!["cornerTicks"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Start_AppearanceInputMutation_AppliesOnlyToNextSession()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources);
        JsonObject parameters = StartParams();
        var requested = new JsonObject
        {
            ["revision"] = 1,
            ["glass"] = "off",
            ["strength"] = 60,
            ["fit"] = "fill",
            ["opacity"] = 25,
            ["blur"] = 8,
            ["fade"] = true,
            ["hasWallpaper"] = true,
        };
        parameters["overlay"] = new JsonObject { ["appearance"] = requested };
        await host.StartAsync(parameters, CancellationToken.None);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        await WaitForNotificationAsync(peer, "frame.translated");

        requested["revision"] = 2;
        requested["glass"] = "frosted";
        requested["strength"] = 90;
        int beforeCurrent = NotificationsOf(peer, "frame.translated").Count;
        sources[^1].Raise(TinyFrame());
        await WaitUntilAsync(() => NotificationsOf(peer, "frame.translated").Count > beforeCurrent,
            "current-session appearance after input mutation");
        JsonNode? current = NotificationsOf(peer, "frame.translated")[beforeCurrent];
        Assert.Equal(1, current!["appearance"]!["revision"]!.GetValue<int>());
        Assert.Equal("off", current["appearance"]!["glass"]!.GetValue<string>());

        await host.StopAsync(null, CancellationToken.None);
        int beforeNext = NotificationsOf(peer, "frame.translated").Count;
        await host.StartAsync(parameters, CancellationToken.None);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        await WaitUntilAsync(() => NotificationsOf(peer, "frame.translated").Count > beforeNext,
            "next-session appearance after input mutation");
        JsonNode? next = NotificationsOf(peer, "frame.translated")[beforeNext];
        Assert.Equal(2, next!["appearance"]!["revision"]!.GetValue<int>());
        Assert.Equal("frosted", next["appearance"]!["glass"]!.GetValue<string>());
        Assert.Equal(90, next["appearance"]!["strength"]!.GetValue<int>());
    }

    [Fact]
    public async Task Start_LlmLocal_RunsWithFactoryTranslator()
    {
        var sources = new List<FakeCaptureSource>();
        ReTran.Core.Llm.LlmSettings? captured = null;
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), new JsonRpcServer(), sources,
            llmFactory: settings =>
            {
                captured = settings;
                return new CountingTranslator();
            });

        JsonObject parameters = StartParams(provider: "llm");
        ((JsonObject)parameters["translate"]!)["llm"] = new JsonObject
        {
            ["mode"] = "local",
            ["model"] = "Hy-MT2-1.8B-UD-Q4_K_XL",
        };

        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);

        Assert.True(started!["running"]!.GetValue<bool>());
        Assert.NotNull(captured);
        Assert.True(captured!.IsLocal);
        Assert.Equal("Hy-MT2-1.8B-UD-Q4_K_XL", captured.Model);
        await host.StopAsync(null, CancellationToken.None);
    }

    [Fact]
    public async Task Start_NoSidecar_InternalError()
    {
        await using var host = CreateHost(rpc: null, RegistryWith(new CountingTranslator()), new JsonRpcServer());
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(StartParams(), CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("sidecar", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_WhileRunning_InvalidRequest()
    {
        var sources = new List<FakeCaptureSource>();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), new JsonRpcServer(), sources);

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(StartParams(), CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidRequest, ex.Code);
        Assert.Contains("already running", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Stop_BeforeStart_ReturnsFalse()
    {
        await using var host = CreateHost(new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer());
        JsonNode? result = await host.StopAsync(null, CancellationToken.None);
        Assert.NotNull(result);
        Assert.False(result!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ListSources_ReturnsMonitorsAndWindowsShape()
    {
        await using var host = CreateHost(new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer());
        JsonNode? result = await host.ListSourcesAsync(CancellationToken.None);
        Assert.NotNull(result);
        Assert.NotNull(result!["monitors"]);
        Assert.NotNull(result["windows"]);

        JsonArray monitors = result["monitors"]!.AsArray();
        if (monitors.Count == 0) return; // headless env: shape verified for monitors only when present
        foreach (JsonNode? m in monitors)
        {
            Assert.NotNull(m!["id"]);
            Assert.Equal(JsonValueKind.Number, m!["id"]!.GetValueKind());
            Assert.False(string.IsNullOrEmpty(m!["name"]!.GetValue<string>()));
        }
        foreach (JsonNode? w in result["windows"]!.AsArray())
        {
            Assert.StartsWith("0x", w!["hwnd"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(w["title"]);
            Assert.NotNull(w["process"]);
        }
    }

    [Fact]
    public async Task SidecarLost_NotifiesPipelineState()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { Throw = new SidecarRpcException(-32603, "sidecar exited") };
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), peer.Server, sources);

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        await Task.Delay(400, TestContext.Current.CancellationToken); // queued frame consumed by the first-frame wait
        sources[^1].Raise(TinyFrame()); // next tick -> SpotAsync -> SidecarRpcException -> fatal

        JsonNode? state = await WaitForNotificationAsync(peer, "pipeline.state");
        Assert.False(state!["running"]!.GetValue<bool>());
        Assert.Equal("sidecar-exited", state["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Restart_FreshSession_TranslatesAgain()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var translator = new CountingTranslator();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult("HELLO") };
        await using var host = CreateHost(rpc, RegistryWith(translator), peer.Server, sources);

        JsonNode? first = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(first!["running"]!.GetValue<bool>());
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame()); // cycle 1 -> new_texts ["HELLO"] -> translate
        await WaitUntilAsync(() => translator.Calls >= 1, "session-1 translation");

        JsonNode? stopped = await host.StopAsync(null, CancellationToken.None);
        Assert.False(stopped!["running"]!.GetValue<bool>());

        translator.Reset(); // fresh OcrDiff in session 2 must surface the same text as new again
        JsonNode? second = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(second!["running"]!.GetValue<bool>());
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame()); // cycle -> new_texts ["HELLO"] again -> translate
        await WaitUntilAsync(() => translator.Calls >= 1, "session-2 translation (fresh OcrDiff)");
    }

    [Fact]
    public async Task Stop_Normal_NoStateNotification()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources);

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        await Task.Delay(400, TestContext.Current.CancellationToken); // queued frame consumed by the first-frame wait; loop now ticking

        JsonNode? stopped = await host.StopAsync(null, CancellationToken.None);
        Assert.False(stopped!["running"]!.GetValue<bool>());

        await Task.Delay(700, TestContext.Current.CancellationToken); // settle window: a stray fire-and-forget notify would flush here
        Assert.Empty(NotificationsOf(peer, "pipeline.state"));
    }

    [Fact]
    public async Task FatalState_NotifiedExactlyOnce()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { Throw = new SidecarRpcException(-32603, "sidecar exited") };
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), peer.Server, sources);

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        await Task.Delay(400, TestContext.Current.CancellationToken); // queued frame consumed by the first-frame wait
        sources[^1].Raise(TinyFrame()); // next tick -> SpotAsync -> SidecarRpcException -> fatal

        JsonNode? state = await WaitForNotificationAsync(peer, "pipeline.state");
        Assert.False(state!["running"]!.GetValue<bool>());
        await Task.Delay(500, TestContext.Current.CancellationToken); // settle window: a second (buggy) notify would land here
        JsonNode? only = Assert.Single(NotificationsOf(peer, "pipeline.state"));
        Assert.Equal("sidecar-exited", only!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Start_SourceFactoryThrows_RpcInternalError()
    {
        await using var host = CreateHost(
            new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => throw new ArgumentOutOfRangeException("monitor", "no displays"));

        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(StartParams(), CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("capture source unavailable", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_EmitsSlimFrameAnnotated_AndWritesJpegToSharedMemory()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        string previewMapName = UniquePreviewMapName("annotated");
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources,
            annotator: new FakeAnnotator(), previewMapName: previewMapName);

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        JsonNode? frame = await WaitForNotificationAsync(peer, "frame.annotated");
        Assert.Equal(1, frame!["seq"]!.GetValue<long>());
        Assert.Equal(2, frame["w"]!.GetValue<int>());   // TinyFrame 2x2
        Assert.Equal(2, frame["h"]!.GetValue<int>());
        // The JPEG no longer rides the wire: the notification only says "read the section".
        // JPEG không còn đi trên wire: thông báo chỉ nói "hãy đọc vùng nhớ".
        Assert.Null(frame["jpeg"]);

        Assert.True(AppPreview.PreviewChannelReader.TryOpen(
            previewMapName, out AppPreview.PreviewChannelReader? reader));
        using (reader)
        {
            Assert.True(reader!.TryRead(out AppPreview.PreviewChannelFrame mmf));
            Assert.Equal(new byte[] { 1, 2, 3 }, mmf.Jpeg);
            Assert.Equal(2, mmf.Width);
            Assert.Equal(2, mmf.Height);
        }
    }

    [Fact]
    public async Task Stop_AnnotationLoop_StopsEmitting()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() },
            RegistryWith(new CountingTranslator()), peer.Server, sources,
            annotator: new FakeAnnotator(), previewMapName: UniquePreviewMapName("stop"));

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        // Keep frames flowing so the loop would keep emitting if it survived the stop.
        // Giữ frame chảy liên tục để loop sẽ còn emit nếu sống sót sau stop.
        using var feederCts = new CancellationTokenSource();
        Task feeder = Task.Run(async () =>
        {
            while (!feederCts.IsCancellationRequested)
            {
                if (sources.Count > 0) sources[^1].Raise(TinyFrame());
                try { await Task.Delay(50, feederCts.Token); }
                catch (OperationCanceledException) { break; }
            }
        });

        try
        {
            await WaitUntilAsync(
                () => NotificationsOf(peer, "frame.annotated").Count >= 2,
                "two frame.annotated notifications");

            JsonNode? stopped = await host.StopAsync(null, CancellationToken.None);
            Assert.False(stopped!["running"]!.GetValue<bool>());

            int count = NotificationsOf(peer, "frame.annotated").Count;
            await Task.Delay(300, TestContext.Current.CancellationToken);
            Assert.Equal(count, NotificationsOf(peer, "frame.annotated").Count);
        }
        finally
        {
            feederCts.Cancel();
            await feeder;
        }
    }

    [Fact]
    public async Task Start_CaptureFps_FlowsToSourceFactory()
    {
        OcrLoopOptions? captured = null;
        await using var host = CreateHost(
            new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: opts =>
            {
                captured = opts;
                var source = new FakeCaptureSource();
                source.Raise(TinyFrame());
                return source;
            });

        var parameters = StartParams();
        parameters["captureFps"] = 5;
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        Assert.NotNull(captured);
        Assert.Equal(5, captured!.CaptureFps);
    }

    [Fact]
    public async Task Start_CaptureFpsZero_InvalidParams()
    {
        await using var host = CreateHost(
            new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer());

        var parameters = StartParams();
        parameters["captureFps"] = 0;
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
        Assert.Contains("captureFps", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_CaptureFps1000_InvalidParams()
    {
        await using var host = CreateHost(
            new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer());

        var parameters = StartParams();
        parameters["captureFps"] = 1000;
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
        Assert.Contains("captureFps", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_FpsMissing_UsesCoreConfigDefault()
    {
        OcrLoopOptions? captured = null;
        await using var host = CreateHost(
            new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: opts =>
            {
                captured = opts;
                var source = new FakeCaptureSource();
                source.Raise(TinyFrame());
                return source;
            });

        var parameters = new JsonObject // no ocrFps/captureFps: defaults must come from CoreConfig
        {
            ["source"] = new JsonObject { ["kind"] = "screen", ["monitor"] = 0 },
            ["translate"] = new JsonObject { ["provider"] = "google", ["src"] = "auto", ["dst"] = "vi" },
        };
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        Assert.NotNull(captured);
        Assert.Equal(CoreConfig.LoadFrom(CoreConfig.DefaultPath).OcrFps, captured!.Fps);
        Assert.True(captured.Fps >= 1);
        Assert.Equal(CoreConfig.LoadFrom(CoreConfig.DefaultPath).CaptureFps, captured!.CaptureFps);
    }

    //
    // core.start ocr:{det,rec} — installed check + pair switch before any loop work.
    // core.start ocr:{det,rec} — kiểm tra installed + chuyển cặp trước khi loop chạy.
    //

    [Fact]
    public async Task Start_WithOcrPair_ListsThenSetsPairBeforeLoopWork()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult("HELLO") };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true));
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), peer.Server, sources);

        var parameters = StartParams();
        parameters["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA" };
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        // The queued frame is consumed by the loop's first-frame wait; a fresh frame
        // makes the loop do its first real work (an ocr.spot of its own).
        // Frame xếp hàng bị bước chờ frame đầu tiêu thụ; một frame mới khiến loop
        // làm việc thật đầu tiên (một ocr.spot của chính nó).
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());

        // Wait until some ocr.spot happened (loop work or warmup — both come after the pair RPC).
        // Chờ tới khi có ocr.spot (loop hoặc warmup — cả hai đều sau RPC cặp model).
        await WaitUntilAsync(() => rpc.Calls.Any(c => c.Method == "ocr.spot"), "first ocr.spot");

        string[] methods = [.. rpc.Calls.Select(c => c.Method)];
        int listIx = Array.IndexOf(methods, "ocr.models.list");
        int setIx = Array.IndexOf(methods, "ocr.models.set");
        int spotIx = Array.IndexOf(methods, "ocr.spot");
        Assert.True(listIx >= 0, "ocr.models.list was not called");
        Assert.True(setIx >= 0, "ocr.models.set was not called");
        Assert.True(listIx < setIx, $"ocr.models.list must precede ocr.models.set (got {listIx} vs {setIx})");
        Assert.True(setIx < spotIx, $"ocr.models.set must precede the first ocr.spot (got {setIx} vs {spotIx})");
        Assert.Equal(1, methods.Count(m => m == "ocr.models.list"));
        Assert.Equal(1, methods.Count(m => m == "ocr.models.set"));

        // The pair switch must carry exactly the requested names.
        // Lời chuyển cặp phải mang đúng hai tên được yêu cầu.
        JsonNode? setParams = rpc.Calls.Single(c => c.Method == "ocr.models.set").Params;
        Assert.Equal("detA", setParams!["det"]!.GetValue<string>());
        Assert.Equal("recA", setParams!["rec"]!.GetValue<string>());
    }

    [Fact]
    public async Task Start_WithOcrPairNotInstalled_ThrowsOcrModelMissing()
    {
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recB", false));
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(), sources);

        var parameters = StartParams();
        parameters["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recB" };
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("ocr-model-missing: detA/recB", ex.Message, StringComparison.Ordinal);

        // Failed before any side effect: no pair switch, no warmup spot, and the session
        // slot stays free — a start without ocr still works.
        // Thất bại trước mọi side effect: không chuyển cặp, không warmup spot, slot phiên
        // vẫn tự do — start không có ocr vẫn chạy được.
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "ocr.models.set");
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "ocr.spot");
        JsonNode? restarted = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(restarted!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Start_WithoutOcr_MakesNoModelCalls()
    {
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(), sources);

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        // Backward compatible: the sidecar keeps its default pair — the host must not
        // even ask. Wait for real loop work (a fresh frame -> one ocr.spot) before
        // concluding, so the assertion sees a running pipeline.
        // Tương thích ngược: sidecar giữ cặp mặc định — host không hỏi gì cả. Chờ việc
        // thật của loop (frame mới -> một ocr.spot) rồi mới kết luận, để assert thấy
        // pipeline đang chạy.
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        await WaitUntilAsync(() => rpc.Calls.Any(c => c.Method == "ocr.spot"), "first ocr.spot");
        Assert.DoesNotContain(rpc.Calls, c => c.Method.StartsWith("ocr.models.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Start_MalformedOcr_InvalidParams()
    {
        await using var host = CreateHost(
            new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer());

        var notAnObject = StartParams();
        notAnObject["ocr"] = "detA";
        var ex1 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(notAnObject, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex1.Code);
        Assert.Contains("ocr", ex1.Message, StringComparison.Ordinal);

        var emptyDet = StartParams();
        emptyDet["ocr"] = new JsonObject { ["det"] = "", ["rec"] = "recA" };
        var ex2 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(emptyDet, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex2.Code);

        var missingRec = StartParams();
        missingRec["ocr"] = new JsonObject { ["det"] = "detA" };
        var ex3 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(missingRec, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex3.Code);

        var badParams = StartParams();
        badParams["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA", ["params"] = "nope" };
        var ex4 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(badParams, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex4.Code);
        Assert.Equal("'ocr.params' must be an object.", ex4.Message);
    }

    [Fact]
    public async Task Start_NoSidecar_WithOcrPair_InternalError()
    {
        await using var host = CreateHost(rpc: null, RegistryWith(new CountingTranslator()), new JsonRpcServer());

        var parameters = StartParams();
        parameters["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA" };
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("sidecar", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    //
    // core.start ocr.mergeLines — parse-level checks only; the runtime effect (grouping) is
    // covered by Task 4/5.
    // core.start ocr.mergeLines — chỉ kiểm tra ở tầng parse; hiệu ứng runtime (gom dòng) do
    // Task 4/5 phủ.
    //

    [Fact]
    public async Task Start_MergeLinesTrue_ParsesOk()
    {
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true));
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(), sources);

        var parameters = StartParams();
        parameters["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA", ["mergeLines"] = true };
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Start_MergeLinesAbsent_DefaultsFalse()
    {
        await using var host = CreateHost(new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer());

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Start_MergeLinesNull_TreatedAsAbsent()
    {
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true));
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(), sources);

        // JSON null = "keep the default (off)": no -32602.
        // JSON null = "giữ mặc định (tắt)": không -32602.
        var parameters = StartParams();
        parameters["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA", ["mergeLines"] = null };
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Start_MergeLinesNonBool_InvalidParams()
    {
        await using var host = CreateHost(new FakeSidecarRpc(), RegistryWith(new CountingTranslator()), new JsonRpcServer());

        var asString = StartParams();
        asString["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA", ["mergeLines"] = "yes" };
        var ex1 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(asString, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex1.Code);
        Assert.Contains("mergeLines", ex1.Message, StringComparison.Ordinal);

        var asNumber = StartParams();
        asNumber["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA", ["mergeLines"] = 1 };
        var ex2 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(asNumber, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex2.Code);
        Assert.Contains("mergeLines", ex2.Message, StringComparison.Ordinal);
    }

    //
    // core.start ocr.mergeGapRatio / mergeHeightRatio / mergeOverlapRatio — parse-level checks
    // only; the runtime effect (grouping with the custom caps) is covered by OcrPipelineTests.
    // core.start ocr.mergeGapRatio / mergeHeightRatio / mergeOverlapRatio — chỉ kiểm tra ở tầng
    // parse; hiệu ứng runtime (gom dòng theo ngưỡng tùy chọn) do OcrPipelineTests phủ.
    //
    // Dải ngưỡng do spec K2 ấn định (gap 0.1..2.0, height 1.0..3.0, overlap 0..1); test là
    // nơi duy nhất nhắc lại các con số đó.
    //

    /// <summary>
    /// start params with an <c>ocr</c> block whose pair is installed in the fake catalog, plus the
    /// given merge-threshold keys (a <see langword="null"/> <see cref="JsonNode"/> writes JSON null,
    /// omitting the pair leaves the key absent).
    /// Tham số start với khối <c>ocr</c> có cặp model đã cài trong catalog giả, cộng các key ngưỡng
    /// gộp được truyền (<see cref="JsonNode"/> <see langword="null"/> ghi JSON null, bỏ qua cặp
    /// thì key không có mặt).
    /// </summary>
    private static JsonObject StartParamsWithMerge(params (string Key, JsonNode? Value)[] merge)
    {
        var ocr = new JsonObject { ["det"] = "detA", ["rec"] = "recA", ["mergeLines"] = true };
        foreach ((string key, JsonNode? value) in merge)
            ocr[key] = value;
        var parameters = StartParams();
        parameters["ocr"] = ocr;
        return parameters;
    }

    /// <summary>
    /// Host whose fake sidecar reports detA/recA installed, so an <c>ocr</c> block reaches
    /// <c>ParseStart</c>'s validation instead of failing the model check first.
    /// Host có sidecar giả báo detA/recA đã cài, để khối <c>ocr</c> đi tới phần kiểm tra của
    /// <c>ParseStart</c> thay vì hỏng ở bước kiểm tra model trước.
    /// </summary>
    private static PipelineHost CreateHostWithInstalledPair(out FakeSidecarRpc rpc)
    {
        rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true));
        return CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer());
    }

    [Fact]
    public async Task Start_MergeThresholdsInRange_ParsesOk()
    {
        await using var host = CreateHostWithInstalledPair(out _);

        // In-range values (a mid-range gap, a wide height cap, no overlap floor): start must run.
        // Giá trị trong dải (gap giữa dải, cap chiều cao rộng, không có ngưỡng overlap): start
        // phải chạy được.
        JsonNode? started = await host.StartAsync(StartParamsWithMerge(
            ("mergeGapRatio", JsonValue.Create(0.25)),
            ("mergeHeightRatio", JsonValue.Create(2.0)),
            ("mergeOverlapRatio", JsonValue.Create(0.0))), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Start_MergeThresholdsOnBounds_ParsesOk()
    {
        await using var host = CreateHostWithInstalledPair(out _);

        // Spec K2 ranges are inclusive on both ends.
        // Dải theo spec K2 bao gồm cả hai biên.
        JsonNode? started = await host.StartAsync(StartParamsWithMerge(
            ("mergeGapRatio", JsonValue.Create(0.1)),
            ("mergeHeightRatio", JsonValue.Create(1.0)),
            ("mergeOverlapRatio", JsonValue.Create(1.0))), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Start_MergeThresholdsNull_TreatedAsAbsent()
    {
        await using var host = CreateHostWithInstalledPair(out _);

        // JSON null = "keep the shipped defaults (0.6 / 1.35 / 0.5)": no -32602.
        // JSON null = "giữ mặc định gốc (0.6 / 1.35 / 0.5)": không -32602.
        JsonNode? started = await host.StartAsync(StartParamsWithMerge(
            ("mergeGapRatio", null), ("mergeHeightRatio", null), ("mergeOverlapRatio", null)),
            CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Start_MergeThresholdsAbsent_UsesCurrentDefaults()
    {
        await using var host = CreateHostWithInstalledPair(out _);

        // Review Focus #1: an old settings.json has none of the three keys — absent keys fall
        // back to the shipped defaults, never 0 or 1.
        // Review Focus #1: settings.json cũ không có cả ba key — thiếu key phải rơi về mặc định
        // gốc, không bao giờ thành 0 hay 1.
        JsonNode? started = await host.StartAsync(StartParamsWithMerge(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Start_MergeGapRatioNonNumber_InvalidParams()
    {
        await using var host = CreateHostWithInstalledPair(out FakeSidecarRpc rpc);

        // A JSON string number is not a number: silently coercing "0.25" would hide a typo in
        // a hand-edited settings.json.
        // Chuỗi JSON dạng số không phải số: âm thầm ép "0.25" sẽ giấu một lỗi gõ trong
        // settings.json sửa tay.
        var asString = StartParamsWithMerge(("mergeGapRatio", JsonValue.Create("0.25")));
        var ex1 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(asString, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex1.Code);
        Assert.Contains("ocr.mergeGapRatio", ex1.Message, StringComparison.Ordinal);
        Assert.Contains("0.1", ex1.Message, StringComparison.Ordinal);
        Assert.Contains("2.0", ex1.Message, StringComparison.Ordinal);

        var asBool = StartParamsWithMerge(("mergeGapRatio", JsonValue.Create(true)));
        var ex2 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(asBool, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex2.Code);
        Assert.Contains("ocr.mergeGapRatio", ex2.Message, StringComparison.Ordinal);

        // Review Focus #2: a rejected start leaves no half-started session — no sidecar call
        // at all, and the very next valid start still works.
        // Review Focus #2: start bị chặn không để lại phiên nửa vời — không gọi sidecar, và lần
        // start hợp lệ ngay sau vẫn chạy.
        Assert.DoesNotContain(rpc.Calls, c => c.Method.StartsWith("ocr.", StringComparison.Ordinal));
        JsonNode? restarted = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(restarted!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Start_MergeGapRatioOutOfRange_InvalidParams()
    {
        await using var host = CreateHostWithInstalledPair(out _);

        var tooHigh = StartParamsWithMerge(("mergeGapRatio", JsonValue.Create(2.5)));
        var ex1 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(tooHigh, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex1.Code);
        Assert.Contains("ocr.mergeGapRatio", ex1.Message, StringComparison.Ordinal);

        var tooLow = StartParamsWithMerge(("mergeGapRatio", JsonValue.Create(0.05)));
        var ex2 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(tooLow, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex2.Code);
        Assert.Contains("ocr.mergeGapRatio", ex2.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_MergeHeightRatioOutOfRange_InvalidParams()
    {
        await using var host = CreateHostWithInstalledPair(out _);

        var parameters = StartParamsWithMerge(("mergeHeightRatio", JsonValue.Create(0.5)));
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
        Assert.Contains("ocr.mergeHeightRatio", ex.Message, StringComparison.Ordinal);
        Assert.Contains("1.0", ex.Message, StringComparison.Ordinal);
        Assert.Contains("3.0", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Start_MergeOverlapRatioOutOfRange_InvalidParams()
    {
        await using var host = CreateHostWithInstalledPair(out _);

        var parameters = StartParamsWithMerge(("mergeOverlapRatio", JsonValue.Create(1.5)));
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
        Assert.Contains("ocr.mergeOverlapRatio", ex.Message, StringComparison.Ordinal);
    }

    //
    // Warmup — one fire-and-forget tiny spot after core.start; never blocks, never crashes.
    // Warmup — một spot nhỏ fire-and-forget sau core.start; không chặn, không crash.
    //

    [Fact]
    public async Task Start_FiresOneWarmupSpotAfterStart()
    {
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        // A source that never raises a frame: the loop waits for its first frame, so any
        // ocr.spot recorded here can only be the warmup.
        // Source không bao giờ phát frame: loop chờ frame đầu, nên ocr.spot ghi được
        // ở đây chỉ có thể là warmup.
        await using var host = CreateHost(
            rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => new FakeCaptureSource());

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        await WaitUntilAsync(() => rpc.Calls.Any(c => c.Method == "ocr.spot"), "warmup ocr.spot");

        (string _, JsonNode? spotParams) = Assert.Single(rpc.Calls.Where(c => c.Method == "ocr.spot").ToArray());
        string? image = spotParams?["image"] is JsonValue v && v.TryGetValue<string>(out string? b64) ? b64 : null;
        Assert.False(string.IsNullOrEmpty(image), "warmup ocr.spot must carry a non-empty base64 image");
    }

    [Fact]
    public async Task Start_WarmupFailure_LoggedAndNonFatal()
    {
        var stderr = new StringWriter();
        var rpc = new FakeSidecarRpc();
        rpc.ThrowByMethod["ocr.spot"] = new InvalidOperationException("boom");
        await using var host = CreateHost(
            rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(), stderr: stderr,
            sourceFactory: _ => new FakeCaptureSource());

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        // The failure is logged in the host's warning style and swallows cleanly.
        // Lỗi được ghi theo style cảnh báo của host và được nuốt sạch.
        await WaitUntilAsync(() => stderr.ToString().Contains("sidecar warmup failed"),
            "warmup failure warning");
        Assert.Contains("boom", stderr.ToString(), StringComparison.Ordinal);

        JsonNode? stopped = await host.StopAsync(null, CancellationToken.None);
        Assert.False(stopped!["running"]!.GetValue<bool>());
    }

    //
    // core.start mode — "preview" captures + annotates without touching OCR; "full" (the
    // default) keeps the legacy capture/OCR/translate behaviour and the response reports the
    // effective mode. Spec 006 Release 1 (T001).
    // core.start mode — "preview" chỉ capture + ghi chú, không đụng OCR; "full" (mặc định)
    // giữ hành vi capture/OCR/dịch cũ và phản hồi báo mode hiệu dụng. Spec 006 Release 1 (T001).
    //

    [Fact]
    public async Task Start_PreviewMode_CapturesAndAnnotates_WithoutOcrSpot()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), peer.Server, sources,
            annotator: new FakeAnnotator(), previewMapName: UniquePreviewMapName("preview"));

        JsonObject parameters = StartParams();
        parameters["mode"] = "preview";
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);

        Assert.True(started!["running"]!.GetValue<bool>());
        Assert.Equal("preview", started?["mode"]?.GetValue<string>());

        // The queued frame flows through the annotation loop: frame.annotated must arrive.
        // Khung xếp hàng đi qua vòng ghi chú: phải nhận được frame.annotated.
        await WaitUntilAsync(() => NotificationsOf(peer, "frame.annotated").Count >= 1,
            "preview frame.annotated");

        // Preview never touches OCR: no spot, no model/catalog/config calls at all.
        // Preview không đụng OCR: không spot, không gọi model/catalog/config gì cả.
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "ocr.spot");
        Assert.DoesNotContain(rpc.Calls, c => c.Method.StartsWith("ocr.", StringComparison.Ordinal));
        Assert.True(sources[^1].IsRunning);
        await host.StopAsync(null, CancellationToken.None);
    }

    [Fact]
    public async Task Start_PreviewMode_EmitsNoFrameTranslated()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var translator = new CountingTranslator();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult("HELLO") };
        await using var host = CreateHost(rpc, RegistryWith(translator), peer.Server, sources,
            annotator: new FakeAnnotator(), previewMapName: UniquePreviewMapName("preview-no-translate"));

        JsonObject parameters = StartParams();
        parameters["mode"] = "preview";
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        // Keep the session alive with fresh frames so a buggy translation cycle would land.
        // Giữ phiên sống với các khung mới để chu kỳ dịch lỗi (nếu có) sẽ kịp xuất hiện.
        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        await WaitUntilAsync(() => NotificationsOf(peer, "frame.annotated").Count >= 1,
            "preview annotation activity");
        await Task.Delay(500, TestContext.Current.CancellationToken);

        Assert.Empty(NotificationsOf(peer, "frame.translated"));
        Assert.Equal(0, translator.Calls);
        Assert.DoesNotContain(peer.Transport.OutSnapshot(), line =>
            JsonRpc.ParseLine(line)?["method"]?.GetValue<string>() == "translate.request_cache");
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "ocr.spot");
        await host.StopAsync(null, CancellationToken.None);
    }

    [Fact]
    public async Task Start_FullModeRemainsDefaultAndCompatible()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var translator = new CountingTranslator();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult("HELLO") };
        await using var host = CreateHost(rpc, RegistryWith(translator), peer.Server, sources);

        // No "mode" key at all: the legacy payload must keep working exactly as before,
        // and the response now reports the effective mode.
        // Không có key "mode": payload cũ phải chạy nguyên như trước, và phản hồi giờ báo
        // mode hiệu dụng.
        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        Assert.Equal("full", started?["mode"]?.GetValue<string>());

        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        await WaitUntilAsync(() => translator.Calls >= 1, "full-mode translation");
        await WaitUntilAsync(() => NotificationsOf(peer, "frame.translated").Count >= 1,
            "full-mode frame.translated");

        // An explicit "full" behaves the same as the omitted default.
        // "full" tường minh hành xử giống default khi bỏ trống.
        await host.StopAsync(null, CancellationToken.None);
        JsonObject explicitFull = StartParams();
        explicitFull["mode"] = "full";
        started = await host.StartAsync(explicitFull, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        Assert.Equal("full", started["mode"]?.GetValue<string>());
        await host.StopAsync(null, CancellationToken.None);
    }

    [Fact]
    public async Task Start_UnknownMode_InvalidParams()
    {
        var rpc = new FakeSidecarRpc();
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => new FakeCaptureSource());

        JsonObject notAString = StartParams();
        notAString["mode"] = 7;
        var ex1 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(notAString, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex1.Code);
        Assert.Contains("mode", ex1.Message, StringComparison.Ordinal);

        JsonObject unknown = StartParams();
        unknown["mode"] = "bogus";
        var ex2 = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(unknown, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidParams, ex2.Code);
        Assert.Contains("mode", ex2.Message, StringComparison.Ordinal);

        // A rejected mode never touched the sidecar and left no session behind.
        // Mode bị chặn không đụng sidecar và không để lại phiên nào.
        Assert.Empty(rpc.Calls);
        JsonNode? restarted = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(restarted!["running"]!.GetValue<bool>());
        await host.StopAsync(null, CancellationToken.None);
    }

    //
    // core.session.replace — in-place session replacement (spec 006 Release 1): the Core
    // process and the sidecar peer are kept; the old session is stopped and disposed, and a
    // failed replacement rolls back by RECREATING the previous session (never reusing a
    // disposed source); a hook session cannot be rolled back (single-use permit) and must
    // report a clear error.
    // core.session.replace — thay phiên tại chỗ (spec 006 Release 1): giữ Core process và
    // sidecar peer; phiên cũ được dừng và dispose; replacement thất bại thì rollback bằng
    // cách DỰNG LẠI phiên cũ (không bao giờ dùng lại source đã dispose); phiên hook không
    // rollback được (permit dùng một lần) và phải báo lỗi rõ.
    //

    [Fact]
    public async Task Replace_ModeFullToPreview_KeepsCoreProcessAndStopsOldSession()
    {
        await using var peer = new Peer();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult("HELLO") };
        var created = new List<CountingCaptureSource>();
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), peer.Server,
            sourceFactory: _ =>
            {
                var source = new CountingCaptureSource();
                source.Raise(TinyFrame());
                created.Add(source);
                return source;
            },
            annotator: new FakeAnnotator(), previewMapName: UniquePreviewMapName("replace-full-preview"));

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        Assert.Equal("full", started["mode"]?.GetValue<string>());
        await Task.Delay(400, TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => rpc.Calls.Any(c => c.Method == "ocr.spot"), "warmup spot");
        CountingCaptureSource old = Assert.Single(created);
        int sidecarCallsBefore = rpc.Calls.Count;

        JsonObject replacement = StartParams();
        replacement["mode"] = "preview";
        JsonNode? replaced = await host.ReplaceAsync(replacement, CancellationToken.None);

        Assert.True(replaced!["running"]!.GetValue<bool>());
        Assert.Equal("preview", replaced["mode"]?.GetValue<string>());

        // The old session was acknowledged-stopped: its source stopped and disposed exactly once.
        // Phiên cũ đã được dừng: source của nó dừng và dispose đúng một lần.
        Assert.Equal(1, old.DisposeCount);
        Assert.False(old.IsRunning);
        Assert.True(old.StopCount >= 1);

        // Core process/sidecar identity kept: the same host object and the same sidecar peer
        // served both sessions, and the preview replacement made no sidecar call at all.
        // Giữ danh tính Core process/sidecar: cùng host và cùng sidecar peer phục vụ cả hai
        // phiên, và lần thay sang preview không gọi sidecar gì cả.
        Assert.Equal(sidecarCallsBefore, rpc.Calls.Count);

        // The new preview session annotates fresh frames (its seq restarts at 1).
        // Phiên preview mới ghi chú các khung mới (seq của nó bắt đầu lại từ 1).
        Assert.Equal(2, created.Count);
        CountingCaptureSource previewSource = created[^1];
        int annotatedBefore = NotificationsOf(peer, "frame.annotated").Count;
        previewSource.Raise(TinyFrame());
        await WaitUntilAsync(() => NotificationsOf(peer, "frame.annotated").Count > annotatedBefore,
            "replaced preview frame.annotated");
        Assert.True(previewSource.IsRunning);
        await host.StopAsync(null, CancellationToken.None);
        Assert.Equal(1, previewSource.DisposeCount);
    }

    [Fact]
    public async Task Replace_ModePreviewToFull_ReusesReadyLlmHost()
    {
        await using var peer = new Peer();
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult("HELLO") };
        int llmBuilds = 0;
        var llmTranslator = new CountingTranslator();
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), peer.Server, sources,
            llmFactory: _ =>
            {
                llmBuilds++;
                return llmTranslator;
            });

        JsonObject LlmParams(string mode)
        {
            JsonObject p = StartParams(provider: "llm");
            ((JsonObject)p["translate"]!)["llm"] = new JsonObject
            {
                ["mode"] = "api",
                ["baseUrl"] = "http://llm.test/v1",
            };
            p["mode"] = mode;
            return p;
        }

        // Preview parses the translate block (the factory builds the translator once) but the
        // session itself never touches the sidecar.
        // Preview parse khối translate (factory dựng translator một lần) nhưng bản thân phiên
        // không đụng sidecar.
        JsonNode? started = await host.StartAsync(LlmParams("preview"), CancellationToken.None);
        Assert.Equal("preview", started!["mode"]?.GetValue<string>());
        Assert.Equal(1, llmBuilds);
        Assert.Empty(rpc.Calls);

        // The replacement to full reuses the same Core process and sidecar peer. In production
        // the shared llama-server host is resolved lazily inside the factory-built translator
        // and only core.stop stops it — a replacement never signals that stop. What the host
        // pins here: the factory is asked exactly once per session start (no extra resolution
        // churn) and the full session serves translations through the LLM translator.
        // Lần thay sang full dùng lại cùng Core process và sidecar peer. Trong production,
        // host llama-server dùng chung được resolve lười bên trong translator do factory dựng
        // và chỉ core.stop mới dừng nó — replacement không bao giờ ra tín hiệu dừng đó. Điều
        // được ghim ở đây: factory được hỏi đúng một lần mỗi lần start phiên (không resolve
        // thừa) và phiên full phục vụ bản dịch qua translator LLM.
        JsonNode? replaced = await host.ReplaceAsync(LlmParams("full"), CancellationToken.None);
        Assert.True(replaced!["running"]!.GetValue<bool>());
        Assert.Equal("full", replaced["mode"]?.GetValue<string>());
        Assert.Equal(2, llmBuilds);

        await Task.Delay(400, TestContext.Current.CancellationToken);
        sources[^1].Raise(TinyFrame());
        await WaitUntilAsync(() => llmTranslator.Calls >= 1, "LLM translation after replace");
        sources[^1].Raise(TinyFrame()); // next cycle re-emits boxes with the stored translation
        // Chu kỳ kế tiếp emit lại box kèm bản dịch đã lưu
        await WaitUntilAsync(() => NotificationsOf(peer, "frame.translated")
                .Any(n => n?["boxes"] is JsonArray boxes && boxes.Count > 0
                    && boxes[0]?["translated"]?.GetValue<string>() == "vi:HELLO"),
            "translated box on the wire after replace");
        await host.StopAsync(null, CancellationToken.None);
    }

    [Fact]
    public async Task Replace_Failure_DoesNotLeaveTwoSessions()
    {
        await using var peer = new Peer();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        var created = new List<CountingCaptureSource>();
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), peer.Server,
            sourceFactory: opts =>
            {
                if (opts.Monitor != 0) throw new ArgumentOutOfRangeException("monitor", "no such display");
                var source = new CountingCaptureSource();
                source.Raise(TinyFrame());
                created.Add(source);
                return source;
            });

        JsonNode? started = await host.StartAsync(StartParams(monitor: 0), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        await Task.Delay(400, TestContext.Current.CancellationToken);
        CountingCaptureSource first = Assert.Single(created);

        // The replacement target cannot be opened: the start fails after the old session was
        // already stopped.
        // Đích thay thế không mở được: lần start thất bại sau khi phiên cũ đã dừng.
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.ReplaceAsync(StartParams(monitor: 1), CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("capture source unavailable", ex.Message, StringComparison.Ordinal);
        // Rollback succeeded, so the original replacement error surfaces verbatim.
        // Rollback thành công nên lỗi replacement gốc được ném nguyên văn.
        Assert.DoesNotContain("could not be restored", ex.Message, StringComparison.Ordinal);

        // Rollback recreated the previous (monitor 0) session from its saved spec — a NEW
        // source instance, never the disposed one — and the slot holds exactly one session.
        // Rollback đã dựng lại phiên cũ (monitor 0) từ spec đã lưu — một instance source
        // MỚI, không phải instance đã dispose — và slot chỉ giữ đúng một phiên.
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(2, created.Count);
        CountingCaptureSource restored = created[1];
        await WaitUntilAsync(() => restored.IsRunning, "restored session source started");

        // Exactly one session: a fresh core.start is refused with "already running".
        // Đúng một phiên: core.start mới bị chặn với "already running".
        var slotEx = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(StartParams(monitor: 0), CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InvalidRequest, slotEx.Code);

        // The restored session is fully usable: frames translate again.
        // Phiên khôi phục dùng được hoàn toàn: khung hình lại được dịch.
        restored.Raise(TinyFrame());
        await WaitUntilAsync(() => NotificationsOf(peer, "frame.translated").Count >= 1,
            "restored session translation cycle");
        await host.StopAsync(null, CancellationToken.None);
        Assert.Equal(1, restored.DisposeCount);
    }

    [Fact]
    public async Task Replace_HookPreviousSession_RestoreImpossible_ReportsClearError()
    {
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        var target = new HookTarget(123, 0x123);
        var prepared = new PreparedHookSource(target);
        int preparedCalls = 0;
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: opts =>
            {
                if (opts.Monitor != 0) throw new ArgumentOutOfRangeException("monitor", "no such display");
                return new FakeCaptureSource();
            },
            preparedHookFactory: (_, _, _, _) =>
            {
                preparedCalls++;
                return Task.FromResult<ICaptureSource>(prepared);
            });

        JsonNode? started = await host.StartAsync(
            HookStartParams(target.ProcessId, target.Hwnd), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        await WaitUntilAsync(() => prepared.StartCount == 1, "hook source start");
        Assert.Equal(1, prepared.StartCount);

        // A hook session cannot be recreated: its permit is single-use, so the rollback path
        // must refuse and report a clear error instead of re-binding the consumed permit or
        // reusing the disposed source.
        // Phiên hook không thể dựng lại: permit dùng một lần, nên đường rollback phải từ chối
        // và báo lỗi rõ thay vì bind lại permit đã tiêu thụ hay dùng source đã dispose.
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.ReplaceAsync(StartParams(monitor: 1), CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("could not be restored", ex.Message, StringComparison.Ordinal);
        Assert.Contains("permit", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, preparedCalls); // rollback never re-bound the consumed permit
        // Rollback không bao giờ bind lại permit đã tiêu thụ
        Assert.Equal(1, prepared.DisposeCount);

        // No session survives the failed replacement: a fresh start works again.
        // Không còn phiên nào sống sót sau lần replace thất bại: start mới chạy lại được.
        JsonNode? restarted = await host.StartAsync(StartParams(monitor: 0), CancellationToken.None);
        Assert.True(restarted!["running"]!.GetValue<bool>());
        await host.StopAsync(null, CancellationToken.None);
    }

    //
    // core.warmup.start / core.warmup.status — explicit OCR warmup readiness with a monotonic
    // generation, idempotent for the active (loading) pair, error reporting, and cancellation
    // on core.stop (spec 006 Release 1).
    // core.warmup.start / core.warmup.status — warmup OCR tường minh với generation tăng đơn
    // điệu, idempotent với cặp đang load, báo lỗi, và bị hủy bởi core.stop (spec 006 Release 1).
    //

    /// <summary>
    /// Polls <c>core.warmup.status</c> until its state matches, or fails after the deadline.
    /// Poll <c>core.warmup.status</c> tới khi state khớp, hoặc thất bại sau khi hết hạn.
    /// </summary>
    private static async Task<JsonNode> WaitUntilWarmupStatusAsync(
        PipelineHost host, string state, int timeoutMs = 10_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        JsonNode? status = null;
        while (DateTime.UtcNow < deadline)
        {
            status = await host.WarmupStatusAsync(CancellationToken.None);
            if (status?["state"]?.GetValue<string>() == state) return status;
            await Task.Delay(50);
        }
        Assert.Fail($"timed out waiting for warmup state {state}");
        return status!;
    }

    [Fact]
    public async Task Warmup_StartIsIdempotentForActivePair_StatusBecomesReady()
    {
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rpc.GateByMethod["ocr.spot"] = gate;
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => new FakeCaptureSource());

        // Before any start: idle with attempt 0.
        // Trước mọi lần start: idle với attempt 0.
        JsonNode? initial = await host.WarmupStatusAsync(CancellationToken.None);
        Assert.Equal("idle", initial!["state"]?.GetValue<string>());
        Assert.Equal(0, initial["attempt"]?.GetValue<long>());
        Assert.Null(initial["error"]);

        JsonNode? first = await host.WarmupStartAsync(
            new JsonObject { ["det"] = "detA", ["rec"] = "recA" }, CancellationToken.None);
        Assert.True(first!["accepted"]?.GetValue<bool>());
        Assert.Equal(1, first["attempt"]?.GetValue<long>());

        JsonNode? loading = await WaitUntilWarmupStatusAsync(host, "loading");
        Assert.Equal(1, loading["attempt"]?.GetValue<long>());
        Assert.Null(loading["error"]);

        // The pair was validated against the catalog and set before the warmup spot.
        // Cặp model đã được kiểm tra với catalog và set trước spot warmup.
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "ocr.models.list"));
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "ocr.models.set"));
        // The spot itself is issued by the background warmup task: wait for the real call
        // instead of assuming the synchronous "loading" state implies it started (full-suite
        // CPU contention can delay the task).
        // Bản thân spot do task warmup nền phát: chờ lời gọi thật thay vì giả định state
        // "loading" (đặt đồng bộ) hàm ý task đã bắt đầu (CPU contention của full-suite có
        // thể làm task chậm).
        await WaitUntilAsync(() => rpc.Calls.Any(c => c.Method == "ocr.spot"), "warmup ocr.spot started");
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "ocr.spot"));

        // Second start for the same ACTIVE pair: idempotent — same attempt, no second spot.
        // Lần start thứ hai cho cặp ĐANG active: idempotent — cùng attempt, không spot lần hai.
        JsonNode? second = await host.WarmupStartAsync(
            new JsonObject { ["det"] = "detA", ["rec"] = "recA" }, CancellationToken.None);
        Assert.True(second!["accepted"]?.GetValue<bool>());
        Assert.Equal(1, second["attempt"]?.GetValue<long>());
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "ocr.spot"));

        gate.SetResult();
        JsonNode? ready = await WaitUntilWarmupStatusAsync(host, "ready");
        Assert.Equal(1, ready["attempt"]?.GetValue<long>());
        Assert.Null(ready["error"]);
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "ocr.spot"));
    }

    [Fact]
    public async Task Warmup_ErrorIsReportedAndStopCancelsIt()
    {
        // Part 1 — a failing spot is reported as state "error" with the message.
        // Phần 1 — spot lỗi được báo thành state "error" kèm thông điệp.
        var stderr = new StringWriter();
        var rpc = new FakeSidecarRpc();
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true));
        rpc.ThrowByMethod["ocr.spot"] = new InvalidOperationException("boom");
        await using (var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            stderr: stderr, sourceFactory: _ => new FakeCaptureSource()))
        {
            JsonNode? accepted = await host.WarmupStartAsync(
                new JsonObject { ["det"] = "detA", ["rec"] = "recA" }, CancellationToken.None);
            Assert.True(accepted!["accepted"]?.GetValue<bool>());

            JsonNode? errored = await WaitUntilWarmupStatusAsync(host, "error");
            Assert.Equal(1, errored["attempt"]?.GetValue<long>());
            Assert.Contains("boom", errored["error"]?.GetValue<string>(), StringComparison.Ordinal);
            Assert.Contains("sidecar warmup failed", stderr.ToString(), StringComparison.Ordinal);
        }

        // Part 2 — core.stop cancels a warmup that is still loading; the state goes back to
        // idle and the cancelled task never overwrites it afterwards.
        // Phần 2 — core.stop hủy warmup còn đang loading; state về idle và task đã hủy không
        // ghi đè lại sau đó.
        var rpc2 = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc2.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rpc2.GateByMethod["ocr.spot"] = gate;
        await using var host2 = CreateHost(rpc2, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => new FakeCaptureSource());
        JsonNode? accepted2 = await host2.WarmupStartAsync(
            new JsonObject { ["det"] = "detA", ["rec"] = "recA" }, CancellationToken.None);
        Assert.Equal(1, accepted2!["attempt"]?.GetValue<long>());
        await WaitUntilWarmupStatusAsync(host2, "loading");

        JsonNode? stopped = await host2.StopAsync(null, CancellationToken.None);
        Assert.False(stopped!["running"]?.GetValue<bool>());
        Assert.Equal("idle", (await host2.WarmupStatusAsync(CancellationToken.None))!["state"]?.GetValue<string>());

        gate.SetResult(); // too late — the warmup task already observed cancellation
        // Quá muộn — task warmup đã thấy lệnh hủy
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal("idle", (await host2.WarmupStatusAsync(CancellationToken.None))!["state"]?.GetValue<string>());
    }

    [Fact]
    public async Task Warmup_StopDuringValidation_IsNotSupersededByLateStart()
    {
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true));
        var validationGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rpc.GateByMethod["ocr.models.list"] = validationGate;
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => new FakeCaptureSource());

        JsonObject pair = new() { ["det"] = "detA", ["rec"] = "recA" };
        Task<JsonNode?> start = host.WarmupStartAsync(pair, CancellationToken.None);
        // Let the start reach the gated models.list call (validation in flight).
        // Để lần start đi tới lời gọi models.list bị chặn (validation đang bay).
        await WaitUntilAsync(() => rpc.Calls.Any(c => c.Method == "ocr.models.list"),
            "validation call reached the sidecar");

        // core.stop lands while validation is still in flight.
        // core.stop rơi xuống trong khi validation vẫn đang bay.
        JsonNode? stopped = await host.StopAsync(null, CancellationToken.None);
        Assert.False(stopped!["running"]?.GetValue<bool>());

        // Release the validation: the late start must NOT create an attempt, must NOT reset
        // the stop, and must report the request as not accepted.
        // Nhả validation: lần start muộn KHÔNG được tạo attempt, KHÔNG được reset lệnh
        // dừng, và phải báo yêu cầu chưa được chấp nhận.
        validationGate.SetResult();
        JsonNode? raced = await start;
        Assert.False(raced!["accepted"]?.GetValue<bool>());

        JsonNode? status = await host.WarmupStatusAsync(CancellationToken.None);
        Assert.Equal("idle", status!["state"]?.GetValue<string>());
        Assert.Equal(0, status["attempt"]?.GetValue<long>());
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "ocr.spot");

        // Warmup still works afterwards: a fresh start is accepted and completes.
        // Warmup vẫn chạy sau đó: một lần start mới được chấp nhận và hoàn tất.
        JsonNode? fresh = await host.WarmupStartAsync(pair, CancellationToken.None);
        Assert.True(fresh!["accepted"]?.GetValue<bool>());
        Assert.Equal(1, fresh["attempt"]?.GetValue<long>());
        JsonNode? ready = await WaitUntilWarmupStatusAsync(host, "ready");
        Assert.Equal(1, ready["attempt"]?.GetValue<long>());
    }

    [Fact]
    public async Task Replace_FailureAfterOcrMutation_RefusesUnreproducibleRollback()
    {
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detB", true), ("recB", true));
        var created = new List<CountingCaptureSource>();
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: opts =>
            {
                if (opts.Monitor != 0) throw new ArgumentOutOfRangeException("monitor", "no such display");
                var source = new CountingCaptureSource();
                source.Raise(TinyFrame());
                created.Add(source);
                return source;
            });

        // The previous session omitted the ocr block: its effective OCR state is the
        // sidecar's current pair/config, which no saved spec can re-apply.
        // Phiên cũ bỏ qua khối ocr: trạng thái OCR hiệu dụng của nó là cặp/cấu hình hiện
        // tại của sidecar, không spec nào lưu sẵn có thể áp lại.
        JsonNode? started = await host.StartAsync(StartParams(monitor: 0), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        CountingCaptureSource first = Assert.Single(created);

        // The replacement carries an ocr pair: models.set succeeds, then the source factory
        // fails — the sidecar's active pair is now detB/recB.
        // Replacement mang cặp ocr: models.set thành công, rồi source factory thất bại —
        // cặp active của sidecar giờ là detB/recB.
        var replacement = StartParams(monitor: 1);
        replacement["ocr"] = new JsonObject { ["det"] = "detB", ["rec"] = "recB" };
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.ReplaceAsync(replacement, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("capture source unavailable", ex.Message, StringComparison.Ordinal);
        Assert.Contains("could not be restored", ex.Message, StringComparison.Ordinal);

        // The mutation really happened and the rollback refused: no new source was created,
        // the old source was disposed exactly once, and the slot is free again.
        // Mutation đã thật sự xảy ra và rollback đã từ chối: không source mới được tạo,
        // source cũ dispose đúng một lần, và slot lại tự do.
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "ocr.models.set"));
        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(1, created.Count);
        JsonNode? restarted = await host.StartAsync(StartParams(monitor: 0), CancellationToken.None);
        Assert.True(restarted!["running"]!.GetValue<bool>());
        await host.StopAsync(null, CancellationToken.None);
    }

    [Fact]
    public async Task Replace_FailureWithExplicitOcrSpec_RestoresEffectiveOcrState()
    {
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true), ("detB", true), ("recB", true));
        rpc.ResultsByMethod["ocr.config.schema"] = JsonNode.Parse("""{"params":[{"key":"device"}]}""")!;
        var created = new List<CountingCaptureSource>();
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: opts =>
            {
                if (opts.Monitor != 0) throw new ArgumentOutOfRangeException("monitor", "no such display");
                var source = new CountingCaptureSource();
                source.Raise(TinyFrame());
                created.Add(source);
                return source;
            });

        // The previous session pinned an explicit pair AND params: re-running its spec
        // re-applies both (ocr.config.set replaces the whole override map), so the
        // effective OCR state is reproducible.
        // Phiên cũ ghim cặp model VÀ params tường minh: chạy lại spec của nó áp lại cả hai
        // (ocr.config.set thay thế toàn bộ map override), nên trạng thái OCR hiệu dụng tái
        // tạo được.
        var oldParams = StartParams(monitor: 0);
        oldParams["ocr"] = new JsonObject
        {
            ["det"] = "detA",
            ["rec"] = "recA",
            ["params"] = new JsonObject { ["device"] = "cpu" },
        };
        JsonNode? started = await host.StartAsync(oldParams, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());
        CountingCaptureSource first = Assert.Single(created);

        // The replacement pins a DIFFERENT pair/params and then fails at the source factory.
        // Replacement ghim cặp/params KHÁC rồi thất bại ở source factory.
        var replacement = StartParams(monitor: 1);
        replacement["ocr"] = new JsonObject
        {
            ["det"] = "detB",
            ["rec"] = "recB",
            ["params"] = new JsonObject { ["device"] = "cuda" },
        };
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.ReplaceAsync(replacement, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("capture source unavailable", ex.Message, StringComparison.Ordinal);
        // The rollback reproduced the previous effective state, so it surfaces the original
        // replacement error instead of a "could not be restored" failure.
        // Rollback đã tái tạo trạng thái hiệu dụng cũ nên ném lỗi replacement gốc thay vì
        // báo "could not be restored".
        Assert.DoesNotContain("could not be restored", ex.Message, StringComparison.Ordinal);

        // Three starts ran (old, replacement, rollback): the LAST config.set carries the old
        // params and the LAST models.set carries the old pair — the effective OCR state is
        // restored, not the replacement's.
        // Ba lần start đã chạy (cũ, replacement, rollback): config.set CUỐI mang params cũ
        // và models.set CUỐI mang cặp cũ — trạng thái OCR hiệu dụng được khôi phục, không
        // phải của replacement.
        Assert.Equal(3, rpc.Calls.Count(c => c.Method == "ocr.config.set"));
        Assert.Equal(3, rpc.Calls.Count(c => c.Method == "ocr.models.set"));
        JsonNode? lastConfig = rpc.Calls.Last(c => c.Method == "ocr.config.set").Params;
        Assert.Equal("cpu", lastConfig!["params"]!["device"]?.GetValue<string>());
        JsonNode? lastPair = rpc.Calls.Last(c => c.Method == "ocr.models.set").Params;
        Assert.Equal("detA", lastPair!["det"]?.GetValue<string>());
        Assert.Equal("recA", lastPair["rec"]?.GetValue<string>());

        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(2, created.Count);
        CountingCaptureSource restored = created[1];
        await WaitUntilAsync(() => restored.IsRunning, "restored session source started");
        await host.StopAsync(null, CancellationToken.None);
        Assert.Equal(1, restored.DisposeCount);
    }

    [Fact]
    public async Task Replace_FailedPreviewRollback_RestoresPreviewWithoutSidecarWork()
    {
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detB", true), ("recB", true));
        var created = new List<CountingCaptureSource>();
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: opts =>
            {
                if (opts.Monitor != 0) throw new ArgumentOutOfRangeException("monitor", "no such display");
                var source = new CountingCaptureSource();
                source.Raise(TinyFrame());
                created.Add(source);
                return source;
            });

        // The previous session is preview: it never depends on the sidecar's OCR state.
        // Phiên cũ là preview: không bao giờ phụ thuộc trạng thái OCR của sidecar.
        JsonObject previewParams = StartParams(monitor: 0);
        previewParams["mode"] = "preview";
        JsonNode? started = await host.StartAsync(previewParams, CancellationToken.None);
        Assert.Equal("preview", started!["mode"]?.GetValue<string>());
        Assert.Empty(rpc.Calls);
        CountingCaptureSource first = Assert.Single(created);

        // A full replacement with an ocr pair mutates the sidecar, then fails at the source
        // factory. The preview rollback re-runs the old preview spec: no sidecar work.
        // Một replacement full với cặp ocr mutate sidecar, rồi thất bại ở source factory.
        // Rollback về preview chạy lại spec preview cũ: không việc gì với sidecar.
        var replacement = StartParams(monitor: 1);
        replacement["ocr"] = new JsonObject { ["det"] = "detB", ["rec"] = "recB" };
        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.ReplaceAsync(replacement, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("capture source unavailable", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be restored", ex.Message, StringComparison.Ordinal);

        // Only the replacement's validation+set ran; the rollback added no sidecar calls.
        // Chỉ validation+set của replacement chạy; rollback không thêm lời gọi sidecar nào.
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "ocr.models.list"));
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "ocr.models.set"));

        Assert.Equal(1, first.DisposeCount);
        Assert.Equal(2, created.Count);
        CountingCaptureSource restored = created[1];
        await WaitUntilAsync(() => restored.IsRunning, "restored preview source started");
        await host.StopAsync(null, CancellationToken.None);
        Assert.Equal(1, restored.DisposeCount);
    }

    /// <summary>
    /// Capture source whose Stop() invokes a test hook, reproducing the race window where
    /// the capture thread emits one last frame while the session is being stopped.
    /// Capture source mà Stop() gọi một hook test, tái tạo cửa sổ đua khi luồng chụp phát
    /// khung hình cuối trong lúc phiên đang bị dừng.
    /// </summary>
    private sealed class LateFrameOnStopSource : ICaptureSource
    {
        public CaptureTarget Target { get; } = new ScreenTarget(0);
        public event EventHandler<FrameArrivedEventArgs>? FrameArrived;
        public bool IsRunning { get; private set; }
        public int DisposeCount { get; private set; }

        /// <summary>Invoked synchronously inside Stop(); the test emits the late frame there.
        /// Được gọi đồng bộ bên trong Stop(); test phát khung muộn tại đây.</summary>
        public Action? OnStop { get; set; }

        public void Start() => IsRunning = true;

        public void Stop()
        {
            IsRunning = false;
            OnStop?.Invoke();
        }

        public void Dispose()
        {
            DisposeCount++;
            IsRunning = false;
        }

        /// <summary>Fires a frame regardless of IsRunning, like an in-flight capture-thread
        /// iteration. Phát khung bất kể IsRunning, giống một vòng lặp luồng capture đang bay.</summary>
        public void EmitLate(Frame frame) => FrameArrived?.Invoke(this, new FrameArrivedEventArgs(frame));
    }

    [Fact]
    public async Task Preview_StopUnsubscribesDrainOnlyAfterSourceStopped()
    {
        var source = new LateFrameOnStopSource();
        var lateFrame = Frame.FromBgra(2, 2, new byte[16]);
        source.OnStop = () => source.EmitLate(lateFrame);
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() }, RegistryWith(new CountingTranslator()),
            new JsonRpcServer(), sourceFactory: _ => source);

        JsonObject parameters = StartParams();
        parameters["mode"] = "preview";
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        // Stop the host: the runner stops the source, whose Stop() hook emits one last frame.
        // Frame ownership transfers to the handler, so the drain must still be subscribed at
        // that moment — otherwise the frame leaks (never disposed).
        // Dừng host: runner dừng source, hook Stop() của source phát một khung cuối.
        // Quyền sở hữu frame chuyển cho handler, nên drain phải còn được đăng ký đúng lúc
        // đó — nếu không, frame bị rò rỉ (không bao giờ được dispose).
        JsonNode? stopped = await host.StopAsync(null, CancellationToken.None);
        Assert.False(stopped!["running"]?.GetValue<bool>());

        // Frame.Dispose clears Pixels; length 0 proves the drain handler took and disposed it.
        // Frame.Dispose xóa Pixels; độ dài 0 chứng minh handler drain đã nhận và dispose nó.
        Assert.Equal(0, lateFrame.Pixels.Length);
        Assert.Equal(1, source.DisposeCount);
    }

    //
    // core.start ocr.params + ocr.config.set — schema-filtered engine params applied before
    // the model pair, and the forced deferReload while a session is running.
    // core.start ocr.params + ocr.config.set — tham số engine lọc theo schema, áp trước cặp
    // model, và deferReload bị ép khi phiên đang chạy.
    //

    [Fact]
    public async Task Start_OcrParamsNull_CountsAsAbsent()
    {
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true));
        await using var host = CreateHost(
            rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(), sources);

        var parameters = StartParams();
        // JSON null = "keep the sidecar's current config": no -32602, no ocr.config.set.
        // JSON null = "giữ cấu hình hiện tại của sidecar": không -32602, không ocr.config.set.
        parameters["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA", ["params"] = null };
        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        Assert.DoesNotContain(rpc.Calls, c => c.Method == "ocr.config.set");
    }

    [Fact]
    public async Task Start_SendsFilteredOcrParams_BeforeModelsSet()
    {
        var sources = new List<FakeCaptureSource>();
        var stderr = new StringWriter();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.ResultsByMethod["ocr.config.schema"] = JsonNode.Parse("""
            {"params":[{"key":"device","group":"device","type":"string","default":null,"reloadRequired":true},
                       {"key":"text_det_thresh","group":"det","type":"float","default":0.3,"reloadRequired":false}]}
            """);
        rpc.ResultsByMethod["ocr.models.list"] = JsonNode.Parse("""
            {"catalog":[{"name":"PP-OCRv6_small_det","kind":"det","installed":true},
                        {"name":"PP-OCRv6_small_rec","kind":"rec","installed":true}]}
            """);
        await using var host = CreateHost(
            rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(), sources, stderr);

        // One payload node reused by both starts: a second start on the same node must not
        // throw the JsonNode "node already has a parent" error.
        // Một node payload dùng cho cả hai lần start: lần start thứ hai trên cùng node không
        // được ném lỗi "node already has a parent" của JsonNode.
        JsonNode payload = JsonNode.Parse("""
            {"source":{"kind":"screen","monitor":0},
             "translate":{"provider":"google","src":"auto","dst":"vi"},
             "ocr":{"det":"PP-OCRv6_small_det","rec":"PP-OCRv6_small_rec",
                    "params":{"device":"cpu","bogus":1}}}
            """)!;
        JsonNode? started = await host.StartAsync(payload, CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        var setCall = rpc.Calls.Single(c => c.Method == "ocr.config.set");
        var sent = (JsonObject)setCall.Params!;
        Assert.True(sent["params"]!["device"]!.GetValue<string>() == "cpu");
        Assert.Null(sent["params"]!["bogus"]);           // key lạ bị lọc
        Assert.False(sent["deferReload"]!.GetValue<bool>());
        Assert.Contains("dropping unknown key 'bogus'", stderr.ToString(), StringComparison.Ordinal);
        // thứ tự: config.set trước models.set
        var methods = rpc.Calls.Select(c => c.Method).ToList();
        Assert.True(methods.IndexOf("ocr.config.set") < methods.IndexOf("ocr.models.set"));

        // gọi lần hai sau core.stop không được ném node-parent
        await host.StopAsync(null, CancellationToken.None);
        JsonNode? restarted = await host.StartAsync(payload, CancellationToken.None);
        Assert.True(restarted!["running"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SetOcrConfig_WhileRunning_ForcesDeferReloadTrue()
    {
        var sources = new List<FakeCaptureSource>();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        await using var host = CreateHost(
            rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(), sources);

        JsonNode? started = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(started!["running"]!.GetValue<bool>());

        await host.SetOcrConfigAsync(new JsonObject { ["params"] = new JsonObject { ["device"] = "cpu" } },
            CancellationToken.None);

        var sent = (JsonObject)rpc.Calls.Last(c => c.Method == "ocr.config.set").Params!;
        Assert.True(sent["deferReload"]!.GetValue<bool>());   // IsRunning => Core ép true
    }

    //
    // ocr.models.recommend proxy — forwards {src} to the sidecar and returns its {det, rec}
    // verbatim (the first-run wizard preselects the pair without parsing the catalog itself).
    // Proxy ocr.models.recommend — chuyển {src} sang sidecar và trả {det, rec} nguyên văn
    // (wizard lần chạy đầu chọn sẵn cặp model mà không phải tự đọc catalog).
    //

    [Fact]
    public async Task RecommendOcrModels_ForwardsSrcToSidecar_Verbatim()
    {
        var rpc = new FakeSidecarRpc();
        rpc.ResultsByMethod["ocr.models.recommend"] = new JsonObject { ["det"] = "d1", ["rec"] = "r1" };
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer());

        JsonNode? result = await host.RecommendOcrModelsAsync(new JsonObject { ["src"] = "ko" }, CancellationToken.None);

        Assert.Equal("d1", result!["det"]!.GetValue<string>());
        Assert.Equal("r1", result["rec"]!.GetValue<string>());

        // The sidecar must see exactly the method and params the wizard sent.
        // Sidecar phải thấy đúng method và params mà wizard gửi xuống.
        (string method, JsonNode? sent) = Assert.Single(rpc.Calls.Where(c => c.Method == "ocr.models.recommend").ToArray());
        Assert.Equal("ocr.models.recommend", method);
        Assert.Equal("ko", sent!["src"]!.GetValue<string>());
    }

    [Fact]
    public async Task RecommendOcrModels_NullSidecar_ThrowsMinus32603()
    {
        await using var host = CreateHost(rpc: null, RegistryWith(new CountingTranslator()), new JsonRpcServer());
        var ex = await Assert.ThrowsAsync<RpcMethodException>(async () =>
            await host.RecommendOcrModelsAsync(new JsonObject { ["src"] = "ko" }, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("sidecar", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecommendOcrModels_ParentedParams_ForwardsDetachedClone()
    {
        // Core's JSON-RPC server hands handlers a params node that is still a child of the
        // parsed request envelope (JsonRpcServer.DispatchRequestAsync). The proxy must not
        // hand that same node on: serializing the sidecar request re-parents it and throws
        // InvalidOperationException "The node already has a parent." — a -32603 on the wire.
        // Server JSON-RPC của Core đưa cho handler node params vẫn còn là con của envelope
        // đã parse (JsonRpcServer.DispatchRequestAsync). Proxy không được chuyển đúng node
        // đó: serialize request sidecar re-parent nó và ném InvalidOperationException
        // "The node already has a parent." — thành -32603 trên wire.
        var rpc = new FakeSidecarRpc();
        rpc.ResultsByMethod["ocr.models.recommend"] = new JsonObject { ["det"] = "d1", ["rec"] = "r1" };
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer());

        var envelope = new JsonObject { ["params"] = new JsonObject { ["src"] = "ko" } };
        JsonNode parented = envelope["params"]!;
        Assert.NotNull(parented.Parent); // precondition: the node is owned by the envelope

        JsonNode? result = await host.RecommendOcrModelsAsync(parented, CancellationToken.None);

        Assert.Equal("d1", result!["det"]!.GetValue<string>());
        (string _, JsonNode? sent) = Assert.Single(rpc.Calls.Where(c => c.Method == "ocr.models.recommend").ToArray());
        Assert.NotSame(parented, sent);
        Assert.Null(sent!.Parent);
        Assert.Equal("ko", sent["src"]!.GetValue<string>());
        Assert.Equal("""{"src":"ko"}""", parented.ToJsonString()); // caller's node untouched
    }

    //
    // sidecar.ping / sidecar.device proxies — the setup wizard's liveness and GPU-CC probes
    // go through the core; without these proxies serve mode answers -32601 and the
    // VerifyingSidecar step can never pass (smoke-blocker, task 23c).
    // Proxy sidecar.ping / sidecar.device — phép thử sống và phép dò CC GPU của wizard thiết
    // lập đi qua core; thiếu các proxy này serve mode trả -32601 và bước VerifyingSidecar
    // không bao giờ qua được (smoke-blocker, task 23c).
    //

    [Fact]
    public async Task SidecarPing_ForwardsAndReturnsPong()
    {
        var rpc = new FakeSidecarRpc();
        rpc.ResultsByMethod["sidecar.ping"] = JsonValue.Create("pong");
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer());

        JsonNode? result = await host.SidecarPingAsync(null, CancellationToken.None);

        Assert.Equal("pong", result!.GetValue<string>());

        // The sidecar must see exactly the verb the wizard sends, with no params.
        // Sidecar phải thấy đúng verb mà wizard gửi, không params.
        (string method, JsonNode? sent) = Assert.Single(rpc.Calls.Where(c => c.Method == "sidecar.ping").ToArray());
        Assert.Equal("sidecar.ping", method);
        Assert.Null(sent);
    }

    [Fact]
    public async Task SidecarDevice_ForwardsAndReturnsCapability()
    {
        var rpc = new FakeSidecarRpc();
        rpc.ResultsByMethod["sidecar.device"] = JsonNode.Parse(
            """{"device":"gpu:0","capability":[12,0]}""")!;
        await using var host = CreateHost(rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer());

        JsonNode? result = await host.SidecarDeviceAsync(null, CancellationToken.None);

        Assert.Equal("gpu:0", result!["device"]!.GetValue<string>());
        Assert.Equal(12, result["capability"]![0]!.GetValue<int>());
        Assert.Equal(0, result["capability"]![1]!.GetValue<int>());

        // Forwarded verbatim: same method, no params — the reply rides back untouched.
        // Chuyển tiếp nguyên văn: đúng method, không params — phản hồi quay về nguyên trạng.
        (string method, JsonNode? sent) = Assert.Single(rpc.Calls.Where(c => c.Method == "sidecar.device").ToArray());
        Assert.Equal("sidecar.device", method);
        Assert.Null(sent);
    }

    [Fact]
    public async Task SidecarProxies_NullRpc_Throw32603()
    {
        await using var host = CreateHost(rpc: null, RegistryWith(new CountingTranslator()), new JsonRpcServer());

        var ping = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.SidecarPingAsync(null, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ping.Code);
        Assert.Equal("sidecar not available (python/venv missing or spawn failed).", ping.Message);

        var device = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.SidecarDeviceAsync(null, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, device.Code);
        Assert.Equal("sidecar not available (python/venv missing or spawn failed).", device.Message);
    }

    [Fact]
    public async Task HookStart_BindsPermitBeforeOcrMutationWithoutNestedRpc()
    {
        await using var peer = new Peer();
        var steps = new ConcurrentQueue<string>();
        var rpc = new FakeSidecarRpc { NextResult = SpotResult() };
        rpc.Called = method => steps.Enqueue("rpc:" + method);
        rpc.ResultsByMethod["ocr.config.schema"] = new JsonObject { ["params"] = new JsonArray() };
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", true));
        Guid permit = Guid.NewGuid();
        var target = new HookTarget(123, 0x123);
        var prepared = new PreparedHookSource(target);
        HookTarget? boundTarget = null;
        Guid boundPermit = Guid.Empty;
        await using var host = CreateHost(
            rpc, RegistryWith(new CountingTranslator()), peer.Server,
            preparedHookFactory: (actualTarget, actualPermit, _, _) =>
            {
                steps.Enqueue("bind");
                boundTarget = actualTarget;
                boundPermit = actualPermit;
                return Task.FromResult<ICaptureSource>(prepared);
            });
        JsonObject parameters = HookStartParams(target.ProcessId, target.Hwnd, permit);
        parameters["ocr"] = new JsonObject
        {
            ["det"] = "detA", ["rec"] = "recA", ["params"] = new JsonObject(),
        };

        JsonNode? started = await host.StartAsync(parameters, CancellationToken.None);

        Assert.True(started!["running"]!.GetValue<bool>());
        Assert.Equal(target, boundTarget);
        Assert.Equal(permit, boundPermit);
        Assert.Equal(
            ["bind", "rpc:ocr.config.schema", "rpc:ocr.config.set", "rpc:ocr.models.list", "rpc:ocr.models.set"],
            steps.Take(5).ToArray());
        Assert.DoesNotContain(peer.Transport.OutSnapshot(), line =>
            JsonRpc.ParseLine(line)?["method"]?.GetValue<string>().StartsWith("hook.", StringComparison.Ordinal) == true);
        await host.StopAsync(null, CancellationToken.None);
        Assert.Equal(1, prepared.DisposeCount);
        Assert.Equal(1, prepared.ReleaseCount);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("expired")]
    [InlineData("used")]
    [InlineData("revoked")]
    public async Task HookStart_PermitDenied_DoesNotMutateOcrOrUseWindowFallback(string denial)
    {
        int fallbackCalls = 0;
        var rpc = new FakeSidecarRpc();
        await using var host = CreateHost(
            rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => { fallbackCalls++; return new FakeCaptureSource(); },
            preparedHookFactory: (_, _, _, _) => throw new HookCaptureException(
                "consent-denied", $"permit is {denial}."));
        JsonObject parameters = HookStartParams();
        parameters["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA" };

        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));

        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("capture-error:consent-denied", ex.Message, StringComparison.Ordinal);
        Assert.Empty(rpc.Calls);
        Assert.Equal(0, fallbackCalls);
    }

    [Fact]
    public async Task HookStart_WithoutPreparedFactory_FailsClosed()
    {
        int fallbackCalls = 0;
        var rpc = new FakeSidecarRpc();
        await using var host = CreateHost(
            rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => { fallbackCalls++; return new FakeCaptureSource(); });
        JsonObject parameters = HookStartParams();
        parameters["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA" };

        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));

        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("capture-error:consent-denied", ex.Message, StringComparison.Ordinal);
        Assert.Empty(rpc.Calls);
        Assert.Equal(0, fallbackCalls);
    }

    [Fact]
    public async Task HookStart_ValidPermit_HandsOffPreparedSourceWithoutWindowFallback()
    {
        int fallbackCalls = 0;
        Guid permit = Guid.NewGuid();
        var target = new HookTarget(123, 0x123);
        var prepared = new PreparedHookSource(target);
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() }, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => { fallbackCalls++; return new FakeCaptureSource(); },
            preparedHookFactory: (_, _, _, _) => Task.FromResult<ICaptureSource>(prepared));

        JsonNode? started = await host.StartAsync(HookStartParams(target.ProcessId, target.Hwnd, permit), CancellationToken.None);

        Assert.True(started!["running"]!.GetValue<bool>());
        await WaitUntilAsync(() => prepared.StartCount == 1, "prepared hook source start");
        Assert.Equal(0, fallbackCalls);
        await host.StopAsync(null, CancellationToken.None);
        Assert.Equal(1, prepared.DisposeCount);
        Assert.Equal(1, prepared.ReleaseCount);
    }

    [Fact]
    public async Task HookStart_NonDefaultCaptureFps_ReachesPreparedFactory()
    {
        int captureFps = 0;
        var target = new HookTarget(123, 0x123);
        var prepared = new PreparedHookSource(target);
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() }, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            preparedHookFactory: (_, _, fps, _) =>
            {
                captureFps = fps;
                return Task.FromResult<ICaptureSource>(prepared);
            });
        JsonObject parameters = HookStartParams();
        parameters["captureFps"] = 23;

        await host.StartAsync(parameters, CancellationToken.None);

        Assert.Equal(23, captureFps);
        await host.StopAsync(null, CancellationToken.None);
    }

    [Fact]
    public async Task HookStart_LaterOcrFailure_DisposesPreparedSourceAndReleasesPermit()
    {
        var rpc = new FakeSidecarRpc();
        rpc.ResultsByMethod["ocr.models.list"] = CatalogResult(("detA", true), ("recA", false));
        var target = new HookTarget(123, 0x123);
        var prepared = new PreparedHookSource(target);
        await using var host = CreateHost(
            rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            preparedHookFactory: (_, _, _, _) => Task.FromResult<ICaptureSource>(prepared));
        JsonObject parameters = HookStartParams();
        parameters["ocr"] = new JsonObject { ["det"] = "detA", ["rec"] = "recA" };

        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));

        Assert.Contains("ocr-model-missing", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, prepared.DisposeCount);
        Assert.Equal(1, prepared.ReleaseCount);
        Assert.Equal(0, prepared.StartCount);
    }

    [Fact]
    public async Task HookStart_SecondSessionSlotRace_DisposesPreparedSourceAndReleasesPermit()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var target = new HookTarget(123, 0x123);
        var prepared = new PreparedHookSource(target);
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() }, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ =>
            {
                var source = new FakeCaptureSource();
                source.Raise(TinyFrame());
                return source;
            },
            preparedHookFactory: async (_, _, _, _) =>
            {
                entered.SetResult();
                await release.Task;
                return prepared;
            });

        Task<JsonNode?> hookStart = host.StartAsync(HookStartParams(), CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        JsonNode? screenStart = await host.StartAsync(StartParams(), CancellationToken.None);
        Assert.True(screenStart!["running"]!.GetValue<bool>());
        release.SetResult();

        var ex = await Assert.ThrowsAsync<RpcMethodException>(() => hookStart);
        Assert.Equal(RpcErrorCodes.InvalidRequest, ex.Code);
        Assert.Equal(1, prepared.DisposeCount);
        Assert.Equal(1, prepared.ReleaseCount);
        Assert.Equal(0, prepared.StartCount);
        await host.StopAsync(null, CancellationToken.None);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("abc")]
    public async Task HookStart_InvalidProcessId_InvalidParams(string processId)
    {
        JsonObject parameters = HookStartParams();
        parameters["source"]!["processId"] = int.TryParse(processId, out int parsed)
            ? JsonValue.Create(parsed)
            : JsonValue.Create(processId);
        await AssertHookStartInvalidAsync(parameters, "processId");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0x0")]
    [InlineData("not-a-hwnd")]
    public async Task HookStart_InvalidHwnd_InvalidParams(string? hwnd)
    {
        JsonObject parameters = HookStartParams();
        parameters["source"]!["hwnd"] = hwnd;
        await AssertHookStartInvalidAsync(parameters, "hwnd");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("not-a-guid")]
    public async Task HookStart_InvalidPermit_InvalidParams(string? permit)
    {
        JsonObject parameters = HookStartParams();
        parameters["source"]!["permit"] = permit;
        await AssertHookStartInvalidAsync(parameters, "permit");
    }

    [Fact]
    public async Task HookStart_UsesProcessNameTranslationContext()
    {
        await using var peer = new Peer();
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        string expected = (process.ProcessName + ".exe").ToLowerInvariant();
        var target = new HookTarget(process.Id, 1);
        var prepared = new PreparedHookSource(target);
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult("HELLO") }, RegistryWith(new CountingTranslator()), peer.Server,
            preparedHookFactory: (_, _, _, _) => Task.FromResult<ICaptureSource>(prepared));

        await host.StartAsync(HookStartParams(process.Id, 1), CancellationToken.None);
        await Task.Delay(400, TestContext.Current.CancellationToken);
        prepared.Raise(TinyFrame());
        JsonNode? cacheParams = null;
        await WaitUntilAsync(() =>
        {
            foreach (string line in peer.Transport.OutSnapshot())
            {
                JsonNode? node = JsonRpc.ParseLine(line);
                if (node?["method"]?.GetValue<string>() == "translate.request_cache")
                {
                    cacheParams = node["params"];
                    return true;
                }
            }
            return false;
        }, "hook translation cache context");

        Assert.Equal(expected, cacheParams!["context"]!.GetValue<string>());
        await host.StopAsync(null, CancellationToken.None);
    }

    [Fact]
    public async Task HookStart_NoHeartbeatAfterFiveSeconds_PublishesTypedTimeout()
    {
        await using var peer = new Peer();
        var target = new HookTarget(123, 0x123);
        var prepared = new NoHeartbeatHookSource(target);
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() }, RegistryWith(new CountingTranslator()), peer.Server,
            preparedHookFactory: (_, _, _, _) => Task.FromResult<ICaptureSource>(prepared));

        await host.StartAsync(HookStartParams(), CancellationToken.None);
        JsonNode? state = await WaitForNotificationAsync(peer, "pipeline.state");

        Assert.Equal("capture-error:hook-timeout", state!["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task HookStart_EarlyCaptureFailure_PublishesTypedReason()
    {
        await using var peer = new Peer();
        var target = new HookTarget(123, 0x123);
        var prepared = new PreparedHookSource(target)
        {
            StartException = new HookCaptureException("injection-failed", "injection fixture failed"),
        };
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() }, RegistryWith(new CountingTranslator()), peer.Server,
            preparedHookFactory: (_, _, _, _) => Task.FromResult<ICaptureSource>(prepared));

        await host.StartAsync(HookStartParams(), CancellationToken.None);
        JsonNode? state = await WaitForNotificationAsync(peer, "pipeline.state");

        Assert.Equal("capture-error:injection-failed", state!["reason"]!.GetValue<string>());
        await WaitUntilAsync(() => prepared.DisposeCount == 1, "early-failure source disposal");
    }

    [Fact]
    public async Task LateHookFailure_PublishesTypedReasonAndCancelsLoops()
    {
        await using var peer = new Peer();
        var stderr = new StringWriter();
        var annotator = new FakeAnnotator();
        var target = new HookTarget(123, 0x123);
        var prepared = new PreparedHookSource(target);
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() }, RegistryWith(new CountingTranslator()), peer.Server,
            stderr: stderr, annotator: annotator, previewMapName: UniquePreviewMapName("late-hook"),
            preparedHookFactory: (_, _, _, _) => Task.FromResult<ICaptureSource>(prepared));
        await host.StartAsync(HookStartParams(), CancellationToken.None);
        await WaitUntilAsync(() => annotator.Calls > 0, "annotation loop active");

        prepared.Fail();
        prepared.Fail();
        JsonNode? state = await WaitForNotificationAsync(peer, "pipeline.state");

        Assert.Equal("capture-error:device-lost", state!["reason"]!.GetValue<string>());
        Assert.Contains("device was lost", stderr.ToString(), StringComparison.Ordinal);
        await WaitUntilAsync(
            () => prepared.DisposeCount == 1 && !prepared.HasFrameSubscribers && !prepared.HasFailureSubscribers,
            "both loops stopped and capture events unsubscribed");
        await host.StopAsync(null, CancellationToken.None);
        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.Single(NotificationsOf(peer, "pipeline.state"));
        Assert.Equal(1, prepared.DisposeCount);
        Assert.Equal(1, prepared.ReleaseCount);
    }

    [Fact]
    public async Task LateHookFailure_AfterStop_DoesNotPublish()
    {
        await using var peer = new Peer();
        var target = new HookTarget(123, 0x123);
        var prepared = new PreparedHookSource(target);
        await using var host = CreateHost(
            new FakeSidecarRpc { NextResult = SpotResult() }, RegistryWith(new CountingTranslator()), peer.Server,
            preparedHookFactory: (_, _, _, _) => Task.FromResult<ICaptureSource>(prepared));
        await host.StartAsync(HookStartParams(), CancellationToken.None);
        await host.StopAsync(null, CancellationToken.None);

        prepared.Fail();
        await Task.Delay(250, TestContext.Current.CancellationToken);

        Assert.Empty(NotificationsOf(peer, "pipeline.state"));
        Assert.False(prepared.HasFailureSubscribers);
    }

    private static async Task AssertHookStartInvalidAsync(JsonObject parameters, string expectedField)
    {
        int preparedCalls = 0;
        int fallbackCalls = 0;
        var rpc = new FakeSidecarRpc();
        await using var host = CreateHost(
            rpc, RegistryWith(new CountingTranslator()), new JsonRpcServer(),
            sourceFactory: _ => { fallbackCalls++; return new FakeCaptureSource(); },
            preparedHookFactory: (_, _, _, _) =>
            {
                preparedCalls++;
                return Task.FromResult<ICaptureSource>(new PreparedHookSource(new HookTarget(1, 1)));
            });

        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.StartAsync(parameters, CancellationToken.None));

        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
        Assert.Contains(expectedField, ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, preparedCalls);
        Assert.Equal(0, fallbackCalls);
        Assert.Empty(rpc.Calls);
    }
}
