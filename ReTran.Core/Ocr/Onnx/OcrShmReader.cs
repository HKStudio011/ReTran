using System.Diagnostics;
using System.IO.MemoryMappedFiles;

namespace ReTran.Core.Ocr.Onnx;

/// <summary>
/// Reads BGRA frames the Core publishes into a named shared-memory section — the C# port of the
/// Python sidecar's <c>retran_core.ocr.shm.ShmReader</c>. Unlike the Python reader, whose
/// <c>mmap</c> creates a zero-filled section when the name is missing, this reader opens with
/// <see cref="MemoryMappedFile.OpenExisting(string)"/>: a missing section is an open error, never
/// a provisional zero-filled mapping that would pin the writer's section read-only.
/// Đọc khung BGRA mà Core ghi vào vùng shared memory có tên — bản port C# của
/// <c>retran_core.ocr.shm.ShmReader</c> phía sidecar Python. Khác reader Python (mà <c>mmap</c>
/// tạo section zero-filled khi tên chưa tồn tại), reader này mở bằng
/// <see cref="MemoryMappedFile.OpenExisting(string)"/>: section thiếu là lỗi mở, không bao giờ là
/// mapping zero-filled tạm giữ section của writer ở trạng thái chỉ đọc.
/// </summary>
/// <remarks>
/// Seqlock semantics mirror the Python reader: wait up to ~1 s for the expected seq (even =
/// stable), poll every 1 ms, discard and retry torn copies (header invalid mid-copy, or seq moved
/// on) at most 100 times and never past the ~1 s deadline; the payload is copied out as an owned
/// <c>byte[]</c>, never a view of the section. The section is mapped once and kept for the
/// reader's lifetime; an invalid header (wrong magic/version) disposes the mapping so a later
/// read re-opens and re-validates it.
/// Ngữ nghĩa seqlock phỏng theo reader Python: chờ seq mong muốn tối đa ~1 s (chẵn = ổn định),
/// poll mỗi 1 ms, bỏ và retry bản copy torn (header invalid giữa chừng copy, hoặc seq đã sang
/// khung khác) tối đa 100 lần và không quá hạn ~1 s; payload được copy ra thành <c>byte[]</c>
/// owned, không bao giờ là view của section. Section được map một lần và giữ suốt đời reader;
/// header invalid (magic/version sai) làm dispose mapping để lần read sau mở lại và validate lại.
/// </remarks>
public sealed class OcrShmReader : IDisposable
{
    // Bounded wait + retry budget, mirrored from retran_core.ocr.shm.
    // Chờ có giới hạn + ngân sách retry, phỏng theo retran_core.ocr.shm.
    private const int WaitForSeqMs = 1000;
    private const int MaxTornRetries = 100;
    private const int PollMs = 1;

    private readonly string _name;
    private MemoryMappedFile? _section;
    private MemoryMappedViewAccessor? _view;
    private bool _disposed;

    /// <summary>
    /// Creates a reader for the named OCR section; nothing is mapped until the first
    /// <see cref="Read"/>. Tạo reader cho vùng OCR có tên; chưa map gì cho đến lần
    /// <see cref="Read"/> đầu tiên.
    /// </summary>
    /// <param name="mapName">
    /// Windows mapping name of the section (e.g. <see cref="OcrShm.Name"/>).
    /// Tên mapping Windows của section (vd <see cref="OcrShm.Name"/>).
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="mapName"/> is null. <paramref name="mapName"/> null.
    /// </exception>
    public OcrShmReader(string mapName)
    {
        ArgumentNullException.ThrowIfNull(mapName);
        _name = mapName;
    }

    /// <summary>
    /// Returns the stable frame published under <paramref name="seq"/>: waits up to ~1 s for the
    /// section's seqlock counter to reach it (even = stable), then copies the payload out under
    /// seqlock rules — a frame overwritten mid-copy is discarded and retried, at most 100 times
    /// and never past the ~1 s deadline. Trả về khung ổn định đã ghi dưới <paramref name="seq"/>:
    /// chờ tối đa ~1 s để bộ đếm seqlock của section đạt tới nó (chẵn = ổn định), rồi copy
    /// payload ra theo luật seqlock — khung bị ghi đè giữa chừng copy bị bỏ và retry, tối đa
    /// 100 lần và không quá hạn ~1 s.
    /// </summary>
    /// <param name="seq">
    /// The stable (even) seq <see cref="Ocr.OcrShmWriter.Publish"/> returned for the frame to
    /// read. Seq ổn định (chẵn) mà <see cref="Ocr.OcrShmWriter.Publish"/> trả về cho khung cần đọc.
    /// </param>
    /// <returns>
    /// An owned BGRA copy of the frame plus its width and height in pixels.
    /// Bản copy BGRA owned của khung kèm chiều rộng và chiều cao theo pixel.
    /// </returns>
    /// <exception cref="ObjectDisposedException">Thrown when the reader was disposed. Ném khi reader đã bị dispose.</exception>
    /// <exception cref="InvalidOperationException">
    /// The section cannot be opened (no writer has created it) or its header is not a ReTran OCR
    /// section (wrong magic/version). Section không mở được (chưa writer nào tạo) hoặc header
    /// không phải section ReTran OCR (magic/version sai).
    /// </exception>
    /// <exception cref="TimeoutException">
    /// The expected seq never appeared, or copies stayed torn / the header stayed invalid past the
    /// retry budget or the ~1 s deadline. Seq mong muốn không bao giờ xuất hiện, hoặc các bản copy
    /// vẫn torn / header vẫn invalid vượt ngân sách retry hoặc hạn ~1 s.
    /// </exception>
    public (byte[] Bgra, int Width, int Height) Read(long seq)
    {
        MemoryMappedViewAccessor view = EnsureSection();
        Stopwatch watch = Stopwatch.StartNew();
        int torn = 0;
        while (true)
        {
            long seqBefore = view.ReadInt64(OcrShm.OffsetSeq);
            if (seqBefore != seq || (seqBefore & 1L) != 0)
            {
                if (watch.ElapsedMilliseconds >= WaitForSeqMs)
                {
                    throw new TimeoutException(
                        $"frame seq {seq} in shared memory '{_name}' was not readable within " +
                        $"{WaitForSeqMs / 1000}s (header seq {seqBefore}, {torn} torn read(s) discarded)");
                }
                Thread.Sleep(PollMs);
                continue;
            }

            (byte[] Bgra, int Width, int Height) frame;
            try
            {
                frame = CopyFrame(view);
            }
            catch (InvalidOperationException)
            {
                // A header invalid while the seqlock reads even is a torn window (the writer was
                // mid-update when we copied): retry like a torn read instead of failing transport.
                // Header invalid trong khi seqlock đọc ra số chẵn là cửa sổ torn (writer đang
                // giữa lúc cập nhật khi ta copy): retry như một torn read thay vì fail transport.
                torn++;
                if (torn >= MaxTornRetries || watch.ElapsedMilliseconds >= WaitForSeqMs)
                {
                    throw new TimeoutException(
                        $"frame header at seq {seq} in shared memory '{_name}' stayed invalid for " +
                        $"{torn} read(s) (cap {MaxTornRetries} or {WaitForSeqMs / 1000}s deadline)");
                }
                Thread.Sleep(PollMs);
                continue;
            }

            if (view.ReadInt64(OcrShm.OffsetSeq) == seqBefore)
            {
                return (frame.Bgra, frame.Width, frame.Height);
            }

            // Torn: a writer moved on while we were copying — discard and retry.
            // Torn: writer đã sang khung khác trong lúc ta copy — bỏ và retry.
            torn++;
            if (torn >= MaxTornRetries || watch.ElapsedMilliseconds >= WaitForSeqMs)
            {
                throw new TimeoutException(
                    $"frame at seq {seq} in shared memory '{_name}' stayed torn after {torn} " +
                    $"read(s) (cap {MaxTornRetries} or {WaitForSeqMs / 1000}s deadline)");
            }
            Thread.Sleep(PollMs);
        }
    }

    /// <summary>
    /// Releases the section mapping. Giải phóng mapping của section.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _view?.Dispose();
        _section?.Dispose();
    }

    /// <summary>
    /// Opens + validates the mapping once; a missing section or a foreign header leaves no mapping
    /// behind, so the next <see cref="Read"/> re-opens and re-validates.
    /// Mở + validate mapping một lần; section thiếu hoặc header của vùng nhớ lạ để lại không có
    /// mapping nào, nên lần <see cref="Read"/> sau sẽ mở lại và validate lại.
    /// </summary>
    private MemoryMappedViewAccessor EnsureSection()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_view is not null)
        {
            return _view;
        }

        MemoryMappedFile section;
        try
        {
            section = MemoryMappedFile.OpenExisting(_name);
        }
        catch (Exception ex)
        {
            // Empirically .NET 10 throws FileNotFoundException for a missing section (the
            // NameNotFoundException of the brief / .NET Framework docs does not exist in
            // .NET 10); every open failure is an open error, inner reason preserved.
            // Thực nghiệm: .NET 10 ném FileNotFoundException cho section thiếu (NameNotFoundException
            // trong brief / tài liệu .NET Framework không tồn tại trong .NET 10); mọi lỗi mở đều
            // là lỗi mở, lý do bên trong được giữ lại.
            throw new InvalidOperationException(
                $"cannot open OCR shared memory '{_name}' (no writer has created the section yet): " +
                ex.Message,
                ex);
        }

        MemoryMappedViewAccessor view;
        try
        {
            view = section.CreateViewAccessor(0, OcrShm.TotalSize, MemoryMappedFileAccess.Read);
        }
        catch (Exception ex)
        {
            section.Dispose();
            throw new InvalidOperationException($"cannot open OCR shared memory '{_name}': {ex.Message}", ex);
        }

        uint magic = view.ReadUInt32(0);
        int version = view.ReadInt32(OcrShm.OffsetVersion);
        if (magic != OcrShm.Magic || version != OcrShm.Version)
        {
            // Release the mapping immediately: keeping it would pin the section and block Core
            // from (re)creating it.
            // Giải phóng mapping ngay: giữ nó sẽ pin section và chặn Core (re)tạo vùng nhớ.
            view.Dispose();
            section.Dispose();
            throw new InvalidOperationException(
                $"OCR shared memory '{_name}' is not a ReTran OCR section " +
                $"(magic 0x{magic:X8}, version {version})");
        }

        _section = section;
        _view = view;
        return view;
    }

    /// <summary>
    /// Snapshots the payload into an owned array, validating the frame header first (a frame
    /// overwritten mid-update fails here and is retried as torn by <see cref="Read"/>).
    /// Snapshot payload thành mảng owned, validate header khung trước (khung bị ghi đè giữa lúc
    /// cập nhật sẽ fail ở đây và được <see cref="Read"/> retry như torn).
    /// </summary>
    private (byte[] Bgra, int Width, int Height) CopyFrame(MemoryMappedViewAccessor view)
    {
        int width = view.ReadInt32(OcrShm.OffsetWidth);
        int height = view.ReadInt32(OcrShm.OffsetHeight);
        int stride = view.ReadInt32(OcrShm.OffsetStride);
        int format = view.ReadInt32(OcrShm.OffsetFormat);
        if (format != OcrShm.FormatBgra32 || width <= 0 || height <= 0
            || width > OcrShm.MaxWidth || height > OcrShm.MaxHeight || stride != width * 4)
        {
            throw new InvalidOperationException(
                $"invalid frame header in shared memory '{_name}' " +
                $"({width}x{height}, stride {stride}, format {format})");
        }

        int length = height * stride;
        byte[] bgra = new byte[length];
        view.ReadArray(OcrShm.HeaderSize, bgra, 0, length);
        return (bgra, width, height);
    }
}
