using Clipper2Lib;

namespace ReTran.Core.Ocr.Onnx;

/// <summary>
/// Pure Differentiable-Binarization (DB) det post-processing: a det model's probability map
/// becomes 4-point text boxes in original-frame pixels. Free port of the RapidOCR
/// DBPostProcess algorithm (Apache-2.0, read as reference — no code copied): threshold →
/// 8-neighbour connected components → convex hull + min-area rectangle → Clipper2 unclip →
/// score/size filters → scale back to the frame. No I/O, no model — deterministic pure
/// functions.
/// Hậu xử lý det DB (Differentiable Binarization) thuần: prob map của model det thành các
/// box chữ 4 điểm theo pixel frame gốc. Bản port tự do của thuật toán DBPostProcess trong
/// RapidOCR (Apache-2.0, đọc làm tham chiếu — không copy code): ngưỡng → connected component
/// 8-láng giềng → convex hull + min-area rectangle → unclip Clipper2 → lọc điểm/kích thước →
/// scale về frame. Không I/O, không model — hàm thuần tất định.
/// </summary>
public static class OcrDetPostprocess
{
    // Size floors mirrored from the reference (RapidOCR min_size = 3): a region thinner than
    // 3 prob-map px is noise, and a box thinner than 3 frame px after scaling would only
    // clutter the overlay. The reference also re-checks after unclip (min_size + 2); unclip
    // only expands, so the pre-unclip floor plus the post-scale floor cover it.
    // Ngưỡng kích thước lấy theo tham chiếu (RapidOCR min_size = 3): vùng mỏng hơn 3 px
    // prob map là nhiễu, box mỏng hơn 3 px frame sau scale chỉ làm rác overlay. Tham chiếu
    // còn kiểm tra lại sau unclip (min_size + 2); unclip chỉ nở nên ngưỡng trước unclip cộng
    // ngưỡng sau scale đã bao trọn.
    private const int MinSideProbPx = 3;
    private const int MinSideFramePx = 3;

    // Clipper2 miter limit — unused by the Round join, passed per the API default.
    // Giới hạn miter của Clipper2 — Round join không dùng, truyền theo default của API.
    private const double MiterLimit = 2.0;

    /// <summary>
    /// Finds text boxes in a det model's probability map.
    /// Tìm các box chữ trong prob map của model det.
    /// </summary>
    /// <param name="prob">
    /// Flat det probability map (<c>probH * probW</c> values, 0..1, no sigmoid needed).
    /// Prob map det dạng phẳng (<c>probH * probW</c> giá trị, 0..1, không cần sigmoid).
    /// </param>
    /// <param name="probW">Probability map width in pixels. Chiều rộng prob map theo pixel.</param>
    /// <param name="probH">Probability map height in pixels. Chiều cao prob map theo pixel.</param>
    /// <param name="srcW">Original frame width in pixels. Chiều rộng frame gốc theo pixel.</param>
    /// <param name="srcH">Original frame height in pixels. Chiều cao frame gốc theo pixel.</param>
    /// <param name="cfg">
    /// Det model config: <c>DetThresh</c> (binarization), <c>DetBoxThresh</c> (mean-prob score
    /// floor), <c>DetUnclipRatio</c> (unclip expansion).
    /// Config model det: <c>DetThresh</c> (nhị phân), <c>DetBoxThresh</c> (ngưỡng điểm mean
    /// prob), <c>DetUnclipRatio</c> (tỉ lệ nở unclip).
    /// </param>
    /// <returns>
    /// Boxes in original-frame pixels, each <c>float[4][2]</c> — four <c>[x, y]</c> points
    /// ordered clockwise on screen (<c>[top-left, top-right, bottom-right, bottom-left]</c>
    /// for axis-aligned boxes), sorted top-to-bottom then left-to-right for a stable overlay.
    /// Empty when no region passes the filters.
    /// Các box theo pixel frame gốc, mỗi box <c>float[4][2]</c> — bốn điểm <c>[x, y]</c> theo
    /// thứ tự clockwise trên màn hình (<c>[trên-trái, trên-phải, dưới-phải, dưới-trái]</c> với
    /// box thẳng cạnh), sắp từ trên xuống rồi trái sang phải để overlay ổn định.
    /// Rỗng khi không vùng nào qua lọc.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="prob"/> or <paramref name="cfg"/> is null. <paramref name="prob"/> hoặc
    /// <paramref name="cfg"/> là null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// A dimension is not positive (also thrown as
    /// <see cref="ArgumentOutOfRangeException"/>), or <c>prob.Length</c> is not
    /// <c>probW * probH</c>.
    /// Một chiều không dương (lỗi dưới dạng
    /// <see cref="ArgumentOutOfRangeException"/>), hoặc <c>prob.Length</c> không phải
    /// <c>probW * probH</c>.
    /// </exception>
    public static List<float[][]> FindBoxes(float[] prob, int probW, int probH, int srcW, int srcH, InferenceConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(prob);
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentOutOfRangeException.ThrowIfLessThan(probW, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(probH, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(srcW, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(srcH, 1);
        if ((long)probW * probH != prob.Length)
        {
            throw new ArgumentException(
                $"prob has {prob.Length} values, expected {probW} * {probH}.", nameof(prob));
        }

        var boxes = new List<float[][]>();
        double scaleX = (double)srcW / probW;
        double scaleY = (double)srcH / probH;

        foreach (int[] component in LabelComponents(prob, probW, probH, cfg.DetThresh))
        {
            // Step 3: convex hull + min-area rectangle of the component's pixel centres.
            // Bước 3: convex hull + min-area rectangle trên tâm các pixel của vùng.
            var points = new List<(double X, double Y)>(component.Length);
            foreach (int pixel in component)
            {
                points.Add((pixel % probW, pixel / probW));
            }

            List<(double X, double Y)> hull = ConvexHull(points);
            if (hull.Count < 3)
            {
                continue;
            }

            (double X, double Y)[] quad = MinAreaRect(hull);
            if (MinEdge(quad) < MinSideProbPx)
            {
                continue;
            }

            // Step 5a: confidence = mean prob inside the region polygon — measured on the
            // pre-unclip quad (the reference scores the mini-box; the expanded box would
            // swallow background and dilute the score below any sane threshold).
            // Bước 5a: điểm tin cậy = mean prob trong polygon vùng — đo trên quad trước unclip
            // (tham chiếu chấm điểm mini-box; box đã nở sẽ nuốt nền và pha điểm xuống dưới
            // mọi ngưỡng hợp lý).
            if (MeanProbInside(prob, probW, probH, quad) <= cfg.DetBoxThresh)
            {
                continue;
            }

            // Step 4: unclip — offset the quad outward, re-fit a quad on the offset hull;
            // keep the raw quad when the offset does not yield one.
            // Bước 4: unclip — offset quad ra ngoài, fit lại quad trên hull của kết quả;
            // giữ quad thô khi offset không cho quad.
            quad = Unclip(quad, cfg.DetUnclipRatio) ?? quad;

            // Step 6: scale to original-frame pixels and clip to the frame.
            // Bước 6: scale về pixel frame gốc và clip theo frame.
            float[][] box = ScaleAndClip(quad, scaleX, scaleY, srcW, srcH);

            // Step 5b: drop boxes thinner than the frame-pixel floor (post-scale, post-clip —
            // a clipped sliver is noise too).
            // Bước 5b: bỏ box mỏng hơn ngưỡng pixel frame (sau scale, sau clip — sọc bị clip
            // cũng là nhiễu).
            if (MinEdge(box) < MinSideFramePx)
            {
                continue;
            }

            boxes.Add(box);
        }

        // Step 7: stable overlay order — top-to-bottom, then left-to-right.
        // Bước 7: thứ tự overlay ổn định — từ trên xuống, rồi trái sang phải.
        boxes.Sort((a, b) =>
        {
            int byY = MinY(a).CompareTo(MinY(b));
            return byY != 0 ? byY : MinX(a).CompareTo(MinX(b));
        });
        return boxes;
    }

    // Steps 1+2 folded into one pass: a pixel is foreground iff prob > DetThresh; every
    // unvisited foreground pixel is flood-filled (8-neighbour) into one component.
    // Gộp bước 1+2 trong một lượt quét: pixel là foreground khi prob > DetThresh; mỗi pixel
    // foreground chưa thăm được flood-fill (8-láng giềng) thành một vùng.
    private static List<int[]> LabelComponents(float[] prob, int probW, int probH, float thresh)
    {
        int[] label = new int[prob.Length];
        var components = new List<int[]>();
        var stack = new Stack<int>();
        for (int seed = 0; seed < prob.Length; seed++)
        {
            if (prob[seed] <= thresh || label[seed] != 0)
            {
                continue;
            }

            int id = components.Count + 1;
            label[seed] = id;
            stack.Push(seed);
            var pixels = new List<int>();
            while (stack.Count > 0)
            {
                int pixel = stack.Pop();
                pixels.Add(pixel);
                int px = pixel % probW;
                int py = pixel / probW;
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0)
                        {
                            continue;
                        }

                        int nx = px + dx;
                        int ny = py + dy;
                        if ((uint)nx >= (uint)probW || (uint)ny >= (uint)probH)
                        {
                            continue;
                        }

                        int next = ny * probW + nx;
                        if (label[next] == 0 && prob[next] > thresh)
                        {
                            label[next] = id;
                            stack.Push(next);
                        }
                    }
                }
            }

            components.Add([.. pixels]);
        }

        return components;
    }

    // Andrew's monotone chain over the given points; collinear points are dropped. An empty
    // or 2-point result means a degenerate region (callers treat < 3 as skip).
    // Monotone chain của Andrew trên các điểm cho trước; bỏ điểm thẳng hàng. Kết quả rỗng hoặc
    // 2 điểm nghĩa là vùng suy biến (người gọi coi < 3 là bỏ).
    private static List<(double X, double Y)> ConvexHull(List<(double X, double Y)> points)
    {
        if (points.Count == 0)
        {
            return [];
        }

        points.Sort();
        int n = points.Count;
        var hull = new List<(double X, double Y)>(2 * n);
        foreach ((double x, double y) in points)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], (x, y)) <= 0)
            {
                hull.RemoveAt(hull.Count - 1);
            }

            hull.Add((x, y));
        }

        int stop = hull.Count + 1;
        for (int i = n - 2; i >= 0; i--)
        {
            (double x, double y) = points[i];
            while (hull.Count >= stop && Cross(hull[^2], hull[^1], (x, y)) <= 0)
            {
                hull.RemoveAt(hull.Count - 1);
            }

            hull.Add((x, y));
        }

        hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    private static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) =>
        (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    // Minimum-area enclosing rectangle by sweeping the hull's edge directions — the practical
    // rotating-calipers form: the min-area rect of a convex polygon always has one side
    // collinear with a hull edge, so the best over all edges is exact. Corners are ordered by
    // ascending angle around their centroid → clockwise on screen (y down); for axis-aligned
    // rects that is [top-left, top-right, bottom-right, bottom-left], the reference's
    // order_points_clockwise convention.
    // Hình chữ nhật bao diện tích nhỏ nhất bằng quét theo các hướng cạnh của hull — dạng
    // rotating-calipers thực dụng: min-area rect của polygon lồi luôn có một cạnh thẳng hàng
    // với cạnh hull, nên tốt nhất trên mọi cạnh là chính xác. Các góc sắp theo góc tăng dần
    // quanh trọng tâm → clockwise trên màn hình (y xuống); với rect thẳng cạnh đó là
    // [trên-trái, trên-phải, dưới-phải, dưới-trái], theo quy ước order_points_clockwise của
    // tham chiếu.
    private static (double X, double Y)[] MinAreaRect(List<(double X, double Y)> hull)
    {
        int n = hull.Count;
        double bestArea = double.MaxValue;
        double bUx = 0, bUy = 0, bVx = 0, bVy = 0;
        double bMinU = 0, bMaxU = 0, bMinV = 0, bMaxV = 0;
        for (int i = 0; i < n; i++)
        {
            (double ax, double ay) = hull[i];
            (double bx, double by) = hull[(i + 1) % n];
            double ex = bx - ax;
            double ey = by - ay;
            double length = Math.Sqrt(ex * ex + ey * ey);
            if (length <= 0)
            {
                continue;
            }

            double ux = ex / length;
            double uy = ey / length;
            double vx = -uy;
            double vy = ux;
            double minU = double.MaxValue, maxU = double.MinValue;
            double minV = double.MaxValue, maxV = double.MinValue;
            foreach ((double px, double py) in hull)
            {
                double u = px * ux + py * uy;
                double v = px * vx + py * vy;
                minU = Math.Min(minU, u);
                maxU = Math.Max(maxU, u);
                minV = Math.Min(minV, v);
                maxV = Math.Max(maxV, v);
            }

            double area = (maxU - minU) * (maxV - minV);
            if (area < bestArea)
            {
                bestArea = area;
                bUx = ux; bUy = uy; bVx = vx; bVy = vy;
                bMinU = minU; bMaxU = maxU; bMinV = minV; bMaxV = maxV;
            }
        }

        // Corner = position along the winning edge direction (U) plus along its perpendicular
        // (V): P = U*u + V*v.
        // Góc = vị trí theo hướng cạnh thắng (U) cộng theo pháp tuyến (V): P = U*u + V*v.
        (double X, double Y)[] corners =
        [
            (bUx * bMinU + bVx * bMinV, bUy * bMinU + bVy * bMinV),
            (bUx * bMaxU + bVx * bMinV, bUy * bMaxU + bVy * bMinV),
            (bUx * bMaxU + bVx * bMaxV, bUy * bMaxU + bVy * bMaxV),
            (bUx * bMinU + bVx * bMaxV, bUy * bMinU + bVy * bMaxV),
        ];
        return OrderClockwise(corners);
    }

    // Ascending angle around the centroid → consistent clockwise-on-screen order.
    // Góc tăng dần quanh trọng tâm → thứ tự clockwise-trên-màn-hình nhất quán.
    private static (double X, double Y)[] OrderClockwise((double X, double Y)[] points)
    {
        double cx = 0, cy = 0;
        foreach ((double x, double y) in points)
        {
            cx += x;
            cy += y;
        }

        cx /= points.Length;
        cy /= points.Length;
        double centerX = cx;
        double centerY = cy;
        Array.Sort(points, (a, b) =>
            Math.Atan2(a.Y - centerY, a.X - centerX).CompareTo(Math.Atan2(b.Y - centerY, b.X - centerX)));
        return points;
    }

    // DB unclip: expand the quad outward by L = unclipRatio * area / perimeter (the DB
    // paper's area-constrained expansion — exactly what the reference's unclip does with
    // pyclipper), using Clipper2's Round join, then re-fit a quad on the offset hull.
    // Returns null when the ratio is non-positive, the offset does not yield a single
    // polygon, or the hull is degenerate — the caller keeps the raw quad.
    // Unclip DB: nở quad ra ngoài theo L = unclipRatio * area / perimeter (công thức nở theo
    // ràng buộc diện tích của bài báo DB — đúng việc unclip của tham chiếu làm với pyclipper),
    // dùng Round join của Clipper2, rồi fit lại quad trên hull của kết quả offset. Trả về
    // null khi ratio không dương, offset không cho một polygon duy nhất, hoặc hull suy biến —
    // người gọi giữ quad thô.
    private static (double X, double Y)[]? Unclip((double X, double Y)[] quad, float ratio)
    {
        if (ratio <= 0f)
        {
            return null;
        }

        double shoelace = 0;
        double perimeter = 0;
        int n = quad.Length;
        for (int i = 0; i < n; i++)
        {
            (double ax, double ay) = quad[i];
            (double bx, double by) = quad[(i + 1) % n];
            shoelace += ax * by - bx * ay;
            perimeter += Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        }

        double area = Math.Abs(shoelace) / 2;
        if (area <= 0 || perimeter <= 0)
        {
            return null;
        }

        double distance = area * ratio / perimeter;
        var subject = new PathsD();
        var path = new PathD();
        foreach ((double x, double y) in quad)
        {
            path.Add(new PointD(x, y));
        }

        subject.Add(path);
        PathsD solution = Clipper.InflatePaths(subject, distance, JoinType.Round, EndType.Polygon, MiterLimit);
        if (solution.Count != 1 || solution[0].Count < 3)
        {
            return null;
        }

        var offsetPoints = new List<(double X, double Y)>(solution[0].Count);
        foreach (PointD point in solution[0])
        {
            offsetPoints.Add((point.x, point.y));
        }

        List<(double X, double Y)> hull = ConvexHull(offsetPoints);
        return hull.Count < 3 ? null : MinAreaRect(hull);
    }

    // Mean prob over the pixel centres inside the polygon — the reference's box_score_fast
    // (fill the box mask, average the probability map over it). 0 when the polygon covers no
    // pixel centre, which fails every positive box threshold.
    // Mean prob trên tâm các pixel nằm trong polygon — box_score_fast của tham chiếu (đổ mặt
    // nạ box, lấy trung bình prob map trên đó). 0 khi polygon không phủ tâm pixel nào, dù sao
    // cũng trượt mọi ngưỡng box dương.
    private static float MeanProbInside(float[] prob, int probW, int probH, (double X, double Y)[] poly)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        foreach ((double x, double y) in poly)
        {
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
        }

        int x0 = Math.Clamp((int)Math.Floor(minX), 0, probW - 1);
        int x1 = Math.Clamp((int)Math.Ceiling(maxX), 0, probW - 1);
        int y0 = Math.Clamp((int)Math.Floor(minY), 0, probH - 1);
        int y1 = Math.Clamp((int)Math.Ceiling(maxY), 0, probH - 1);

        double sum = 0;
        int count = 0;
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                if (PointInPolygon(x + 0.5, y + 0.5, poly))
                {
                    sum += prob[y * probW + x];
                    count++;
                }
            }
        }

        return count == 0 ? 0f : (float)(sum / count);
    }

    // Crossing-number point-in-polygon test; boundary points count as outside.
    // Kiểm điểm-nằm-trong-polygon bằng đếm số lần cắt cạnh; điểm trên biên coi như ngoài.
    private static bool PointInPolygon(double px, double py, (double X, double Y)[] poly)
    {
        bool inside = false;
        int n = poly.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            (double xi, double yi) = poly[i];
            (double xj, double yj) = poly[j];
            if ((yi > py) != (yj > py) && px < (xj - xi) * (py - yi) / (yj - yi) + xi)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    // Scale the quad from prob-map coordinates to original-frame pixels and clip every point
    // to [0, srcW] x [0, srcH] — the frame bound the overlay can draw.
    // Scale quad từ tọa độ prob map về pixel frame gốc và clip mỗi điểm vào
    // [0, srcW] x [0, srcH] — ranh giới frame mà overlay có thể vẽ.
    private static float[][] ScaleAndClip((double X, double Y)[] quad, double scaleX, double scaleY, int srcW, int srcH)
    {
        var box = new float[4][];
        for (int i = 0; i < 4; i++)
        {
            box[i] =
            [
                (float)Math.Clamp(quad[i].X * scaleX, 0.0, (double)srcW),
                (float)Math.Clamp(quad[i].Y * scaleY, 0.0, (double)srcH),
            ];
        }

        return box;
    }

    // Shortest edge of a polygon — the box's thinner side.
    // Cạnh ngắn nhất của polygon — cạnh mỏng hơn của box.
    private static double MinEdge((double X, double Y)[] points)
    {
        double min = double.MaxValue;
        for (int i = 0; i < points.Length; i++)
        {
            (double ax, double ay) = points[i];
            (double bx, double by) = points[(i + 1) % points.Length];
            min = Math.Min(min, Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay)));
        }

        return min;
    }

    private static double MinEdge(float[][] box)
    {
        double min = double.MaxValue;
        for (int i = 0; i < box.Length; i++)
        {
            float[] a = box[i];
            float[] b = box[(i + 1) % box.Length];
            double dx = a[0] - b[0];
            double dy = a[1] - b[1];
            min = Math.Min(min, Math.Sqrt(dx * dx + dy * dy));
        }

        return min;
    }

    private static float MinX(float[][] box)
    {
        float min = float.MaxValue;
        foreach (float[] point in box)
        {
            min = Math.Min(min, point[0]);
        }

        return min;
    }

    private static float MinY(float[][] box)
    {
        float min = float.MaxValue;
        foreach (float[] point in box)
        {
            min = Math.Min(min, point[1]);
        }

        return min;
    }
}
