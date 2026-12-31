using ReTran.Core.Ocr.Onnx;

namespace RetranCore.Tests;

/// <summary>
/// Synthetic-matrix tests for the pure DB det postprocess: no network, no model — every
/// prob map is drawn by hand and the expected box geometry is derived from the DB unclip
/// formula (L = ratio * area / perimeter, the same expansion the RapidOCR/PaddleOCR
/// reference applies), so the whole chain (binarize → components → hull → min-area rect →
/// unclip → scale) is checked against known geometry within 1px.
/// Kiểm tra ma trận synthetic cho DB det postprocess thuần: không network, không model —
/// mọi prob map được vẽ tay và hình học box mong đợi suy ra từ công thức unclip DB
/// (L = ratio * area / perimeter, cùng phép nở mà tham chiếu RapidOCR/PaddleOCR áp dụng),
/// nên toàn bộ chuỗi (nhị phân → vùng → hull → min-area rect → unclip → scale) được đối
/// chiếu hình học đã biết với sai số 1px.
/// </summary>
public class OcrDetPostprocessTests
{
    // Fake config with the brief's explicit values (matches the det fixture yml).
    // Config giả với các giá trị rõ ràng theo brief (khớp fixture yml det).
    private static InferenceConfig Cfg() => new(
        Charset: [],
        DetThresh: 0.2f,
        DetBoxThresh: 0.45f,
        DetUnclipRatio: 1.4f,
        DetMaxSide: 736f,
        RecImgHeight: 48,
        Mean: [0.5f, 0.5f, 0.5f],
        Std: [0.5f, 0.5f, 0.5f]);

    // Draws value into the half-open rect [x0,x1) x [y0,y1) of an all-zero prob map.
    // Vẽ value vào rect mở một nửa [x0,x1) x [y0,y1) của prob map toàn 0.
    private static float[] ProbMap(int w, int h, params (int X0, int Y0, int X1, int Y1, float Value)[] rects)
    {
        float[] prob = new float[w * h];
        foreach ((int x0, int y0, int x1, int y1, float value) in rects)
        {
            for (int y = y0; y < y1; y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    prob[y * w + x] = value;
                }
            }
        }

        return prob;
    }

    // Expected box for a drawn rect: the pixel set's min-area rect spans the drawn extent
    // [x0, x1-1] x [y0, y1-1] in prob-map coordinates; unclip expands it by
    // L = ratio * area / perimeter (DB formula); the result is scaled to the frame and
    // clipped to it. Returns (minX, minY, maxX, maxY) in frame pixels.
    // Box mong đợi cho rect đã vẽ: min-area rect của tập pixel trải extent đã vẽ
    // [x0, x1-1] x [y0, y1-1] theo tọa độ prob map; unclip nở ra L = ratio * area /
    // perimeter (công thức DB); kết quả được scale về frame và clip theo frame.
    // Trả về (minX, minY, maxX, maxY) theo pixel frame.
    private static (double MinX, double MinY, double MaxX, double MaxY) ExpectedBox(
        int x0, int y0, int x1, int y1, int probW, int probH, int srcW, int srcH, float ratio)
    {
        double w = (x1 - 1) - x0;
        double h = (y1 - 1) - y0;
        double area = w * h;
        double perimeter = 2 * (w + h);
        double distance = area * ratio / perimeter;
        double scaleX = (double)srcW / probW;
        double scaleY = (double)srcH / probH;
        return (
            Math.Max(0, (x0 - distance) * scaleX),
            Math.Max(0, (y0 - distance) * scaleY),
            Math.Min(srcW, ((x1 - 1) + distance) * scaleX),
            Math.Min(srcH, ((y1 - 1) + distance) * scaleY));
    }

    // Asserts box `index`'s bounding bounds match `expected` within 1px (the prob-map
    // quantization budget); every point must be a 2-float [x, y] pair.
    // Kiểm tra ranh giới bao của box `index` khớp `expected` trong ±1px (ngân sách lượng
    // tử hóa prob map); mỗi điểm phải là cặp [x, y] hai float.
    private static void AssertBoxMatches(List<float[][]> boxes, int index,
        (double MinX, double MinY, double MaxX, double MaxY) expected)
    {
        float[][] box = boxes[index];
        Assert.Equal(4, box.Length);
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (float[] point in box)
        {
            Assert.Equal(2, point.Length);
            minX = Math.Min(minX, point[0]);
            minY = Math.Min(minY, point[1]);
            maxX = Math.Max(maxX, point[0]);
            maxY = Math.Max(maxY, point[1]);
        }

        Assert.InRange(minX, expected.MinX - 1, expected.MinX + 1);
        Assert.InRange(minY, expected.MinY - 1, expected.MinY + 1);
        Assert.InRange(maxX, expected.MaxX - 1, expected.MaxX + 1);
        Assert.InRange(maxY, expected.MaxY - 1, expected.MaxY + 1);
    }

    [Fact]
    public void SingleRect_OneBox_HugsDrawnRectWithinOnePx()
    {
        // (a) prob map cùng kích thước frame; 1 vùng chữ nhật 40x20 px prob=1 → đúng 1 box,
        // 4 điểm sát rect đã vẽ (±1px khi prob map cùng kích thước frame).
        // (a) prob map cùng kích thước frame; 1 vùng chữ nhật 40x20 px prob=1 → đúng 1 box,
        // 4 điểm sát rect đã vẽ (±1px khi prob map cùng kích thước frame).
        const int w = 100, h = 60;
        float[] prob = ProbMap(w, h, (X0: 20, Y0: 10, X1: 60, Y1: 30, Value: 1f));

        List<float[][]> boxes = OcrDetPostprocess.FindBoxes(prob, w, h, w, h, Cfg());

        Assert.Single(boxes);
        AssertBoxMatches(boxes, 0, ExpectedBox(20, 10, 60, 30, w, h, w, h, 1.4f));
    }

    [Fact]
    public void TwoSeparatedRegions_TwoBoxes_SortedTopToBottom()
    {
        // (b) 2 vùng tách biệt ≥1px gap → 2 box; kết quả sắp theo y rồi x nên vùng trên trước.
        // (b) 2 vùng tách biệt ≥1px gap → 2 box; kết quả sắp theo y rồi x nên vùng trên trước.
        const int w = 100, h = 60;
        float[] prob = ProbMap(w, h,
            (X0: 10, Y0: 10, X1: 40, Y1: 25, Value: 1f),
            (X0: 50, Y0: 35, X1: 80, Y1: 50, Value: 1f));

        List<float[][]> boxes = OcrDetPostprocess.FindBoxes(prob, w, h, w, h, Cfg());

        Assert.Equal(2, boxes.Count);
        AssertBoxMatches(boxes, 0, ExpectedBox(10, 10, 40, 25, w, h, w, h, 1.4f));
        AssertBoxMatches(boxes, 1, ExpectedBox(50, 35, 80, 50, w, h, w, h, 1.4f));
    }

    [Fact]
    public void AllZeroProb_EmptyList()
    {
        // (c) prob toàn 0 → không có vùng foreground nào → list rỗng.
        // (c) prob toàn 0 → không có vùng foreground nào → list rỗng.
        const int w = 100, h = 60;
        float[] prob = new float[w * h];

        List<float[][]> boxes = OcrDetPostprocess.FindBoxes(prob, w, h, w, h, Cfg());

        Assert.Empty(boxes);
    }

    [Fact]
    public void HalfScaleProbMap_BoxScalesUpToFramePixels()
    {
        // (d) prob map 1/2 frame → box scale x2, góc khớp rect trong frame gốc.
        // (d) prob map 1/2 frame → box scale x2, góc khớp rect trong frame gốc.
        const int probW = 50, probH = 30, srcW = 100, srcH = 60;
        float[] prob = ProbMap(probW, probH, (X0: 10, Y0: 5, X1: 30, Y1: 15, Value: 1f));

        List<float[][]> boxes = OcrDetPostprocess.FindBoxes(prob, probW, probH, srcW, srcH, Cfg());

        Assert.Single(boxes);
        AssertBoxMatches(boxes, 0, ExpectedBox(10, 5, 30, 15, probW, probH, srcW, srcH, 1.4f));
    }

    [Fact]
    public void RegionTouchingFrameEdge_BoxClippedNoNegativeNoOverflow()
    {
        // (e) vùng chạm biên frame (góc trên-trái) → box clip vào frame: không tọa độ âm,
        // không vượt srcW/srcH; cạnh xa biên vẫn theo hình học unclip đúng.
        // (e) vùng chạm biên frame (góc trên-trái) → box clip vào frame: không tọa độ âm,
        // không vượt srcW/srcH; cạnh xa biên vẫn theo hình học unclip đúng.
        const int w = 100, h = 60;
        float[] prob = ProbMap(w, h, (X0: 0, Y0: 0, X1: 30, Y1: 20, Value: 1f));

        List<float[][]> boxes = OcrDetPostprocess.FindBoxes(prob, w, h, w, h, Cfg());

        Assert.Single(boxes);
        foreach (float[] point in boxes[0])
        {
            Assert.InRange(point[0], 0f, w);
            Assert.InRange(point[1], 0f, h);
        }

        AssertBoxMatches(boxes, 0, ExpectedBox(0, 0, 30, 20, w, h, w, h, 1.4f));
    }

    [Fact]
    public void RegionBelowBoxThresh_Dropped()
    {
        // (f) vùng có prob=0.3 (mean dưới DetBoxThresh 0.45) → bị loại → list rỗng.
        // (f) vùng có prob=0.3 (mean dưới DetBoxThresh 0.45) → bị loại → list rỗng.
        const int w = 100, h = 60;
        float[] prob = ProbMap(w, h, (X0: 20, Y0: 10, X1: 60, Y1: 30, Value: 0.3f));

        List<float[][]> boxes = OcrDetPostprocess.FindBoxes(prob, w, h, w, h, Cfg());

        Assert.Empty(boxes);
    }
}
