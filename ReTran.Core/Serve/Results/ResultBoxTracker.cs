using System.Text;
using System.Text.Json.Nodes;

namespace ReTran.Core.Serve.Results;

/// <summary>
/// One normalized detector box supplied to a session result tracker.
/// Một box detector đã chuẩn hoá được cấp cho bộ theo dõi kết quả của phiên.
/// </summary>
/// <param name="Text">OCR text used for track matching. Text OCR dùng để khớp track.</param>
/// <param name="X">Normalized left edge. Cạnh trái đã chuẩn hoá.</param>
/// <param name="Y">Normalized top edge. Cạnh trên đã chuẩn hoá.</param>
/// <param name="W">Normalized width. Chiều rộng đã chuẩn hoá.</param>
/// <param name="H">Normalized height. Chiều cao đã chuẩn hoá.</param>
/// <param name="Source">Owning spot node retained for output shape. Spot gốc được giữ để bảo toàn hình dạng đầu ra.</param>
internal readonly record struct ResultBoxObservation(
    string Text,
    double X,
    double Y,
    double W,
    double H,
    JsonObject? Source = null);

/// <summary>
/// One stable box produced by a session result tracker.
/// Một box ổn định do bộ theo dõi kết quả của phiên tạo ra.
/// </summary>
/// <param name="Id">Stable track identity for this session. Định danh track ổn định trong phiên này.</param>
/// <param name="Text">Text associated with the track. Text gắn với track.</param>
/// <param name="X">Pre-rounding smoothed left edge. Cạnh trái đã làm mượt, chưa làm tròn.</param>
/// <param name="Y">Pre-rounding smoothed top edge. Cạnh trên đã làm mượt, chưa làm tròn.</param>
/// <param name="W">Pre-rounding smoothed width. Chiều rộng đã làm mượt, chưa làm tròn.</param>
/// <param name="H">Pre-rounding smoothed height. Chiều cao đã làm mượt, chưa làm tròn.</param>
/// <param name="Source">Spot node used to build the output. Spot được dùng để dựng đầu ra.</param>
/// <param name="Snapped">True when this cycle replaced smoothed geometry with a snap. Đúng khi chu kỳ này thay geometry đã làm mượt bằng một cú snap.</param>
internal readonly record struct TrackedResultBox(
    int Id,
    string Text,
    double X,
    double Y,
    double W,
    double H,
    JsonObject? Source,
    bool Snapped = false);

/// <summary>
/// Matches detector boxes across frames in one composer session and smooths their geometry.
/// Khớp các box detector giữa các khung trong một phiên composer và làm mượt geometry của chúng.
/// </summary>
internal sealed class ResultBoxTracker
{
    internal const int SampleWindow = 5;
    internal const double EmaAlpha = 0.10d;
    internal const int MissGraceCycles = 3;
    internal const double MinIoU = 0.12d;
    internal const double TextSimilarity = 0.80d;
    internal const double SnapCenterDistanceRatio = 0.04d;
    internal const double SnapSizeRatio = 0.30d;

    private readonly List<Track> _tracks = [];
    private int _nextTrackId = 1;

    /// <summary>
    /// Matches one frame of normalized observations and returns visible stable boxes.
    /// Khớp một khung observation đã chuẩn hoá và trả về các box ổn định đang hiển thị.
    /// </summary>
    /// <param name="observations">Current normalized boxes in detector order. Các box hiện tại đã chuẩn hoá theo thứ tự detector.</param>
    /// <returns>Current boxes first, then boxes retained only by miss grace. Box hiện tại trước, rồi box chỉ được giữ nhờ thời gian ân hạn.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="observations"/> is null. Ném khi <paramref name="observations"/> là null.</exception>
    /// <exception cref="ArgumentException">Thrown when a box has non-finite or non-positive geometry. Ném khi box có geometry không hữu hạn hoặc không dương.</exception>
    internal IReadOnlyList<TrackedResultBox> Update(IReadOnlyList<ResultBoxObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        foreach (ResultBoxObservation observation in observations)
            Validate(observation);

        var current = new List<TrackedResultBox>(observations.Count);
        var used = new bool[_tracks.Count + observations.Count];
        int existingTrackCount = _tracks.Count;
        for (int observationIndex = 0; observationIndex < observations.Count; observationIndex++)
        {
            ResultBoxObservation observation = observations[observationIndex];
            int best = -1;
            double bestScore = 0d;
            for (int trackIndex = 0; trackIndex < _tracks.Count; trackIndex++)
            {
                if (used[trackIndex]) continue;
                Track track = _tracks[trackIndex];
                double similarity = TextSimilarityScore(track.Text, observation.Text);
                if (similarity < TextSimilarity) continue;
                double iou = IoU(track, observation);
                if (iou < MinIoU) continue;
                if (CenterDistance(track, observation) >
                    SnapCenterDistanceRatio * Diagonal(observation.W, observation.H)) continue;
                if (SizeRatio(track.SmoothedW, observation.W) > SnapSizeRatio
                    || SizeRatio(track.SmoothedH, observation.H) > SnapSizeRatio) continue;

                double score = similarity * iou;
                if (score <= bestScore) continue;
                best = trackIndex;
                bestScore = score;
            }

            if (best < 0)
            {
                int snapIndex = -1;
                double nearestCenterDistance = double.PositiveInfinity;
                for (int trackIndex = 0; trackIndex < existingTrackCount; trackIndex++)
                {
                    if (used[trackIndex]) continue;
                    Track candidate = _tracks[trackIndex];
                    if (TextSimilarityScore(candidate.Text, observation.Text) < TextSimilarity) continue;
                    if (SizeRatio(candidate.SmoothedW, observation.W) > SnapSizeRatio
                        || SizeRatio(candidate.SmoothedH, observation.H) > SnapSizeRatio) continue;

                    double centerDistance = CenterDistance(candidate, observation);
                    if (centerDistance <= SnapCenterDistanceRatio * Diagonal(observation.W, observation.H)
                        || centerDistance >= nearestCenterDistance) continue;
                    snapIndex = trackIndex;
                    nearestCenterDistance = centerDistance;
                }

                if (snapIndex >= 0)
                {
                    Track snapped = _tracks[snapIndex];
                    used[snapIndex] = true;
                    snapped.MissingCycles = 0;
                    snapped.Text = observation.Text;
                    snapped.SmoothedX = observation.X;
                    snapped.SmoothedY = observation.Y;
                    snapped.SmoothedW = observation.W;
                    snapped.SmoothedH = observation.H;
                    snapped.Samples.Clear();
                    snapped.Samples.Add(Clone(observation));
                    current.Add(Result(snapped, observation, snapped: true));
                    continue;
                }
            }

            if (best < 0)
            {
                Track created = new(_nextTrackId++, observation.Text, observation)
                {
                    SmoothedX = observation.X,
                    SmoothedY = observation.Y,
                    SmoothedW = observation.W,
                    SmoothedH = observation.H,
                };
                created.Samples.Add(Clone(observation));
                _tracks.Add(created);
                used[_tracks.Count - 1] = true;
                current.Add(Result(created, observation));
                continue;
            }

            Track matched = _tracks[best];
            used[best] = true;
            matched.MissingCycles = 0;
            matched.Text = observation.Text;
            matched.Samples.Add(Clone(observation));
            while (matched.Samples.Count > SampleWindow)
                matched.Samples.RemoveAt(0);

            if (matched.Samples.Count < SampleWindow)
            {
                (double MedianX, double MedianY, double MedianW, double MedianH) = Median(matched.Samples);
                matched.SmoothedX = MedianX;
                matched.SmoothedY = MedianY;
                matched.SmoothedW = MedianW;
                matched.SmoothedH = MedianH;
            }
            else
            {
                matched.SmoothedX = EmaAlpha * observation.X + (1d - EmaAlpha) * matched.SmoothedX;
                matched.SmoothedY = EmaAlpha * observation.Y + (1d - EmaAlpha) * matched.SmoothedY;
                matched.SmoothedW = EmaAlpha * observation.W + (1d - EmaAlpha) * matched.SmoothedW;
                matched.SmoothedH = EmaAlpha * observation.H + (1d - EmaAlpha) * matched.SmoothedH;
            }

            current.Add(Result(matched, observation));
        }

        for (int index = _tracks.Count - 1; index >= 0; index--)
        {
            if (used[index]) continue;
            Track track = _tracks[index];
            track.MissingCycles++;
            if (track.MissingCycles > MissGraceCycles)
            {
                _tracks.RemoveAt(index);
                continue;
            }

            current.Add(new TrackedResultBox(
                track.Id,
                track.Text,
                track.SmoothedX,
                track.SmoothedY,
                track.SmoothedW,
                track.SmoothedH,
                track.LastSource));
        }

        return current;
    }

    private static void Validate(ResultBoxObservation observation)
    {
        if (!double.IsFinite(observation.X) || !double.IsFinite(observation.Y)
            || !double.IsFinite(observation.W) || !double.IsFinite(observation.H)
            || observation.W <= 0d || observation.H <= 0d)
            throw new ArgumentException("A result box contains non-finite or non-positive geometry.", nameof(observation));
    }

    private static ResultBoxObservation Clone(ResultBoxObservation observation) => new(
        observation.Text,
        observation.X,
        observation.Y,
        observation.W,
        observation.H,
        observation.Source);

    private static TrackedResultBox Result(
        Track track, ResultBoxObservation observation, bool snapped = false)
    {
        track.LastSource = observation.Source;
        return new TrackedResultBox(
            track.Id,
            observation.Text,
            track.SmoothedX,
            track.SmoothedY,
            track.SmoothedW,
            track.SmoothedH,
            observation.Source,
            snapped);
    }

    private static (double X, double Y, double W, double H) Median(IReadOnlyList<ResultBoxObservation> samples)
    {
        return (
            MedianAxis(samples, static sample => sample.X),
            MedianAxis(samples, static sample => sample.Y),
            MedianAxis(samples, static sample => sample.W),
            MedianAxis(samples, static sample => sample.H));
    }

    private static double MedianAxis(
        IReadOnlyList<ResultBoxObservation> samples,
        Func<ResultBoxObservation, double> selector)
    {
        double[] values = new double[samples.Count];
        for (int index = 0; index < samples.Count; index++) values[index] = selector(samples[index]);
        Array.Sort(values);
        return values[(values.Length - 1) / 2];
    }

    private static double TextSimilarityScore(string left, string right)
    {
        string normalizedLeft = NormalizeText(left);
        string normalizedRight = NormalizeText(right);
        if (normalizedLeft.Length == 0 || normalizedRight.Length == 0)
            return normalizedLeft.Length == normalizedRight.Length ? 1d : 0d;
        if (normalizedLeft == normalizedRight)
            return 1d;

        int lengthDifference = Math.Abs(normalizedLeft.Length - normalizedRight.Length);
        int maximumLength = Math.Max(normalizedLeft.Length, normalizedRight.Length);
        if (lengthDifference / (double)maximumLength > 1d - TextSimilarity)
            return 0d;

        int distance = LevenshteinDistance(normalizedLeft, normalizedRight);
        return 1d - distance / (double)maximumLength;
    }

    private static string NormalizeText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var builder = new StringBuilder(text.Length);
        bool previousWhitespace = false;
        foreach (char character in text.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                previousWhitespace = true;
                continue;
            }

            if (previousWhitespace && builder.Length > 0) builder.Append(' ');
            previousWhitespace = false;
            builder.Append(char.ToLowerInvariant(character));
        }

        return builder.ToString();
    }

    private static int LevenshteinDistance(string left, string right)
    {
        int[] previous = new int[right.Length + 1];
        int[] current = new int[right.Length + 1];
        for (int column = 0; column <= right.Length; column++) previous[column] = column;

        for (int row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            for (int column = 1; column <= right.Length; column++)
            {
                int substitution = previous[column - 1] + (left[row - 1] == right[column - 1] ? 0 : 1);
                int insertion = current[column - 1] + 1;
                int deletion = previous[column] + 1;
                current[column] = Math.Min(substitution, Math.Min(insertion, deletion));
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }

    private static double IoU(Track track, ResultBoxObservation observation)
    {
        double left = Math.Max(track.SmoothedX, observation.X);
        double top = Math.Max(track.SmoothedY, observation.Y);
        double right = Math.Min(track.SmoothedX + track.SmoothedW, observation.X + observation.W);
        double bottom = Math.Min(track.SmoothedY + track.SmoothedH, observation.Y + observation.H);
        double intersection = Math.Max(0d, right - left) * Math.Max(0d, bottom - top);
        double union = track.SmoothedW * track.SmoothedH
            + observation.W * observation.H
            - intersection;
        return union <= 0d ? 0d : intersection / union;
    }

    private static double CenterDistance(Track track, ResultBoxObservation observation)
    {
        double dx = (track.SmoothedX + track.SmoothedW / 2d) - (observation.X + observation.W / 2d);
        double dy = (track.SmoothedY + track.SmoothedH / 2d) - (observation.Y + observation.H / 2d);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double Diagonal(double width, double height) => Math.Sqrt(width * width + height * height);

    private static double SizeRatio(double left, double right)
    {
        double maximum = Math.Max(left, right);
        return maximum <= 0d ? double.PositiveInfinity : Math.Abs(left - right) / maximum;
    }

    private sealed class Track(int id, string text, ResultBoxObservation initial)
    {
        public int Id { get; } = id;
        public string Text { get; set; } = text;
        public double SmoothedX { get; set; } = initial.X;
        public double SmoothedY { get; set; } = initial.Y;
        public double SmoothedW { get; set; } = initial.W;
        public double SmoothedH { get; set; } = initial.H;
        public int MissingCycles { get; set; }
        public JsonObject? LastSource { get; set; } = initial.Source;
        public List<ResultBoxObservation> Samples { get; } = [];
    }
}
