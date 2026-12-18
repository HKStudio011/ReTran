using System.Buffers.Binary;

namespace ReTran.Core.Capture.Hook;

/// <summary>
/// Checked dimensions and byte offsets derived from an ABI v1 frame mapping.
/// Kích thước và offset byte đã kiểm tra được suy ra từ frame mapping ABI v1.
/// </summary>
/// <param name="Width">Capacity width in pixels. Chiều rộng dung lượng theo pixel.</param>
/// <param name="Height">Capacity height in pixels. Chiều cao dung lượng theo pixel.</param>
/// <param name="Stride">Capacity bytes per row. Số byte mỗi hàng của dung lượng.</param>
/// <param name="SlotStrideBytes">Aligned distance between slot headers. Khoảng cách đã căn chỉnh giữa các slot header.</param>
/// <param name="MappingBytes">Exact total mapping length. Tổng chiều dài chính xác của mapping.</param>
public readonly record struct HookFrameMapLayout(
    uint Width,
    uint Height,
    uint Stride,
    ulong SlotStrideBytes,
    ulong MappingBytes);

/// <summary>
/// Validates the fixed-width little-endian ABI shared with the native hook.
/// Kiểm tra ABI little-endian có độ rộng cố định dùng chung với native hook.
/// </summary>
public static class HookProtocol
{
    internal const uint MaxWidth = 3840;
    internal const uint MaxHeight = 2160;
    internal const ulong MaxMappingBytes = 100_000_000;

    /// <summary>
    /// Validates a complete frame mapping header and returns its checked layout.
    /// Kiểm tra toàn bộ frame mapping header và trả về layout đã được kiểm tra.
    /// </summary>
    /// <param name="mapping">Complete frame mapping bytes. Toàn bộ byte của frame mapping.</param>
    /// <param name="expectedGeneration">Expected nonzero frame-map generation. Generation frame-map khác không mong đợi.</param>
    /// <param name="expectedNonce">Expected 16-byte session nonce. Nonce session 16 byte mong đợi.</param>
    /// <returns>The checked mapping layout. Layout mapping đã được kiểm tra.</returns>
    /// <exception cref="ArgumentException">The nonce length is not 16 bytes. Chiều dài nonce không phải 16 byte.</exception>
    /// <exception cref="InvalidDataException">The mapping violates ABI v1. Mapping vi phạm ABI v1.</exception>
    /// <exception cref="OverflowException">Checked ABI arithmetic overflows. Phép tính ABI có kiểm tra bị tràn số.</exception>
    public static HookFrameMapLayout ValidateFrameMap(
        ReadOnlySpan<byte> mapping,
        ulong expectedGeneration,
        ReadOnlySpan<byte> expectedNonce) =>
        ValidateFrameMapHeader(mapping, checked((ulong)mapping.Length), expectedGeneration, expectedNonce);

    internal static HookFrameMapLayout ValidateFrameMapHeader(
        ReadOnlySpan<byte> mapping,
        ulong mappingBytes,
        ulong expectedGeneration,
        ReadOnlySpan<byte> expectedNonce)
    {
        if (expectedNonce.Length != 16)
            throw new ArgumentException("The hook session nonce must contain 16 bytes.", nameof(expectedNonce));
        if (mapping.Length < 128) throw Invalid("mapping length");
        if (!mapping[..8].SequenceEqual("RTHKFRM1"u8)) throw Invalid("magic");
        if (U32(mapping, 8) != 1) throw Invalid("ABI version");
        if (U32(mapping, 12) != 128) throw Invalid("header bytes");
        if (expectedGeneration == 0 || U64(mapping, 16) != expectedGeneration) throw Invalid("generation");
        if (!mapping.Slice(24, 16).SequenceEqual(expectedNonce)) throw Invalid("nonce");

        HookFrameMapLayout layout = CreateLayout(U32(mapping, 40), U32(mapping, 44));
        if (U32(mapping, 48) != layout.Stride) throw Invalid("capacity stride");
        if (U32(mapping, 52) != 1) throw Invalid("format");
        if (U32(mapping, 56) != 3) throw Invalid("slot count");
        if (U32(mapping, 60) != 64) throw Invalid("slot header bytes");
        if (U64(mapping, 64) != layout.SlotStrideBytes) throw Invalid("slot stride");
        if (U64(mapping, 72) != layout.MappingBytes || layout.MappingBytes != mappingBytes)
            throw Invalid("mapping bytes");
        if (mapping.Slice(80, 48).IndexOfAnyExcept((byte)0) >= 0) throw Invalid("reserved bytes");
        return layout;
    }

    internal static HookFrameMapLayout CreateLayout(uint width, uint height)
    {
        if (width == 0 || height == 0 || width > MaxWidth || height > MaxHeight)
            throw Invalid("dimensions");
        uint stride = checked(width * 4);
        ulong payloadBytes = checked((ulong)stride * height);
        ulong slotStride = checked(64UL + payloadBytes);
        slotStride = checked(slotStride + 63) & ~63UL;
        ulong mappingBytes = checked(128UL + checked(3UL * slotStride));
        if (mappingBytes > MaxMappingBytes) throw Invalid("mapping bytes");
        return new(width, height, stride, slotStride, mappingBytes);
    }

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));

    private static ulong U64(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(offset, 8));

    private static InvalidDataException Invalid(string field) =>
        new($"Invalid hook ABI metadata: {field}.");
}
