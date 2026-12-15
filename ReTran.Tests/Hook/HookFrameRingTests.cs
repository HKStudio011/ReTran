using ReTran.Core.Capture.Hook;
using Frame = ReTran.Core.Capture.Frame;

namespace RetranCore.Tests.Hook;

public sealed class HookFrameRingTests
{
    [Fact]
    public void ReadLatest_EmitsOnlyGreatestSequenceAndFreesClaimedSlots()
    {
        byte[] bytes = HookTestVector.Load();
        var ring = new HookFrameRing(bytes, 7, HookTestVector.Nonce);

        using Frame frame = Assert.IsType<Frame>(ring.ReadLatest());

        Assert.Equal(2, frame.Width);
        Assert.Equal(2, frame.Height);
        Assert.Equal(8, frame.Stride);
        Assert.Equal(HookTestVector.GoldenPixels, frame.Pixels);
        Assert.Equal(0u, HookTestVector.U32(bytes, 136));
        Assert.Equal(0u, HookTestVector.U32(bytes, 264));
        Assert.Equal(0u, HookTestVector.U32(bytes, 392));
        Assert.Null(ring.ReadLatest());
    }

    [Fact]
    public void ReadLatest_CopiesPixelsIntoOwnedFrame()
    {
        byte[] bytes = HookTestVector.Load();
        var ring = new HookFrameRing(bytes, 7, HookTestVector.Nonce);
        using Frame frame = Assert.IsType<Frame>(ring.ReadLatest());

        bytes.AsSpan(320, 16).Fill(0);

        Assert.Equal(HookTestVector.GoldenPixels, frame.Pixels);
        Assert.NotSame(bytes, frame.Pixels);
    }

    [Fact]
    public void ReadLatest_DiscardsStaleAndDuplicateSequencesWithoutEmission()
    {
        byte[] bytes = HookTestVector.Load();
        var ring = new HookFrameRing(bytes, 7, HookTestVector.Nonce);
        using Frame frame = Assert.IsType<Frame>(ring.ReadLatest());
        HookTestVector.WriteU32(bytes, 136, 2);
        HookTestVector.WriteU32(bytes, 264, 2);

        Assert.Null(ring.ReadLatest());
        Assert.Equal(0u, HookTestVector.U32(bytes, 136));
        Assert.Equal(0u, HookTestVector.U32(bytes, 264));
    }

    [Fact]
    public void ReadLatest_ReadingSlotIsNotReclaimedOrEmitted()
    {
        byte[] bytes = HookTestVector.Load();
        HookTestVector.WriteU32(bytes, 264, 3);
        var ring = new HookFrameRing(bytes, 7, HookTestVector.Nonce);

        using Frame frame = Assert.IsType<Frame>(ring.ReadLatest());

        Assert.All(frame.Pixels, value => Assert.Equal(0, value));
        Assert.Equal(0u, HookTestVector.U32(bytes, 136));
        Assert.Equal(3u, HookTestVector.U32(bytes, 264));
    }

    [Fact]
    public void ReadLatest_InvertedTimestampWithinBatch_IsRejectedAndReleased()
    {
        AssertSlotInvalid(bytes => HookTestVector.WriteI64(bytes, 160, 3_000));
    }

    [Fact]
    public void ReadLatest_TimestampOlderThanPreviousEmission_IsRejectedAndReleased()
    {
        byte[] bytes = HookTestVector.Load();
        var ring = new HookFrameRing(bytes, 7, HookTestVector.Nonce);
        using Frame first = Assert.IsType<Frame>(ring.ReadLatest());
        HookTestVector.WriteU64(bytes, 128, 3);
        HookTestVector.WriteI64(bytes, 160, 1_999);
        HookTestVector.WriteU32(bytes, 136, 2);

        Assert.Throws<InvalidDataException>(() => ring.ReadLatest());
        Assert.Equal(0u, HookTestVector.U32(bytes, 136));
        Assert.Equal(0u, HookTestVector.U32(bytes, 264));
    }

    [Fact]
    public void ReadLatest_EqualTimestampsAcrossSequencesAreAccepted()
    {
        byte[] bytes = HookTestVector.Load();
        HookTestVector.WriteI64(bytes, 160, 2_000);
        var ring = new HookFrameRing(bytes, 7, HookTestVector.Nonce);
        using Frame first = Assert.IsType<Frame>(ring.ReadLatest());
        HookTestVector.WriteU64(bytes, 128, 3);
        HookTestVector.WriteU32(bytes, 136, 2);

        using Frame second = Assert.IsType<Frame>(ring.ReadLatest());
        Assert.Equal(0u, HookTestVector.U32(bytes, 136));
        Assert.Equal(0u, HookTestVector.U32(bytes, 264));
    }

    [Theory]
    [InlineData(268, 2)]
    [InlineData(272, 0)]
    [InlineData(272, 3)]
    [InlineData(276, 0)]
    [InlineData(276, 3)]
    [InlineData(280, 12)]
    [InlineData(284, 12)]
    public void MalformedReadySlotScalarMetadata_IsRejectedAndReleased(int offset, uint value)
    {
        AssertSlotInvalid(bytes => HookTestVector.WriteU32(bytes, offset, value));
    }

    [Fact]
    public void MalformedReadySlotWideMetadata_IsRejectedAndReleased()
    {
        AssertSlotInvalid(bytes => HookTestVector.WriteU64(bytes, 256, 0));
        AssertSlotInvalid(bytes => HookTestVector.WriteI64(bytes, 288, -1));
        AssertSlotInvalid(bytes => HookTestVector.WriteU64(bytes, 296, 63));
        AssertSlotInvalid(bytes => bytes[304] = 1);
    }

    private static void AssertSlotInvalid(Action<byte[]> mutate)
    {
        byte[] bytes = HookTestVector.Load();
        mutate(bytes);
        var ring = new HookFrameRing(bytes, 7, HookTestVector.Nonce);

        Assert.Throws<InvalidDataException>(() => ring.ReadLatest());
        Assert.Equal(0u, HookTestVector.U32(bytes, 136));
        Assert.Equal(0u, HookTestVector.U32(bytes, 264));
        Assert.Equal(0u, HookTestVector.U32(bytes, 392));
    }
}
