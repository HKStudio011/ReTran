using System.Text.Json.Nodes;
using ReTran.Core.Capture;

namespace ReTran.Core.Serve.Results;

/// <summary>
/// Composes one captured OCR frame into a stable result payload for a session.
/// Ghép một khung OCR đã chụp thành payload kết quả ổn định cho một phiên.
/// </summary>
public interface IResultFrameComposer
{
    /// <summary>
    /// Stabilizes spot geometry while preserving the pipeline result shape.
    /// Ổn định geometry của các spot đồng thời bảo toàn hình dạng kết quả pipeline.
    /// </summary>
    /// <param name="frame">Captured frame that owns the coordinate space. Khung đã chụp sở hữu hệ toạ độ.</param>
    /// <param name="spotResult">Pipeline result with a <c>spots</c> array. Kết quả pipeline có mảng <c>spots</c>.</param>
    /// <param name="options">Composition options for this session frame. Tùy chọn ghép cho khung của phiên này.</param>
    /// <returns>A new result object with stabilized, 1/1000-rounded geometry and optional validated colors. Một object mới với geometry đã ổn định, làm tròn 1/1000 và màu đã kiểm tra tùy chọn.</returns>
    /// <exception cref="ArgumentNullException">Thrown when a reference parameter is null. Ném khi tham số tham chiếu nào đó là null.</exception>
    JsonObject Compose(Frame frame, JsonObject spotResult, ResultCompositionOptions options);
}

/// <summary>
/// Options for one result composition.
/// Tùy chọn cho một lần ghép kết quả.
/// </summary>
/// <param name="AdaptiveStyle">Whether this session samples game-matched result colors from the captured frame. Phiên này có lấy màu kết quả bám game từ khung đã chụp hay không.</param>
/// <param name="Stabilization">Reserved extension point; T007 uses the recorded internal constants. Điểm mở rộng để dành; T007 dùng các hằng số nội bộ đã ghi nhận.</param>
public sealed record ResultCompositionOptions(
    bool AdaptiveStyle,
    ResultStabilizationOptions? Stabilization = null);

/// <summary>
/// Reserved stabilization options carrier; T007 keeps tuning values internal.
/// Kiểu chứa tùy chọn ổn định để dành; T007 giữ các giá trị tinh chỉnh ở nội bộ.
/// </summary>
public sealed record ResultStabilizationOptions;

/// <summary>
/// Session-scoped result composer backed by one box tracker.
/// Composer kết quả phạm vi phiên dựa trên một bộ theo dõi box.
/// </summary>
public sealed class ResultFrameComposer : IResultFrameComposer
{
    private const double RoundDenominator = 1000d;
    private readonly ResultBoxTracker _tracker = new();
    private readonly GameResultStyleSampler _styleSampler = new();

    /// <summary>
    /// Creates a composer whose tracks begin empty and never outlive this instance.
    /// Tạo composer có danh sách track bắt đầu rỗng và không sống lâu hơn instance này.
    /// </summary>
    public ResultFrameComposer()
    {
    }

    /// <inheritdoc/>
    public JsonObject Compose(Frame frame, JsonObject spotResult, ResultCompositionOptions options)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(spotResult);
        ArgumentNullException.ThrowIfNull(options);

        JsonObject composed = (JsonObject)spotResult.DeepClone();
        if (composed["spots"] is not JsonArray spots)
            return composed;

        var observations = new List<ResultBoxObservation>(spots.Count);
        var currentSources = new HashSet<JsonObject>(ReferenceComparer.Instance);
        foreach (JsonNode? node in spots)
        {
            if (node is not JsonObject spot)
                continue;

            string text = ReadText(spot["text"]);
            (double X, double Y, double W, double H) = SpotGeometry.NormalizeQuad(
                spot["box"] as JsonArray, frame.Width, frame.Height);
            if (string.IsNullOrWhiteSpace(text)
                || !double.IsFinite(X) || !double.IsFinite(Y)
                || !double.IsFinite(W) || !double.IsFinite(H)
                || W <= 0d || H <= 0d)
                continue;

            observations.Add(new ResultBoxObservation(text, X, Y, W, H, spot));
            currentSources.Add(spot);
        }

        IReadOnlyList<TrackedResultBox> tracked = _tracker.Update(observations);
        var bySource = new Dictionary<JsonObject, TrackedResultBox>(ReferenceComparer.Instance);
        Dictionary<int, GameResultStyle>? styles = null;
        if (options.AdaptiveStyle)
        {
            styles = new Dictionary<int, GameResultStyle>(tracked.Count);
            foreach (TrackedResultBox result in tracked)
            {
                GameResultStyle? style = _styleSampler.Sample(
                    frame, result.Id, result.X, result.Y, result.W, result.H, result.Snapped);
                if (style is not null) styles[result.Id] = style.Value;
            }
            _styleSampler.Retain(tracked.Select(static result => result.Id));
        }
        foreach (TrackedResultBox result in tracked)
        {
            if (result.Source is not null)
                bySource[result.Source] = result;
        }

        foreach (JsonNode? node in spots.ToArray())
        {
            if (node is not JsonObject spot)
                continue;

            RemoveColorFields(spot);
            if (bySource.TryGetValue(spot, out TrackedResultBox result))
            {
                spot["box"] = RoundedBox(result, frame.Width, frame.Height);
                ApplyStyle(spot, styles, result.Id);
            }
        }

        foreach (TrackedResultBox result in tracked)
        {
            if (result.Source is null || currentSources.Contains(result.Source))
                continue;
            JsonObject retained = result.Source?.DeepClone().AsObject() ?? new JsonObject
            {
                ["text"] = result.Text,
            };
            retained["box"] = RoundedBox(result, frame.Width, frame.Height);
            RemoveColorFields(retained);
            ApplyStyle(retained, styles, result.Id);
            spots.Add(retained);
        }

        return composed;
    }

    private static void ApplyStyle(
        JsonObject spot, Dictionary<int, GameResultStyle>? styles, int trackId)
    {
        if (styles is null || !styles.TryGetValue(trackId, out GameResultStyle style)) return;
        spot["backgroundColor"] = style.BackgroundColor;
        spot["textColor"] = style.TextColor;
    }

    private static void RemoveColorFields(JsonObject spot)
    {
        spot.Remove("backgroundColor");
        spot.Remove("textColor");
    }

    private static JsonArray RoundedBox(TrackedResultBox box, int frameWidth, int frameHeight)
    {
        double x = Round(box.X) * frameWidth;
        double y = Round(box.Y) * frameHeight;
        double right = (Round(box.X) + Round(box.W)) * frameWidth;
        double bottom = (Round(box.Y) + Round(box.H)) * frameHeight;
        return
        [
            new JsonArray(x, y),
            new JsonArray(right, y),
            new JsonArray(right, bottom),
            new JsonArray(x, bottom),
        ];
    }

    private static double Round(double value) =>
        Math.Round(value * RoundDenominator, MidpointRounding.AwayFromZero) / RoundDenominator;

    private static string ReadText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out string? text) && text is not null
            ? text
            : string.Empty;

    private sealed class ReferenceComparer : IEqualityComparer<JsonObject>
    {
        internal static readonly ReferenceComparer Instance = new();

        public bool Equals(JsonObject? left, JsonObject? right) => ReferenceEquals(left, right);

        public int GetHashCode(JsonObject obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
