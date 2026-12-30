namespace ReTran.Core.Ocr.Onnx;

/// <summary>
/// Pure rec-side decode helpers for the ONNX OCR pipeline: perspective crop of a det quad
/// (inverse-mapping + bilinear sampling, BGRA→BGR) and CTC greedy decoding (softmax →
/// argmax → collapse repeats → drop blank). No I/O, no model — deterministic pure functions.
/// Helper decode thuần phía rec cho pipeline ONNX OCR: crop phối cảnh theo quad det
/// (inverse-mapping + lấy mẫu bilinear, BGRA→BGR) và decode CTC greedy (softmax →
/// argmax → gộp lặp kề → bỏ blank). Không I/O, không model — hàm thuần tất định.
/// </summary>
public static class OcrRecDecode
{
    // Nominal rec input width (image_shape[2] of PP-OCRv6 rec): the default per-crop cap and
    // the floor of the engine's dynamic batch width (Paddle's reference starts max_wh_ratio
    // at this nominal ratio).
    // shortcut: InferenceConfig does not parse image_shape[2] (no width field) —
    // revisit if a catalog model ships a different rec width.
    // Chiều rộng rec danh nghĩa (image_shape[2] của rec PP-OCRv6): cap mặc định cho từng
    // crop và sàn của chiều rộng batch động của engine (reference Paddle bắt đầu
    // max_wh_ratio từ ratio danh nghĩa này).
    // shortcut: InferenceConfig không parse image_shape[2] (không có field width) —
    // xem lại nếu model trong catalog dùng chiều rộng rec khác.
    public const int MaxRecWidth = 320;

    /// <summary>
    /// Warps the source quad out of a BGRA frame into a BGR image of <paramref name="outH"/>
    /// rows via inverse-mapping + bilinear sampling (hand-rolled, no dependencies). The
    /// quad is four [x, y] pairs — topLeft, topRight, bottomRight, bottomLeft — in original
    /// frame pixels, flattened to eight floats. Output width keeps the quad's aspect:
    /// <c>outW = round(outH * widthExtent / heightExtent)</c>, clamped to [1, <paramref name="maxOutW"/>].
    /// The default cap 320 is the rec model's nominal width; the engine passes a larger cap
    /// because the Paddle reference (resize_norm_img) widens the rec batch tensor to the
    /// batch's widest crop instead of squeezing wide lines — squeezing destroys small text.
    /// Source pixels are read as B, G, R (alpha dropped) and written as B, G, R —
    /// the BGRA→BGR channel mapping happens exactly once, here. Samples landing outside the
    /// frame are edge-clamped.
    /// Warp quad nguồn từ frame BGRA sang ảnh BGR cao <paramref name="outH"/> pixel bằng
    /// inverse-mapping + lấy mẫu bilinear (tự viết, không dependency). Quad là bốn cặp
    /// [x, y] — topLeft, topRight, bottomRight, bottomLeft — theo pixel frame gốc, dẹt thành
    /// tám float. Chiều rộng output giữ aspect của quad:
    /// <c>outW = round(outH * widthExtent / heightExtent)</c>, clamp trong
    /// [1, <paramref name="maxOutW"/>]. Cap mặc định 320 là chiều rộng danh nghĩa của model
    /// rec; engine truyền cap lớn hơn vì reference Paddle (resize_norm_img) mở rộng tensor
    /// batch rec theo crop rộng nhất của batch thay vì nén dòng rộng — nén làm hỏng chữ nhỏ.
    /// Pixel nguồn đọc theo B, G, R (bỏ alpha) và ghi theo B, G, R — ánh xạ kênh BGRA→BGR
    /// diễn ra đúng một lần, tại đây. Mẫu rơi ngoài frame sẽ được clamp theo mép.
    /// </summary>
    /// <param name="bgra">
    /// Source BGRA frame; pixel stride is <c>srcW * 4</c> and the buffer must hold at least
    /// <c>srcW * srcH * 4</c> bytes. Frame BGRA nguồn; stride pixel là <c>srcW * 4</c> và
    /// buffer phải chứa tối thiểu <c>srcW * srcH * 4</c> byte.
    /// </param>
    /// <param name="srcW">Frame width in pixels (≥ 1). Chiều rộng frame theo pixel (≥ 1).</param>
    /// <param name="srcH">Frame height in pixels (≥ 1). Chiều cao frame theo pixel (≥ 1).</param>
    /// <param name="quad">
    /// Eight floats: (x, y) pairs in topLeft, topRight, bottomRight, bottomLeft order, in
    /// original frame pixels. Eight float: các cặp (x, y) theo thứ tự topLeft, topRight,
    /// bottomRight, bottomLeft, theo pixel frame gốc.
    /// </param>
    /// <param name="outH">Output height in pixels (≥ 1). Chiều cao output theo pixel (≥ 1).</param>
    /// <param name="outW">
    /// Computed output width (aspect-preserving, clamped to [1, <paramref name="maxOutW"/>]).
    /// Chiều rộng output tính được (giữ aspect, clamp trong [1, <paramref name="maxOutW"/>]).
    /// </param>
    /// <param name="maxOutW">
    /// Upper bound for the output width (≥ 1); defaults to the nominal rec width 320.
    /// Chặn trên cho chiều rộng output (≥ 1); mặc định là chiều rộng rec danh nghĩa 320.
    /// </param>
    /// <returns>A BGR image of <c>outH * outW * 3</c> bytes, row-major.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="quad"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="quad"/> does not hold exactly eight floats, <paramref name="bgra"/> is
    /// too small for <c>srcW * srcH * 4</c>, or the quad is degenerate (zero-area homography).
    /// <paramref name="quad"/> không chứa đúng tám float, <paramref name="bgra"/> không đủ
    /// lớn cho <c>srcW * srcH * 4</c>, hoặc quad suy biến (homography diện tích 0).
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="srcW"/>, <paramref name="srcH"/> or <paramref name="outH"/> is less
    /// than 1. <paramref name="srcW"/>, <paramref name="srcH"/> hoặc <paramref name="outH"/>
    /// nhỏ hơn 1.
    /// </exception>
    public static byte[] CropWarp(
        ReadOnlySpan<byte> bgra, int srcW, int srcH, float[] quad, int outH, out int outW, int maxOutW = MaxRecWidth)
    {
        ArgumentNullException.ThrowIfNull(quad);
        ArgumentOutOfRangeException.ThrowIfLessThan(srcW, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(srcH, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(outH, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxOutW, 1);
        if (quad.Length != 8)
        {
            throw new ArgumentException(
                $"quad must hold 8 floats (4 [x, y] points), got {quad.Length}.", nameof(quad));
        }

        if ((long)srcW * srcH * 4 > bgra.Length)
        {
            throw new ArgumentException(
                $"bgra holds {bgra.Length} bytes, expected at least {srcW} * {srcH} * 4.", nameof(bgra));
        }

        float minX = Math.Min(quad[0], Math.Min(quad[2], Math.Min(quad[4], quad[6])));
        float maxX = Math.Max(quad[0], Math.Max(quad[2], Math.Max(quad[4], quad[6])));
        float minY = Math.Min(quad[1], Math.Min(quad[3], Math.Min(quad[5], quad[7])));
        float maxY = Math.Max(quad[1], Math.Max(quad[3], Math.Max(quad[5], quad[7])));
        double widthExtent = maxX - minX;
        double heightExtent = maxY - minY;

        // Aspect-preserving width, capped by maxOutW (nominal rec width by default; the
        // engine passes a generous cap — see the summary for the Paddle-parity reason).
        // Chiều rộng giữ aspect, cap bởi maxOutW (mặc định là chiều rộng rec danh nghĩa;
        // engine truyền cap rộng — lý do parity Paddle xem phần summary).
        outW = widthExtent > 0 && heightExtent > 0
            ? (int)Math.Round(outH * widthExtent / heightExtent, MidpointRounding.AwayFromZero)
            : 1;
        outW = Math.Clamp(outW, 1, maxOutW);

        // Homography H mapping the unit square (0,0), (1,0), (1,1), (0,1) onto the quad
        // TL, TR, BR, BL. Solving the four correspondence constraints reduces to the 2x2
        // system u*(x1-x2) + v*(x3-x2) = x0-x2 and likewise for y, with u = g+1, v = h+1
        // (H's third row is [g, h, 1]); a = x1*u - x0, b = x3*v - x0, d = y1*u - y0,
        // e = y3*v - y0 complete the matrix. Parallelogram quads give u = v = 1 (affine).
        // Homography H chiếu hình vuông đơn vị (0,0), (1,0), (1,1), (0,1) lên quad
        // TL, TR, BR, BL. Giải bốn ràng buộc tương ứng rút về hệ 2x2
        // u*(x1-x2) + v*(x3-x2) = x0-x2 và tương tự với y, với u = g+1, v = h+1
        // (hàng thứ ba của H là [g, h, 1]); a = x1*u - x0, b = x3*v - x0, d = y1*u - y0,
        // e = y3*v - y0 hoàn thiện ma trận. Quad hình bình hành cho u = v = 1 (affine).
        double x0 = quad[0], y0 = quad[1];
        double x1 = quad[2], y1 = quad[3];
        double x2 = quad[4], y2 = quad[5];
        double x3 = quad[6], y3 = quad[7];
        double dx1 = x1 - x2, dx2 = x3 - x2;
        double dy1 = y1 - y2, dy2 = y3 - y2;
        double det = dx1 * dy2 - dx2 * dy1;
        if (Math.Abs(det) < 1e-12)
        {
            throw new ArgumentException("quad is degenerate (zero-area homography).", nameof(quad));
        }

        double u = ((x0 - x2) * dy2 - dx2 * (y0 - y2)) / det;
        double v = (dx1 * (y0 - y2) - (x0 - x2) * dy1) / det;
        double ha = x1 * u - x0;
        double hb = x3 * v - x0;
        double hc = x0;
        double hd = y1 * u - y0;
        double he = y3 * v - y0;
        double hf = y0;
        double hg = u - 1;
        double hh = v - 1;

        byte[] outImg = new byte[outH * outW * 3];
        double invOutW = 1.0 / outW;
        double invOutH = 1.0 / outH;
        for (int oy = 0; oy < outH; oy++)
        {
            double pv = oy * invOutH;
            int outRow = oy * outW * 3;
            for (int ox = 0; ox < outW; ox++)
            {
                double pu = ox * invOutW;
                double denom = hg * pu + hh * pv + 1.0;
                double sx = (ha * pu + hb * pv + hc) / denom;
                double sy = (hd * pu + he * pv + hf) / denom;

                // Edge-clamp the inverse-mapped sample into the frame.
                // Clamp mẫu inverse-mapping vào trong frame theo mép.
                sx = Math.Clamp(sx, 0, srcW - 1);
                sy = Math.Clamp(sy, 0, srcH - 1);
                int px = (int)Math.Floor(sx);
                int py = (int)Math.Floor(sy);
                int px1 = Math.Min(px + 1, srcW - 1);
                int py1 = Math.Min(py + 1, srcH - 1);
                double fx = sx - px;
                double fy = sy - py;
                int base00 = (py * srcW + px) * 4;
                int base10 = (py * srcW + px1) * 4;
                int base01 = (py1 * srcW + px) * 4;
                int base11 = (py1 * srcW + px1) * 4;
                double w00 = (1 - fx) * (1 - fy);
                double w10 = fx * (1 - fy);
                double w01 = (1 - fx) * fy;
                double w11 = fx * fy;

                // The one and only channel mapping: BGRA source → BGR output, alpha
                // dropped; bytes 0..2 stay in B, G, R order.
                // Ánh xạ kênh duy nhất: nguồn BGRA → output BGR, bỏ alpha;
                // byte 0..2 giữ nguyên thứ tự B, G, R.
                int outPixel = outRow + ox * 3;
                for (int ch = 0; ch < 3; ch++)
                {
                    double value = w00 * bgra[base00 + ch]
                        + w10 * bgra[base10 + ch]
                        + w01 * bgra[base01 + ch]
                        + w11 * bgra[base11 + ch];
                    outImg[outPixel + ch] = (byte)Math.Round(value, MidpointRounding.AwayFromZero);
                }
            }
        }

        return outImg;
    }

    /// <summary>
    /// Greedy-decodes a rec model's CTC logits into text. <paramref name="logits"/> is flat
    /// row-major <c>[seqLen, numClasses]</c>; each step is softmaxed, its argmax taken,
    /// adjacent repeats collapsed, and blanks (index 0) dropped. Class mapping — implemented
    /// here, once: 0 = blank, 1..charset.Count = <c>charset[index - 1]</c>,
    /// charset.Count + 1 = <c>' '</c>; indices beyond that cannot occur for a well-formed
    /// model and are skipped like blanks. <paramref name="charset"/> must NOT contain the
    /// blank or the space (it is the raw <c>character_dict</c>).
    /// Decode CTC logits của model rec thành text theo greedy. <paramref name="logits"/> dẹt
    /// row-major <c>[seqLen, numClasses]</c>; mỗi bước được softmax, lấy argmax, gộp các lặp
    /// kề nhau, rồi bỏ blank (index 0). Ánh xạ lớp — triển khai đúng một chỗ tại đây:
    /// 0 = blank, 1..charset.Count = <c>charset[index - 1]</c>, charset.Count + 1 = <c>' '</c>;
    /// index vượt quá đó không thể xảy ra với model đúng chuẩn và bị bỏ như blank.
    /// <paramref name="charset"/> KHÔNG được chứa blank hay space (đó là
    /// <c>character_dict</c> thô).
    /// </summary>
    /// <param name="logits">
    /// Flat row-major logits, at least <c>seqLen * numClasses</c> values. Logits dẹt
    /// row-major, tối thiểu <c>seqLen * numClasses</c> giá trị.
    /// </param>
    /// <param name="seqLen">Number of decode steps (≥ 0). Số bước decode (≥ 0).</param>
    /// <param name="numClasses">Classes per step (≥ 1). Số lớp mỗi bước (≥ 1).</param>
    /// <param name="charset">
    /// Recognised characters without blank/space. Ký tự nhận diện không chứa blank/space.
    /// </param>
    /// <returns>
    /// The decoded text and the mean softmax probability of the retained steps (the first
    /// step of each collapsed run); an all-blank sequence yields <c>("", 0)</c>.
    /// Chuỗi decode và prob softmax trung bình của các bước được giữ (bước đầu mỗi run đã
    /// gộp); chuỗi toàn blank cho ra <c>("", 0)</c>.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="logits"/> or <paramref name="charset"/> is null.
    /// <paramref name="logits"/> hoặc <paramref name="charset"/> null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="logits"/> holds fewer than <c>seqLen * numClasses</c> values.
    /// <paramref name="logits"/> chứa ít hơn <c>seqLen * numClasses</c> giá trị.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="seqLen"/> is negative or <paramref name="numClasses"/> is less than 1.
    /// <paramref name="seqLen"/> âm hoặc <paramref name="numClasses"/> nhỏ hơn 1.
    /// </exception>
    public static (string Text, float Score) CtcDecode(
        float[] logits, int seqLen, int numClasses, IReadOnlyList<string> charset)
    {
        ArgumentNullException.ThrowIfNull(logits);
        ArgumentNullException.ThrowIfNull(charset);
        ArgumentOutOfRangeException.ThrowIfNegative(seqLen);
        ArgumentOutOfRangeException.ThrowIfLessThan(numClasses, 1);
        if ((long)seqLen * numClasses > logits.Length)
        {
            throw new ArgumentException(
                $"logits has {logits.Length} values, expected at least {seqLen} * {numClasses}.",
                nameof(logits));
        }

        int dictCount = charset.Count;
        var text = new System.Text.StringBuilder();
        double probSum = 0;
        int keptSteps = 0;
        int prev = -1;
        for (int step = 0; step < seqLen; step++)
        {
            int row = step * numClasses;
            int best = 0;
            for (int c = 1; c < numClasses; c++)
            {
                if (logits[row + c] > logits[row + best])
                {
                    best = c;
                }
            }

            if (best == prev)
            {
                continue; // collapsed repeat — the run's first step already kept
                // lặp đã gộp — bước đầu của run đã được giữ
            }

            prev = best;
            if (best == 0 || best > dictCount + 1)
            {
                continue; // blank (or unmappable index) — dropped, but still a separator
                // blank (hoặc index không map được) — bỏ, nhưng vẫn là dấu phân cách
            }

            // Softmax of this step, only the argmax class' probability is needed.
            // Softmax của bước này, chỉ cần prob của lớp argmax.
            double max = double.NegativeInfinity;
            for (int c = 0; c < numClasses; c++)
            {
                max = Math.Max(max, logits[row + c]);
            }

            double sum = 0;
            for (int c = 0; c < numClasses; c++)
            {
                sum += Math.Exp(logits[row + c] - max);
            }

            probSum += Math.Exp(logits[row + best] - max) / sum;
            keptSteps++;
            text.Append(best <= dictCount ? charset[best - 1] : " ");
        }

        float score = keptSteps > 0 ? (float)(probSum / keptSteps) : 0f;
        return (text.ToString(), score);
    }
}
