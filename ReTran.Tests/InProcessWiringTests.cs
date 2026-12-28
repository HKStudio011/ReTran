using System.Text.Json.Nodes;
using ReTran.Core;
using ReTran.Core.Config;
using ReTran.Core.JsonRpc;
using ReTran.Core.Ocr.Onnx;
using ReTran.Core.OcrClient;
using ReTran.Core.Serve;
using ReTran.Core.Translate;
using Xunit;

namespace RetranCore.Tests;

/// <summary>
/// Task 8 wiring tests: <see cref="Program.BuildOcrRpc"/> picks the OCR peer from the
/// <c>ocrEngine</c> flag — the in-process ONNX adapter for "onnx", the unchanged Python
/// sidecar spawn otherwise.
/// Test wiring Task 8: <see cref="Program.BuildOcrRpc"/> chọn peer OCR theo cờ <c>ocrEngine</c> —
/// adapter ONNX trong tiến trình cho "onnx", ngược lại giữ nguyên đường spawn sidecar Python.
/// </summary>
public class InProcessWiringTests
{
    private static string TempDir(string stem) =>
        Path.Combine(Path.GetTempPath(), $"retran-wiring-{stem}-{Guid.NewGuid():N}");

    [Fact]
    public void BuildOcrRpc_OnnxEngine_ReturnsInProcessRpc_AnsweringModelsList()
    {
        string modelsDir = TempDir("onnx");
        var config = new CoreConfig(PythonExe: @"Z:\does\not\exist\python.exe",
            OcrEngine: "onnx", OnnxModelsDir: modelsDir);

        var rpc = Assert.IsType<InProcessOcrRpc>(
            Program.BuildOcrRpc(config, ocrShmName: OcrTestSupport.UniqueOcrShmName("onnx")));
        using (rpc)
        {
            JsonNode? list = rpc.CallAsync("ocr.models.list", null, CancellationToken.None)
                .GetAwaiter().GetResult();
            Assert.NotNull(list?["catalog"]);
            Assert.IsType<JsonArray>(list!["catalog"]);
        }
        if (Directory.Exists(modelsDir)) Directory.Delete(modelsDir, recursive: true);
    }

    [Fact]
    public void BuildOcrRpc_SidecarEngine_MissingPython_ReturnsNull()
    {
        // An empty repo root makes the venv fallback miss deterministically — the test never
        // depends on a machine venv and never spawns a process.
        // Gốc repo rỗng khiến fallback venv trượt một cách tất định — test không phụ thuộc venv
        // trên máy và không bao giờ spawn process.
        string emptyRoot = TempDir("root");
        Directory.CreateDirectory(emptyRoot);
        try
        {
            var config = new CoreConfig(PythonExe: @"Z:\does\not\exist\python.exe", OcrEngine: "sidecar");
            Assert.Null(Program.BuildOcrRpc(config, repoRoot: emptyRoot));
        }
        finally
        {
            Directory.Delete(emptyRoot, recursive: true);
        }
    }

    [Fact]
    public void BuildOcrRpc_OnnxEngine_NeverResolvesPython_WhileSidecarWouldBeNull()
    {
        string emptyRoot = TempDir("root");
        string modelsDir = TempDir("onnx");
        Directory.CreateDirectory(emptyRoot);
        try
        {
            var config = new CoreConfig(PythonExe: @"Z:\does\not\exist\python.exe",
                OcrEngine: "onnx", OnnxModelsDir: modelsDir);
            using var onnx = Assert.IsType<InProcessOcrRpc>(Program.BuildOcrRpc(config, repoRoot: emptyRoot));
            // Same config with the sidecar flag → null (python missing); the onnx peer above
            // proves the onnx branch never reaches the python resolution at all.
            // Cùng config với cờ sidecar → null (thiếu python); peer onnx ở trên chứng minh
            // nhánh onnx không hề chạm tới việc phân giải python.
            ISidecarRpc? sidecar = Program.BuildOcrRpc(config with { OcrEngine = "sidecar" }, repoRoot: emptyRoot);
            Assert.Null(sidecar);
            Assert.NotNull(onnx);
        }
        finally
        {
            Directory.Delete(emptyRoot, recursive: true);
            if (Directory.Exists(modelsDir)) Directory.Delete(modelsDir, recursive: true);
        }
    }

    [Fact]
    public async Task WarmupStart_WithUninstalledOnnxPair_ThrowsStructuredOcrModelMissing()
    {
        // Review Focus 5 substitution: core.start needs a capture-source harness; the identical
        // installed-check gate (EnsureOcrPairInstalledAsync) is reachable through the public
        // WarmupStartAsync with no mocks beyond the host itself — and with the REAL
        // InProcessOcrRpc, proving the adapter's catalog shape satisfies the installed check.
        // Thay thế Review Focus 5: core.start cần harness capture source; cùng cổng kiểm tra cài
        // đặt (EnsureOcrPairInstalledAsync) đi qua WarmupStartAsync công khai, không cần mock nào
        // ngoài chính host — và với InProcessOcrRpc THẬT, chứng minh shape catalog của adapter
        // thỏa check installed.
        string modelsDir = TempDir("onnx");
        var config = new CoreConfig(OcrEngine: "onnx", OnnxModelsDir: modelsDir);
        using var rpc = Assert.IsType<InProcessOcrRpc>(Program.BuildOcrRpc(config));
        await using var host = new PipelineHost(rpc, new TranslatorRegistry(), new JsonRpcServer(), TextWriter.Null);

        // The pair comes from the manager's own active pair — no hardcoded catalog names.
        // Cặp model lấy từ cặp đang hoạt động của manager — không hardcode tên catalog.
        JsonNode? list = rpc.CallAsync("ocr.models.list", null, CancellationToken.None).GetAwaiter().GetResult();
        JsonNode? active = list?["active"];
        string det = active!["det"]!.GetValue<string>();
        string rec = active!["rec"]!.GetValue<string>();

        var ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => host.WarmupStartAsync(new JsonObject { ["det"] = det, ["rec"] = rec }, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.Contains("ocr-model-missing", ex.Message, StringComparison.Ordinal);
        if (Directory.Exists(modelsDir)) Directory.Delete(modelsDir, recursive: true);
    }
}
