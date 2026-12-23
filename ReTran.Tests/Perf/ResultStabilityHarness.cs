using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReTran.Core.Capture;
using ReTran.Core.Serve;
using ReTran.Core.Serve.Results;
using CaptureFrame = ReTran.Core.Capture.Frame;
using Brush = System.Drawing.Brush;
using Color = System.Drawing.Color;
using Font = System.Drawing.Font;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace ReTran.Tests.Perf;

/// <summary>
/// Deterministic result-stability harness for detector-box jitter, duplicate text, moving text, annotation cost and Release 2 composer cost.
/// Harness xác định đo jitter box detector, text trùng, text chuyển động, chi phí annotate và chi phí composer Release 2.
/// </summary>
public sealed class ResultStabilityHarness
{
    internal const int FrameWidth = 1920;
    internal const int FrameHeight = 1080;
    internal const int StaticFrameCount = 25;
    internal const int MovingFrameCount = 25;
    internal const int DuplicateFrameCount = 25;
    internal const int AnnotateBoxCount = 60;
    internal const int AnnotateWarmupCount = 3;
    internal const int AnnotateSampleCount = 20;
    internal const string StaticText = "RETRAN T006 STATIC RESULT";
    internal const string MovingText = "RETRAN T006 MOVING RESULT";
    internal const string DuplicateText = "RETRAN T006 DUPLICATE RESULT";
    internal const double MovingStepXPixels = 16d;

    private const double BaseX = 320d;
    private const double BaseY = 240d;
    private const double BaseW = 640d;
    private const double BaseH = 96d;
    private const double MovingY = 320d;
    private const double MovingW = 320d;
    private const double MovingH = 64d;
    private const double DuplicateLeftX = 160d;
    private const double DuplicateRightX = 1120d;
    private const double DuplicateY = 240d;
    private const double DuplicateW = 480d;
    private const double DuplicateH = 80d;

    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    /// <summary>Final T007 constants. EmaAlpha was lowered after the recorded static-X p95 failure; SnapCenterDistanceRatio was lowered after the separate 16 px moving-lag failure recorded with alpha 0.10 and threshold 0.18.</summary>
    /// <summary>Hằng số T007 cuối cùng. EmaAlpha được hạ sau lỗi p95 tĩnh-X đã ghi nhận; SnapCenterDistanceRatio được hạ sau lỗi moving-lag riêng của bước 16 px, ghi nhận với alpha 0.10 và ngưỡng 0.18.</summary>
    internal static CandidateStabilityConstants Candidates { get; } = new(
        SampleWindow: 5,
        EmaAlpha: 0.10,
        MissGraceCycles: 3,
        MinIoU: 0.12,
        TextSimilarity: 0.80,
        SnapCenterDistanceRatio: 0.04,
        SnapSizeRatio: 0.30,
        NormalizedRoundDenominator: 1000);

    [Fact]
    public void Fixtures_AreDeterministicAndHaveRequiredShapes()
    {
        IReadOnlyList<DetectorFrame> staticFirst = CreateStaticFrames();
        IReadOnlyList<DetectorFrame> staticSecond = CreateStaticFrames();
        IReadOnlyList<MovingDetectorFrame> moving = CreateMovingFrames();
        IReadOnlyList<DetectorFrame> duplicate = CreateDuplicateFrames();

        Assert.Equal(JsonSerializer.Serialize(staticFirst), JsonSerializer.Serialize(staticSecond));
        Assert.Equal(StaticFrameCount, staticFirst.Count);
        Assert.Equal(MovingFrameCount, moving.Count);
        Assert.Equal(DuplicateFrameCount, duplicate.Count);
        Assert.All(staticFirst, frame =>
        {
            DetectorSpot spot = Assert.Single(frame.Spots);
            Assert.Equal(StaticText, spot.Text);
        });
        Assert.All(duplicate, frame =>
        {
            Assert.Equal(2, frame.Spots.Count);
            Assert.Equal(DuplicateText, frame.Spots[0].Text);
            Assert.Equal(DuplicateText, frame.Spots[1].Text);
        });
        Assert.Equal(
            MovingStepXPixels,
            moving[1].TruthCenterXPixels - moving[0].TruthCenterXPixels,
            6);
    }

    [Fact]
    public void Baseline_MeasuresAndWritesRequiredEvidence()
    {
        string evidenceRoot = Environment.GetEnvironmentVariable("RETRAN_T006_EVIDENCE")
            ?? Path.Combine(Path.GetTempPath(), $"retran-result-stability-{Guid.NewGuid():N}");
        Directory.CreateDirectory(evidenceRoot);

        if (string.Equals(
                Environment.GetEnvironmentVariable("RETRAN_T010_ORDERED"),
                "ordered",
                StringComparison.Ordinal))
        {
            string protocolPath = Path.Combine(evidenceRoot, "result-stability-t010-protocol.json");
            ResultStabilityProtocolReport protocol = RunOrderedProtocol();
            File.WriteAllText(protocolPath, JsonSerializer.Serialize(protocol, IndentedJson));

            Assert.Equal(AnnotateSampleCount, protocol.AnnotateBeforeComposer.Distribution.Count);
            Assert.True(protocol.AnnotateBeforeComposer.Distribution.AverageMs > 0d);
            Assert.Equal(AnnotateSampleCount, protocol.StabilizerOnly.Distribution.Count);
            Assert.True(protocol.StabilizerOnly.Distribution.AverageMs > 0d);
            Assert.Equal(AnnotateSampleCount, protocol.StabilizerSampler.Distribution.Count);
            Assert.True(protocol.StabilizerSampler.Distribution.AverageMs > 0d);
            Assert.Equal(AnnotateSampleCount, protocol.AnnotateAfterComposer.Distribution.Count);
            Assert.True(protocol.AnnotateAfterComposer.Distribution.AverageMs > 0d);
            Assert.True(protocol.AnnotateBeforeComposer.Distribution.JpegBytes > 0);
            Assert.True(protocol.AnnotateAfterComposer.Distribution.JpegBytes > 0);
            Assert.True(File.Exists(protocolPath));
            return;
        }

        string evidencePath = Path.Combine(evidenceRoot, "result-stability-t006.json");
        ResultStabilityReport report = RunBaseline();
        File.WriteAllText(evidencePath, JsonSerializer.Serialize(report, IndentedJson));

        Assert.Equal(StaticFrameCount, report.StaticFrameCount);
        Assert.Equal(StaticFrameCount - 1, report.RawPixelDelta.X.Count);
        Assert.Equal(StaticFrameCount - 1, report.NormalizedDelta.X.Count);
        Assert.Equal(StaticFrameCount - 1, report.NormalizedRoundedDelta.X.Count);
        Assert.Equal(StaticFrameCount - 1, report.StabilizedPreRoundingDelta.X.Count);
        Assert.Equal(StaticFrameCount - 1, report.StabilizedRoundedDelta.X.Count);
        Assert.Equal(DuplicateFrameCount, report.DuplicateAmbiguousFrames);
        Assert.Equal(0, report.DuplicateMergeEvents);
        Assert.Equal(0, report.DuplicateCrossFrameTrackIdentityEvents);
        Assert.Equal(0d, report.MovingLagP95Cycles, 9);
        Assert.Equal(AnnotateSampleCount, report.StabilizerOnly.Count);
        Assert.True(report.StabilizerOnly.AverageMs > 0d);
        Assert.Equal(AnnotateSampleCount, report.StabilizerSampler.Count);
        Assert.True(report.StabilizerSampler.AverageMs > 0d);
        Assert.Equal(AnnotateSampleCount, report.Annotate.Count);
        Assert.True(report.Annotate.AverageMs > 0d);
        Assert.True(report.Annotate.JpegBytes > 0);
        Assert.True(File.Exists(evidencePath));
    }

    [Theory]
    [InlineData(19)]
    [InlineData(31)]
    public void ValidateFrameCount_RejectsOutsideTwentyToThirty(int count)
    {
        ArgumentException exception = Assert.Throws<ArgumentException>(() => ValidateFrameCount(count));
        Assert.Contains("20", exception.Message);
    }

    [Fact]
    public void ValidateDetectorFrames_RejectsMalformedTextAndQuad()
    {
        DetectorSpot[] missingTextSpots = [new DetectorSpot(" ", Quad(0d, 0d, 10d, 10d), 1d)];
        DetectorSpot[] shortQuadSpots = [new DetectorSpot("X", new JsonArray(), 1d)];
        DetectorSpot[] nonFiniteQuadSpots = [new DetectorSpot("X", Quad(double.NaN, 0d, 10d, 10d), 1d)];
        DetectorSpot[] wrongSequenceSpots = [new DetectorSpot("X", Quad(0d, 0d, 10d, 10d), 1d)];
        DetectorFrame missingText = new(1, missingTextSpots);
        DetectorFrame shortQuad = new(1, shortQuadSpots);
        DetectorFrame nonFiniteQuad = new(1, nonFiniteQuadSpots);
        DetectorFrame wrongSequence = new(2, wrongSequenceSpots);
        DetectorFrame[] missingTextFrames = [missingText];
        DetectorFrame[] shortQuadFrames = [shortQuad];
        DetectorFrame[] nonFiniteQuadFrames = [nonFiniteQuad];
        DetectorFrame[] wrongSequenceFrames = [wrongSequence];

        Assert.Throws<ArgumentException>(() => ValidateDetectorFrames(missingTextFrames, 1));
        Assert.Throws<ArgumentException>(() => ValidateDetectorFrames(shortQuadFrames, 1));
        Assert.Throws<ArgumentException>(() => ValidateDetectorFrames(nonFiniteQuadFrames, 1));
        Assert.Throws<ArgumentException>(() => ValidateDetectorFrames(wrongSequenceFrames, 1));
    }

    [Fact]
    public void ValidateDuplicateTrackIdentity_RejectsCollapsedGroup()
    {
        DetectorFrame[] frames = [.. CreateDuplicateFrames()];
        TrackedResultBox collapsed = new(
            1,
            DuplicateText,
            0.1d,
            0.1d,
            0.2d,
            0.1d,
            Source: null);

        int events = ComputeDuplicateCrossFrameTrackIdentityEvents(
            frames,
            _ => [collapsed]);

        Assert.True(events > 0, "A collapsed duplicate-text group must fail identity validation.");
    }

    [Fact]
    public void ValidateMetrics_RejectsMalformedBoxesDistributionsAndTiming()
    {
        ResultBox[] outsideUnitBox = [new ResultBox("X", 1.1, 0d, 0.1, 0.1)];
        Assert.Throws<ArgumentException>(() => ValidateNormalizedBoxes(
            outsideUnitBox, normalized: true));
        Assert.Throws<ArgumentException>(() => ValidateDistribution(
            new AxisDelta(2, 0d, 4d, 3d, 5d), 2));
        Assert.Throws<ArgumentException>(() => ValidateAnnotateDistribution(
            new AnnotateDistribution(1, -1d, 2d, 3d, 0d, 4d, 100)));
        Assert.Throws<ArgumentException>(() => ValidateCompositionDistribution(
            new CompositionDistribution(1, -1d, 2d, 3d, 0d, 4d)));

        IReadOnlyList<MovingDetectorFrame> moving = CreateMovingFrames(2);
        ResultBox finiteBox = new("X", 0.1d, 0.1d, 0.2d, 0.1d);
        ResultBox nonFiniteBox = new("X", double.NaN, 0.1d, 0.2d, 0.1d);
        MovingDetectorFrame nonFiniteTruth = moving[0] with { TruthCenterXPixels = double.NaN };
        Assert.Throws<ArgumentException>(() => ComputeMovingLag(
            [nonFiniteBox], moving, MovingStepXPixels, FrameWidth));
        Assert.Throws<ArgumentException>(() => ComputeMovingLag(
            [finiteBox], [moving[0], nonFiniteTruth], MovingStepXPixels, FrameWidth));
        Assert.Throws<ArgumentException>(() => ComputeMovingLag(
            [finiteBox], [moving[0], moving[1]], double.NaN, FrameWidth));
    }

    internal static ResultStabilityReport RunBaseline()
    {
        IReadOnlyList<DetectorFrame> staticFrames = CreateStaticFrames();
        IReadOnlyList<MovingDetectorFrame> movingFrames = CreateMovingFrames();
        IReadOnlyList<DetectorFrame> duplicateFrames = CreateDuplicateFrames();
        ValidateDetectorFrames(staticFrames, StaticFrameCount);
        ValidateDetectorFrames(duplicateFrames, DuplicateFrameCount);
        ValidateDetectorFrames(movingFrames.Select(frame => frame.DetectorFrame).ToArray(), MovingFrameCount);

        // Exercise the production frame/pixel helper once so the synthetic fixture is tied to Frame.FromBgra.
        using CaptureFrame pixelProbe = CaptureFrame.FromBgra(FrameWidth, FrameHeight, CreateStaticTextPixels());
        if (pixelProbe.Width != FrameWidth || pixelProbe.Height != FrameHeight)
            throw new InvalidOperationException("The synthetic 1080p frame helper returned the wrong size.");

        ResultBox[] rawStatic = staticFrames.Select(frame => RawBox(AssertSingleStatic(frame))).ToArray();
        ResultBox[] normalizedStatic = staticFrames.Select(frame => NormalizeBox(AssertSingleStatic(frame))).ToArray();
        ResultBox[] roundedStatic = normalizedStatic.Select(RoundBox).ToArray();
        ValidateNormalizedBoxes(rawStatic, normalized: false);
        ValidateNormalizedBoxes(normalizedStatic, normalized: true);
        ValidateNormalizedBoxes(roundedStatic, normalized: true);

        ResultBox[] stabilizedStaticPreRounding = RunStaticTracker(staticFrames);
        ResultBox[] stabilizedStaticRounded = stabilizedStaticPreRounding.Select(RoundBox).ToArray();
        ValidateNormalizedBoxes(stabilizedStaticPreRounding, normalized: true);
        ValidateNormalizedBoxes(stabilizedStaticRounded, normalized: true);

        ResultBox[] normalizedMoving = movingFrames
            .Select(frame => NormalizeBox(frame.DetectorFrame.Spots[0])).ToArray();
        ValidateNormalizedBoxes(normalizedMoving, normalized: true);
        MovingLagDistribution movingLag = ComputeMovingLag(
            normalizedMoving, movingFrames, MovingStepXPixels, FrameWidth);
        ResultBox[] stabilizedMoving = RunMovingTracker(movingFrames);
        ValidateNormalizedBoxes(stabilizedMoving, normalized: true);
        MovingLagDistribution stabilizedMovingLag = ComputeMovingLag(
            stabilizedMoving, movingFrames, MovingStepXPixels, FrameWidth);

        DuplicateBaseline duplicate = ComputeDuplicateBaseline(duplicateFrames);
        int duplicateTrackIdentityEvents = ComputeDuplicateCrossFrameTrackIdentityEvents(duplicateFrames);

        CompositionDistribution stabilizerOnly = MeasureComposition(adaptiveStyle: false);
        CompositionDistribution stabilizerSampler = MeasureComposition(adaptiveStyle: true);
        AnnotateDistribution annotate = MeasureAnnotate();
        ResultStabilityReport report = new(
            StaticFrameCount: staticFrames.Count,
            RawPixelDelta: ComputeAxisDistribution(rawStatic, normalized: false),
            NormalizedDelta: ComputeAxisDistribution(normalizedStatic, normalized: true),
            NormalizedRoundedDelta: ComputeAxisDistribution(roundedStatic, normalized: true),
            StabilizedPreRoundingDelta: ComputeAxisDistribution(stabilizedStaticPreRounding, normalized: true),
            StabilizedRoundedDelta: ComputeAxisDistribution(stabilizedStaticRounded, normalized: true),
            DuplicateAmbiguousFrames: duplicate.AmbiguousFrames,
            DuplicateMergeEvents: duplicate.MergeEvents,
            DuplicateCrossFrameTrackIdentityEvents: duplicateTrackIdentityEvents,
            MovingLagP50Cycles: movingLag.P50,
            MovingLagP95Cycles: movingLag.P95,
            MovingLagMaxCycles: movingLag.Max,
            StabilizedMovingLagP50Cycles: stabilizedMovingLag.P50,
            StabilizedMovingLagP95Cycles: stabilizedMovingLag.P95,
            StabilizedMovingLagMaxCycles: stabilizedMovingLag.Max,
            StabilizerOnly: stabilizerOnly,
            StabilizerSampler: stabilizerSampler,
            Annotate: annotate,
            Candidates: Candidates);
        ValidateReport(report);
        return report;
    }

    /// <summary>
    /// Runs the controlled T010 order probe: annotate before composer work, both composer modes, then annotate again.
    /// Chạy probe thứ tự T010 có kiểm soát: annotate trước khi composer chạy, cả hai chế độ composer, rồi annotate lần nữa.
    /// </summary>
    internal static ResultStabilityProtocolReport RunOrderedProtocol()
    {
        using Process process = Process.GetCurrentProcess();
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();

        ProtocolSegment<AnnotateDistribution> annotateBeforeComposer = MeasureSegment(
            process, "annotate-before-composer", MeasureAnnotate);
        ProtocolSegment<CompositionDistribution> stabilizerOnly = MeasureSegment(
            process, "stabilizer-only", () => MeasureComposition(adaptiveStyle: false));
        ProtocolSegment<CompositionDistribution> stabilizerSampler = MeasureSegment(
            process, "stabilizer-sampler", () => MeasureComposition(adaptiveStyle: true));
        ProtocolSegment<AnnotateDistribution> annotateAfterComposer = MeasureSegment(
            process, "annotate-after-composer", MeasureAnnotate);

        stopwatch.Stop();
        return new ResultStabilityProtocolReport(
            Protocol: "t010-ordered-v1",
            StartedUtc: startedUtc,
            CompletedUtc: DateTimeOffset.UtcNow,
            ElapsedMs: stopwatch.Elapsed.TotalMilliseconds,
            ProcessId: process.Id,
            AnnotateBeforeComposer: annotateBeforeComposer,
            StabilizerOnly: stabilizerOnly,
            StabilizerSampler: stabilizerSampler,
            AnnotateAfterComposer: annotateAfterComposer,
            Candidates: Candidates);
    }

    private static ProtocolSegment<T> MeasureSegment<T>(
        Process process,
        string name,
        Func<T> measure)
    {
        GcSnapshot before = CaptureGcSnapshot(process);
        T distribution = measure();
        GcSnapshot after = CaptureGcSnapshot(process);
        return new ProtocolSegment<T>(name, distribution, before, after);
    }

    private static GcSnapshot CaptureGcSnapshot(Process process) => new(
        GC.CollectionCount(0),
        GC.CollectionCount(1),
        GC.CollectionCount(2),
        GC.GetTotalAllocatedBytes(),
        process.PrivateMemorySize64,
        process.WorkingSet64,
        process.TotalProcessorTime.TotalMilliseconds);

    internal static IReadOnlyList<DetectorFrame> CreateStaticFrames(int count = StaticFrameCount)
    {
        ValidateFrameCount(count);
        var frames = new List<DetectorFrame>(count);
        for (int index = 0; index < count; index++)
        {
            double phase = 2d * Math.PI * index / count;
            double[] dx =
            [
                2.0d * Math.Sin(phase),
                -1.5d * Math.Cos(phase * 1.1d),
                1.7d * Math.Sin(phase * 0.9d + 1.0d),
                -2.1d * Math.Cos(phase * 1.3d + 2.0d),
            ];
            double[] dy =
            [
                1.4d * Math.Cos(phase * 1.2d),
                2.2d * Math.Sin(phase * 0.8d + 0.5d),
                -1.6d * Math.Cos(phase * 1.1d + 1.5d),
                1.9d * Math.Sin(phase * 1.4d + 2.5d),
            ];
            JsonArray quad = new();
            AddPoint(quad, BaseX + dx[0], BaseY + dy[0]);
            AddPoint(quad, BaseX + BaseW + dx[1], BaseY + dy[1]);
            AddPoint(quad, BaseX + BaseW + dx[2], BaseY + BaseH + dy[2]);
            AddPoint(quad, BaseX + dx[3], BaseY + BaseH + dy[3]);
            DetectorSpot[] spots = [new DetectorSpot(StaticText, quad, 1d)];
            frames.Add(new DetectorFrame(index + 1, spots));
        }

        return frames;
    }

    internal static IReadOnlyList<MovingDetectorFrame> CreateMovingFrames(int count = MovingFrameCount)
    {
        if (count < 2 || count > 30)
            throw new ArgumentException("The moving fixture must contain 2..30 frames.", nameof(count));

        var frames = new List<MovingDetectorFrame>(count);
        for (int index = 0; index < count; index++)
        {
            double x = BaseX + index * MovingStepXPixels;
            JsonArray quad = Quad(x, MovingY, MovingW, MovingH);
            DetectorSpot[] spots = [new DetectorSpot(MovingText, quad, 1d)];
            DetectorFrame frame = new(index + 1, spots);
            frames.Add(new MovingDetectorFrame(
                frame,
                TruthCenterXPixels: x + MovingW / 2d,
                TruthCenterYPixels: MovingY + MovingH / 2d));
        }

        return frames;
    }

    internal static IReadOnlyList<DetectorFrame> CreateDuplicateFrames(int count = DuplicateFrameCount)
    {
        ValidateFrameCount(count);
        var frames = new List<DetectorFrame>(count);
        for (int index = 0; index < count; index++)
        {
            double phase = 2d * Math.PI * index / count;
            double leftOffset = 1.2d * Math.Sin(phase);
            double rightOffset = 1.2d * Math.Cos(phase * 1.2d);
            JsonArray left = Quad(DuplicateLeftX + leftOffset, DuplicateY, DuplicateW, DuplicateH);
            JsonArray right = Quad(DuplicateRightX + rightOffset, DuplicateY, DuplicateW, DuplicateH);
            DetectorSpot[] spots =
            [
                new DetectorSpot(DuplicateText, left, 1d),
                new DetectorSpot(DuplicateText, right, 1d),
            ];
            frames.Add(new DetectorFrame(index + 1, spots));
        }

        return frames;
    }

    internal static void ValidateFrameCount(int count)
    {
        if (count is < 20 or > 30)
            throw new ArgumentException("A jitter fixture must contain 20..30 consecutive frames.", nameof(count));
    }

    internal static void ValidateDetectorFrames(IReadOnlyList<DetectorFrame> frames, int expectedCount)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count != expectedCount)
            throw new ArgumentException($"Expected {expectedCount} frames, got {frames.Count}.", nameof(frames));

        for (int index = 0; index < frames.Count; index++)
        {
            DetectorFrame frame = frames[index];
            if (frame.Sequence != index + 1)
                throw new ArgumentException($"Frame {index} has sequence {frame.Sequence}.", nameof(frames));
            if (frame.Spots.Count == 0)
                throw new ArgumentException($"Frame {frame.Sequence} has no spots.", nameof(frames));

            foreach (DetectorSpot spot in frame.Spots)
            {
                if (string.IsNullOrWhiteSpace(spot.Text))
                    throw new ArgumentException($"Frame {frame.Sequence} contains blank text.", nameof(frames));
                if (spot.Quad is null || spot.Quad.Count != 4)
                    throw new ArgumentException($"Frame {frame.Sequence} contains a quad without four points.", nameof(frames));
                for (int point = 0; point < spot.Quad.Count; point++)
                {
                    if (spot.Quad[point] is not JsonArray coordinate || coordinate.Count != 2)
                        throw new ArgumentException($"Frame {frame.Sequence} contains a malformed quad point.", nameof(frames));
                    for (int component = 0; component < 2; component++)
                    {
                        if (coordinate[component] is not JsonValue value
                            || !value.TryGetValue<double>(out double number)
                            || !double.IsFinite(number))
                            throw new ArgumentException($"Frame {frame.Sequence} contains a non-finite quad coordinate.", nameof(frames));
                    }
                }

                if (!double.IsFinite(spot.Score) || spot.Score is < 0d or > 1d)
                    throw new ArgumentException($"Frame {frame.Sequence} contains an invalid score.", nameof(frames));
            }
        }
    }

    internal static void ValidateNormalizedBoxes(IReadOnlyList<ResultBox> boxes, bool normalized)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        if (boxes.Count == 0)
            throw new ArgumentException("At least one box is required.", nameof(boxes));

        foreach (ResultBox box in boxes)
        {
            if (!double.IsFinite(box.X) || !double.IsFinite(box.Y)
                || !double.IsFinite(box.W) || !double.IsFinite(box.H)
                || box.W <= 0d || box.H <= 0d)
                throw new ArgumentException("A result box contains non-finite or non-positive geometry.", nameof(boxes));

            if (normalized && (box.X is < 0d or > 1d || box.Y is < 0d or > 1d
                || box.W is < 0d or > 1d || box.H is < 0d or > 1d))
                throw new ArgumentException("A normalized result box is outside [0,1].", nameof(boxes));
        }
    }

    internal static void ValidateDistribution(AxisDelta distribution, int expectedCount)
    {
        if (distribution.Count != expectedCount || expectedCount <= 0)
            throw new ArgumentException("Delta distribution count does not match the fixture.", nameof(distribution));
        if (!double.IsFinite(distribution.Min) || !double.IsFinite(distribution.P50)
            || !double.IsFinite(distribution.P95) || !double.IsFinite(distribution.Max)
            || distribution.Min > distribution.P50 || distribution.P50 > distribution.P95
            || distribution.P95 > distribution.Max)
            throw new ArgumentException("Delta distribution is not finite or not monotonic.", nameof(distribution));
    }

    internal static void ValidateAnnotateDistribution(AnnotateDistribution distribution)
    {
        if (distribution.Count <= 0
            || !double.IsFinite(distribution.AverageMs) || !double.IsFinite(distribution.P50Ms)
            || !double.IsFinite(distribution.P95Ms) || !double.IsFinite(distribution.MinMs)
            || !double.IsFinite(distribution.MaxMs)
            || distribution.AverageMs <= 0d
            || distribution.AverageMs < distribution.MinMs || distribution.AverageMs > distribution.MaxMs
            || distribution.MinMs > distribution.P50Ms || distribution.P50Ms > distribution.P95Ms
            || distribution.P95Ms > distribution.MaxMs
            || distribution.JpegBytes <= 0)
            throw new ArgumentException("Annotate timing distribution is malformed.", nameof(distribution));
    }

    internal static void ValidateCompositionDistribution(CompositionDistribution distribution)
    {
        if (distribution.Count <= 0
            || !double.IsFinite(distribution.AverageMs) || !double.IsFinite(distribution.P50Ms)
            || !double.IsFinite(distribution.P95Ms) || !double.IsFinite(distribution.MinMs)
            || !double.IsFinite(distribution.MaxMs)
            || distribution.AverageMs <= 0d
            || distribution.AverageMs < distribution.MinMs || distribution.AverageMs > distribution.MaxMs
            || distribution.MinMs > distribution.P50Ms || distribution.P50Ms > distribution.P95Ms
            || distribution.P95Ms > distribution.MaxMs)
            throw new ArgumentException("Composition timing distribution is malformed.", nameof(distribution));
    }

    private static void ValidateReport(ResultStabilityReport report)
    {
        ValidateDistribution(report.RawPixelDelta.X, report.StaticFrameCount - 1);
        ValidateDistribution(report.RawPixelDelta.Y, report.StaticFrameCount - 1);
        ValidateDistribution(report.RawPixelDelta.W, report.StaticFrameCount - 1);
        ValidateDistribution(report.RawPixelDelta.H, report.StaticFrameCount - 1);
        ValidateDistribution(report.NormalizedDelta.X, report.StaticFrameCount - 1);
        ValidateDistribution(report.NormalizedDelta.Y, report.StaticFrameCount - 1);
        ValidateDistribution(report.NormalizedDelta.W, report.StaticFrameCount - 1);
        ValidateDistribution(report.NormalizedDelta.H, report.StaticFrameCount - 1);
        ValidateDistribution(report.NormalizedRoundedDelta.X, report.StaticFrameCount - 1);
        ValidateDistribution(report.NormalizedRoundedDelta.Y, report.StaticFrameCount - 1);
        ValidateDistribution(report.NormalizedRoundedDelta.W, report.StaticFrameCount - 1);
        ValidateDistribution(report.NormalizedRoundedDelta.H, report.StaticFrameCount - 1);
        ValidateDistribution(report.StabilizedPreRoundingDelta.X, report.StaticFrameCount - 1);
        ValidateDistribution(report.StabilizedPreRoundingDelta.Y, report.StaticFrameCount - 1);
        ValidateDistribution(report.StabilizedPreRoundingDelta.W, report.StaticFrameCount - 1);
        ValidateDistribution(report.StabilizedPreRoundingDelta.H, report.StaticFrameCount - 1);
        ValidateDistribution(report.StabilizedRoundedDelta.X, report.StaticFrameCount - 1);
        ValidateDistribution(report.StabilizedRoundedDelta.Y, report.StaticFrameCount - 1);
        ValidateDistribution(report.StabilizedRoundedDelta.W, report.StaticFrameCount - 1);
        ValidateDistribution(report.StabilizedRoundedDelta.H, report.StaticFrameCount - 1);
        ValidateCompositionDistribution(report.StabilizerOnly);
        ValidateCompositionDistribution(report.StabilizerSampler);
        ValidateAnnotateDistribution(report.Annotate);
        if (report.DuplicateAmbiguousFrames != DuplicateFrameCount || report.DuplicateMergeEvents != 0)
            throw new InvalidOperationException("The duplicate-text baseline is inconsistent.");
        if (report.DuplicateCrossFrameTrackIdentityEvents != 0)
            throw new InvalidOperationException(
                $"Duplicate text lost cross-frame track identity {report.DuplicateCrossFrameTrackIdentityEvents} time(s).");
        if (!double.IsFinite(report.MovingLagP50Cycles)
            || !double.IsFinite(report.MovingLagP95Cycles)
            || !double.IsFinite(report.MovingLagMaxCycles)
            || report.MovingLagP50Cycles < 0d
            || report.MovingLagP95Cycles < report.MovingLagP50Cycles
            || report.MovingLagMaxCycles < report.MovingLagP95Cycles)
            throw new InvalidOperationException("The moving-lag baseline is inconsistent.");
        if (!double.IsFinite(report.StabilizedMovingLagP50Cycles)
            || !double.IsFinite(report.StabilizedMovingLagP95Cycles)
            || !double.IsFinite(report.StabilizedMovingLagMaxCycles)
            || report.StabilizedMovingLagP50Cycles < 0d
            || report.StabilizedMovingLagP95Cycles < report.StabilizedMovingLagP50Cycles
            || report.StabilizedMovingLagMaxCycles < report.StabilizedMovingLagP95Cycles)
            throw new InvalidOperationException("The stabilized moving-lag result is inconsistent.");

        ValidateStabilizedAxis(report.NormalizedDelta.X, report.StabilizedPreRoundingDelta.X, "X");
        ValidateStabilizedAxis(report.NormalizedDelta.Y, report.StabilizedPreRoundingDelta.Y, "Y");
        ValidateStabilizedAxis(report.NormalizedDelta.W, report.StabilizedPreRoundingDelta.W, "W");
        ValidateStabilizedAxis(report.NormalizedDelta.H, report.StabilizedPreRoundingDelta.H, "H");
        if (report.StabilizedMovingLagP95Cycles > 2d || report.StabilizedMovingLagMaxCycles > 3d)
            throw new InvalidOperationException(
                $"Stabilized moving lag p95 {report.StabilizedMovingLagP95Cycles:R} / max {report.StabilizedMovingLagMaxCycles:R} exceeds 2 / 3 cycles.");
    }

    private static void ValidateStabilizedAxis(AxisDelta baseline, AxisDelta stabilized, string axis)
    {
        if (stabilized.P95 > baseline.P95 * 0.5d)
            throw new InvalidOperationException(
                $"{axis} stabilized pre-rounding p95 {stabilized.P95:R} is not at least 50% below normalized baseline {baseline.P95:R}.");
        if (stabilized.P95 > 0.0005d)
            throw new InvalidOperationException(
                $"{axis} stabilized pre-rounding p95 {stabilized.P95:R} exceeds 0.0005.");
        if (stabilized.Max > 0.001d)
            throw new InvalidOperationException(
                $"{axis} stabilized pre-rounding max {stabilized.Max:R} exceeds 0.001.");
    }


    private static DetectorSpot AssertSingleStatic(DetectorFrame frame)
    {
        if (frame.Spots.Count != 1)
            throw new ArgumentException($"Static frame {frame.Sequence} must contain one spot.", nameof(frame));
        return frame.Spots[0];
    }

    private static JsonArray Quad(double x, double y, double width, double height)
    {
        JsonArray quad = new();
        AddPoint(quad, x, y);
        AddPoint(quad, x + width, y);
        AddPoint(quad, x + width, y + height);
        AddPoint(quad, x, y + height);
        return quad;
    }

    private static void AddPoint(JsonArray quad, double x, double y) =>
        quad.Add(new JsonArray { x, y });

    private static ResultBox RawBox(DetectorSpot spot)
    {
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        for (int index = 0; index < 4; index++)
        {
            if (spot.Quad[index] is not JsonArray point || point.Count != 2
                || point[0] is not JsonValue xValue || !xValue.TryGetValue<double>(out double x)
                || point[1] is not JsonValue yValue || !yValue.TryGetValue<double>(out double y))
                throw new ArgumentException("A detector quad contains a malformed point.", nameof(spot));
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
        }

        ResultBox box = new(spot.Text, minX, minY, maxX - minX, maxY - minY);
        ResultBox[] boxes = [box];
        ValidateNormalizedBoxes(boxes, normalized: false);
        return box;
    }

    private static ResultBox NormalizeBox(DetectorSpot spot)
    {
        (double X, double Y, double W, double H) = SpotGeometry.NormalizeQuad(spot.Quad, FrameWidth, FrameHeight);
        ResultBox box = new(spot.Text, X, Y, W, H);
        ResultBox[] boxes = [box];
        ValidateNormalizedBoxes(boxes, normalized: true);
        return box;
    }

    private static ResultBox RoundBox(ResultBox box) => new(
        box.Text,
        Math.Round(box.X * Candidates.NormalizedRoundDenominator) / Candidates.NormalizedRoundDenominator,
        Math.Round(box.Y * Candidates.NormalizedRoundDenominator) / Candidates.NormalizedRoundDenominator,
        Math.Round(box.W * Candidates.NormalizedRoundDenominator) / Candidates.NormalizedRoundDenominator,
        Math.Round(box.H * Candidates.NormalizedRoundDenominator) / Candidates.NormalizedRoundDenominator);

    internal static AxisDistribution ComputeAxisDistribution(IReadOnlyList<ResultBox> boxes, bool normalized)
    {
        ValidateNormalizedBoxes(boxes, normalized);
        if (boxes.Count < 2)
            throw new ArgumentException("At least two consecutive boxes are required.", nameof(boxes));

        return new AxisDistribution(
            AxisStatistics(boxes.Count - 1, [.. boxes.Skip(1).Select((box, index) => Math.Abs(box.X - boxes[index].X))]),
            AxisStatistics(boxes.Count - 1, [.. boxes.Skip(1).Select((box, index) => Math.Abs(box.Y - boxes[index].Y))]),
            AxisStatistics(boxes.Count - 1, [.. boxes.Skip(1).Select((box, index) => Math.Abs(box.W - boxes[index].W))]),
            AxisStatistics(boxes.Count - 1, [.. boxes.Skip(1).Select((box, index) => Math.Abs(box.H - boxes[index].H))]));
    }

    internal static MovingLagDistribution ComputeMovingLag(
        IReadOnlyList<ResultBox> boxes,
        IReadOnlyList<MovingDetectorFrame> truth,
        double stepXPixels,
        int frameWidth)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        ArgumentNullException.ThrowIfNull(truth);
        if (boxes.Count != truth.Count || boxes.Count < 2)
            throw new ArgumentException("Moving boxes and ground truth must have the same non-empty count.", nameof(boxes));
        if (!double.IsFinite(stepXPixels) || stepXPixels <= 0d)
            throw new ArgumentException("Moving step must be finite and positive.", nameof(stepXPixels));

        double[] lag = new double[boxes.Count];
        for (int index = 0; index < boxes.Count; index++)
        {
            ResultBox box = boxes[index];
            double centerXPixels = (box.X + box.W / 2d) * frameWidth;
            double truthCenterXPixels = truth[index].TruthCenterXPixels;
            if (!double.IsFinite(box.X) || !double.IsFinite(box.W)
                || !double.IsFinite(centerXPixels) || !double.IsFinite(truthCenterXPixels))
                throw new ArgumentException(
                    "Moving boxes and ground-truth centers must be finite.", nameof(boxes));
            lag[index] = Math.Abs(centerXPixels - truthCenterXPixels) / stepXPixels;
        }

        if (lag.Any(value => !double.IsFinite(value)))
            throw new ArgumentException("Moving lag must be finite.", nameof(boxes));
        Array.Sort(lag);
        return new MovingLagDistribution(Percentile(lag, 0.50), Percentile(lag, 0.95), lag[^1]);
    }

    private static DuplicateBaseline ComputeDuplicateBaseline(IReadOnlyList<DetectorFrame> frames)
    {
        int ambiguous = 0;
        int merges = 0;
        foreach (DetectorFrame frame in frames)
        {
            var groups = frame.Spots.GroupBy(spot => spot.Text, StringComparer.Ordinal).ToArray();
            if (groups.Any(group => group.Count() > 1))
                ambiguous++;

            foreach (IGrouping<string, DetectorSpot> group in groups)
            {
                int distinct = group
                    .Select(spot => NormalizeBox(spot))
                    .Select(box => (box.X, box.Y, box.W, box.H))
                    .Distinct()
                    .Count();
                merges += Math.Max(0, group.Count() - distinct);
            }
        }

        return new DuplicateBaseline(ambiguous, merges);
    }

    private static ResultBox[] RunStaticTracker(IReadOnlyList<DetectorFrame> frames)
    {
        ResultBoxTracker tracker = new();
        var boxes = new List<ResultBox>(frames.Count);
        foreach (DetectorFrame frame in frames)
        {
            TrackedResultBox tracked = AssertSingleTracked(tracker.Update(ToObservations(frame)), frame.Sequence);
            boxes.Add(new ResultBox(tracked.Text, tracked.X, tracked.Y, tracked.W, tracked.H));
        }

        return [.. boxes];
    }

    private static ResultBox[] RunMovingTracker(IReadOnlyList<MovingDetectorFrame> frames)
    {
        ResultBoxTracker tracker = new();
        var boxes = new List<ResultBox>(frames.Count);
        foreach (MovingDetectorFrame frame in frames)
        {
            TrackedResultBox tracked = AssertSingleTracked(
                tracker.Update(ToObservations(frame.DetectorFrame)), frame.DetectorFrame.Sequence);
            boxes.Add(new ResultBox(tracked.Text, tracked.X, tracked.Y, tracked.W, tracked.H));
        }

        return [.. boxes];
    }

    private static TrackedResultBox AssertSingleTracked(
        IReadOnlyList<TrackedResultBox> boxes, long frameSequence)
    {
        if (boxes.Count != 1)
            throw new InvalidOperationException(
                $"Expected one stabilized track in frame {frameSequence}, got {boxes.Count}.");
        return boxes[0];
    }

    private static IReadOnlyList<ResultBoxObservation> ToObservations(DetectorFrame frame) =>
        [.. frame.Spots.Select(spot =>
        {
            (double X, double Y, double W, double H) = SpotGeometry.NormalizeQuad(
                spot.Quad, FrameWidth, FrameHeight);
            return new ResultBoxObservation(spot.Text, X, Y, W, H);
        })];

    /// <summary>
    /// Runs the production duplicate fixture through an optional tracker update seam so metric
    /// regressions can be validated without constructing a second measurement implementation.
    /// Chạy fixture duplicate của production qua seams cập nhật tracker tùy chọn để kiểm tra lỗi
    /// metric mà không tạo hệ đo thứ hai.
    /// </summary>
    internal static int ComputeDuplicateCrossFrameTrackIdentityEvents(
        IReadOnlyList<DetectorFrame> frames,
        Func<IReadOnlyList<ResultBoxObservation>, IReadOnlyList<TrackedResultBox>>? update = null)
    {
        update ??= new ResultBoxTracker().Update;
        var expectedIds = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
        var sides = new Dictionary<int, string>();
        int events = 0;

        foreach (DetectorFrame frame in frames)
        {
            IReadOnlyList<TrackedResultBox> results = update(ToObservations(frame));
            Dictionary<string, int> expectedCounts = frame.Spots
                .GroupBy(spot => spot.Text, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

            foreach ((string text, int expectedCount) in expectedCounts)
            {
                TrackedResultBox[] group = [.. results.Where(result => result.Text == text)];
                if (group.Length != expectedCount)
                {
                    events++;
                    continue;
                }

                int[] ids = [.. group.Select(result => result.Id)];
                if (ids.Distinct().Count() != ids.Length) events++;
                if (!expectedIds.TryGetValue(text, out IReadOnlyList<int>? expected))
                    expectedIds[text] = ids;
                else if (!ids.SequenceEqual(expected))
                    events++;

                foreach (TrackedResultBox result in group)
                {
                    string side = result.X + result.W / 2d < 0.5d ? "left" : "right";
                    if (!sides.TryAdd(result.Id, side) && sides[result.Id] != side)
                        events++;
                }
            }
        }

        return events;
    }

    private static CompositionDistribution MeasureComposition(bool adaptiveStyle)
    {
        IReadOnlyList<AnnotBox> boxes = CreateAnnotateBoxes();
        using CaptureFrame frame = CaptureFrame.FromBgra(
            FrameWidth, FrameHeight, CreateCompositionPixels(boxes));
        JsonObject spotResult = CreateCompositionSpotResult(boxes);
        ResultFrameComposer composer = new();
        ResultCompositionOptions options = new(adaptiveStyle);
        for (int index = 0; index < AnnotateWarmupCount; index++)
            composer.Compose(frame, spotResult, options);

        double[] times = new double[AnnotateSampleCount];
        JsonObject? last = null;
        for (int index = 0; index < AnnotateSampleCount; index++)
        {
            long started = Stopwatch.GetTimestamp();
            last = composer.Compose(frame, spotResult, options);
            times[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        ValidateCompositionColorFields(last, adaptiveStyle);
        Array.Sort(times);
        CompositionDistribution distribution = new(
            times.Length,
            times.Average(),
            Percentile(times, 0.50),
            Percentile(times, 0.95),
            times[0],
            times[^1]);
        ValidateCompositionDistribution(distribution);
        return distribution;
    }

    private static AnnotateDistribution MeasureAnnotate()
    {
        byte[] pixels = CreateStaticTextPixels();
        using CaptureFrame frame = CaptureFrame.FromBgra(FrameWidth, FrameHeight, pixels);
        AnnotSnapshot snapshot = new AnnotSnapshot(FrameWidth, FrameHeight, CreateAnnotateBoxes());
        var annotator = new FrameAnnotator();
        for (int index = 0; index < AnnotateWarmupCount; index++)
            annotator.Annotate(frame, snapshot);

        double[] times = new double[AnnotateSampleCount];
        long jpegBytes = 0;
        for (int index = 0; index < AnnotateSampleCount; index++)
        {
            long started = Stopwatch.GetTimestamp();
            AnnotatedFrame annotated = annotator.Annotate(frame, snapshot);
            times[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            jpegBytes = annotated.Jpeg.Length;
        }

        Array.Sort(times);
        AnnotateDistribution distribution = new(
            times.Length,
            times.Average(),
            Percentile(times, 0.50),
            Percentile(times, 0.95),
            times[0],
            times[^1],
            jpegBytes);
        ValidateAnnotateDistribution(distribution);
        return distribution;
    }

    private static JsonObject CreateCompositionSpotResult(IReadOnlyList<AnnotBox> boxes)
    {
        var spots = new JsonArray();
        foreach (AnnotBox box in boxes)
        {
            double left = box.X * FrameWidth;
            double top = box.Y * FrameHeight;
            double right = (box.X + box.W) * FrameWidth;
            double bottom = (box.Y + box.H) * FrameHeight;
            spots.Add(new JsonObject
            {
                ["text"] = box.Translated ?? box.Text,
                ["box"] = new JsonArray
                {
                    new JsonArray(left, top),
                    new JsonArray(right, top),
                    new JsonArray(right, bottom),
                    new JsonArray(left, bottom),
                },
                ["score"] = 0.9,
                ["paragraph"] = box.IsParagraph,
            });
        }

        return new JsonObject { ["spots"] = spots };
    }

    private static byte[] CreateCompositionPixels(IReadOnlyList<AnnotBox> boxes)
    {
        byte[] pixels = new byte[FrameWidth * FrameHeight * 4];
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = 255;
            pixels[offset + 1] = 255;
            pixels[offset + 2] = 255;
            pixels[offset + 3] = 255;
        }

        foreach (AnnotBox box in boxes)
        {
            int left = Math.Clamp((int)Math.Floor(box.X * FrameWidth), 0, FrameWidth - 1);
            int top = Math.Clamp((int)Math.Floor(box.Y * FrameHeight), 0, FrameHeight - 1);
            int right = Math.Clamp(
                (int)Math.Ceiling((box.X + box.W) * FrameWidth) - 1, left, FrameWidth - 1);
            int bottom = Math.Clamp(
                (int)Math.Ceiling((box.Y + box.H) * FrameHeight) - 1, top, FrameHeight - 1);
            for (int y = top; y <= bottom; y++)
                for (int x = left; x <= right; x++)
                {
                    int offset = (y * FrameWidth + x) * 4;
                    pixels[offset] = 0;
                    pixels[offset + 1] = 0;
                    pixels[offset + 2] = 0;
                    pixels[offset + 3] = 255;
                }
        }

        return pixels;
    }

    private static void ValidateCompositionColorFields(JsonObject? composed, bool adaptiveStyle)
    {
        JsonArray? spots = composed?["spots"] as JsonArray;
        if (spots is null || spots.Count != AnnotateBoxCount)
            throw new InvalidOperationException(
                $"The composition fixture retained {spots?.Count.ToString() ?? "null"} of {AnnotateBoxCount} result boxes.");

        int colored = spots.OfType<JsonObject>().Count(spot =>
            spot["backgroundColor"] is not null && spot["textColor"] is not null);
        if (adaptiveStyle ? colored == 0 : colored != 0)
            throw new InvalidOperationException(
                $"Adaptive style {adaptiveStyle} produced {colored} valid color pairs; expected " +
                $"{(adaptiveStyle ? ">0" : "0")} for the 60-box fixture.");
    }

    private static IReadOnlyList<AnnotBox> CreateAnnotateBoxes()
    {
        string[] labels =
        [
            "Xin chào thế giới", "Bản dịch tiếng Việt", "Hello world text",
            "Congratulations on the win", "Press space to continue", "Điểm kinh nghiệm +250",
        ];
        var boxes = new List<AnnotBox>(AnnotateBoxCount);
        for (int index = 0; index < AnnotateBoxCount; index++)
        {
            int row = index / 10;
            int column = index % 10;
            string text = labels[index % labels.Length];
            boxes.Add(new AnnotBox(
                0.015 + column * 0.097,
                0.035 + row * 0.078,
                0.085,
                0.032,
                text,
                text));
        }

        return boxes;
    }

    private static byte[] CreateStaticTextPixels()
    {
        using Bitmap bitmap = new(FrameWidth, FrameHeight, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.FromArgb(24, 28, 36));
            using Font font = new("Segoe UI", 48f, FontStyle.Bold, GraphicsUnit.Pixel);
            using Brush brush = new SolidBrush(Color.White);
            graphics.DrawString(StaticText, font, brush, (float)BaseX, (float)BaseY);
        }

        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, FrameWidth, FrameHeight), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] stridePixels = new byte[data.Stride * FrameHeight];
            for (int y = 0; y < FrameHeight; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, stridePixels, y * data.Stride, data.Stride);

            byte[] packed = new byte[FrameWidth * FrameHeight * 4];
            for (int y = 0; y < FrameHeight; y++)
                Buffer.BlockCopy(stridePixels, y * data.Stride, packed, y * FrameWidth * 4, FrameWidth * 4);
            return packed;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static AxisDelta AxisStatistics(int count, double[] values)
    {
        if (values.Length != count)
            throw new ArgumentException("Delta sample count does not match the fixture.", nameof(values));
        Array.Sort(values);
        return new AxisDelta(
            count,
            values[0],
            Percentile(values, 0.50),
            Percentile(values, 0.95),
            values[^1]);
    }

    private static double Percentile(double[] sorted, double quantile)
    {
        if (sorted.Length == 0)
            throw new ArgumentException("Percentile requires at least one value.", nameof(sorted));
        return sorted[(int)Math.Floor((sorted.Length - 1) * quantile)];
    }

    internal sealed record CandidateStabilityConstants(
        int SampleWindow,
        double EmaAlpha,
        int MissGraceCycles,
        double MinIoU,
        double TextSimilarity,
        double SnapCenterDistanceRatio,
        double SnapSizeRatio,
        int NormalizedRoundDenominator);

    internal sealed record DetectorSpot(string Text, JsonArray Quad, double Score);

    internal sealed record DetectorFrame(long Sequence, IReadOnlyList<DetectorSpot> Spots);

    internal sealed record MovingDetectorFrame(DetectorFrame DetectorFrame, double TruthCenterXPixels, double TruthCenterYPixels);

    internal readonly record struct ResultBox(string Text, double X, double Y, double W, double H);

    internal readonly record struct AxisDelta(int Count, double Min, double P50, double P95, double Max);

    internal readonly record struct AxisDistribution(AxisDelta X, AxisDelta Y, AxisDelta W, AxisDelta H);

    internal readonly record struct MovingLagDistribution(double P50, double P95, double Max);

    internal readonly record struct CompositionDistribution(
        int Count,
        double AverageMs,
        double P50Ms,
        double P95Ms,
        double MinMs,
        double MaxMs);

    internal readonly record struct AnnotateDistribution(
        int Count,
        double AverageMs,
        double P50Ms,
        double P95Ms,
        double MinMs,
        double MaxMs,
        long JpegBytes);

    internal readonly record struct GcSnapshot(
        int Gen0Collections,
        int Gen1Collections,
        int Gen2Collections,
        long TotalAllocatedBytes,
        long PrivateMemoryBytes,
        long WorkingSetBytes,
        double TotalProcessorMs);

    internal sealed record ProtocolSegment<T>(
        string Name,
        T Distribution,
        GcSnapshot Before,
        GcSnapshot After);

    internal sealed record ResultStabilityProtocolReport(
        string Protocol,
        DateTimeOffset StartedUtc,
        DateTimeOffset CompletedUtc,
        double ElapsedMs,
        int ProcessId,
        ProtocolSegment<AnnotateDistribution> AnnotateBeforeComposer,
        ProtocolSegment<CompositionDistribution> StabilizerOnly,
        ProtocolSegment<CompositionDistribution> StabilizerSampler,
        ProtocolSegment<AnnotateDistribution> AnnotateAfterComposer,
        CandidateStabilityConstants Candidates);

    internal readonly record struct DuplicateBaseline(int AmbiguousFrames, int MergeEvents);

    internal sealed record ResultStabilityReport(
        int StaticFrameCount,
        AxisDistribution RawPixelDelta,
        AxisDistribution NormalizedDelta,
        AxisDistribution NormalizedRoundedDelta,
        AxisDistribution StabilizedPreRoundingDelta,
        AxisDistribution StabilizedRoundedDelta,
        int DuplicateAmbiguousFrames,
        int DuplicateMergeEvents,
        int DuplicateCrossFrameTrackIdentityEvents,
        double MovingLagP50Cycles,
        double MovingLagP95Cycles,
        double MovingLagMaxCycles,
        double StabilizedMovingLagP50Cycles,
        double StabilizedMovingLagP95Cycles,
        double StabilizedMovingLagMaxCycles,
        CompositionDistribution StabilizerOnly,
        CompositionDistribution StabilizerSampler,
        AnnotateDistribution Annotate,
        CandidateStabilityConstants Candidates);
}