namespace ReTran_App.Services;

/// <summary>
/// Describes an App-owned wallpaper PNG and its decoded dimensions and persisted byte length.
/// Mô tả wallpaper PNG do App sở hữu cùng kích thước đã decode và độ dài byte đã lưu.
/// </summary>
/// <param name="Id">App-generated asset ID in GUID <c>N</c> format; never a user-supplied filesystem path. ID asset do App sinh ở định dạng GUID <c>N</c>; không phải đường dẫn filesystem do user cung cấp.</param>
/// <param name="Width">Decoded image width in pixels, from 1 through 4096. Chiều rộng ảnh đã decode tính bằng pixel, từ 1 đến 4096.</param>
/// <param name="Height">Decoded image height in pixels, from 1 through 4096. Chiều cao ảnh đã decode tính bằng pixel, từ 1 đến 4096.</param>
/// <param name="LengthBytes">Normalized/prepared PNG length, from 1 through 67,108,864 bytes (64 MiB). Độ dài PNG đã chuẩn hóa/chuẩn bị, từ 1 đến 67.108.864 byte (64 MiB).</param>
/// <param name="ContentType">Persisted media type, always <c>image/png</c>. Media type đã lưu, luôn là <c>image/png</c>.</param>
public sealed record WallpaperAssetInfo(
    string Id,
    int Width,
    int Height,
    long LengthBytes,
    string ContentType);

/// <summary>
/// Imports, prepares, opens and deletes App-owned source wallpaper assets without exposing destination paths to the UI.
/// Import, chuẩn bị, mở và xóa source wallpaper asset do App sở hữu mà không expose destination path cho UI.
/// </summary>
/// <remarks>
/// Source deletion and prepared-cache eviction do not own or delete immutable capture-session copies.
/// Việc xóa source và evict prepared cache không sở hữu hoặc xóa các bản sao capture-session bất biến.
/// </remarks>
public interface IWallpaperStore
{
    /// <summary>
    /// Validates a PNG/JPEG input of at most 10 MB and 4096×4096 pixels, then atomically persists a normalized PNG of at most 64 MiB.
    /// Kiểm tra input PNG/JPEG tối đa 10 MB và 4096×4096 pixel, rồi lưu nguyên tử một PNG đã chuẩn hóa tối đa 64 MiB.
    /// </summary>
    /// <param name="input">Readable source image stream. Stream ảnh nguồn có thể đọc.</param>
    /// <param name="fileName">Original file name used as input metadata, never as the destination path. Tên file gốc dùng làm metadata input, không dùng làm destination path.</param>
    /// <param name="cancellationToken">Token used to cancel validation and persistence. Token dùng để hủy validation và persistence.</param>
    /// <returns>Metadata for the new normalized PNG with an App-generated ID. Metadata của PNG đã chuẩn hóa mới với ID do App sinh.</returns>
    /// <exception cref="InvalidDataException">Thrown when the input signature, decoding, dimensions or byte limits are invalid. Ném khi signature, decode, kích thước hoặc giới hạn byte của input không hợp lệ.</exception>
    Task<WallpaperAssetInfo> ImportAsync(
        Stream input,
        string fileName,
        CancellationToken cancellationToken);

    /// <summary>
    /// Opens a read-only prepared PNG stream owned and disposed by the caller.
    /// Mở stream PNG đã chuẩn bị ở chế độ read-only, do caller sở hữu và dispose.
    /// </summary>
    /// <param name="assetId">App-generated asset ID in GUID <c>N</c> format. ID asset do App sinh ở định dạng GUID <c>N</c>.</param>
    /// <param name="blur">Requested prepared blur in pixels, from 0 through 24. Độ blur đã chuẩn bị yêu cầu tính bằng pixel, từ 0 đến 24.</param>
    /// <param name="cancellationToken">Token used to cancel preparation and opening. Token dùng để hủy preparation và mở stream.</param>
    /// <returns>A read-only stream containing at most 64 MiB of PNG data. Stream read-only chứa tối đa 64 MiB dữ liệu PNG.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="assetId"/> or <paramref name="blur"/> is invalid. Ném khi <paramref name="assetId"/> hoặc <paramref name="blur"/> không hợp lệ.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the requested source asset does not exist. Ném khi source asset yêu cầu không tồn tại.</exception>
    /// <exception cref="InvalidDataException">Thrown when a source or prepared PNG is corrupt or exceeds 64 MiB. Ném khi PNG nguồn hoặc đã chuẩn bị bị hỏng hoặc vượt 64 MiB.</exception>
    Task<Stream> OpenReadAsync(
        string assetId,
        int blur,
        CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a known source asset and its prepared variants idempotently without accepting arbitrary paths.
    /// Xóa idempotent một source asset đã biết cùng các prepared variant mà không chấp nhận đường dẫn tùy ý.
    /// </summary>
    /// <param name="assetId">App-generated asset ID in GUID <c>N</c> format. ID asset do App sinh ở định dạng GUID <c>N</c>.</param>
    /// <param name="cancellationToken">Token used to cancel deletion. Token dùng để hủy thao tác xóa.</param>
    /// <returns>A task that completes after the owned source files are removed. Task hoàn tất sau khi các source file thuộc sở hữu đã được xóa.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="assetId"/> is not a valid asset ID. Ném khi <paramref name="assetId"/> không phải ID asset hợp lệ.</exception>
    Task DeleteAsync(
        string assetId,
        CancellationToken cancellationToken);
}
