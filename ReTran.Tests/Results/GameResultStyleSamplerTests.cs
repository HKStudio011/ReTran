using ReTran.Core.Capture;
using ReTran.Core.Serve.Results;
using Frame = ReTran.Core.Capture.Frame;

namespace RetranCore.Tests;

public class GameResultStyleSamplerTests
{
    [Fact]
    public void SolidBackground_HighContrastForeground_ExtractsValidPair()
    {
        using Frame frame = FrameWithBox(100, 100, background: White, box: Black);
        GameResultStyleSampler sampler = new();

        GameResultStyle? style = sampler.Sample(
            frame, trackId: 1, x: 0.2d, y: 0.2d, w: 0.4d, h: 0.4d, snapped: false);

        Assert.Equal("#FFFFFF", style?.BackgroundColor);
        Assert.Equal("#000000", style?.TextColor);
    }

    [Fact]
    public void GradientBackground_FallsBackWithoutThrowing()
    {
        using Frame frame = CreateFrame(100, 100, static (x, _) =>
        {
            byte value = (byte)(x * 255 / 99);
            return (value, value, value);
        });
        GameResultStyleSampler sampler = new();

        GameResultStyle? style = sampler.Sample(
            frame, trackId: 1, x: 0.2d, y: 0.2d, w: 0.4d, h: 0.4d, snapped: false);

        Assert.Null(style);
    }

    [Fact]
    public void NoisyBackground_FallsBackWithoutThrowing()
    {
        using Frame frame = CreateFrame(100, 100, static (x, y) => ((x * 31 + y * 17) & 1) == 0 ? White : Black);
        GameResultStyleSampler sampler = new();

        GameResultStyle? style = sampler.Sample(
            frame, trackId: 1, x: 0.2d, y: 0.2d, w: 0.4d, h: 0.4d, snapped: false);

        Assert.Null(style);
    }

    [Fact]
    public void PeriodicBackgroundWhosePeriodDividesStride_FallsBackWithoutThrowing()
    {
        const int frameSize = 100;
        const int patternPeriod = 3;
        const double x = 0.2d;
        const double y = 0.2d;
        const double w = 0.3d;
        const double h = 0.3d;
        int boxLeft = (int)Math.Floor(x * frameSize);
        int boxTop = (int)Math.Floor(y * frameSize);
        int boxRight = (int)Math.Ceiling((x + w) * frameSize) - 1;
        int boxBottom = (int)Math.Ceiling((y + h) * frameSize) - 1;
        int ringSpan = boxRight - boxLeft + 1 + (2 * GameResultStyleSampler.RingThickness);
        int step = GameResultStyleSampler.SamplingStep(ringSpan, ringSpan);

        // Box 20..49 plus the 4 px ring on each side is 16..53: span 38, stride 3.
        Assert.Equal(38, ringSpan);
        Assert.Equal(3, step);
        Assert.Equal(0, step % patternPeriod);

        using Frame frame = CreateFrame(frameSize, frameSize, static (px, py) =>
            ((px + py) % patternPeriod) == 0 ? Black : White);
        GameResultStyleSampler sampler = new();

        GameResultStyle? style = sampler.Sample(
            frame, trackId: 1, x: x, y: y, w: w, h: h, snapped: false);

        Assert.Null(style);
    }

    [Fact]
    public void LowContrastPair_IsRejected()
    {
        using Frame frame = FrameWithBox(100, 100, background: (128, 128, 128), box: (150, 150, 150));
        GameResultStyleSampler sampler = new();

        GameResultStyle? style = sampler.Sample(
            frame, trackId: 1, x: 0.2d, y: 0.2d, w: 0.4d, h: 0.4d, snapped: false);

        Assert.Null(style);
    }

    [Fact]
    public void StyleCache_IsBoundedByActiveTracksAndRefreshesAfterSnap()
    {
        using Frame whiteFrame = FrameWithBox(100, 100, background: White, box: Black);
        using Frame blackFrame = FrameWithBox(100, 100, background: Black, box: White);
        GameResultStyleSampler sampler = new();

        GameResultStyle? first = sampler.Sample(
            whiteFrame, trackId: 1, x: 0.2d, y: 0.2d, w: 0.4d, h: 0.4d, snapped: false);
        GameResultStyle? cached = sampler.Sample(
            blackFrame, trackId: 1, x: 0.2d, y: 0.2d, w: 0.4d, h: 0.4d, snapped: false);
        GameResultStyle? snapped = sampler.Sample(
            blackFrame, trackId: 1, x: 0.2d, y: 0.2d, w: 0.4d, h: 0.4d, snapped: true);

        Assert.Equal(new GameResultStyle("#FFFFFF", "#000000"), first);
        Assert.Equal(first, cached);
        Assert.Equal(new GameResultStyle("#000000", "#FFFFFF"), snapped);

        for (int trackId = 2; trackId <= 120; trackId++)
            sampler.Sample(whiteFrame, trackId, 0.1d, 0.1d, 0.1d, 0.1d, snapped: false);
        Assert.Equal(120, sampler.CachedTrackCount);

        sampler.Retain([1, 2, 3, 4, 5]);
        Assert.Equal(5, sampler.CachedTrackCount);
    }

    [Fact]
    public void StyleCache_RefreshesEveryTenCycles()
    {
        using Frame whiteFrame = FrameWithBox(100, 100, background: White, box: Black);
        using Frame blackFrame = FrameWithBox(100, 100, background: Black, box: White);
        GameResultStyleSampler sampler = new();
        GameResultStyle? expected = sampler.Sample(
            whiteFrame, trackId: 1, x: 0.2d, y: 0.2d, w: 0.4d, h: 0.4d, snapped: false);

        for (int cycle = 2; cycle < 10; cycle++)
        {
            GameResultStyle? cached = sampler.Sample(
                blackFrame, trackId: 1, x: 0.2d, y: 0.2d, w: 0.4d, h: 0.4d, snapped: false);
            Assert.Equal(expected, cached);
        }

        GameResultStyle? refreshed = sampler.Sample(
            blackFrame, trackId: 1, x: 0.2d, y: 0.2d, w: 0.4d, h: 0.4d, snapped: false);
        Assert.Equal(new GameResultStyle("#000000", "#FFFFFF"), refreshed);
    }

    private static readonly (byte B, byte G, byte R) White = (255, 255, 255);
    private static readonly (byte B, byte G, byte R) Black = (0, 0, 0);

    private static Frame CreateFrame(int width, int height, Func<int, int, (byte B, byte G, byte R)> colorAt)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                (byte B, byte G, byte R) = colorAt(x, y);
                int offset = (y * width + x) * 4;
                pixels[offset] = B;
                pixels[offset + 1] = G;
                pixels[offset + 2] = R;
                pixels[offset + 3] = 255;
            }
        }

        return Frame.FromBgra(width, height, pixels);
    }

    private static Frame FrameWithBox(
        int width, int height,
        (byte B, byte G, byte R) background,
        (byte B, byte G, byte R) box) =>
        CreateFrame(width, height, (x, y) =>
            x is >= 20 and < 60 && y is >= 20 and < 60 ? box : background);
}