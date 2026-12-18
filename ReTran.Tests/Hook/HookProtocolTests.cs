using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ReTran.Core.Capture.Hook;

namespace RetranCore.Tests.Hook;

public sealed class HookProtocolTests
{
    [Fact]
    public void AbiVector_MatchesRustFixture()
    {
        byte[] bytes = HookTestVector.Load();

        Assert.Equal(512, bytes.Length);
        Assert.Equal("C2C161C46D5680EFB57B547E6E591B2B5207E0371C37DF9AEC788E215BCB01CA",
            Convert.ToHexString(SHA256.HashData(bytes)));
        Assert.Equal("RTHKFRM1", Encoding.ASCII.GetString(bytes, 0, 8));
        Assert.Equal(1u, HookTestVector.U32(bytes, 8));
        Assert.Equal(128u, HookTestVector.U32(bytes, 12));
        Assert.Equal(7ul, HookTestVector.U64(bytes, 16));
        Assert.Equal(HookTestVector.Nonce, bytes[24..40]);
        Assert.Equal(2u, HookTestVector.U32(bytes, 40));
        Assert.Equal(2u, HookTestVector.U32(bytes, 44));
        Assert.Equal(8u, HookTestVector.U32(bytes, 48));
        Assert.Equal(1u, HookTestVector.U32(bytes, 52));
        Assert.Equal(3u, HookTestVector.U32(bytes, 56));
        Assert.Equal(64u, HookTestVector.U32(bytes, 60));
        Assert.Equal(128ul, HookTestVector.U64(bytes, 64));
        Assert.Equal(512ul, HookTestVector.U64(bytes, 72));
        Assert.All(bytes[80..128], value => Assert.Equal(0, value));

        Assert.Equal(1ul, HookTestVector.U64(bytes, 128));
        Assert.Equal(2u, HookTestVector.U32(bytes, 136));
        Assert.Equal(2ul, HookTestVector.U64(bytes, 256));
        Assert.Equal(2u, HookTestVector.U32(bytes, 264));
        Assert.Equal(1u, HookTestVector.U32(bytes, 268));
        Assert.Equal(2u, HookTestVector.U32(bytes, 272));
        Assert.Equal(2u, HookTestVector.U32(bytes, 276));
        Assert.Equal(8u, HookTestVector.U32(bytes, 280));
        Assert.Equal(16u, HookTestVector.U32(bytes, 284));
        Assert.Equal(2_000L, HookTestVector.I64(bytes, 288));
        Assert.Equal(64ul, HookTestVector.U64(bytes, 296));
        Assert.All(bytes[304..320], value => Assert.Equal(0, value));
        Assert.Equal(HookTestVector.GoldenPixels, bytes[320..336]);
        Assert.Equal(0ul, HookTestVector.U64(bytes, 384));
        Assert.Equal(0u, HookTestVector.U32(bytes, 392));

        HookFrameMapLayout layout = HookProtocol.ValidateFrameMap(bytes, 7, HookTestVector.Nonce);
        Assert.Equal(new HookFrameMapLayout(2, 2, 8, 128, 512), layout);
    }

    [Theory]
    [InlineData(8, 2)]
    [InlineData(12, 64)]
    [InlineData(40, 0)]
    [InlineData(44, 0)]
    [InlineData(48, 12)]
    [InlineData(52, 2)]
    [InlineData(56, 4)]
    [InlineData(60, 32)]
    public void MalformedScalarHeaderField_IsRejected(int offset, uint value)
    {
        byte[] bytes = HookTestVector.Load();
        HookTestVector.WriteU32(bytes, offset, value);

        Assert.Throws<InvalidDataException>(() =>
            HookProtocol.ValidateFrameMap(bytes, 7, HookTestVector.Nonce));
    }

    [Fact]
    public void MalformedIdentityWideSizesAndReservedAreas_AreRejected()
    {
        AssertInvalid(bytes => HookTestVector.WriteU32(bytes, 0, 0));
        AssertInvalid(bytes => HookTestVector.WriteU64(bytes, 16, 8));
        AssertInvalid(bytes => bytes[24] ^= 1);
        AssertInvalid(bytes => HookTestVector.WriteU64(bytes, 64, 192));
        AssertInvalid(bytes => HookTestVector.WriteU64(bytes, 72, 513));
        AssertInvalid(bytes => bytes[80] = 1);
        AssertInvalid(bytes => { }, expectedGeneration: 8);
        AssertInvalid(bytes => { }, nonce: [15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0]);
        Assert.Throws<InvalidDataException>(() =>
            HookProtocol.ValidateFrameMap(HookTestVector.Load()[..511], 7, HookTestVector.Nonce));
    }

    [Fact]
    public void ZeroGeneration_IsRejected()
    {
        byte[] bytes = HookTestVector.Load();
        HookTestVector.WriteU64(bytes, 16, 0);

        Assert.Throws<InvalidDataException>(() =>
            HookProtocol.ValidateFrameMap(bytes, 0, HookTestVector.Nonce));
    }

    [Theory]
    [InlineData(3841, 2160)]
    [InlineData(3840, 2161)]
    [InlineData(uint.MaxValue, uint.MaxValue)]
    public void DimensionsAbove4K_AreRejectedBeforeAllocation(uint width, uint height)
    {
        Assert.Throws<InvalidDataException>(() => HookProtocol.CreateLayout(width, height));

        byte[] bytes = HookTestVector.Load();
        HookTestVector.WriteU32(bytes, 40, width);
        HookTestVector.WriteU32(bytes, 44, height);
        Assert.Throws<InvalidDataException>(() =>
            HookProtocol.ValidateFrameMap(bytes, 7, HookTestVector.Nonce));
    }

    [Fact]
    public void Exact4KLayout_IsAcceptedWithoutAllocatingMapping()
    {
        HookFrameMapLayout layout = HookProtocol.CreateLayout(3840, 2160);

        Assert.Equal(15360u, layout.Stride);
        Assert.Equal(33_177_664UL, layout.SlotStrideBytes);
        Assert.Equal(99_533_120UL, layout.MappingBytes);
        Assert.True(layout.MappingBytes <= 100_000_000UL);
    }

    [Fact]
    public void MappingBytesAboveCap_AreRejectedFromHeaderOnly()
    {
        byte[] bytes = HookTestVector.Load();
        HookTestVector.WriteU64(bytes, 72, 100_000_001UL);

        Assert.Throws<InvalidDataException>(() => HookProtocol.ValidateFrameMapHeader(
            bytes, 100_000_001UL, 7, HookTestVector.Nonce));
    }

    private static void AssertInvalid(Action<byte[]> mutate, ulong expectedGeneration = 7, byte[]? nonce = null)
    {
        byte[] bytes = HookTestVector.Load();
        mutate(bytes);
        Assert.Throws<InvalidDataException>(() =>
            HookProtocol.ValidateFrameMap(bytes, expectedGeneration, nonce ?? HookTestVector.Nonce));
    }
}

internal static class HookTestVector
{
    internal static readonly byte[] Nonce = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
    internal static readonly byte[] GoldenPixels =
        [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255];

    internal static byte[] Load() => File.ReadAllBytes(Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "../../../Hook/Fixtures/abi-v1-2x2.bin")));

    internal static uint U32(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));

    internal static ulong U64(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(offset, 8));

    internal static long I64(byte[] bytes, int offset) =>
        BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(offset, 8));

    internal static void WriteU32(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), value);

    internal static void WriteU64(byte[] bytes, int offset, ulong value) =>
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset, 8), value);

    internal static void WriteI64(byte[] bytes, int offset, long value) =>
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset, 8), value);
}
