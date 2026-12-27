using ReTran.Core.Serve;
using ReTran.Core.Serve.Results;
using ReTran.Tests.Perf;
using AxisDelta = ReTran.Tests.Perf.ResultStabilityHarness.AxisDelta;
using AxisDistribution = ReTran.Tests.Perf.ResultStabilityHarness.AxisDistribution;
using DetectorFrame = ReTran.Tests.Perf.ResultStabilityHarness.DetectorFrame;
using DetectorSpot = ReTran.Tests.Perf.ResultStabilityHarness.DetectorSpot;
using MovingDetectorFrame = ReTran.Tests.Perf.ResultStabilityHarness.MovingDetectorFrame;
using MovingLagDistribution = ReTran.Tests.Perf.ResultStabilityHarness.MovingLagDistribution;
using ResultBox = ReTran.Tests.Perf.ResultStabilityHarness.ResultBox;

namespace RetranCore.Tests;

public class ResultBoxTrackerTests
{
    [Fact]
    public void SameText_SmallQuadJitter_StableBoxWithinMeasuredTolerance()
    {
        IReadOnlyList<DetectorFrame> frames = ResultStabilityHarness.CreateStaticFrames();
        ResultBoxTracker tracker = new();
        List<ResultBox> stabilized = [];
        List<ResultBox> baseline = [];

        foreach (DetectorFrame frame in frames)
        {
            baseline.Add(Normalize(AssertSingle(frame)));
            TrackedResultBox tracked = Assert.Single(tracker.Update(Observe(frame)));
            stabilized.Add(new ResultBox(tracked.Text, tracked.X, tracked.Y, tracked.W, tracked.H));
        }

        AxisDistribution baselineDistribution =
            ResultStabilityHarness.ComputeAxisDistribution(baseline, normalized: true);
        AxisDistribution stabilizedDistribution =
            ResultStabilityHarness.ComputeAxisDistribution(stabilized, normalized: true);

        AssertAtLeastHalfReduction(baselineDistribution, stabilizedDistribution);
        Assert.All(
            new[] { stabilizedDistribution.X, stabilizedDistribution.Y, stabilizedDistribution.W, stabilizedDistribution.H },
            axis => Assert.True(axis.P95 <= 0.0005d, $"p95 {axis.P95:R} exceeds 0.0005."));
        Assert.All(
            new[] { stabilizedDistribution.X, stabilizedDistribution.Y, stabilizedDistribution.W, stabilizedDistribution.H },
            axis => Assert.True(axis.Max <= 0.001d, $"max {axis.Max:R} exceeds 0.001."));
    }

    [Fact]
    public void DuplicateText_DifferentLocations_RemainSeparateTracks()
    {
        ResultBoxTracker tracker = new();
        int? leftId = null;
        int? rightId = null;

        foreach (DetectorFrame frame in ResultStabilityHarness.CreateDuplicateFrames())
        {
            IReadOnlyList<TrackedResultBox> results = tracker.Update(Observe(frame));
            Assert.Equal(2, results.Count);
            Assert.Equal(2, results.Select(result => result.Id).Distinct().Count());

            TrackedResultBox left = Assert.Single(results, result => result.X + result.W / 2d < 0.5d);
            TrackedResultBox right = Assert.Single(results, result => result.X + result.W / 2d >= 0.5d);
            leftId ??= left.Id;
            rightId ??= right.Id;
            Assert.Equal(leftId, left.Id);
            Assert.Equal(rightId, right.Id);
        }
    }

    [Fact]
    public void MovingText_FollowsWithoutExcessLag()
    {
        IReadOnlyList<MovingDetectorFrame> frames = ResultStabilityHarness.CreateMovingFrames();
        ResultBoxTracker tracker = new();
        List<ResultBox> stabilized = [];

        foreach (MovingDetectorFrame frame in frames)
        {
            TrackedResultBox tracked = Assert.Single(tracker.Update(Observe(frame.DetectorFrame)));
            stabilized.Add(new ResultBox(tracked.Text, tracked.X, tracked.Y, tracked.W, tracked.H));
        }

        MovingLagDistribution lag = ResultStabilityHarness.ComputeMovingLag(
            stabilized,
            frames,
            ResultStabilityHarness.MovingStepXPixels,
            ResultStabilityHarness.FrameWidth);

        Assert.True(lag.P95 <= 2d, $"moving p95 lag {lag.P95:R} exceeds 2 cycles.");
        Assert.True(lag.Max <= 3d, $"moving max lag {lag.Max:R} exceeds 3 cycles.");
    }

    [Fact]
    public void LargeJumpOrTextChanged_ReusesExistingTrack()
    {
        ResultBoxTracker jumpTracker = new();
        TrackedResultBox jumpBefore = Assert.Single(
            jumpTracker.Update([Observation("SAME", 0.10d, 0.10d, 0.20d, 0.10d)]));
        TrackedResultBox jumped = Assert.Single(
            jumpTracker.Update([Observation("SAME", 0.60d, 0.10d, 0.20d, 0.10d)]));
        Assert.Equal(jumpBefore.Id, jumped.Id);
        Assert.Equal(0.60d, jumped.X, 10);

        ResultBoxTracker textTracker = new();
        TrackedResultBox textBefore = Assert.Single(
            textTracker.Update([Observation("BEFORE", 0.10d, 0.10d, 0.20d, 0.10d)]));
        TrackedResultBox changed = Assert.Single(
            textTracker.Update([Observation("AFTER", 0.10d, 0.10d, 0.20d, 0.10d)]));
        Assert.Equal(textBefore.Id, changed.Id);
        Assert.Equal("AFTER", changed.Text);
        Assert.Equal(0.10d, changed.X, 10);
    }

    [Fact]
    public void MissingBox_SurvivesGraceThenExpires()
    {
        ResultBoxTracker tracker = new();
        tracker.Update([Observation("MISSING", 0.10d, 0.10d, 0.20d, 0.10d)]);

        for (int cycle = 1; cycle <= 3; cycle++)
            Assert.Single(tracker.Update([]));

        Assert.Empty(tracker.Update([]));
    }

    private static DetectorSpot AssertSingle(DetectorFrame frame) => Assert.Single(frame.Spots);

    private static ResultBox Normalize(DetectorSpot spot)
    {
        (double X, double Y, double W, double H) = SpotGeometry.NormalizeQuad(
            spot.Quad,
            ResultStabilityHarness.FrameWidth,
            ResultStabilityHarness.FrameHeight);
        return new ResultBox(spot.Text, X, Y, W, H);
    }

    private static IReadOnlyList<ResultBoxObservation> Observe(DetectorFrame frame) =>
        [.. frame.Spots.Select(spot =>
        {
            (double X, double Y, double W, double H) = SpotGeometry.NormalizeQuad(
                spot.Quad,
                ResultStabilityHarness.FrameWidth,
                ResultStabilityHarness.FrameHeight);
            return new ResultBoxObservation(spot.Text, X, Y, W, H);
        })];

    private static ResultBoxObservation Observation(
        string text, double x, double y, double w, double h) => new(text, x, y, w, h);

    private static void AssertAtLeastHalfReduction(
        AxisDistribution baseline, AxisDistribution stabilized)
    {
        AssertReduction(baseline.X, stabilized.X, "X");
        AssertReduction(baseline.Y, stabilized.Y, "Y");
        AssertReduction(baseline.W, stabilized.W, "W");
        AssertReduction(baseline.H, stabilized.H, "H");
    }

    private static void AssertReduction(AxisDelta baseline, AxisDelta stabilized, string axis) =>
        Assert.True(
            stabilized.P95 <= baseline.P95 * 0.5d,
            $"{axis} p95 {stabilized.P95:R} is not at least 50% below baseline {baseline.P95:R}.");
}
