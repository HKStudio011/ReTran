using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using ReTran.Core.Cli;

namespace ReTran.Core.Ocr.Onnx;

/// <summary>
/// One recognized text line: the detection quad in original-frame pixels and its decoded text.
/// Một dòng text đã nhận diện: quad phát hiện theo pixel frame gốc và text đã decode.
/// </summary>
/// <param name="Box">
/// Four [x, y] points (topLeft, topRight, bottomRight, bottomLeft) in original-frame pixels.
/// Bốn điểm [x, y] (trên-trái, trên-phải, dưới-phải, dưới-trái) theo pixel frame gốc.
/// </param>
/// <param name="Text">
/// Decoded text; empty when every CTC step collapsed to blank. Text đã decode; rỗng khi mọi
/// bước CTC gộp về blank.
/// </param>
/// <param name="Score">
/// Mean softmax probability of the retained CTC steps, in [0, 1]. Prob softmax trung bình của
/// các bước CTC được giữ, trong [0, 1].
/// </param>
public sealed record OcrSpot(float[][] Box, string Text, float Score);

/// <summary>
/// In-process ONNX OCR engine contract consumed by the OCR RPC layer: one det/rec model pair,
/// lazily loaded sessions, batched recognition. The interface exists so the RPC layer can be
/// tested against a fake engine. Hợp đồng engine ONNX in-process cho lớp RPC OCR: một cặp
/// model det/rec, session load lười, nhận diện theo batch. Giao diện tách ra để lớp RPC test
/// được với engine giả.
/// </summary>
public interface IOnnxOcrEngine : IDisposable
{
    /// <summary>
    /// Catalog name of the currently active det model. Tên catalog của model det đang hoạt động.
    /// </summary>
    string DetModel { get; }

    /// <summary>
    /// Catalog name of the currently active rec model. Tên catalog của model rec đang hoạt động.
    /// </summary>
    string RecModel { get; }

    /// <summary>
    /// Switches to another det/rec model pair: the loaded sessions are dropped and the next
    /// <see cref="Spot"/> rebuilds them lazily. Đổi sang cặp model det/rec khác: session đã
    /// load bị drop và lần gọi <see cref="Spot"/> kế tiếp rebuild lười.
    /// </summary>
    /// <param name="detName">New det model name. Tên model det mới.</param>
    /// <param name="recName">New rec model name. Tên model rec mới.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="detName"/> or <paramref name="recName"/> is null.
    /// <paramref name="detName"/> hoặc <paramref name="recName"/> null.
    /// </exception>
    void SetModels(string detName, string recName);

    /// <summary>
    /// Runs det + rec over one BGRA frame and returns the recognized lines in det order
    /// (top-to-bottom, then left-to-right). Chạy det + rec trên một frame BGRA và trả các
    /// dòng đã nhận diện theo thứ tự det (trên xuống, rồi trái sang phải).
    /// </summary>
    /// <param name="bgra">
    /// BGRA pixel buffer holding at least <c>width * height * 4</c> bytes. Buffer pixel BGRA
    /// chứa tối thiểu <c>width * height * 4</c> byte.
    /// </param>
    /// <param name="width">Frame width in pixels (≥ 1). Chiều rộng frame theo pixel (≥ 1).</param>
    /// <param name="height">Frame height in pixels (≥ 1). Chiều cao frame theo pixel (≥ 1).</param>
    /// <returns>
    /// One <see cref="OcrSpot"/> per detected text line; empty when nothing is found.
    /// Mỗi <see cref="OcrSpot"/> cho một dòng text phát hiện được; rỗng khi không thấy gì.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="width"/> or <paramref name="height"/> is less than 1.
    /// <paramref name="width"/> hoặc <paramref name="height"/> nhỏ hơn 1.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="bgra"/> is too small for <c>width * height * 4</c> bytes.
    /// <paramref name="bgra"/> không đủ lớn cho <c>width * height * 4</c> byte.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// A model file is missing or unreadable; the message starts with <c>model init failed: </c>
    /// (the sidecar contract). File model thiếu hoặc không đọc được; message bắt đầu bằng
    /// <c>model init failed: </c> (contract của sidecar).
    /// </exception>
    IReadOnlyList<OcrSpot> Spot(ReadOnlySpan<byte> bgra, int width, int height);
}

/// <summary>
/// ONNX OCR engine facade: one det session (resize → normalize → DB postprocess) plus one rec
/// session (perspective crop → CTC decode), wired from the pure Task 3/4/5 pieces. Sessions
/// load lazily on the first <see cref="Spot"/> after construction or <see cref="SetModels"/>;
/// with <c>useGpu</c> the DirectML EP is tried first and a failed load falls back to CPU.
/// Facade engine ONNX: một session det (resize → normalize → DB postprocess) cộng một session
/// rec (crop phối cảnh → CTC decode), nối từ các mảnh thuần Task 3/4/5. Session load lười ở
/// lần gọi <see cref="Spot"/> đầu tiên sau khi khởi tạo hoặc <see cref="SetModels"/>; với
/// <c>useGpu</c>, DirectML EP được thử trước và load thất bại sẽ fallback CPU.
/// </summary>
/// <remarks>
/// Not thread-safe: call <see cref="Spot"/> sequentially from the pipeline thread.
/// Không thread-safe: gọi <see cref="Spot"/> tuần tự từ pipeline thread.
/// </remarks>
public sealed class OnnxOcrEngine : IOnnxOcrEngine
{
    // Rec crops stacked into one session.Run call — the rec model's batch axis is dynamic.
    // Các crop rec stack vào một lần session.Run — trục batch của model rec là dynamic.
    private const int RecBatchSize = 8;

    // Sanity ceiling for a rec crop's aspect-preserving width: far above any real text line
    // (a full-width 1080p subtitle at rec height 48 is ~2600). shortcut: degenerate-quad
    // guard only — a line wider than ~85:1 aspect is still squeezed into this bound.
    // Trần an toàn cho chiều rộng crop rec giữ aspect: vượt xa mọi dòng chữ thật (subtitle
    // chiếm trọn 1080p ở rec cao 48 là ~2600). shortcut: chỉ chống quad suy biến — dòng
    // rộng hơn aspect ~85:1 vẫn bị nén về trần này.
    private const int RecMaxCropWidth = 4096;

    // Det input tensor name pinned by the model export contract (spike-verified).
    // Tên tensor input det theo contract export model (spike đã xác minh).
    private const string DetInputName = "x";

    // Fallback logger for the DirectML→CPU warning: the engine is constructed outside DI, so
    // it reuses the repo's minimal stderr ILogger (stdout stays reserved for JSON-RPC).
    // Logger fallback cho cảnh báo DirectML→CPU: engine được tạo ngoài DI nên tái dùng
    // ILogger stderr tối thiểu của repo (stdout dành riêng cho JSON-RPC).
    private static readonly ILogger Logger = new ConsoleErrorLogger();

    private readonly string _modelsDir;
    private readonly bool _useGpu;
    private string _detName;
    private string _recName;
    private InferenceSession? _detSession;
    private InferenceSession? _recSession;
    private InferenceConfig? _detCfg;
    private InferenceConfig? _recCfg;

    // Reused scratch buffers — a 736-max-side det input is ~11 MB of floats; reallocating it
    // per frame at 3 fps would churn the LOH during gaming (repo performance budget).
    // Buffer scratch tái sử dụng — input det cạnh 736 tốn ~11 MB float; cấp phát lại mỗi
    // frame ở 3 fps sẽ churn LOH khi đang gaming (ngân sách perf của repo).
    private float[] _detPixels = [];
    private float[] _decodeScratch = [];

    /// <summary>
    /// Creates the engine for one det/rec model pair under <paramref name="modelsDir"/>; no
    /// session is loaded until the first <see cref="Spot"/>. Tạo engine cho một cặp model
    /// det/rec trong <paramref name="modelsDir"/>; chưa load session nào cho tới lần gọi
    /// <see cref="Spot"/> đầu tiên.
    /// </summary>
    /// <param name="modelsDir">
    /// Root model directory; each model lives at <c>&lt;modelsDir&gt;/&lt;name&gt;/inference.onnx</c>
    /// plus <c>inference.yml</c>. Thư mục model gốc; mỗi model nằm tại
    /// <c>&lt;modelsDir&gt;/&lt;name&gt;/inference.onnx</c> cộng <c>inference.yml</c>.
    /// </param>
    /// <param name="detName">Det model catalog name. Tên catalog model det.</param>
    /// <param name="recName">Rec model catalog name. Tên catalog model rec.</param>
    /// <param name="useGpu">
    /// Try the DirectML EP first (falling back to CPU on failure); false forces CPU.
    /// Thử DirectML EP trước (fallback CPU khi thất bại); false ép CPU.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="modelsDir"/>, <paramref name="detName"/> or <paramref name="recName"/>
    /// is null. <paramref name="modelsDir"/>, <paramref name="detName"/> hoặc
    /// <paramref name="recName"/> null.
    /// </exception>
    public OnnxOcrEngine(string modelsDir, string detName, string recName, bool useGpu = true)
    {
        ArgumentNullException.ThrowIfNull(modelsDir);
        ArgumentNullException.ThrowIfNull(detName);
        ArgumentNullException.ThrowIfNull(recName);
        _modelsDir = modelsDir;
        _detName = detName;
        _recName = recName;
        _useGpu = useGpu;
    }

    /// <inheritdoc />
    public string DetModel => _detName;

    /// <inheritdoc />
    public string RecModel => _recName;

    /// <inheritdoc />
    public void SetModels(string detName, string recName)
    {
        ArgumentNullException.ThrowIfNull(detName);
        ArgumentNullException.ThrowIfNull(recName);
        DisposeSessions();
        _detName = detName;
        _recName = recName;
    }

    /// <inheritdoc />
    public IReadOnlyList<OcrSpot> Spot(ReadOnlySpan<byte> bgra, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if ((long)width * height * 4 > bgra.Length)
        {
            throw new ArgumentException(
                $"bgra holds {bgra.Length} bytes, expected at least {width} * {height} * 4.",
                nameof(bgra));
        }

        EnsureLoaded();
        InferenceSession detSession = _detSession!;
        InferenceConfig detCfg = _detCfg!;

        // ---- det: resize to 32-multiple ≤ DetMaxSide, BGRA→BGR CHW normalize ----
        // ---- det: resize về bội số 32 ≤ DetMaxSide, BGRA→BGR CHW normalize ----
        (float[] pixels, int detW, int detH) = PrepareDetInput(bgra, width, height, detCfg);
        var detTensor = new DenseTensor<float>(pixels, new[] { 1, 3, detH, detW });
        using var detResults = detSession.Run([NamedOnnxValue.CreateFromTensor(DetInputName, detTensor)]);
        Tensor<float> detOut = (Tensor<float>)detResults.First().Value;
        int probH = detOut.Dimensions[^2];
        int probW = detOut.Dimensions[^1];
        List<float[][]> boxes =
            OcrDetPostprocess.FindBoxes(detOut.ToArray(), probW, probH, width, height, detCfg);
        if (boxes.Count == 0)
        {
            return [];
        }

        // ---- rec: perspective-crop each box, batch ≤ 8 per Run, CTC decode ----
        // ---- rec: crop phối cảnh từng box, batch ≤ 8 mỗi Run, CTC decode ----
        InferenceSession recSession = _recSession!;
        InferenceConfig recCfg = _recCfg!;
        string recInputName = recSession.InputMetadata.Keys.First();
        int recH = recCfg.RecImgHeight;
        var spots = new List<OcrSpot>(boxes.Count);

        foreach (IList<float[][]> chunk in boxes.Chunk(RecBatchSize))
        {
            var crops = new List<(byte[] Img, int Width)>(chunk.Count);
            foreach (float[][] box in chunk)
            {
                // Flatten the [TL, TR, BR, BL] quad without reordering — CropWarp's contract.
                // Dẹt quad [TL, TR, BR, BL] không sắp xếp lại — contract của CropWarp.
                float[] quadFlat =
                [
                    box[0][0], box[0][1], box[1][0], box[1][1],
                    box[2][0], box[2][1], box[3][0], box[3][1],
                ];
                // Cap far above any real line so the crop keeps its aspect: the Paddle
                // reference (resize_norm_img) widens the rec batch tensor to the batch's
                // widest crop instead of squeezing wide lines — squeezing destroyed small
                // text (bench verify 2026-12-29). RecMaxCropWidth only guards degenerate
                // quads; it is not a Paddle-parity limit.
                // Cap vượt xa mọi dòng thật để crop giữ aspect: reference Paddle
                // (resize_norm_img) mở rộng tensor batch rec theo crop rộng nhất của batch
                // thay vì nén dòng rộng — nén làm hỏng chữ nhỏ (bench verify 2026-12-29).
                // RecMaxCropWidth chỉ chống quad suy biến, không phải giới hạn parity Paddle.
                byte[] crop = OcrRecDecode.CropWarp(
                    bgra, width, height, quadFlat, recH, out int cropW, maxOutW: RecMaxCropWidth);
                crops.Add((crop, cropW));
            }

            // Batch width = the widest crop, floored at the nominal rec width — Paddle's
            // reference starts its dynamic max_wh_ratio at the nominal 320/48 ratio, so
            // narrow-only batches must still pad to 320 to match it numerically.
            // Chiều rộng batch = crop rộng nhất, giữ sàn ở chiều rộng rec danh nghĩa —
            // reference Paddle khởi động max_wh_ratio động từ ratio danh nghĩa 320/48 nên
            // batch toàn dòng ngắn vẫn phải pad tới 320 để khớp về mặt số học.
            int maxW = OcrRecDecode.MaxRecWidth;
            foreach ((byte[] _, int w) in crops)
            {
                maxW = Math.Max(maxW, w);
            }

            // Batch tensor [B, 3, recH, maxW]; the width tail beyond each crop stays 0 —
            // zero padding in normalized space, which CTC reads as blank-ish steps.
            // Tensor batch [B, 3, recH, maxW]; phần đuôi rộng quá mỗi crop giữ 0 — zero
            // padding trong không gian đã normalize, CTC đọc thành các bước dạng blank.
            int plane = recH * maxW;
            float[] batch = new float[crops.Count * 3 * plane];
            float[] mean = recCfg.Mean;
            float[] std = recCfg.Std;
            for (int i = 0; i < crops.Count; i++)
            {
                (byte[] img, int cropW) = crops[i];
                int sampleBase = i * 3 * plane;
                for (int c = 0; c < 3; c++)
                {
                    float m = mean[c];
                    float s = std[c];
                    int chanBase = sampleBase + c * plane;
                    for (int y = 0; y < recH; y++)
                    {
                        int srcRow = y * cropW * 3 + c;
                        int dstRow = chanBase + y * maxW;
                        for (int x = 0; x < cropW; x++)
                        {
                            batch[dstRow + x] = (img[srcRow + x * 3] / 255f - m) / s;
                        }
                    }
                }
            }

            var recTensor = new DenseTensor<float>(batch, new[] { crops.Count, 3, recH, maxW });
            using var recResults = recSession.Run(
                [NamedOnnxValue.CreateFromTensor(recInputName, recTensor)]);
            Tensor<float> recOut = (Tensor<float>)recResults.First().Value;
            int seqLen = recOut.Dimensions[1];
            int numClasses = recOut.Dimensions[2];
            float[] logits = recOut.ToArray();
            int slice = seqLen * numClasses;
            if (_decodeScratch.Length < slice)
            {
                _decodeScratch = new float[slice];
            }

            for (int i = 0; i < crops.Count; i++)
            {
                Array.Copy(logits, i * slice, _decodeScratch, 0, slice);
                (string text, float score) =
                    OcrRecDecode.CtcDecode(_decodeScratch, seqLen, numClasses, recCfg.Charset);
                spots.Add(new OcrSpot(chunk[i], text, score));
            }
        }

        return spots;
    }

    /// <inheritdoc />
    public void Dispose() => DisposeSessions();

    private void DisposeSessions()
    {
        _detSession?.Dispose();
        _detSession = null;
        _recSession?.Dispose();
        _recSession = null;
    }

    // Loads both models' configs and sessions on first use; any failure (missing file, bad
    // yml, broken model) surfaces with the sidecar's "model init failed: " prefix. A partial
    // load disposes what it created so the next Spot retries cleanly.
    // Load config và session của cả hai model ở lần dùng đầu; mọi lỗi (thiếu file, yml hỏng,
    // model hỏng) surface với prefix "model init failed: " của sidecar. Load dở dang sẽ dispose
    // phần đã tạo để lần Spot kế tiếp retry sạch.
    private void EnsureLoaded()
    {
        if (_detSession is not null && _recSession is not null)
        {
            return;
        }

        InferenceSession? detSession = null;
        InferenceSession? recSession = null;
        try
        {
            string detDir = Path.Combine(_modelsDir, _detName);
            string recDir = Path.Combine(_modelsDir, _recName);
            _detCfg = InferenceConfig.Load(detDir);
            _recCfg = InferenceConfig.Load(recDir);
            detSession = CreateSession(RequireOnnx(detDir, _detName));
            recSession = CreateSession(RequireOnnx(recDir, _recName));
        }
        catch (Exception ex)
        {
            detSession?.Dispose();
            recSession?.Dispose();
            throw new InvalidOperationException($"model init failed: {ex.Message}", ex);
        }

        _detSession = detSession;
        _recSession = recSession;
    }

    private static string RequireOnnx(string modelDir, string name)
    {
        string path = Path.Combine(modelDir, "inference.onnx");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"inference.onnx not found for model '{name}' in '{modelDir}'.");
        }

        return path;
    }

    private InferenceSession CreateSession(string modelPath)
    {
        if (_useGpu)
        {
            try
            {
                using var options = new SessionOptions();
                options.AppendExecutionProvider_DML(0);
                return new InferenceSession(modelPath, options);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(
                    ex, "OnnxOcrEngine: DirectML EP failed for {Model}, falling back to CPU.", modelPath);
            }
        }

        return new InferenceSession(modelPath);
    }

    // Bilinear resize to the largest 32-multiple box with longest side ≤ DetMaxSide
    // (scale capped at 1 — small frames are never upscaled; 1:1 frames stay identity),
    // then BGRA→BGR planar normalize (px/255 − mean)/std into a reused buffer.
    // Bilinear thay nearest-neighbor (runtime verify 2026-12-29): nearest làm chữ nhỏ
    // 16–20px mất nét so với tham chiếu Paddle (INTER_LINEAR) — 3/6 exact vs 5/6.
    // Resize bilinear về hộp bội số 32 lớn nhất với cạnh dài ≤ DetMaxSide (scale chặn
    // ở 1 — frame nhỏ không bao giờ được up; frame 1:1 giữ nguyên), rồi normalize
    // BGRA→BGR planar (px/255 − mean)/std vào buffer tái sử dụng.
    private (float[] Pixels, int W, int H) PrepareDetInput(
        ReadOnlySpan<byte> bgra, int width, int height, InferenceConfig cfg)
    {
        float scale = Math.Min(1f, cfg.DetMaxSide / Math.Max(width, height));
        int detW = Math.Max(32, (int)Math.Round(width * scale / 32f) * 32);
        int detH = Math.Max(32, (int)Math.Round(height * scale / 32f) * 32);
        int needed = 3 * detW * detH;
        if (_detPixels.Length != needed)
        {
            _detPixels = new float[needed];
        }

        float[] mean = cfg.Mean;
        float[] std = cfg.Std;
        int plane = detW * detH;
        float sx = (float)width / detW;
        float sy = (float)height / detH;
        for (int y = 0; y < detH; y++)
        {
            // Pixel-center mapping ((o+0.5)*scale − 0.5) keeps 1:1 frames exact (frac 0).
            float fy = (y + 0.5f) * sy - 0.5f;
            int y0 = (int)MathF.Floor(fy);
            float wy = fy - y0;
            int y0c = Math.Clamp(y0, 0, height - 1);
            int y1c = Math.Min(y0c + 1, height - 1);
            int row0 = y0c * width * 4;
            int row1 = y1c * width * 4;
            int dstRow = y * detW;
            for (int x = 0; x < detW; x++)
            {
                float fx = (x + 0.5f) * sx - 0.5f;
                int x0 = (int)MathF.Floor(fx);
                float wx = fx - x0;
                int x0c = Math.Clamp(x0, 0, width - 1);
                int x1c = Math.Min(x0c + 1, width - 1);
                int i00 = row0 + x0c * 4;
                int i01 = row0 + x1c * 4;
                int i10 = row1 + x0c * 4;
                int i11 = row1 + x1c * 4;
                int di = dstRow + x;
                _detPixels[di] = BilinearChannel(bgra, i00, i01, i10, i11, wx, wy, 0, mean[0], std[0]);
                _detPixels[plane + di] = BilinearChannel(bgra, i00, i01, i10, i11, wx, wy, 1, mean[1], std[1]);
                _detPixels[2 * plane + di] = BilinearChannel(bgra, i00, i01, i10, i11, wx, wy, 2, mean[2], std[2]);
            }
        }

        return (_detPixels, detW, detH);
    }

    // Bilinear sample of one BGRA channel from 4 neighbors, normalized (px/255 − mean)/std.
    // Lấy mẫu bilinear một kênh BGRA từ 4 điểm lân cận, chuẩn hoá (px/255 − mean)/std.
    private static float BilinearChannel(
        ReadOnlySpan<byte> bgra, int i00, int i01, int i10, int i11, float wx, float wy, int c, float mean, float std)
    {
        float top = bgra[i00 + c] + (bgra[i01 + c] - bgra[i00 + c]) * wx;
        float bottom = bgra[i10 + c] + (bgra[i11 + c] - bgra[i10 + c]) * wx;
        return ((top + (bottom - top) * wy) / 255f - mean) / std;
    }
}
