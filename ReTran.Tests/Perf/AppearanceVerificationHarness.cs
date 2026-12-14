using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ReTran.Core.Capture;
using ReTran.Core.Serve;
using CaptureFrame = ReTran.Core.Capture.Frame;
using Color = System.Drawing.Color;
using Font = System.Drawing.Font;
using ImageFormat = System.Drawing.Imaging.ImageFormat;
using ReTran_App.Core;
using ReTran_App.Services.Appearance;
using ReTran_App.Services.OverlayWindow;
using AppAppearance = ReTran_App.Services.Appearance.OverlayAppearanceSnapshot;
using CoreAppearance = ReTran.Core.Serve.OverlayAppearance;

namespace ReTran.Tests.Perf;

/// <summary>
/// Hosts deterministic US3 renderer fixtures without production capture, OCR, translation or game claims.
/// Chạy fixture US3 xác định mà không tuyên bố capture, OCR, dịch hoặc game production thật.
/// </summary>
public static partial class AppearanceVerificationHarness
{
    private const int FrameWidth = 1920;
    private const int FrameHeight = 1080;
    private const int FixtureRevision = 42;
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private static IReadOnlyList<AnnotBox> CreateCoreBoxes()
    {
        var boxes = new List<AnnotBox>(60);
        for (int index = 0; index < 60; index++)
        {
            int row = index / 6;
            int column = index % 6;
            bool paragraph = index == 58;
            bool tiny = index == 59;
            string text = paragraph
                ? "Paragraph fixture: dòng đầu của khối văn bản dài để kiểm tra pill-grow, font-fit và wallpaper crop liên tục xuống phần mở rộng."
                : tiny ? "T" : $"L{row + 1:00}{column + 1:00} Bản dịch {index + 1:00}";
            boxes.Add(new AnnotBox(
                tiny ? 0.912 : 0.018 + column * 0.163,
                tiny ? 0.952 : 0.025 + row * 0.096,
                tiny ? 0.003 : 0.128,
                tiny ? 0.008 : paragraph ? 0.075 : 0.042,
                text,
                text,
                paragraph));
        }
        return boxes;
    }

    private static IReadOnlyList<OverlayBox> ToAppBoxes(IEnumerable<AnnotBox> boxes) =>
        boxes.Select(box => new OverlayBox(
            box.X, box.Y, box.W, box.H, box.Text, box.Translated ?? box.Text, box.IsParagraph)).ToArray();

    private static JsonArray ToWireBoxes(IEnumerable<AnnotBox> boxes) => new(boxes.Select(box =>
        (JsonNode)new JsonObject
        {
            ["x"] = box.X,
            ["y"] = box.Y,
            ["w"] = box.W,
            ["h"] = box.H,
            ["text"] = box.Text,
            ["translated"] = box.Translated,
            ["paragraph"] = box.IsParagraph,
        }).ToArray());

    private static byte[] CreateScenePixels(int width = FrameWidth, int height = FrameHeight)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                pixels[offset] = (byte)(24 + (x / 16 + y / 12) % 72);
                pixels[offset + 1] = (byte)(32 + (x / 24) % 96);
                pixels[offset + 2] = (byte)(48 + (y / 18) % 104);
                pixels[offset + 3] = 255;
            }
        }
        return pixels;
    }

    private static byte[] CreateWallpaperPng(int width = FrameWidth, int height = FrameHeight, int salt = 0)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.FromArgb(250, 250, 250));
            var colors = new[]
            {
                Color.FromArgb(220, 30, 60), Color.FromArgb(30, 190, 90), Color.FromArgb(30, 80, 220),
                Color.FromArgb(235, 190, 30), Color.FromArgb(150, 50, 190), Color.FromArgb(20, 180, 190),
            };
            const int columns = 24;
            const int rows = 14;
            float cellWidth = width / (float)columns;
            float cellHeight = height / (float)rows;
            for (int y = 0; y < rows; y++)
            {
                for (int x = 0; x < columns; x++)
                {
                    using var brush = new SolidBrush(colors[(x + y * 3 + salt) % colors.Length]);
                    graphics.FillRectangle(brush, x * cellWidth, y * cellHeight, cellWidth + 1, cellHeight + 1);
                }
            }
            using var grid = new Pen(Color.FromArgb(110, 255, 255, 255), 2f);
            for (int x = 0; x <= columns; x++) graphics.DrawLine(grid, x * cellWidth, 0, x * cellWidth, height);
            for (int y = 0; y <= rows; y++) graphics.DrawLine(grid, 0, y * cellHeight, width, y * cellHeight);
            using var font = new Font("Arial", Math.Max(12, height / 24), FontStyle.Bold, GraphicsUnit.Pixel);
            using var text = new SolidBrush(Color.FromArgb(220, 255, 255, 255));
            graphics.DrawString("RETRAN APPEARANCE 1920×1080", font, text, width * 0.08f, height * 0.44f);
        }
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private static string GlassForMode(string mode) => mode switch
    {
        "off-nowall" or "off-wall" => "off",
        "transparent" => "transparent",
        "frosted" => "frosted",
        _ => throw new ArgumentException($"Unknown appearance mode '{mode}'.", nameof(mode)),
    };

    private static bool HasWallpaperForMode(string mode) => mode != "off-nowall";

    private static async Task<FixtureAppearanceContext> CreateAppearanceAsync(
        string evidenceRoot, string mode, int blur, int revision = FixtureRevision, int salt = 0)
    {
        string root = Path.Combine(evidenceRoot, "store");
        Directory.CreateDirectory(root);
        var store = new AppWallpaperStore(root);
        SessionWallpaperCopy? copy = null;
        string? assetId = null;
        if (HasWallpaperForMode(mode))
        {
            byte[] png = CreateWallpaperPng(salt: salt);
            await using var input = new MemoryStream(png, writable: false);
            assetId = (await store.ImportAsync(input, $"fixture-{salt}.png", CancellationToken.None)).Id;
            copy = await store.PrepareSessionCopyAsync(assetId, blur, revision, CancellationToken.None);
            copy.CompleteStart();
        }

        var requested = new CoreAppearance(
            GlassForMode(mode), 60, "fill", 25, blur, true, revision, HasWallpaper: false);
        CoreAppearance effective = requested.ValidateWallpaper(copy?.Path, Console.Error);
        var app = new AppAppearance(
            effective.Glass, effective.Strength, effective.Fit, effective.Opacity,
            effective.Blur, effective.Fade, effective.Revision, effective.HasWallpaper);
        return new FixtureAppearanceContext(store, copy, effective, app, assetId, root);
    }

    private static object EnvironmentEvidence() => new
    {
        os = Environment.OSVersion.ToString(),
        dotnet = Environment.Version.ToString(),
        logicalProcessors = Environment.ProcessorCount,
        process64Bit = Environment.Is64BitProcess,
        timestampUtc = DateTime.UtcNow,
    };

    private static async Task WriteJsonAsync(string path, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, IndentedJson), Encoding.UTF8);
    }

    /// <summary>Computes non-negative memory growth above the matched legacy warm baseline. Tính mức tăng bộ nhớ không âm so với baseline legacy đã warm.</summary>
    internal static long ComputeBaselineAdjustedDelta(long baselineWarmBytes, long currentWarmBytes) =>
        Math.Max(0, currentWarmBytes - baselineWarmBytes);

    private static Dictionary<string, object> Stats(IEnumerable<double> input)
    {
        double[] values = input.ToArray();
        Array.Sort(values);
        return new Dictionary<string, object>
        {
            ["count"] = values.Length,
            ["averageMs"] = values.Length == 0 ? 0 : values.Average(),
            ["p50Ms"] = Percentile(values, 0.50),
            ["p95Ms"] = Percentile(values, 0.95),
            ["minMs"] = values.Length == 0 ? 0 : values[0],
            ["maxMs"] = values.Length == 0 ? 0 : values[^1],
        };
    }

    private static double Percentile(double[] sorted, double quantile) =>
        sorted.Length == 0 ? 0 : sorted[(int)Math.Floor((sorted.Length - 1) * quantile)];

    /// <summary>
    /// Runs the production Core annotator and preview channel behind a deterministic JSON-RPC fixture peer.
    /// Chạy annotator và preview channel production sau một peer JSON-RPC fixture xác định.
    /// </summary>
    public static async Task<int> RunFixtureCoreAsync()
    {
        string tracePath = Path.Combine(
            Environment.GetEnvironmentVariable("RETRAN_APPEARANCE_EVIDENCE") ?? Path.GetTempPath(),
            $"fixture-stdio-{Environment.ProcessId}.log");
        Directory.CreateDirectory(Path.GetDirectoryName(tracePath)!);
        void Trace(string message) => File.AppendAllText(tracePath,
            $"{DateTime.UtcNow:O} {message}{Environment.NewLine}");
        Trace("entered");
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = Encoding.UTF8;
        Trace("encodings configured");
        string? memoryControl = Environment.GetEnvironmentVariable("RETRAN_APPEARANCE_CORE_MEMORY_CONTROL");
        if (!string.IsNullOrWhiteSpace(memoryControl))
            _ = AppearanceMemoryProbe.RunAsync(memoryControl, CancellationToken.None);
        var writeGate = new object();
        FixtureCoreSession? session = null;
        try
        {
            Trace("reading stdin");
            while (await Console.In.ReadLineAsync() is { } line)
            {
                Trace($"received {line.Length} chars");
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonObject? message;
                try { message = JsonNode.Parse(line) as JsonObject; }
                catch (JsonException) { continue; }
                if (message?["method"] is not JsonValue methodNode
                    || !methodNode.TryGetValue(out string? method) || method is null)
                {
                    continue;
                }

                JsonNode? id = message["id"]?.DeepClone();
                JsonObject? parameters = message["params"] as JsonObject;
                object? result = null;
                switch (method)
                {
                    case "core.ping":
                        result = "pong";
                        break;
                    case "core.list_sources":
                        result = new JsonObject
                        {
                            ["monitors"] = new JsonArray(new JsonObject { ["id"] = 0, ["name"] = @"\\.\DISPLAY1" }),
                            ["windows"] = new JsonArray(),
                        };
                        break;
                    case "core.start":
                        if (session is not null) throw new InvalidOperationException("pipeline already running");
                        session = new FixtureCoreSession(parameters, writeGate);
                        session.Start();
                        result = new JsonObject { ["running"] = true };
                        break;
                    case "core.stop":
                        if (session is not null)
                        {
                            await session.StopAsync();
                            session.Dispose();
                            session = null;
                        }
                        result = new JsonObject { ["running"] = false };
                        break;
                    default:
                        result = new JsonObject();
                        break;
                }

                if (id is not null)
                {
                    Trace($"responding to {method}");
                    WriteFixtureMessage(writeGate, new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = id,
                        ["result"] = result is JsonNode node ? node : JsonValue.Create(result),
                    });
                }
            }
        }
        finally
        {
            if (session is not null)
            {
                await session.StopAsync();
                session.Dispose();
            }
        }
        return 0;
    }

    private static void WriteFixtureMessage(object gate, JsonObject message)
    {
        string line = message.ToJsonString();
        lock (gate)
        {
            Console.Out.Write(line);
            Console.Out.Write('\n');
            Console.Out.Flush();
        }
    }

    private sealed class FixtureCoreSession : IDisposable
    {
        private readonly object _writeGate;
        private readonly CancellationTokenSource _lifetime = new();
        private readonly string _evidenceRoot;
        private readonly string _sessionId = Guid.NewGuid().ToString("N");
        private readonly CoreAppearance _appearance;
        private readonly bool _cornerTicks;
        private readonly int _captureFps;
        private readonly DateTime _startedUtc = DateTime.UtcNow;
        private readonly long _allocatedStart = GC.GetTotalAllocatedBytes(true);
        private readonly double _cpuStart = Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds;
        private readonly long _workingSetStart = Process.GetCurrentProcess().WorkingSet64;
        private readonly List<double> _annotateTimes = [];
        private readonly IReadOnlyList<AnnotBox> _boxes;
        private readonly byte[] _pixels;
        private readonly int _frameWidth = FrameWidth;
        private readonly int _frameHeight = FrameHeight;
        private readonly bool _legacy;
        private Task? _loop;
        private int _deadlineMisses;

        internal FixtureCoreSession(JsonObject? parameters, object writeGate)
        {
            _writeGate = writeGate;
            _evidenceRoot = Environment.GetEnvironmentVariable("RETRAN_APPEARANCE_EVIDENCE")
                ?? Path.Combine(Path.GetTempPath(), "opencode", "appearance-us3", "core");
            OverlayAppearanceRequest request = CoreAppearance.Parse(parameters?["overlay"]?["appearance"]);
            _appearance = request.Appearance.ValidateWallpaper(request.WallpaperPath, Console.Error);
            _cornerTicks = parameters?["overlay"]?["cornerTicks"]?.GetValue<bool>() ?? true;
            int requestedFps = parameters?["captureFps"]?.GetValue<int>() ?? 10;
            _captureFps = Math.Clamp(requestedFps, 1, 30);
            string controlPath = Environment.GetEnvironmentVariable("RETRAN_APPEARANCE_CONTROL")
                ?? Path.Combine(_evidenceRoot, "control.json");
            JsonObject control = File.Exists(controlPath)
                ? JsonNode.Parse(File.ReadAllText(controlPath)) as JsonObject ?? new JsonObject()
                : new JsonObject();
            if (control["shape"]?.GetValue<string>() == "square")
            {
                _frameWidth = 1080;
                _frameHeight = 1080;
            }
            _legacy = control["legacy"]?.GetValue<bool>() ?? false;
            bool empty = control["empty"]?.GetValue<bool>() ?? false;
            _boxes = empty ? Array.Empty<AnnotBox>() : CreateCoreBoxes();
            _pixels = CreateScenePixels(_frameWidth, _frameHeight);
        }

        internal void Start() => _loop = Task.Run(RunAsync);

        internal async Task StopAsync()
        {
            _lifetime.Cancel();
            if (_loop is not null)
            {
                try { await _loop; }
                catch (OperationCanceledException) { }
            }
        }

        private async Task RunAsync()
        {
            var annotator = new FrameAnnotator();
            using var writer = new PreviewChannelWriter();
            using var frame = CaptureFrame.FromBgra(_frameWidth, _frameHeight, _pixels);
            var snapshot = new AnnotSnapshot(_frameWidth, _frameHeight, _boxes, _cornerTicks, _appearance);
            TimeSpan interval = TimeSpan.FromSeconds(1d / _captureFps);
            var stopwatch = Stopwatch.StartNew();
            TimeSpan next = TimeSpan.Zero;
            long sequence = 0;
            Exception? failure = null;
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    if (stopwatch.Elapsed - next > interval) _deadlineMisses++;
                    long annotateStart = Stopwatch.GetTimestamp();
                    AnnotatedFrame annotated = annotator.Annotate(frame, snapshot);
                    _annotateTimes.Add(Stopwatch.GetElapsedTime(annotateStart).TotalMilliseconds);
                    writer.Write(annotated.Width, annotated.Height, annotated.Jpeg);
                    sequence++;
                    WriteFixtureMessage(_writeGate, new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = "frame.annotated",
                        ["params"] = new JsonObject
                        {
                            ["seq"] = sequence,
                            ["w"] = annotated.Width,
                            ["h"] = annotated.Height,
                        },
                    });
                    var translated = new JsonObject
                    {
                        ["seq"] = sequence,
                        ["w"] = _frameWidth,
                        ["h"] = _frameHeight,
                        ["cornerTicks"] = _cornerTicks,
                        ["boxes"] = ToWireBoxes(_boxes),
                    };
                    if (!_legacy) translated["appearance"] = _appearance.ToWire();
                    WriteFixtureMessage(_writeGate, new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = "frame.translated",
                        ["params"] = translated,
                    });
                    next += interval;
                    TimeSpan remaining = next - stopwatch.Elapsed;
                    if (remaining > TimeSpan.Zero)
                        await Task.Delay(remaining, _lifetime.Token);
                    else if (remaining < -interval)
                        next = stopwatch.Elapsed;
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex)
            {
                failure = ex;
                WriteFixtureMessage(_writeGate, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "pipeline.state",
                    ["params"] = new JsonObject { ["running"] = false, ["reason"] = "fixture-error" },
                });
            }
            finally
            {
                Process process = Process.GetCurrentProcess();
                double[] measured = _annotateTimes.Skip(3).Take(20).ToArray();
                await WriteJsonAsync(Path.Combine(_evidenceRoot, $"core-session-{_sessionId}.json"), new
                {
                    kind = "deterministic fixture peer running production FrameAnnotator and PreviewChannelWriter; no real capture/OCR/game",
                    sessionId = _sessionId,
                    startedUtc = _startedUtc,
                    endedUtc = DateTime.UtcNow,
                    appearance = _appearance.ToWire(),
                    captureFps = _captureFps,
                    boxes = _boxes.Count,
                    frameWidth = _frameWidth,
                    frameHeight = _frameHeight,
                    legacyPayload = _legacy,
                    allAnnotateMs = _annotateTimes,
                    measuredAnnotateMs = measured,
                    measuredStats = Stats(measured),
                    allStats = Stats(_annotateTimes),
                    deadlineMisses = _deadlineMisses,
                    allocatedBytes = GC.GetTotalAllocatedBytes(true) - _allocatedStart,
                    cpuSeconds = process.TotalProcessorTime.TotalSeconds - _cpuStart,
                    workingSetStart = _workingSetStart,
                    workingSetEnd = process.WorkingSet64,
                    privateBytesEnd = process.PrivateMemorySize64,
                    failure = failure?.ToString(),
                });
                if (failure is not null) throw failure;
            }
        }

        public void Dispose() => _lifetime.Dispose();
    }

    private sealed class FixtureAppearanceContext(
        AppWallpaperStore store,
        SessionWallpaperCopy? copy,
        CoreAppearance core,
        AppAppearance app,
        string? assetId,
        string rootPath) : IDisposable
    {
        internal AppWallpaperStore Store { get; } = store;
        internal SessionWallpaperCopy? Copy { get; } = copy;
        internal CoreAppearance Core { get; } = core;
        internal AppAppearance App { get; } = app;
        internal string? AssetId { get; } = assetId;
        internal string RootPath { get; } = rootPath;
        internal long WallpaperCacheRequests { get; set; }
        internal WallpaperRenderCache Cache { get; } = new(store, NullLogger<WallpaperRenderCache>.Instance);

        public void Dispose()
        {
            Cache.Dispose();
            Copy?.Dispose();
        }
    }
}
