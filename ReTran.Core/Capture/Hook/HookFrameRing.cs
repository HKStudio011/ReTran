using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace ReTran.Core.Capture.Hook;

/// <summary>
/// Consumes the latest complete frame from an aligned ABI v1 shared frame ring.
/// Đọc khung hình hoàn chỉnh mới nhất từ shared frame ring ABI v1 đã căn chỉnh.
/// </summary>
public sealed class HookFrameRing
{
    private readonly Memory<byte> _mapping;
    private readonly HookFrameMapLayout _layout;
    private ulong _lastEmittedSequence;
    private long _lastTimestampQpc;

    /// <summary>
    /// Opens a consumer over a validated frame mapping without taking ownership of its storage.
    /// Mở consumer trên frame mapping đã kiểm tra mà không chiếm quyền sở hữu vùng nhớ lưu trữ.
    /// </summary>
    /// <param name="mapping">Complete writable mapping with an aligned base address. Mapping writable hoàn chỉnh có địa chỉ nền đã căn chỉnh.</param>
    /// <param name="expectedGeneration">Expected nonzero frame-map generation. Generation frame-map khác không mong đợi.</param>
    /// <param name="expectedNonce">Expected 16-byte session nonce. Nonce session 16 byte mong đợi.</param>
    /// <exception cref="ArgumentException">The nonce length is not 16 bytes. Chiều dài nonce không phải 16 byte.</exception>
    /// <exception cref="InvalidDataException">The mapping violates ABI v1. Mapping vi phạm ABI v1.</exception>
    /// <exception cref="OverflowException">Checked ABI arithmetic overflows. Phép tính ABI có kiểm tra bị tràn số.</exception>
    public HookFrameRing(Memory<byte> mapping, ulong expectedGeneration, ReadOnlySpan<byte> expectedNonce)
    {
        _layout = HookProtocol.ValidateFrameMap(mapping.Span, expectedGeneration, expectedNonce);
        _mapping = mapping;
    }

    /// <summary>
    /// Claims all currently ready slots, emits only the greatest new sequence, and frees every claimed slot.
    /// Claim mọi slot đang ready, chỉ phát sequence mới lớn nhất và giải phóng mọi slot đã claim.
    /// </summary>
    /// <returns>An owned latest frame, or <see langword="null"/> when no new frame exists. Khung mới nhất sở hữu riêng, hoặc <see langword="null"/> khi không có khung mới.</returns>
    /// <exception cref="InvalidDataException">A claimed slot violates ABI v1. Một slot đã claim vi phạm ABI v1.</exception>
    public Frame? ReadLatest()
    {
        Span<int> claimed = stackalloc int[3];
        int claimedCount = 0;
        try
        {
            for (int slot = 0; slot < 3; slot++)
            {
                // ABI offsets preserve alignment. The successful CAS has acquire semantics, so the
                // producer's metadata/pixel writes are visible before this reader accesses them.
                ref int state = ref SlotState(slot);
                if (Interlocked.CompareExchange(ref state, 3, 2) == 2)
                    claimed[claimedCount++] = slot;
            }

            Span<SlotMetadata> candidates = stackalloc SlotMetadata[3];
            for (int i = 0; i < claimedCount; i++) candidates[i] = ValidateSlot(claimed[i]);
            candidates[..claimedCount].Sort(static (left, right) => left.Sequence.CompareTo(right.Sequence));

            SlotMetadata latest = default;
            ulong previousSequence = _lastEmittedSequence;
            long previousTimestamp = _lastTimestampQpc;
            foreach (SlotMetadata candidate in candidates[..claimedCount])
            {
                if (candidate.Sequence <= previousSequence) continue;
                if (candidate.TimestampQpc < previousTimestamp) throw Invalid("timestamp");
                latest = candidate;
                previousSequence = candidate.Sequence;
                previousTimestamp = candidate.TimestampQpc;
            }

            if (latest.Sequence == 0) return null;

            byte[] pixels = new byte[latest.PayloadBytes];
            _mapping.Span.Slice(latest.SlotOffset + 64, latest.PayloadBytes).CopyTo(pixels);
            Frame frame = Frame.FromBgra(latest.Width, latest.Height, pixels);
            _lastEmittedSequence = latest.Sequence;
            _lastTimestampQpc = latest.TimestampQpc;
            return frame;
        }
        finally
        {
            for (int i = 0; i < claimedCount; i++)
            {
                // Release-store Free only after the owned copy is complete; Rust must never reclaim Reading.
                Volatile.Write(ref SlotState(claimed[i]), 0);
            }
        }
    }

    private ref int SlotState(int slot) =>
        ref MemoryMarshal.Cast<byte, int>(_mapping.Span.Slice(SlotOffset(slot) + 8, 4))[0];

    private SlotMetadata ValidateSlot(int slot)
    {
        int offset = SlotOffset(slot);
        ReadOnlySpan<byte> header = _mapping.Span.Slice(offset, 64);
        ulong sequence = U64(header, 0);
        uint width = U32(header, 16);
        uint height = U32(header, 20);
        uint stride = U32(header, 24);
        uint payloadBytes = U32(header, 28);
        long timestampQpc = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(32, 8));

        if (sequence == 0) throw Invalid("sequence");
        if (U32(header, 12) != 1) throw Invalid("slot format");
        if (width == 0 || height == 0 || width > _layout.Width || height > _layout.Height)
            throw Invalid("frame dimensions");
        if (stride != checked(width * 4)) throw Invalid("frame stride");
        if (payloadBytes != checked(stride * height)) throw Invalid("payload bytes");
        if (timestampQpc < 0) throw Invalid("timestamp");
        if (U64(header, 40) != 64) throw Invalid("payload offset");
        if (header.Slice(48, 16).IndexOfAnyExcept((byte)0) >= 0) throw Invalid("slot reserved bytes");

        int payload = checked((int)payloadBytes);
        if (checked((ulong)64 + payloadBytes) > _layout.SlotStrideBytes) throw Invalid("payload capacity");
        return new(sequence, offset, checked((int)width), checked((int)height), payload, timestampQpc);
    }

    private int SlotOffset(int slot) => checked(128 + slot * (int)_layout.SlotStrideBytes);

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(offset, 4));

    private static ulong U64(ReadOnlySpan<byte> bytes, int offset) =>
        BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(offset, 8));

    private static InvalidDataException Invalid(string field) =>
        new($"Invalid hook ABI metadata: {field}.");

    private readonly record struct SlotMetadata(
        ulong Sequence,
        int SlotOffset,
        int Width,
        int Height,
        int PayloadBytes,
        long TimestampQpc);
}
