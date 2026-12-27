using System.Globalization;
using ReTran.Core.Capture;

namespace ReTran.Core.Serve.Results;

/// <summary>
/// One validated game-matched result color pair.
/// Một cặp màu kết quả bám game đã được kiểm tra.
/// </summary>
/// <param name="BackgroundColor">Six-digit <c>#RRGGBB</c> background color. Màu nền <c>#RRGGBB</c> sáu chữ số.</param>
/// <param name="TextColor">Six-digit <c>#RRGGBB</c> text color. Màu chữ <c>#RRGGBB</c> sáu chữ số.</param>
internal readonly record struct GameResultStyle(string BackgroundColor, string TextColor)
{
    /// <summary>
    /// Whether the value is exactly a six-digit <c>#RRGGBB</c> color.
    /// Giá trị có đúng dạng màu <c>#RRGGBB</c> sáu chữ số hay không.
    /// </summary>
    /// <param name="value">Candidate color, or <see langword="null"/>. Màu ứng viên, hoặc <see langword="null"/>.</param>
    /// <returns>True for a syntactically valid RGB color; true khi màu RGB hợp lệ về cú pháp.</returns>
    internal static bool IsValidColor(string? value)
    {
        if (value is null || value.Length != 7 || value[0] != '#') return false;
        for (int index = 1; index < value.Length; index++)
            if (!Uri.IsHexDigit(value[index])) return false;
        return true;
    }
}

/// <summary>
/// Samples contrast-safe result colors from a captured frame and caches them by stable track id.
/// Lấy màu kết quả an toàn về tương phản từ khung đã chụp và lưu cache theo id track ổn định.
/// </summary>
internal sealed class GameResultStyleSampler
{
    internal const int RefreshCycles = 10;
    internal const int RingThickness = 4;
    internal const int MaxSamples = 256;
    internal const double MinimumForegroundDistance = 0.12d;
    internal const double MinimumContrast = 4.5d;
    private const double MaximumBackgroundDeviation = 24d;

    private readonly Dictionary<int, CacheEntry> _cache = [];

    /// <summary>Number of tracks currently retained by the session cache. Số track hiện được cache của phiên giữ.</summary>
    internal int CachedTrackCount => _cache.Count;

    /// <summary>
    /// Samples or reuses the color pair for one stable track.
    /// Lấy hoặc dùng lại cặp màu cho một track ổn định.
    /// </summary>
    /// <param name="frame">Captured BGRA frame that owns every sampled pixel. Khung BGRA đã chụp sở hữu mọi pixel được lấy mẫu.</param>
    /// <param name="trackId">Stable track identity used as the cache key. Định danh track ổn định dùng làm khóa cache.</param>
    /// <param name="x">Normalized stable box left edge. Cạnh trái đã chuẩn hoá của box ổn định.</param>
    /// <param name="y">Normalized stable box top edge. Cạnh trên đã chuẩn hoá của box ổn định.</param>
    /// <param name="w">Normalized stable box width. Chiều rộng đã chuẩn hoá của box ổn định.</param>
    /// <param name="h">Normalized stable box height. Chiều cao đã chuẩn hoá của box ổn định.</param>
    /// <param name="snapped">Whether the tracker snapped this track and must refresh its style immediately. Track có bị snap hay không; có thì phải refresh style ngay.</param>
    /// <returns>The validated pair, or <see langword="null"/> when sampling must fall back. Cặp màu đã kiểm tra, hoặc <see langword="null"/> khi phải fallback.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="frame"/> is null. Ném khi <paramref name="frame"/> là null.</exception>
    internal GameResultStyle? Sample(
        Frame frame, int trackId, double x, double y, double w, double h, bool snapped)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (_cache.TryGetValue(trackId, out CacheEntry? entry) && !snapped)
        {
            entry.Cycles++;
            if (entry.Cycles < RefreshCycles) return entry.Style;
        }

        GameResultStyle? style = SampleCore(frame, x, y, w, h);
        _cache[trackId] = new CacheEntry(style);
        return style;
    }

    /// <summary>
    /// Removes cached styles for tracks that are no longer active in this session.
    /// Xóa style đã cache của các track không còn hoạt động trong phiên này.
    /// </summary>
    /// <param name="activeTrackIds">Current stable track identities. Định danh track ổn định hiện tại.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="activeTrackIds"/> is null. Ném khi <paramref name="activeTrackIds"/> là null.</exception>
    internal void Retain(IEnumerable<int> activeTrackIds)
    {
        ArgumentNullException.ThrowIfNull(activeTrackIds);
        if (_cache.Count == 0) return;
        HashSet<int> active = new(activeTrackIds);
        List<int> stale = [];
        foreach (int trackId in _cache.Keys)
            if (!active.Contains(trackId)) stale.Add(trackId);
        foreach (int trackId in stale) _cache.Remove(trackId);
    }

    private static GameResultStyle? SampleCore(Frame frame, double x, double y, double w, double h)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(w) || !double.IsFinite(h)
            || w <= 0d || h <= 0d || frame.Pixels.Length != frame.Width * frame.Height * 4)
            return null;

        int left = Clamp((int)Math.Floor(x * frame.Width), 0, frame.Width - 1);
        int top = Clamp((int)Math.Floor(y * frame.Height), 0, frame.Height - 1);
        int right = Clamp((int)Math.Ceiling((x + w) * frame.Width) - 1, left, frame.Width - 1);
        int bottom = Clamp((int)Math.Ceiling((y + h) * frame.Height) - 1, top, frame.Height - 1);
        if (right < left || bottom < top) return null;

        List<Pixel> ring = SampleRegion(
            frame,
            Math.Max(0, left - RingThickness), Math.Max(0, top - RingThickness),
            Math.Min(frame.Width - 1, right + RingThickness),
            Math.Min(frame.Height - 1, bottom + RingThickness),
            left, top, right, bottom, includeOutsideBox: true);
        Pixel? background = Median(ring);
        if (background is null || !IsUniform(ring, background.Value)) return null;

        List<Pixel> inside = SampleRegion(
            frame, left, top, right, bottom,
            left, top, right, bottom, includeOutsideBox: false);
        double backgroundLuminance = Luminance(background.Value);
        Pixel? foreground = SelectForeground(inside, backgroundLuminance);
        if (foreground is null) return null;

        double foregroundLuminance = Luminance(foreground.Value);
        if (Contrast(backgroundLuminance, foregroundLuminance) < MinimumContrast) return null;
        return new GameResultStyle(Format(background.Value), Format(foreground.Value));
    }

    /// <summary>
    /// Returns the bounded grid stride used for one sampling region.
    /// Trả về grid stride có giới hạn cho một vùng lấy mẫu.
    /// </summary>
    /// <param name="regionWidth">Region width in pixels. Chiều rộng vùng tính theo pixel.</param>
    /// <param name="regionHeight">Region height in pixels. Chiều cao vùng tính theo pixel.</param>
    /// <returns>A stride of at least 1 whose grid stays within the sampled-pixel budget. Stride ít nhất 1 với grid nằm trong ngân sách mẫu.</returns>
    internal static int SamplingStep(int regionWidth, int regionHeight)
    {
        long area = (long)regionWidth * regionHeight;
        return Math.Max(1, (int)Math.Ceiling(Math.Sqrt(area / (double)MaxSamples)));
    }

    private static List<Pixel> SampleRegion(
        Frame frame, int regionLeft, int regionTop, int regionRight, int regionBottom,
        int left, int top, int right, int bottom, bool includeOutsideBox)
    {
        int spanX = regionRight - regionLeft + 1;
        int spanY = regionBottom - regionTop + 1;
        int step = SamplingStep(spanX, spanY);
        var samples = new List<Pixel>(MaxSamples);
        for (int y = regionTop; y <= regionBottom && samples.Count < MaxSamples; y += step)
        {
            for (int x = regionLeft; x <= regionRight && samples.Count < MaxSamples; x += step)
            {
                // Cell-index offsets cover every phase, including periods that divide the stride.
                int cellX = (x - regionLeft) / step;
                int cellY = (y - regionTop) / step;
                int sampleX = regionLeft + ((x - regionLeft + Jitter(cellX, cellY, step, 0)) % spanX);
                int sampleY = regionTop + ((y - regionTop + Jitter(cellX, cellY, step, 1)) % spanY);
                bool outsideBox = sampleX < left || sampleX > right || sampleY < top || sampleY > bottom;
                if (includeOutsideBox ? !outsideBox : outsideBox) continue;
                samples.Add(Read(frame, sampleX, sampleY));
            }
        }

        return samples;
    }

    private static int Jitter(int cellX, int cellY, int step, int salt)
    {
        if (step <= 1) return 0;
        return salt == 0 ? cellX % step : cellY % step;
    }

    private static Pixel Read(Frame frame, int x, int y)
    {
        int offset = (y * frame.Width + x) * 4;
        return new Pixel(frame.Pixels[offset], frame.Pixels[offset + 1], frame.Pixels[offset + 2]);
    }

    private static Pixel? Median(List<Pixel> samples)
    {
        if (samples.Count == 0) return null;
        return new Pixel(
            MedianChannel(samples, static pixel => pixel.B),
            MedianChannel(samples, static pixel => pixel.G),
            MedianChannel(samples, static pixel => pixel.R));
    }

    private static byte MedianChannel(List<Pixel> samples, Func<Pixel, byte> selector)
    {
        byte[] values = new byte[samples.Count];
        for (int index = 0; index < samples.Count; index++) values[index] = selector(samples[index]);
        Array.Sort(values);
        return values[values.Length / 2];
    }

    private static bool IsUniform(List<Pixel> samples, Pixel median)
    {
        if (samples.Count < 4) return false;
        double[] deviations = [0d, 0d, 0d];
        foreach (Pixel pixel in samples)
        {
            deviations[0] += Math.Abs(pixel.B - median.B);
            deviations[1] += Math.Abs(pixel.G - median.G);
            deviations[2] += Math.Abs(pixel.R - median.R);
        }

        return deviations[0] / samples.Count <= MaximumBackgroundDeviation
            && deviations[1] / samples.Count <= MaximumBackgroundDeviation
            && deviations[2] / samples.Count <= MaximumBackgroundDeviation;
    }

    private static Pixel? SelectForeground(List<Pixel> samples, double backgroundLuminance)
    {
        if (samples.Count < 3) return null;
        var darker = new List<Pixel>();
        var lighter = new List<Pixel>();
        foreach (Pixel pixel in samples)
        {
            double distance = Luminance(pixel) - backgroundLuminance;
            if (distance <= -MinimumForegroundDistance) darker.Add(pixel);
            else if (distance >= MinimumForegroundDistance) lighter.Add(pixel);
        }

        Pixel? dark = darker.Count >= 3 ? Median(darker) : null;
        Pixel? light = lighter.Count >= 3 ? Median(lighter) : null;
        double darkDistance = dark is null ? 0d : Math.Abs(Luminance(dark.Value) - backgroundLuminance);
        double lightDistance = light is null ? 0d : Math.Abs(Luminance(light.Value) - backgroundLuminance);
        if (darkDistance >= lightDistance) return dark;
        return light;
    }

    private static double Luminance(Pixel color) =>
        0.2126d * Linear(color.R) + 0.7152d * Linear(color.G) + 0.0722d * Linear(color.B);

    private static double Linear(byte value)
    {
        double normalized = value / 255d;
        return normalized <= 0.03928d
            ? normalized / 12.92d
            : Math.Pow((normalized + 0.055d) / 1.055d, 2.4d);
    }

    private static double Contrast(double left, double right)
    {
        double lighter = Math.Max(left, right);
        double darker = Math.Min(left, right);
        return (lighter + 0.05d) / (darker + 0.05d);
    }

    private static string Format(Pixel color) => string.Create(
        CultureInfo.InvariantCulture,
        $"#{color.R:X2}{color.G:X2}{color.B:X2}");

    private static int Clamp(int value, int min, int max) => Math.Min(max, Math.Max(min, value));

    private sealed class CacheEntry(GameResultStyle? style)
    {
        public GameResultStyle? Style { get; } = style;
        public int Cycles { get; set; } = 1;
    }

    private readonly record struct Pixel(byte B, byte G, byte R);
}