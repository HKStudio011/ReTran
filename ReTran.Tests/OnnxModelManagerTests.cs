using System.Diagnostics;
using System.Text.Json.Nodes;
using ReTran.Core.Ocr.Onnx;

namespace RetranCore.Tests;

/// <summary>
/// Tests for the ONNX model manager: marker lifecycle, background download, byte progress,
/// and the Delete/SetPair/Recommend rules. The downloader is always a fake — no network.
/// Kiểm tra quản lý model ONNX: vòng đời marker, tải nền, tiến độ theo byte, và các quy tắc
/// Delete/SetPair/Recommend. Downloader luôn là bản giả — không network.
/// </summary>
public class OnnxModelManagerTests : IDisposable
{
    private const string SmallDet = "PP-OCRv6_small_det";
    private const string SmallRec = "PP-OCRv6_small_rec";
    private const string MediumRec = "PP-OCRv6_medium_rec";
    private const string KoreanRec = "korean_PP-OCRv5_mobile_rec";

    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "retran-onnx-mgr-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    // -- (a) successful download ---------------------------------------------

    [Fact]
    public async Task Download_Success_RemovesMarker_InstallsModel()
    {
        var fake = new FakeDownloader((spec, dir, ct, onProgress) => WriteModelFilesAsync(dir));
        var manager = new OnnxModelManager(_dir, fake);

        manager.Download(SmallRec);
        await WaitUntilAsync(() => manager.IsInstalled(SmallRec));

        Assert.Equal(1, fake.Calls);
        Assert.False(File.Exists(Marker(SmallRec)));
        Assert.True(File.Exists(Path.Combine(ModelDir(SmallRec), "inference.onnx")));
        Assert.True(File.Exists(Path.Combine(ModelDir(SmallRec), "inference.yml")));

        JsonObject list = manager.List();
        Assert.Equal(OnnxModelCatalog.Models.Count, list["catalog"]!.AsArray().Count);
        JsonObject entry = Entry(list, SmallRec);
        Assert.True(entry["installed"]!.GetValue<bool>());
        Assert.False(entry["downloading"]!.GetValue<bool>());
        Assert.Equal("rec", entry["kind"]!.GetValue<string>());
        Assert.Equal(21.2f, entry["sizeMb"]!.GetValue<float>());
        Assert.Contains("vi", entry["langs"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("https://huggingface.co/PaddlePaddle/PP-OCRv6_small_rec_onnx", entry["sourceUrl"]!.GetValue<string>());
        Assert.Equal("Apache-2.0", entry["license"]!.GetValue<string>());
        Assert.Equal(SmallDet, list["active"]!["det"]!.GetValue<string>());
        Assert.Equal(SmallRec, list["active"]!["rec"]!.GetValue<string>());
    }

    [Fact]
    public async Task Download_WritesMarkerSynchronously_BeforeBackgroundRuns()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeDownloader(async (spec, dir, ct, onProgress) =>
        {
            await gate.Task;
            await WriteModelFilesAsync(dir);
        });
        var manager = new OnnxModelManager(_dir, fake);

        manager.Download(SmallRec);
        Assert.True(File.Exists(Marker(SmallRec)));
        Assert.False(manager.IsInstalled(SmallRec));

        gate.SetResult();
        await WaitUntilAsync(() => manager.IsInstalled(SmallRec));
    }

    // -- (b) failed download + retry ------------------------------------------

    [Fact]
    public async Task Download_Failure_KeepsMarkerAndError_RetryCleansLeftovers()
    {
        int attempts = 0;
        var fake = new FakeDownloader((spec, dir, ct, onProgress) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "garbage.bin"), "junk");
                return Task.FromException(new IOException("network down"));
            }
            return WriteModelFilesAsync(dir);
        });
        var manager = new OnnxModelManager(_dir, fake);

        manager.Download(SmallRec);
        await WaitUntilAsync(() =>
        {
            JsonObject entry = Entry(manager.List(), SmallRec);
            return entry["downloadError"]?.GetValue<string>() == "network down"
                && !entry["downloading"]!.GetValue<bool>();
        });

        Assert.True(File.Exists(Marker(SmallRec)));
        Assert.False(manager.IsInstalled(SmallRec));

        manager.Download(SmallRec);
        await WaitUntilAsync(() => manager.IsInstalled(SmallRec));

        Assert.Equal(2, attempts);
        Assert.False(File.Exists(Path.Combine(ModelDir(SmallRec), "garbage.bin")));
        Assert.False(File.Exists(Marker(SmallRec)));
        Assert.Null(Entry(manager.List(), SmallRec)["downloadError"]?.GetValue<string>());
    }

    // -- (c) byte progress while downloading -----------------------------------

    [Fact]
    public async Task Download_ReportsProgress_WhileRunning()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeDownloader(async (spec, dir, ct, onProgress) =>
        {
            Directory.CreateDirectory(dir);
            onProgress?.Invoke(1024, 0);
            onProgress?.Invoke(4096, 0);
            await gate.Task;
            await WriteModelFilesAsync(dir);
        });
        var manager = new OnnxModelManager(_dir, fake);

        manager.Download(MediumRec);
        await WaitUntilAsync(() =>
        {
            JsonObject entry = Entry(manager.List(), MediumRec);
            return entry["downloading"]!.GetValue<bool>() && entry["progress"] is not null;
        });

        JsonObject progress = Entry(manager.List(), MediumRec)["progress"]!.AsObject();
        Assert.Equal(4096, progress["receivedBytes"]!.GetValue<long>());
        Assert.True(progress["totalBytes"]!.GetValue<long>() > 0);
        Assert.True(progress.ContainsKey("bytesPerSec"));

        gate.SetResult();
        await WaitUntilAsync(() => manager.IsInstalled(MediumRec));
    }

    // -- (d) delete rules --------------------------------------------------------

    [Fact]
    public void Delete_ActivePairModel_ThrowsInUse()
    {
        var manager = new OnnxModelManager(_dir, FailingDownloader());

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => manager.Delete(SmallDet));
        Assert.Contains($"model in use: '{SmallDet}'", ex.Message);
    }

    [Fact]
    public async Task Delete_DownloadingModel_Throws()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeDownloader(async (spec, dir, ct, onProgress) =>
        {
            await gate.Task;
            await WriteModelFilesAsync(dir);
        });
        var manager = new OnnxModelManager(_dir, fake);

        manager.Download(MediumRec);
        await WaitUntilAsync(() => Entry(manager.List(), MediumRec)["downloading"]!.GetValue<bool>());

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => manager.Delete(MediumRec));
        Assert.Contains($"model '{MediumRec}' is being downloaded", ex.Message);

        gate.SetResult();
        await WaitUntilAsync(() => manager.IsInstalled(MediumRec));
    }

    [Fact]
    public async Task Delete_OtherModel_RemovesFiles_Idempotent()
    {
        var fake = new FakeDownloader((spec, dir, ct, onProgress) => WriteModelFilesAsync(dir));
        var manager = new OnnxModelManager(_dir, fake);

        manager.Download(MediumRec);
        await WaitUntilAsync(() => manager.IsInstalled(MediumRec));

        manager.Delete(MediumRec);
        Assert.False(Directory.Exists(ModelDir(MediumRec)));
        Assert.False(File.Exists(Marker(MediumRec)));

        manager.Delete(MediumRec);
        Assert.False(manager.IsInstalled(MediumRec));
    }

    // -- (e) SetPair ---------------------------------------------------------------

    [Fact]
    public void SetPair_UpdatesActive_WithoutInstall_RejectsWrongKindAndUnknown()
    {
        var manager = new OnnxModelManager(_dir, FailingDownloader());

        manager.SetPair(SmallDet, KoreanRec);
        JsonObject active = manager.List()["active"]!.AsObject();
        Assert.Equal(SmallDet, active["det"]!.GetValue<string>());
        Assert.Equal(KoreanRec, active["rec"]!.GetValue<string>());

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
            () => manager.SetPair(KoreanRec, SmallRec));
        Assert.Contains($"model '{KoreanRec}' is a rec model, expected a det model", ex.Message);

        InvalidOperationException unknown = Assert.Throws<InvalidOperationException>(
            () => manager.SetPair("nope_det", SmallRec));
        Assert.Contains("unknown model: nope_det", unknown.Message);
    }

    // -- (f) Recommend ---------------------------------------------------------------

    [Fact]
    public void Recommend_Src_ReturnsPair_MissingOrInvalidSrc_Throws()
    {
        var manager = new OnnxModelManager(_dir, FailingDownloader());

        JsonObject pair = manager.Recommend(JsonNode.Parse("{\"src\":\"ja\"}"));
        Assert.Equal(SmallDet, pair["det"]!.GetValue<string>());
        Assert.Equal(SmallRec, pair["rec"]!.GetValue<string>());

        Assert.Throws<InvalidOperationException>(() => manager.Recommend(null));
        Assert.Throws<InvalidOperationException>(() => manager.Recommend(JsonNode.Parse("{}")));
        Assert.Throws<InvalidOperationException>(() => manager.Recommend(JsonNode.Parse("{\"src\":42}")));
        Assert.Throws<InvalidOperationException>(() => manager.Recommend(JsonNode.Parse("{\"src\":\"  \"}")));
    }

    // -- catalog boundary + concurrency -----------------------------------------------

    [Fact]
    public void Download_UnknownModel_Throws()
    {
        var manager = new OnnxModelManager(_dir, FailingDownloader());

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => manager.Download("nope_rec"));
        Assert.Contains("unknown model: nope_rec", ex.Message);
    }

    [Fact]
    public async Task ConcurrentDownloads_TwoDifferentModels_BothRun()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeDownloader(async (spec, dir, ct, onProgress) =>
        {
            await gate.Task;
            await WriteModelFilesAsync(dir);
        });
        var manager = new OnnxModelManager(_dir, fake);

        manager.Download(MediumRec);
        manager.Download(SmallDet);
        await WaitUntilAsync(() =>
            Entry(manager.List(), MediumRec)["downloading"]!.GetValue<bool>() &&
            Entry(manager.List(), SmallDet)["downloading"]!.GetValue<bool>());
        Assert.Equal(2, fake.Calls);

        gate.SetResult();
        await WaitUntilAsync(() => manager.IsInstalled(MediumRec) && manager.IsInstalled(SmallDet));
    }

    [Fact]
    public async Task Download_SameModelTwice_OnlyOneRuns()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeDownloader(async (spec, dir, ct, onProgress) =>
        {
            await gate.Task;
            await WriteModelFilesAsync(dir);
        });
        var manager = new OnnxModelManager(_dir, fake);

        manager.Download(MediumRec);
        await WaitUntilAsync(() => Entry(manager.List(), MediumRec)["downloading"]!.GetValue<bool>());
        manager.Download(MediumRec);
        await Task.Delay(100);
        Assert.Equal(1, fake.Calls);

        gate.SetResult();
        await WaitUntilAsync(() => manager.IsInstalled(MediumRec));
    }

    // -- helpers ---------------------------------------------------------------------------

    private string Marker(string name) => Path.Combine(_dir, name + ".partial");

    private string ModelDir(string name) => Path.Combine(_dir, name);

    private static async Task WriteModelFilesAsync(string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        await File.WriteAllTextAsync(Path.Combine(targetDir, "inference.onnx"), "onnx");
        await File.WriteAllTextAsync(Path.Combine(targetDir, "inference.yml"), "yaml");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < timeoutMs)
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

    /// Downloader that fails any call — tests must never reach the network.
    /// Downloader fail mọi lượt gọi — test không được đụng network.
    private static IOnnxModelDownloader FailingDownloader() =>
        new FakeDownloader((spec, dir, ct, onProgress) =>
            throw new InvalidOperationException("network must not be used in tests"));

    private sealed class FakeDownloader : IOnnxModelDownloader
    {
        private readonly Func<OnnxModelSpec, string, CancellationToken, Action<long, long>?, Task> _behavior;

        public int Calls;

        public FakeDownloader(Func<OnnxModelSpec, string, CancellationToken, Action<long, long>?, Task> behavior) =>
            _behavior = behavior;

        public Task DownloadAsync(OnnxModelSpec spec, string targetDir, CancellationToken ct, Action<long, long>? onProgress = null)
        {
            Interlocked.Increment(ref Calls);
            return _behavior(spec, targetDir, ct, onProgress);
        }
    }
}
