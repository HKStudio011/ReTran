using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReTran.Core.JsonRpc;
using ReTran.Core.OcrClient;

namespace ReTran.Core.Ocr.Onnx;

/// <summary>
/// In-process stand-in for the Python OCR sidecar: dispatches the sidecar's JSON-RPC surface
/// (<c>ocr.spot</c>, <c>ocr.models.*</c>, <c>sidecar.ping</c>/<c>sidecar.device</c>) to the ONNX
/// model manager and a lazily created <see cref="IOnnxOcrEngine"/>, so the app can run OCR
/// without spawning the sidecar process.
/// Bản thay thế in-process cho sidecar OCR Python: dispatch bề mặt JSON-RPC của sidecar
/// (<c>ocr.spot</c>, <c>ocr.models.*</c>, <c>sidecar.ping</c>/<c>sidecar.device</c>) tới model
/// manager ONNX và một <see cref="IOnnxOcrEngine"/> tạo lười, để app chạy được OCR mà không cần
/// spawn tiến trình sidecar.
/// </summary>
/// <remarks>
/// Error mapping mirrors the Python sidecar (retran_core.jsonrpc): invalid params raise
/// <see cref="SidecarRpcException"/> -32602 (manager <see cref="InvalidOperationException"/>
/// messages are kept verbatim — they are the ported sidecar messages), an unknown method is
/// -32601, and any other handler failure (shm transport, engine model init, undecodable image
/// aside) is -32603.
/// Mapping lỗi phỏng sidecar Python (retran_core.jsonrpc): params không hợp lệ ném
/// <see cref="SidecarRpcException"/> -32602 (message <see cref="InvalidOperationException"/> của
/// manager giữ nguyên văn — chúng là message sidecar đã port), method lạ là -32601, còn mọi lỗi
/// handler khác (transport shm, model init của engine, trừ ảnh không giải mã được) là -32603.
/// <para>
/// Engine lifetime: the engine is created on the first <c>ocr.spot</c> and cached for the adapter's
/// lifetime; <see cref="Dispose"/> disposes an engine this adapter created. <see cref="IOnnxOcrEngine"/>
/// has no disposed flag of its own — never call <c>Spot</c> after disposing the engine. All calls
/// are serialized under one lock, mirroring the single-threaded sidecar stdio loop;
/// <c>ocr.models.download</c> never blocks because the manager downloads on a background task.
/// Vòng đời engine: engine được tạo ở <c>ocr.spot</c> đầu tiên và cache suốt đời adapter;
/// <see cref="Dispose"/> dispose engine do adapter tạo. <see cref="IOnnxOcrEngine"/> không có
/// disposed flag riêng — không bao giờ gọi <c>Spot</c> sau khi dispose engine. Mọi lời gọi được
/// tuần tự hoá dưới một lock, phỏng vòng lặp stdio một luồng của sidecar; <c>ocr.models.download</c>
/// không bao giờ block vì manager tải trên task nền.
/// </para>
/// </remarks>
public sealed class InProcessOcrRpc : ISidecarRpc, IDisposable
{
    private readonly OnnxModelManager _manager;
    private readonly Func<IOnnxOcrEngine> _engineFactory;
    private readonly bool _defaultEngineFactory;
    private readonly string _ocrShmName;
    private readonly object _gate = new();
    private IOnnxOcrEngine? _engine;
    private OcrShmReader? _reader;
    private string _det;
    private string _rec;
    private bool _disposed;

    /// <summary>
    /// Creates the adapter over one model manager. The initial active pair is read from
    /// <see cref="OnnxModelManager.List"/> (the manager is not modified).
    /// Tạo adapter trên một model manager. Cặp đang hoạt động ban đầu được đọc từ
    /// <see cref="OnnxModelManager.List"/> (manager không bị sửa).
    /// </summary>
    /// <param name="manager">
    /// Model manager backing <c>ocr.models.*</c>; not owned by the adapter.
    /// Model manager nền tảng cho <c>ocr.models.*</c>; adapter không sở hữu manager này.
    /// </param>
    /// <param name="engineFactory">
    /// Optional engine factory; the default creates <c>new OnnxOcrEngine(manager.ModelsDir, det,
    /// rec)</c> with the active pair at first use (GPU/DirectML). Injected for tests.
    /// Factory engine tuỳ chọn; mặc định tạo <c>new OnnxOcrEngine(manager.ModelsDir, det, rec)</c>
    /// với cặp đang hoạt động tại lúc dùng lần đầu (GPU/DirectML). Tiêm vào để test.
    /// </param>
    /// <param name="ocrShmName">
    /// Shared-memory section the <c>{seq}</c> transport reads; defaults to <see cref="OcrShm.Name"/>.
    /// Vùng shared memory mà transport <c>{seq}</c> đọc; mặc định là <see cref="OcrShm.Name"/>.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="manager"/> is null. <paramref name="manager"/> null.
    /// </exception>
    public InProcessOcrRpc(OnnxModelManager manager, Func<IOnnxOcrEngine>? engineFactory = null, string? ocrShmName = null)
    {
        ArgumentNullException.ThrowIfNull(manager);
        _manager = manager;
        _defaultEngineFactory = engineFactory is null;
        _ocrShmName = ocrShmName ?? OcrShm.Name;

        JsonObject active = manager.List()["active"]!.AsObject();
        _det = active["det"]!.GetValue<string>();
        _rec = active["rec"]!.GetValue<string>();

        // The default factory reads the pair at FIRST USE, so a pair switched before the first
        // spot is picked up without an engine instance existing yet.
        // Factory mặc định đọc cặp tại lúc DÙNG ĐẦU TIÊN, nên cặp được đổi trước spot đầu được
        // nhận mà chưa cần có instance engine.
        _engineFactory = engineFactory ?? (() => new OnnxOcrEngine(manager.ModelsDir, _det, _rec));
    }

    /// <inheritdoc />
    /// <exception cref="SidecarRpcException">
    /// The handler reported an error: -32602 invalid params, -32601 unknown method, -32603 any
    /// other failure (shm transport, engine model init, ...). Handler báo lỗi: -32602 params
    /// không hợp lệ, -32601 method lạ, -32603 mọi lỗi khác (transport shm, model init engine, ...).
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> was already cancelled. <paramref name="ct"/> đã bị huỷ từ trước.
    /// </exception>
    /// <exception cref="ObjectDisposedException">Thrown when the adapter was disposed. Ném khi adapter đã bị dispose.</exception>
    public Task<JsonNode?> CallAsync(string method, JsonNode? @params, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // One lock for the whole dispatch: the engine is not thread-safe and the Python sidecar
        // is single-threaded, so calls queue exactly like they would over stdio. The disposed
        // check lives inside the lock so a concurrent Dispose cannot slip between check and use.
        // Một lock cho cả lần dispatch: engine không an toàn luồng và sidecar Python là một
        // luồng, nên các lời gọi xếp hàng y như qua stdio. check dispose nằm trong lock để
        // Dispose đồng thời không lọt giữa check và lúc dùng.
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            JsonNode? result;
            try
            {
                result = Dispatch(method, @params);
            }
            catch (SidecarRpcException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Mirrors the Python sidecar: any other handler failure is an internal error
                // (-32603) — including shm transport failures and engine model-init failures.
                // Phỏng sidecar Python: mọi lỗi handler khác là internal error (-32603) — gồm
                // lỗi transport shm và lỗi model init của engine.
                throw new SidecarRpcException(RpcErrorCodes.InternalError, ex.Message);
            }
            return Task.FromResult<JsonNode?>(result);
        }
    }

    /// <summary>
    /// Disposes the reader and an engine this adapter created; calls afterwards are rejected.
    /// Dispose reader và engine do adapter tạo; các lời gọi sau đó bị từ chối.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _reader?.Dispose();
            _engine?.Dispose();
            _reader = null;
            _engine = null;
        }
    }

    private JsonNode? Dispatch(string method, JsonNode? @params) => method switch
    {
        "sidecar.ping" => JsonValue.Create("pong"),
        "sidecar.device" => DeviceInfo(),
        "ocr.spot" => Spot(@params),
        "ocr.models.list" => ManagerCall(() => _manager.List()),
        "ocr.models.download" => Download(@params),
        "ocr.models.delete" => Delete(@params),
        "ocr.models.set" => Set(@params),
        "ocr.models.recommend" => ManagerCall(() => _manager.Recommend(@params)),
        _ => throw new SidecarRpcException(RpcErrorCodes.MethodNotFound, $"Method not found: {method}"),
    };

    // -- ocr.spot -----------------------------------------------------------------

    private JsonNode? Spot(JsonNode? @params)
    {
        // Python parity: a "seq" key routes to the shared-memory transport even when its value
        // is junk — the seq validator then rejects it with invalid params.
        // Parity Python: khóa "seq" định tuyến sang transport shared memory kể cả khi giá trị
        // rác — trình validate seq sau đó từ chối bằng invalid params.
        return @params is JsonObject obj && obj.TryGetPropertyValue("seq", out _)
            ? SpotFromShm(obj)
            : SpotFromImage(@params);
    }

    private JsonNode SpotFromShm(JsonObject p)
    {
        if (!TryGetNumber(p, "seq", out long seq) || seq <= 0)
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams,
                "missing or invalid 'seq' (positive integer frame id)");
        }
        if (!TryGetInt(p, "width", out int width))
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams,
                "missing or invalid 'width' (integer expected)");
        }
        if (!TryGetInt(p, "height", out int height))
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams,
                "missing or invalid 'height' (integer expected)");
        }

        // The reader is cached for the adapter's lifetime (like the sidecar's reader_factory):
        // the section is mapped once and never recreated.
        // Reader được cache suốt đời adapter (như reader_factory của sidecar): section được map
        // một lần và không bao giờ tạo lại.
        _reader ??= new OcrShmReader(_ocrShmName);

        Stopwatch watch = Stopwatch.StartNew();
        // Full-res frame straight from shared memory: the engine sees the real pixels, so its
        // boxes are already in frame coordinates.
        // Khung full-res thẳng từ shared memory: engine thấy pixel thật, nên box của nó đã theo
        // toạ độ khung.
        (byte[] bgra, int frameWidth, int frameHeight) = _reader.Read(seq);

        // Cross-check the request against the frame the section actually holds for this seq: a
        // mismatch means the request describes a different (e.g. overwritten) frame — bad
        // params, not a transport failure.
        // Đối chiếu yêu cầu với khung mà section thực sự giữ cho seq này: không khớp nghĩa là
        // yêu cầu mô tả một khung khác (vd đã bị ghi đè) — params sai, không phải lỗi transport.
        if (width != frameWidth)
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams,
                $"width mismatch: request {width}, frame {frameWidth}");
        }
        if (height != frameHeight)
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams,
                $"height mismatch: request {height}, frame {frameHeight}");
        }

        IOnnxOcrEngine engine = _engine ??= _engineFactory();
        IReadOnlyList<OcrSpot> spots = engine.Spot(bgra, frameWidth, frameHeight);
        return SpotResponse(spots, watch);
    }

    private JsonNode SpotFromImage(JsonNode? @params)
    {
        string? image = @params is JsonObject obj
            && obj["image"] is JsonValue value
            && value.GetValueKind() == JsonValueKind.String
                ? value.GetValue<string>()
                : null;
        if (string.IsNullOrEmpty(image))
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams,
                "missing or invalid 'image' (non-empty base64 PNG/JPEG string)");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(image);
        }
        catch (FormatException ex)
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams, $"cannot decode image: {ex.Message}");
        }

        Stopwatch watch = Stopwatch.StartNew();
        byte[] bgra;
        int width, height;
        try
        {
            using var ms = new MemoryStream(bytes);
            using Bitmap source = new Bitmap(ms);
            width = source.Width;
            height = source.Height;
            // Convert to a tightly packed BGRA buffer at the ORIGINAL size: no downscale and no
            // scale-back (the engine resizes internally; FindBoxes already returns frame-pixel
            // boxes — controller ruling, simpler than the sidecar but equivalent).
            // Convert sang buffer BGRA đóng khít ở kích thước GỐC: không downscale và không
            // scale-back (engine tự resize nội bộ; FindBoxes đã trả box theo pixel frame — ruling
            // của controller, đơn giản hơn sidecar nhưng tương đương).
            using Bitmap target = new(width, height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(target))
            {
                g.DrawImage(source, 0, 0, width, height);
            }
            BitmapData data = target.LockBits(
                new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            bgra = new byte[width * height * 4];
            try
            {
                Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
            }
            finally
            {
                target.UnlockBits(data);
            }
        }
        catch (Exception ex) when (ex is OutOfMemoryException or ArgumentException)
        {
            // System.Drawing reports corrupt/truncated image data as OutOfMemoryException or
            // ArgumentException; the sidecar maps undecodable images to invalid params too.
            // System.Drawing báo ảnh hỏng/bị cắt bằng OutOfMemoryException hoặc ArgumentException;
            // sidecar cũng map ảnh không giải mã được sang invalid params.
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams, $"cannot decode image: {ex.Message}");
        }

        IOnnxOcrEngine engine = _engine ??= _engineFactory();
        IReadOnlyList<OcrSpot> spots = engine.Spot(bgra, width, height);
        return SpotResponse(spots, watch);
    }

    private static JsonObject SpotResponse(IReadOnlyList<OcrSpot> spots, Stopwatch watch)
    {
        var spotArray = new JsonArray();
        foreach (OcrSpot spot in spots)
        {
            var box = new JsonArray();
            foreach (float[] point in spot.Box)
            {
                var pair = new JsonArray();
                foreach (float coordinate in point)
                {
                    pair.Add(JsonValue.Create(coordinate));
                }
                box.Add(pair);
            }
            spotArray.Add(new JsonObject
            {
                ["box"] = box,
                ["text"] = spot.Text,
                ["score"] = JsonValue.Create(spot.Score),
            });
        }
        return new JsonObject
        {
            ["spots"] = spotArray,
            ["elapsed_ms"] = (int)watch.ElapsedMilliseconds,
        };
    }

    // -- ocr.models.* ---------------------------------------------------------------

    private JsonObject Download(JsonNode? @params)
    {
        ManagerAction(() => _manager.Download(RequireName(@params)));
        return new JsonObject { ["accepted"] = true };
    }

    private JsonObject Delete(JsonNode? @params)
    {
        ManagerAction(() => _manager.Delete(RequireName(@params)));
        return new JsonObject { ["deleted"] = true };
    }

    private JsonObject Set(JsonNode? @params)
    {
        (string det, string rec) = RequirePair(@params);
        ManagerAction(() => _manager.SetPair(det, rec));
        _det = det;
        _rec = rec;
        // The engine rebuilds its sessions lazily with the new pair on the next Spot (the
        // manager does not own the engine, so the adapter forwards the switch here).
        // Engine rebuild session lười với cặp mới ở Spot kế tiếp (manager không sở hữu engine,
        // nên adapter chuyển lời đổi cặp xuống đây).
        _engine?.SetModels(det, rec);
        return new JsonObject { ["active"] = new JsonObject { ["det"] = det, ["rec"] = rec } };
    }

    // -- sidecar verbs ----------------------------------------------------------------

    private JsonObject DeviceInfo()
    {
        // Mirrors the sidecar's {"device", "capability"} shape. The in-process engine has no
        // compute-capability probe (DirectML reports none), so capability is an explicit null;
        // the device follows the factory: the default OnnxOcrEngine runs DirectML (useGpu=true),
        // an injected factory's device is unknown and reported as "cpu" rather than claimed.
        // Phỏng shape {"device", "capability"} của sidecar. Engine in-process không có phép dò
        // compute capability (DirectML không báo), nên capability là null tường minh; device theo
        // factory: OnnxOcrEngine mặc định chạy DirectML (useGpu=true), device của factory tiêm
        // vào không rõ nên báo "cpu" thay vì khẳng định.
        // Parsed templates: the node model cannot store an explicit JSON null through its
        // indexer (setting null removes the key), and the sidecar shape always carries
        // "capability".
        // Template dạng parse: node model không lưu được JSON null tường minh qua indexer (gán
        // null là xoá khóa), còn shape sidecar luôn mang "capability".
        string template = _defaultEngineFactory ? GpuDeviceJson : CpuDeviceJson;
        return JsonNode.Parse(template)!.AsObject();
    }

    // Parsed per call (tiny string, wizard-only verb); the returned object is never shared.
    // Parse mỗi lần gọi (chuỗi nhỏ, verb chỉ dùng lúc wizard); object trả về không được chia sẻ.
    private const string GpuDeviceJson = """{"device":"gpu-dml","capability":null}""";
    private const string CpuDeviceJson = """{"device":"cpu","capability":null}""";

    // -- param helpers -------------------------------------------------------------------

    /// <summary>
    /// Runs a manager call, mapping its <see cref="InvalidOperationException"/> (unknown model,
    /// in-use model, wrong kind — the ported sidecar messages) to -32602 with the message kept
    /// verbatim. Chạy lời gọi manager, map <see cref="InvalidOperationException"/> của nó (model
    /// lạ, model đang dùng, kind sai — các message sidecar đã port) sang -32602 giữ nguyên message.
    /// </summary>
    private static JsonObject ManagerCall(Func<JsonObject> call)
    {
        try
        {
            return call();
        }
        catch (InvalidOperationException ex)
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams, ex.Message);
        }
    }

    /// <summary>
    /// Void counterpart of <see cref="ManagerCall"/> for the manager actions.
    /// Bản tương ứng void của <see cref="ManagerCall"/> cho các action của manager.
    /// </summary>
    private static void ManagerAction(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException ex)
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams, ex.Message);
        }
    }

    private static string RequireName(JsonNode? @params)
    {
        if (@params is not JsonObject obj)
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams,
                "params must be an object with 'name'");
        }
        if (obj["name"] is JsonValue value && value.GetValueKind() == JsonValueKind.String)
        {
            string name = value.GetValue<string>()!;
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }
        throw new SidecarRpcException(RpcErrorCodes.InvalidParams,
            "missing or invalid 'name' (non-empty model name string)");
    }

    private static (string Det, string Rec) RequirePair(JsonNode? @params)
    {
        if (@params is not JsonObject obj)
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams,
                "params must be an object with 'det' and 'rec'");
        }
        string? det = GetString(obj, "det");
        string? rec = GetString(obj, "rec");
        if (string.IsNullOrWhiteSpace(det) || string.IsNullOrWhiteSpace(rec))
        {
            throw new SidecarRpcException(RpcErrorCodes.InvalidParams,
                "missing or invalid 'det'/'rec' (non-empty model name strings)");
        }
        return (det, rec);
    }

    private static string? GetString(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>()
            : null;

    private static bool TryGetInt(JsonObject p, string key, out int value)
    {
        if (TryGetNumber(p, key, out long longValue)
            && longValue is >= int.MinValue and <= int.MaxValue)
        {
            value = (int)longValue;
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryGetNumber(JsonObject p, string key, out long value)
    {
        value = 0;
        // JSON booleans and floats are rejected: only integral numbers pass (the Python handler
        // rejects bools too).
        // JSON boolean và float bị từ chối: chỉ số nguyên mới đạt (handler Python cũng từ chối
        // bool).
        if (p[key] is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }
        if (v.TryGetValue<long>(out value))
        {
            return true;
        }
        // In-memory JsonValue<int> (Core-built params, not parsed from JSON): the boxed value is
        // an int, so TryGetValue<long> fails — accept the int form. Parsed JSON numbers and
        // float-typed values still fail both (floats stay rejected).
        // JsonValue<int> trong bộ nhớ (params do Core dựng, không parse từ JSON): giá trị boxed
        // là int nên TryGetValue<long> fail — chấp nhận dạng int. Số parse từ JSON và giá trị
        // kiểu float vẫn fail cả hai (float tiếp tục bị từ chối).
        if (v.TryGetValue<int>(out int intValue))
        {
            value = intValue;
            return true;
        }
        return false;
    }
}
