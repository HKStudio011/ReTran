using ReTran.Core.Ocr.Onnx;

namespace RetranCore.Tests;

/// <summary>
/// Synthetic-matrix tests for the pure rec decode helpers: no network, no model — every
/// expectation is computed by hand from the fixtures built here.
/// Test ma trận tổng hợp cho rec decode thuần: không network, không model — mọi giá trị
/// mong đợi tính bằng tay từ fixture dựng trong file này.
/// </summary>
public class OcrRecDecodeTests
{
    // Builds a BGRA frame (stride = w*4) with per-pixel factory (B, G, R, A).
    // Dựng frame BGRA (stride = w*4) với factory từng pixel (B, G, R, A).
    private static byte[] Frame(int w, int h, Func<int, int, (byte B, byte G, byte R, byte A)> pixel)
    {
        byte[] bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                (byte b, byte g, byte r, byte a) = pixel(x, y);
                int i = (y * w + x) * 4;
                bgra[i] = b;
                bgra[i + 1] = g;
                bgra[i + 2] = r;
                bgra[i + 3] = a;
            }
        }

        return bgra;
    }

    // Position-identifying pattern: B = x, G = y, R = x+y (mod 256) so any wrong sample
    // location or channel order shows up as a mismatch.
    // Mẫu nhận dạng vị trí: B = x, G = y, R = x+y (mod 256) nên sai vị trí lấy mẫu hay
    // sai thứ tự kênh đều lộ ra làm lệch giá trị.
    private static (byte B, byte G, byte R, byte A) Pattern(int x, int y) =>
        ((byte)(x & 0xFF), (byte)(y & 0xFF), (byte)((x + y) & 0xFF), 255);

    [Fact]
    public void CropWarp_StraightRectQuad_EqualsPlainCrop()
    {
        // (a) Quad = rect thẳng frame 100x50: (10,5)-(40,5)-(40,25)-(10,25), outH=20.
        // Width extent = 30, height extent = 20 → outW = round(20 * 30/20) = 30.
        // NOTE: the brief's example writes "outW=24 = 20*30/25", but 25 is not this
        // quad's height (y spans 5→25 = 20); the aspect formula gives 30. Flagged in
        // the task report — implementation follows the formula (width/height), which
        // also makes the result equal the plain crop of the rect.
        // (a) Quad = rect thẳng frame 100x50: (10,5)-(40,5)-(40,25)-(10,25), outH=20.
        // Width extent = 30, height extent = 20 → outW = round(20 * 30/20) = 30.
        // LƯU Ý: ví dụ trong brief ghi "outW=24 = 20*30/25" nhưng 25 không phải chiều
        // cao của quad này (y trải 5→25 = 20); công thức aspect cho 30. Đã ghi vào report.
        const int w = 100, h = 50;
        byte[] bgra = Frame(w, h, Pattern);
        float[] quad = [10, 5, 40, 5, 40, 25, 10, 25];

        byte[] outImg = OcrRecDecode.CropWarp(bgra, w, h, quad, outH: 20, out int outW);

        Assert.Equal(30, outW);
        Assert.Equal(30 * 20 * 3, outImg.Length);

        // Straight rect → integer-aligned sampling: out(ox,oy) = src(ox+10, oy+5).
        // Rect thẳng → lấy mẫu đúng tọa độ nguyên: out(ox,oy) = src(ox+10, oy+5).
        foreach ((int ox, int oy) in new (int, int)[] { (0, 0), (15, 10), (29, 19) })
        {
            int srcX = ox + 10, srcY = oy + 5;
            (byte b, byte g, byte r, byte _) = Pattern(srcX, srcY);
            int i = (oy * outW + ox) * 3;
            Assert.Equal(b, outImg[i]);
            Assert.Equal(g, outImg[i + 1]);
            Assert.Equal(r, outImg[i + 2]);
        }
    }

    [Fact]
    public void CropWarp_SlantedQuad_VertexCentersMapToOutput()
    {
        // (b) Quad nghiêng (hình bình hành): (10,10)-(30,5)-(45,20)-(25,25), outH=20.
        // Extents: width 35, height 20 → outW = 35. For a parallelogram the warp is
        // affine: src = TL + (ox/35)*(TR-TL) + (oy/20)*(BL-TL), so these output pixels
        // land exactly on source pixels (bilinear at integer coords is the identity):
        // out(0,0) → (10,10) [TL], out(7,0) → (14,9), out(0,16) → (22,22).
        // (b) Quad nghiêng (hình bình hành): (10,10)-(30,5)-(45,20)-(25,25), outH=20.
        // Extents: width 35, height 20 → outW = 35. Với hình bình hành, warp là affine:
        // src = TL + (ox/35)*(TR-TL) + (oy/20)*(BL-TL) nên các pixel output rơi đúng
        // vào pixel nguồn (bilinear tại tọa độ nguyên là danh tính):
        // out(0,0) → (10,10) [TL], out(7,0) → (14,9), out(0,16) → (22,22).
        const int w = 60, h = 40;
        byte[] bgra = Frame(w, h, Pattern);
        float[] quad = [10, 10, 30, 5, 45, 20, 25, 25];

        byte[] outImg = OcrRecDecode.CropWarp(bgra, w, h, quad, outH: 20, out int outW);

        Assert.Equal(35, outW);
        Assert.Equal(35 * 20 * 3, outImg.Length);

        foreach ((int ox, int oy, int sx, int sy) in new (int, int, int, int)[]
        {
            (0, 0, 10, 10), (7, 0, 14, 9), (0, 16, 22, 22),
        })
        {
            (byte b, byte g, byte r, byte _) = Pattern(sx, sy);
            int i = (oy * outW + ox) * 3;
            Assert.Equal(b, outImg[i]);
            Assert.Equal(g, outImg[i + 1]);
            Assert.Equal(r, outImg[i + 2]);
        }
    }

    [Fact]
    public void CropWarp_BgraToBgr_SwappedExactlyOnce()
    {
        // (c) One pixel B=255, G=10, R=20, A=255 at (12,8) inside quad
        // (10,5)-(15,5)-(15,10)-(10,10) (5x5, outH=5 → outW=5, integer-aligned).
        // Output BGR at (2,3) must be (255,10,20) — source byte order kept once,
        // alpha dropped; a double swap or RGB read would give (20,10,255).
        // (c) Một pixel B=255, G=10, R=20, A=255 tại (12,8) trong quad
        // (10,5)-(15,5)-(15,10)-(10,10) (5x5, outH=5 → outW=5, canh nguyên).
        // BGR output tại (2,3) phải là (255,10,20) — thứ tự byte nguồn giữ đúng một
        // lần, alpha bỏ; swap hai lần hoặc đọc RGB sẽ cho (20,10,255).
        const int w = 20, h = 20;
        byte[] bgra = Frame(w, h, (x, y) =>
            (x == 12 && y == 8)
                ? ((byte)255, (byte)10, (byte)20, (byte)255)
                : ((byte)0, (byte)0, (byte)0, (byte)255));
        float[] quad = [10, 5, 15, 5, 15, 10, 10, 10];

        byte[] outImg = OcrRecDecode.CropWarp(bgra, w, h, quad, outH: 5, out int outW);

        Assert.Equal(5, outW);
        int i = (3 * outW + 2) * 3;
        Assert.Equal(255, outImg[i]);
        Assert.Equal(10, outImg[i + 1]);
        Assert.Equal(20, outImg[i + 2]);

        // Baseline pixel elsewhere in the crop stays (0,0,0) — no stray channel work.
        // Pixel nền khác trong crop giữ (0,0,0) — không có xử lý kênh thừa.
        Assert.Equal(0, outImg[0]);
        Assert.Equal(0, outImg[1]);
        Assert.Equal(0, outImg[2]);
    }

    [Fact]
    public void CropWarp_WideQuad_RaisedCapKeepsAspect()
    {
        // (g) Wide rect quad 640x20 in a 640x40 frame, outH=48: uncapped outW =
        // round(48 * 640/20) = 1536 — above the nominal 320. Default cap squeezes to 320;
        // the raised cap the engine passes (4096) must keep the aspect (rec-cap parity
        // with Paddle's resize_norm_img, which widens the batch instead of squeezing).
        // (g) Rect quad rộng 640x20 trong frame 640x40, outH=48: outW không cap =
        // round(48 * 640/20) = 1536 — vượt 320 danh nghĩa. Cap mặc định nén về 320;
        // cap rộng engine truyền (4096) phải giữ nguyên aspect (parity rec-cap với
        // resize_norm_img của Paddle — mở rộng batch thay vì nén).
        const int w = 640, h = 40;
        byte[] bgra = Frame(w, h, Pattern);
        float[] quad = [0, 10, 640, 10, 640, 30, 0, 30];

        OcrRecDecode.CropWarp(bgra, w, h, quad, outH: 48, out int squeezedW);
        byte[] raised = OcrRecDecode.CropWarp(bgra, w, h, quad, outH: 48, out int keptW, maxOutW: 4096);

        Assert.Equal(320, squeezedW);
        Assert.Equal(1536, keptW);
        Assert.Equal(1536 * 48 * 3, raised.Length);
    }

    [Fact]
    public void CtcDecode_FiveStepSequence_CollapsesAndScoresRetainedSteps()
    {
        // (d) 5 steps, numClasses=6, charset ["A","B"] → map: 0=blank, 1='A', 2='B',
        // 3=' ' (dict.Count+1); classes 4-5 unused. Argmax = [0,1,1,2,0] →
        // collapse → [0,1,2,0] → drop blank → "AB".
        // Logits: blank steps put 5 on class 0; retained 'A' run (steps 1-2) puts
        // ln(3) on class 1 → softmax = 3/(3+5) = 3/8; 'B' step puts ln(7) on class 2
        // → softmax = 7/(7+5) = 7/12. The run's two steps carry equal probs, so the
        // score is interpretation-independent. Score = (3/8 + 7/12)/2 = 23/48.
        // (d) 5 bước, numClasses=6, charset ["A","B"] → map: 0=blank, 1='A', 2='B',
        // 3=' ' (dict.Count+1); lớp 4-5 không dùng. Argmax = [0,1,1,2,0] →
        // collapse → [0,1,2,0] → bỏ blank → "AB".
        // Logits: bước blank đặt 5 vào lớp 0; run 'A' giữ (bước 1-2) đặt ln(3) vào lớp
        // 1 → softmax = 3/(3+5) = 3/8; bước 'B' đặt ln(7) vào lớp 2 → softmax =
        // 7/(7+5) = 7/12. Hai bước của run có prob bằng nhau nên điểm không phụ thuộc
        // cách hiểu. Score = (3/8 + 7/12)/2 = 23/48.
        // Flat row-major [seqLen, numClasses], 6 classes per step.
        // Dẹt row-major [seqLen, numClasses], 6 lớp mỗi bước.
        float[] logits =
        [
            5, 0, 0, 0, 0, 0,                      // step 0: blank
            0, (float)Math.Log(3), 0, 0, 0, 0,     // step 1: 'A'
            0, (float)Math.Log(3), 0, 0, 0, 0,     // step 2: 'A' (run)
            0, 0, (float)Math.Log(7), 0, 0, 0,     // step 3: 'B'
            5, 0, 0, 0, 0, 0,                      // step 4: blank
        ];

        (string Text, float Score) = OcrRecDecode.CtcDecode(logits, seqLen: 5, numClasses: 6, ["A", "B"]);

        Assert.Equal("AB", Text);
        Assert.Equal(23.0 / 48.0, (double)Score, 4);
    }

    [Fact]
    public void CtcDecode_AllBlank_EmptyTextZeroScore()
    {
        // (e) All-blank sequence → Text="" and Score=0 (no retained steps).
        // (e) Chuỗi toàn blank → Text="" và Score=0 (không có bước nào được giữ).
        float[] logits = [5, 0, 0, 0, 0, 0, 5, 0, 0, 0, 0, 0, 5, 0, 0, 0, 0, 0];

        (string Text, float Score) = OcrRecDecode.CtcDecode(logits, seqLen: 3, numClasses: 6, ["A", "B"]);

        Assert.Equal("", Text);
        Assert.Equal(0f, Score);
    }

    [Fact]
    public void CtcDecode_BlankBetweenSameChar_KeepsBothCharacters()
    {
        // (f) [A, blank, A] → "AA": collapse only merges ADJACENT repeats, a blank
        // between them keeps both. Argmax = [1,0,1].
        // (f) [A, blank, A] → "AA": collapse chỉ gộp lặp LIỀN KỀ, blank ở giữa giữ cả
        // hai. Argmax = [1,0,1].
        float[] logits = [0, 4, 0, 4, 0, 0, 0, 4, 0];

        (string Text, float Score) = OcrRecDecode.CtcDecode(logits, seqLen: 3, numClasses: 3, ["A"]);

        Assert.Equal("AA", Text);
        // Both retained steps have softmax prob e^4/(e^4+2) ≈ 0.9647.
        // Cả hai bước giữ có prob softmax e^4/(e^4+2) ≈ 0.9647.
        Assert.True(Score > 0.9f, $"score {Score} expected > 0.9");
    }

    [Fact]
    public void CtcDecode_SpaceClass_MapsToSpaceAfterDictChars()
    {
        // Contract: index 0 = blank, 1..dict.Count = charset, dict.Count+1 = ' '.
        // With charset ["A"] (dict.Count=1): index 2 must decode to ' '.
        // Argmax = [1,2,1] → "A A".
        // Contract: index 0 = blank, 1..dict.Count = charset, dict.Count+1 = ' '.
        // Với charset ["A"] (dict.Count=1): index 2 phải decode thành ' '.
        // Argmax = [1,2,1] → "A A".
        float[] logits = [0, 4, 0, 0, 0, 4, 0, 4, 0];

        (string Text, float Score) = OcrRecDecode.CtcDecode(logits, seqLen: 3, numClasses: 3, ["A"]);

        Assert.Equal("A A", Text);
    }
}
