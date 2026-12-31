using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ReTran.Core.Ocr.Onnx;
using Brushes = System.Drawing.Brushes;
using Color = System.Drawing.Color;
using Font = System.Drawing.Font;
using Graphics = System.Drawing.Graphics;
using Rectangle = System.Drawing.Rectangle;

namespace RetranCore.Tests;

/// <summary>
/// Tests for the ONNX OCR engine facade. Structural tests need no model — a missing model
/// must fail closed with the sidecar's <c>model init failed: </c> message prefix. The
/// real-model test is gated behind <c>RETRAN_ONNX_TEST_MODELS</c> (a directory holding
/// <c>&lt;name&gt;/inference.onnx|inference.yml</c> per model); when the env var or the
/// artifacts are missing the test returns early (skip with a note), it never fails.
/// Kiểm tra facade ONNX OCR engine. Test structural không cần model — model thiếu phải fail
/// closed với prefix message <c>model init failed: </c> của sidecar. Test model thật gate sau
/// <c>RETRAN_ONNX_TEST_MODELS</c> (thư mục chứa <c>&lt;name&gt;/inference.onnx|inference.yml</c>
/// cho mỗi model); khi thiếu env var hoặc artifact thì test return sớm (skip có ghi chú),
/// không bao giờ fail.
/// </summary>
public class OnnxOcrEngineTests
{
    private const string DetName = "PP-OCRv6_small_det";
    private const string RecName = "PP-OCRv6_small_rec";

    // A directory that does not exist — the engine must fail closed on first Spot, not at
    // construction (sessions load lazily).
    // Một thư mục không tồn tại — engine phải fail closed ở Spot đầu tiên, không phải lúc
    // khởi tạo (session load lười).
    private static string MissingDir =>
        Path.Combine(Path.GetTempPath(), "retran-onnx-engine-missing", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Spot_MissingModels_ThrowsModelInitFailed()
    {
        using var engine = new OnnxOcrEngine(MissingDir, "missing-det", "missing-rec");
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
            () => engine.Spot(new byte[2 * 2 * 4], 2, 2));
        Assert.StartsWith("model init failed: ", ex.Message);
    }

    [Fact]
    public void SetModels_UpdatesNames_AndDropsSessionsForLazyRebuild()
    {
        using var engine = new OnnxOcrEngine(MissingDir, "missing-det", "missing-rec");
        engine.SetModels("other-det", "other-rec");
        Assert.Equal("other-det", engine.DetModel);
        Assert.Equal("other-rec", engine.RecModel);

        // Sessions were dropped and rebuild is lazy: Spot on the new (still missing) models
        // must throw the same contract prefix again.
        // Session đã bị drop và rebuild là lười: Spot với model mới (vẫn thiếu) phải ném lại
        // cùng prefix contract.
        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
            () => engine.Spot(new byte[2 * 2 * 4], 2, 2));
        Assert.StartsWith("model init failed: ", ex.Message);
    }

    [Fact]
    public void Spot_RealModels_DetectsSyntheticText()
    {
        string? modelsRoot = Environment.GetEnvironmentVariable("RETRAN_ONNX_TEST_MODELS");
        if (string.IsNullOrWhiteSpace(modelsRoot))
        {
            return; // skip: RETRAN_ONNX_TEST_MODELS not set — real-model run is opt-in.
            // skip: chưa set RETRAN_ONNX_TEST_MODELS — chạy model thật là opt-in.
        }

        string detOnnx = Path.Combine(modelsRoot, DetName, "inference.onnx");
        string detYml = Path.Combine(modelsRoot, DetName, "inference.yml");
        string recOnnx = Path.Combine(modelsRoot, RecName, "inference.onnx");
        string recYml = Path.Combine(modelsRoot, RecName, "inference.yml");
        if (!File.Exists(detOnnx) || !File.Exists(detYml) || !File.Exists(recOnnx) || !File.Exists(recYml))
        {
            return; // skip: <name>/inference.onnx|inference.yml layout missing under the env var.
            // skip: thiếu layout <name>/inference.onnx|inference.yml dưới env var.
        }

        const int width = 640;
        const int height = 120;
        using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Black);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using Font font = new("Arial", 64f, FontStyle.Bold);
            g.DrawString("HELLO", font, Brushes.White, 20f, 10f);
        }

        byte[] bgra = new byte[width * height * 4];
        BitmapData data = bmp.LockBits(
            new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            Marshal.Copy(data.Scan0, bgra, 0, bgra.Length);
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        using var engine = new OnnxOcrEngine(modelsRoot, DetName, RecName);
        IReadOnlyList<OcrSpot> spots = engine.Spot(bgra, width, height);

        Assert.NotEmpty(spots);
        foreach (OcrSpot spot in spots)
        {
            Assert.Equal(4, spot.Box.Length);
            foreach (float[] point in spot.Box)
            {
                Assert.Equal(2, point.Length);
                Assert.InRange(point[0], 0f, width);
                Assert.InRange(point[1], 0f, height);
            }

            Assert.InRange(spot.Score, 0f, 1f);
        }

        Assert.Contains(spots, spot => !string.IsNullOrEmpty(spot.Text));
    }
}
