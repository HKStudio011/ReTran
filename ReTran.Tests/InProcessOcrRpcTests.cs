using System.Drawing;
using System.Drawing.Imaging;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReTran.Core.Ocr;
using ReTran.Core.Ocr.Onnx;
using ReTran.Core.OcrClient;
using Color = System.Drawing.Color;
using Frame = ReTran.Core.Capture.Frame;
using Graphics = System.Drawing.Graphics;
using ImageFormat = System.Drawing.Imaging.ImageFormat;

namespace RetranCore.Tests;

/// <summary>
/// Tests for the in-process ONNX OCR RPC adapter (Task 7): the two ocr.spot transports (base64
/// image, shared-memory seq), the ocr.models.* delegation, and the sidecar verbs — all against a
/// fake engine, so no models and no network are involved.
/// Kiểm tra adapter RPC ONNX in-process (Task 7): hai transport của ocr.spot (base64 image, seq
/// shared memory), sự ủy quyền ocr.models.* và các verb sidecar — tất cả với engine giả, không
/// model thật, không network.
/// </summary>
public class InProcessOcrRpcTests : IDisposable
{
    private const string SmallDet = "PP-OCRv6_small_det";
    private const string SmallRec = "PP-OCRv6_small_rec";
    private const string MediumRec = "PP-OCRv6_medium_rec";
    private const string KoreanRec = "korean_PP-OCRv5_mobile_rec";

    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "retran-inprocess-rpc-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // -- (a) {image} transport -------------------------------------------------

    [Fact]
    public async Task Spot_Image_PngBase64_FakeEngineGetsOriginalDims_ResponseHasSpotsAndElapsed()
    {
        const int width = 40;
        const int height = 24;
        string image = PngBase64(width, height);
        FakeEngine fake = new(SmallDet, SmallRec);
        fake.Result.Add(SampleSpot());
        using var rpc = new InProcessOcrRpc(Manager(), () => fake);

        JsonNode? result = await rpc.CallAsync("ocr.spot",
            new JsonObject { ["image"] = image }, CancellationToken.None);

        Assert.NotNull(result);
        JsonArray spots = result!["spots"]!.AsArray();
        Assert.Single(spots);
        JsonObject spot = spots[0]!.AsObject();
        Assert.Equal("XIN CHÀO", spot["text"]!.GetValue<string>());
        Assert.Equal(0.75f, spot["score"]!.GetValue<float>());
        JsonArray box = spot["box"]!.AsArray();
        Assert.Equal(4, box.Count);
        foreach (JsonNode? point in box)
        {
            Assert.Equal(2, point!.AsArray().Count);
        }
        Assert.Equal(JsonValueKind.Number, result["elapsed_ms"]!.GetValueKind());
        Assert.True(result["elapsed_ms"]!.GetValue<int>() >= 0);

        // The engine saw the submitted image at its ORIGINAL size — no downscale, no scale-back
        // (the engine resizes internally; FindBoxes already returns frame-pixel boxes).
        // Engine thấy ảnh gửi lên ở kích thước GỐC — không downscale, không scale-back (engine tự
        // resize nội bộ; FindBoxes đã trả box theo pixel frame).
        Assert.Equal(1, fake.SpotCalls);
        Assert.Equal(width, fake.LastWidth);
        Assert.Equal(height, fake.LastHeight);
        Assert.NotNull(fake.LastBgra);
        Assert.Equal(width * height * 4, fake.LastBgra!.Length);
    }

    // -- (b) {seq} transport ----------------------------------------------------

    [Fact]
    public async Task Spot_Seq_ReadsSharedMemoryFrame_FakeEngineGetsFrameDims()
    {
        string name = UniqueShmName("seqspot");
        byte[] pixels = Gradient(64, 32);
        using var writer = new OcrShmWriter(name);
        long seq = writer.Publish(Frame.FromBgra(64, 32, pixels));

        FakeEngine fake = new(SmallDet, SmallRec);
        fake.Result.Add(SampleSpot());
        using var rpc = new InProcessOcrRpc(Manager(), () => fake, name);

        JsonNode? result = await rpc.CallAsync("ocr.spot",
            new JsonObject { ["seq"] = seq, ["width"] = 64, ["height"] = 32 }, CancellationToken.None);

        // The engine gets the exact frame the section holds — no scaling anywhere.
        // Engine nhận đúng khung mà section đang giữ — không scale ở bất kỳ đâu.
        Assert.Equal(1, fake.SpotCalls);
        Assert.Equal(64, fake.LastWidth);
        Assert.Equal(32, fake.LastHeight);
        Assert.Equal(pixels, fake.LastBgra);
        Assert.Single(result!["spots"]!.AsArray());
    }

    // -- (c) transport vs params errors ------------------------------------------

    [Fact]
    public async Task Spot_Seq_SectionMissing_ThrowsTransportErrorNotInvalidParams()
    {
        // Nobody created the section: opening it must fail as a TRANSPORT error (-32603), never
        // -32602 (the params were valid) and never a provisional zero-filled section.
        // Chưa ai tạo section: việc mở phải thất bại như lỗi TRANSPORT (-32603), không bao giờ
        // -32602 (params hợp lệ) và không bao giờ là section zero-filled tạm.
        using var rpc = new InProcessOcrRpc(Manager(), null, UniqueShmName("nosection"));

        SidecarRpcException ex = await Assert.ThrowsAsync<SidecarRpcException>(
            () => rpc.CallAsync("ocr.spot",
                JsonNode.Parse("{\"seq\":2,\"width\":4,\"height\":4}"), CancellationToken.None));

        Assert.Equal(-32603, ex.Code);
    }

    [Fact]
    public async Task Spot_Seq_BadParams_ThrowsInvalidParams32602()
    {
        using var rpc = new InProcessOcrRpc(Manager(), null, UniqueShmName("badparams"));

        string[] bad =
        [
            "{\"seq\":0,\"width\":4,\"height\":4}",     // seq must be positive
            "{\"seq\":-2,\"width\":4,\"height\":4}",    // seq must be positive
            "{\"seq\":2,\"height\":4}",                 // width missing
            "{\"seq\":2,\"width\":4}",                  // height missing
            "{\"seq\":2,\"width\":\"4\",\"height\":4}", // width not an integer
            "{\"seq\":2.5,\"width\":4,\"height\":4}",   // seq not an integer
        ];
        foreach (string json in bad)
        {
            SidecarRpcException ex = await Assert.ThrowsAsync<SidecarRpcException>(
                () => rpc.CallAsync("ocr.spot", JsonNode.Parse(json), CancellationToken.None));
            Assert.Equal(-32602, ex.Code);
        }
    }

    [Fact]
    public async Task Spot_Seq_WidthOrHeightMismatch_ThrowsInvalidParams32602()
    {
        string name = UniqueShmName("mismatch");
        using var writer = new OcrShmWriter(name);
        long seq = writer.Publish(Frame.FromBgra(64, 32, Gradient(64, 32)));

        FakeEngine fake = new(SmallDet, SmallRec);
        using var rpc = new InProcessOcrRpc(Manager(), () => fake, name);

        SidecarRpcException widthEx = await Assert.ThrowsAsync<SidecarRpcException>(
            () => rpc.CallAsync("ocr.spot",
                new JsonObject { ["seq"] = seq, ["width"] = 32, ["height"] = 32 }, CancellationToken.None));
        Assert.Equal(-32602, widthEx.Code);
        Assert.Contains("width mismatch", widthEx.Message);

        SidecarRpcException heightEx = await Assert.ThrowsAsync<SidecarRpcException>(
            () => rpc.CallAsync("ocr.spot",
                new JsonObject { ["seq"] = seq, ["width"] = 64, ["height"] = 16 }, CancellationToken.None));
        Assert.Equal(-32602, heightEx.Code);
        Assert.Contains("height mismatch", heightEx.Message);

        // A mismatched request must never reach the engine.
        // Lời gọi không khớp kích thước không bao giờ được đưa tới engine.
        Assert.Equal(0, fake.SpotCalls);
    }

    [Fact]
    public async Task Spot_Seq_NeverPublished_TimesOutAsTransportError()
    {
        string name = UniqueShmName("timeout");
        using var writer = new OcrShmWriter(name);
        writer.Publish(Frame.FromBgra(8, 8, Gradient(8, 8)));
        using var rpc = new InProcessOcrRpc(Manager(), null, name);

        // Seq 4 will never be published: the reader waits ~1 s for it, then gives up — a
        // transport failure (-32603), not invalid params.
        // Seq 4 sẽ không bao giờ được publish: reader chờ ~1 s rồi bỏ cuộc — lỗi transport
        // (-32603), không phải invalid params.
        SidecarRpcException ex = await Assert.ThrowsAsync<SidecarRpcException>(
            () => rpc.CallAsync("ocr.spot",
                JsonNode.Parse("{\"seq\":4,\"width\":8,\"height\":8}"), CancellationToken.None));

        Assert.Equal(-32603, ex.Code);
        Assert.Contains("was not readable", ex.Message);
    }

    [Fact]
    public async Task Spot_Seq_ForeignSection_ThrowsTransportError()
    {
        string name = UniqueShmName("badheader");
        // A foreign section at the same size: the reader must reject it by magic/version and
        // never treat it as a frame. Our own handle stays open so the section survives the call.
        // Một section lạ cùng kích thước: reader phải chối nó theo magic/version và không bao giờ
        // coi nó là khung. Handle của ta giữ mở để section sống qua lời gọi.
        using var section = MemoryMappedFile.CreateOrOpen(name, OcrShm.TotalSize, MemoryMappedFileAccess.ReadWrite);
        using (var view = section.CreateViewAccessor(0, OcrShm.TotalSize, MemoryMappedFileAccess.Write))
        {
            view.Write(0u, 0xDEADBEEFu);
            view.Write(OcrShm.OffsetVersion, 1);
        }

        using var rpc = new InProcessOcrRpc(Manager(), null, name);
        SidecarRpcException ex = await Assert.ThrowsAsync<SidecarRpcException>(
            () => rpc.CallAsync("ocr.spot",
                JsonNode.Parse("{\"seq\":2,\"width\":4,\"height\":4}"), CancellationToken.None));

        Assert.Equal(-32603, ex.Code);
        Assert.Contains("not a ReTran OCR section", ex.Message);
    }

    // -- (d) ocr.models.* delegation ----------------------------------------------

    [Fact]
    public async Task Models_List_ReturnsCatalogWithSourceAndLicense_AndActivePair()
    {
        using var rpc = new InProcessOcrRpc(Manager());

        JsonNode? result = await rpc.CallAsync("ocr.models.list", null, CancellationToken.None);

        JsonArray catalog = result!["catalog"]!.AsArray();
        Assert.Equal(OnnxModelCatalog.Models.Count, catalog.Count);
        foreach (JsonNode? node in catalog)
        {
            JsonObject entry = node!.AsObject();
            Assert.False(string.IsNullOrWhiteSpace(entry["sourceUrl"]!.GetValue<string>()));
            Assert.False(string.IsNullOrWhiteSpace(entry["license"]!.GetValue<string>()));
        }
        JsonObject active = result["active"]!.AsObject();
        Assert.Equal(SmallDet, active["det"]!.GetValue<string>());
        Assert.Equal(SmallRec, active["rec"]!.GetValue<string>());
    }

    [Fact]
    public async Task Models_Download_ReturnsAccepted_UnknownModelIsInvalidParams()
    {
        OnnxModelManager manager = Manager();
        using var rpc = new InProcessOcrRpc(manager);

        JsonNode? result = await rpc.CallAsync("ocr.models.download",
            new JsonObject { ["name"] = MediumRec }, CancellationToken.None);
        Assert.True(result!["accepted"]!.GetValue<bool>());

        // Let the (fake, failing) background download settle so the temp dir can be deleted.
        // Để lượt tải nền (giả, thất bại) kết thúc để dọn được thư mục tạm.
        await WaitUntilAsync(() => !Entry(manager.List(), MediumRec)["downloading"]!.GetValue<bool>());

        SidecarRpcException ex = await Assert.ThrowsAsync<SidecarRpcException>(
            () => rpc.CallAsync("ocr.models.download",
                JsonNode.Parse("{\"name\":\"nope_rec\"}"), CancellationToken.None));
        Assert.Equal(-32602, ex.Code);
        Assert.Contains("unknown model: nope_rec", ex.Message);
    }

    [Fact]
    public async Task Models_Set_UpdatesActivePair_AndExistingEngineRebuildsLazyWithNewPair()
    {
        OnnxModelManager manager = Manager();
        FakeEngine fake = new("sentinel-det", "sentinel-rec");
        int factoryCalls = 0;
        using var rpc = new InProcessOcrRpc(manager, () => { factoryCalls++; return fake; });

        // Materialize the engine with the first spot (image path), then switch the pair.
        // Hiện diện hoá engine với spot đầu (đường image), rồi đổi cặp.
        await rpc.CallAsync("ocr.spot",
            new JsonObject { ["image"] = PngBase64(8, 8) }, CancellationToken.None);
        Assert.Equal(1, factoryCalls);

        JsonNode? result = await rpc.CallAsync("ocr.models.set",
            new JsonObject { ["det"] = SmallDet, ["rec"] = KoreanRec }, CancellationToken.None);
        Assert.Equal(SmallDet, result!["active"]!["det"]!.GetValue<string>());
        Assert.Equal(KoreanRec, result["active"]!["rec"]!.GetValue<string>());

        // The existing engine was told about the new pair (its lazy rebuild happens inside the
        // engine on the next Spot); no second engine was created.
        // Engine hiện có đã được báo cặp mới (rebuild lười diễn ra trong engine ở Spot kế tiếp);
        // không có engine thứ hai được tạo.
        Assert.Equal(SmallDet, fake.DetModel);
        Assert.Equal(KoreanRec, fake.RecModel);
        Assert.Equal(1, factoryCalls);

        JsonObject active = (await rpc.CallAsync("ocr.models.list", null, CancellationToken.None))!["active"]!.AsObject();
        Assert.Equal(KoreanRec, active["rec"]!.GetValue<string>());
    }

    [Fact]
    public async Task Models_Recommend_PassesThroughManager()
    {
        using var rpc = new InProcessOcrRpc(Manager());

        JsonNode? result = await rpc.CallAsync("ocr.models.recommend",
            JsonNode.Parse("{\"src\":\"ja\"}"), CancellationToken.None);
        Assert.Equal(SmallDet, result!["det"]!.GetValue<string>());
        Assert.Equal(SmallRec, result["rec"]!.GetValue<string>());

        SidecarRpcException ex = await Assert.ThrowsAsync<SidecarRpcException>(
            () => rpc.CallAsync("ocr.models.recommend", JsonNode.Parse("{}"), CancellationToken.None));
        Assert.Equal(-32602, ex.Code);
    }

    // -- (e) sidecar verbs ----------------------------------------------------------

    [Fact]
    public async Task Sidecar_Ping_AnswersPong_UnknownMethodIs32601()
    {
        using var rpc = new InProcessOcrRpc(Manager());

        Assert.Equal("pong", (await rpc.CallAsync("sidecar.ping", null, CancellationToken.None))!.GetValue<string>());

        SidecarRpcException ex = await Assert.ThrowsAsync<SidecarRpcException>(
            () => rpc.CallAsync("ocr.bogus", null, CancellationToken.None));
        Assert.Equal(-32601, ex.Code);
    }

    [Fact]
    public async Task SidecarDevice_MirrorsSidecarShape()
    {
        using var defaultRpc = new InProcessOcrRpc(Manager());
        JsonNode? device = await defaultRpc.CallAsync("sidecar.device", null, CancellationToken.None);

        Assert.NotNull(device);
        Assert.Equal("gpu-dml", device!["device"]!.GetValue<string>());
        // The sidecar shape always carries "capability" (null when there is no CUDA-style probe);
        // the in-process engine has no compute-capability probe, so it is an explicit null.
        // Shape sidecar luôn mang "capability" (null khi không có phép dò kiểu CUDA); engine
        // in-process không có phép dò compute capability nên đây là null tường minh.
        Assert.True(device.AsObject().TryGetPropertyValue("capability", out JsonNode? capability));
        Assert.Null(capability);

        // An injected (fake) engine factory: the adapter cannot know its device, so it reports
        // "cpu" rather than claiming a GPU it never verified.
        // Factory engine tiêm vào (giả): adapter không biết thiết bị của nó nên báo "cpu" thay
        // vì khẳng định một GPU chưa từng xác minh.
        using var fakeRpc = new InProcessOcrRpc(Manager(), () => new FakeEngine(SmallDet, SmallRec));
        device = await fakeRpc.CallAsync("sidecar.device", null, CancellationToken.None);
        Assert.Equal("cpu", device!["device"]!.GetValue<string>());
    }

    // -- helpers ----------------------------------------------------------------------

    private OnnxModelManager Manager() => new(_dir, FailingDownloader());

    /// <summary>Fresh section names per test so runs never collide. Tên section mới mỗi test để không đụng nhau.</summary>
    private static string UniqueShmName(string stem) =>
        $@"Local\ReTran.Tests.OcrShm.{stem}.{Guid.NewGuid():N}";

    /// <summary>Deterministic BGRA pixel pattern. Mẫu điểm ảnh BGRA tất định.</summary>
    private static byte[] Gradient(int width, int height, byte salt = 0)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)((i * 7 + salt) % 251);
        return pixels;
    }

    private static OcrSpot SampleSpot() =>
        new([[0f, 0f], [8f, 0f], [8f, 4f], [0f, 4f]], "XIN CHÀO", 0.75f);

    /// <summary>Synthetic solid-colour PNG as base64. PNG đơn sắc tổng hợp dạng base64.</summary>
    private static string PngBase64(int width, int height)
    {
        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(255, 10, 120, 220));
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return Convert.ToBase64String(ms.ToArray());
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail($"condition not met within {timeoutMs} ms");
    }

    private static JsonObject Entry(JsonObject list, string name)
    {
        foreach (JsonNode? node in list["catalog"]!.AsArray())
        {
            JsonObject entry = node!.AsObject();
            if (entry["name"]!.GetValue<string>() == name) return entry;
        }
        throw new InvalidOperationException($"catalog entry '{name}' not found");
    }

    /// <summary>Downloader that fails any call — tests must never reach the network.
    /// Downloader fail mọi lượt gọi — test không được đụng network.</summary>
    private static IOnnxModelDownloader FailingDownloader() =>
        new FakeDownloader((spec, dir, ct, onProgress) =>
            throw new InvalidOperationException("network must not be used in tests"));

    private sealed class FakeDownloader : IOnnxModelDownloader
    {
        private readonly Func<OnnxModelSpec, string, CancellationToken, Action<long, long>?, Task> _behavior;

        public FakeDownloader(Func<OnnxModelSpec, string, CancellationToken, Action<long, long>?, Task> behavior) =>
            _behavior = behavior;

        public Task DownloadAsync(OnnxModelSpec spec, string targetDir, CancellationToken ct, Action<long, long>? onProgress = null) =>
            _behavior(spec, targetDir, ct, onProgress);
    }

    /// <summary>Engine double recording what the adapter fed it. Engine giả ghi lại những gì adapter đưa vào.</summary>
    private sealed class FakeEngine : IOnnxOcrEngine
    {
        public string DetModel { get; private set; }
        public string RecModel { get; private set; }
        public int SpotCalls;
        public int LastWidth;
        public int LastHeight;
        public byte[]? LastBgra;
        public List<OcrSpot> Result { get; } = [];

        public FakeEngine(string det, string rec)
        {
            DetModel = det;
            RecModel = rec;
        }

        public void SetModels(string detName, string recName)
        {
            DetModel = detName;
            RecModel = recName;
        }

        public IReadOnlyList<OcrSpot> Spot(ReadOnlySpan<byte> bgra, int width, int height)
        {
            SpotCalls++;
            LastWidth = width;
            LastHeight = height;
            LastBgra = bgra.ToArray();
            return Result;
        }

        public void Dispose() { }
    }
}
