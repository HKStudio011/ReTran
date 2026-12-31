namespace ReTran.Core.Ocr.Onnx;

/// <summary>
/// Downloads one ONNX OCR model's files (<c>inference.onnx</c> + <c>inference.yml</c>) into a
/// target directory, reporting byte-level progress. Injected into <see cref="OnnxModelManager"/>
/// so tests never touch the network.
/// Tải các file của một model OCR ONNX (<c>inference.onnx</c> + <c>inference.yml</c>) vào thư mục
/// đích, báo tiến độ theo byte. Được inject vào <see cref="OnnxModelManager"/> để test không
/// đụng network.
/// </summary>
public interface IOnnxModelDownloader
{
    /// <summary>
    /// Downloads <c>inference.onnx</c> and <c>inference.yml</c> from the model's Hugging Face
    /// repository into <paramref name="targetDir"/>, writing each file as its bytes arrive.
    /// Tải <c>inference.onnx</c> và <c>inference.yml</c> từ repo Hugging Face của model vào
    /// <paramref name="targetDir"/>, ghi từng file ngay khi byte tới.
    /// </summary>
    /// <param name="spec">Model to download. Model cần tải.</param>
    /// <param name="targetDir">
    /// Destination directory for this model (the manager guarantees one directory per model and
    /// cleans it before each attempt). Thư mục đích cho model này (manager bảo đảm mỗi model một
    /// thư mục và dọn sạch trước mỗi lượt tải).
    /// </param>
    /// <param name="ct">Cancellation token. Token hủy.</param>
    /// <param name="onProgress">
    /// Optional progress callback <c>(receivedBytes, totalBytes)</c>: cumulative bytes written for
    /// this model so far; <c>totalBytes</c> is the downloader's best total, or ≤ 0 when unknown
    /// (the manager then falls back to the catalog size). Callback tiến độ tùy chọn
    /// <c>(số byte đã nhận, tổng số byte)</c>: byte đã ghi luỹ kế cho model này;
    /// <c>totalBytes</c> là tổng ước lượng của downloader, hoặc ≤ 0 khi chưa biết
    /// (manager sẽ dùng kích thước catalog thay thế).
    /// </param>
    /// <exception cref="HttpRequestException">
    /// Network failure or a non-success HTTP status. Lỗi mạng hoặc status HTTP không thành công.
    /// </exception>
    Task DownloadAsync(OnnxModelSpec spec, string targetDir, CancellationToken ct, Action<long, long>? onProgress = null);
}

/// <summary>
/// Default <see cref="IOnnxModelDownloader"/>: streams <c>inference.onnx</c> + <c>inference.yml</c>
/// from <c>https://huggingface.co/{repo}/resolve/main/{file}</c> into the target directory using one
/// process-wide shared <see cref="HttpClient"/>. Files are written as bytes arrive, so an interrupted
/// download leaves partial files that the manager removes before a retry.
/// Mặc định của <see cref="IOnnxModelDownloader"/>: stream <c>inference.onnx</c> +
/// <c>inference.yml</c> từ <c>https://huggingface.co/{repo}/resolve/main/{file}</c> vào thư mục đích,
/// dùng chung một <see cref="HttpClient"/> cho cả tiến trình. File được ghi ngay khi byte tới nên
/// lượt tải bị cắt giữa chừng để lại file dở dang mà manager xoá trước khi tải lại.
/// </summary>
public sealed class HuggingFaceOnnxModelDownloader : IOnnxModelDownloader
{
    // Shared for the process lifetime: one handler + connection pool, never per call.
    // Dùng chung suốt vòng đời tiến trình: một handler + connection pool, không new mỗi call.
    private static readonly HttpClient SharedClient = HttpUa.CreateClient();

    private const string OnnxFilename = "inference.onnx";
    private const string YmlFilename = "inference.yml";
    private const int BufferSize = 81920;

    /// <inheritdoc />
    public async Task DownloadAsync(OnnxModelSpec spec, string targetDir, CancellationToken ct, Action<long, long>? onProgress = null)
    {
        Directory.CreateDirectory(targetDir);
        long received = 0;
        void Report(int chunk)
        {
            received += chunk;
            onProgress?.Invoke(received, 0);
        }

        await DownloadFileAsync(spec, OnnxFilename, targetDir, ct, Report).ConfigureAwait(false);
        await DownloadFileAsync(spec, YmlFilename, targetDir, ct, Report).ConfigureAwait(false);
    }

    private static async Task DownloadFileAsync(OnnxModelSpec spec, string file, string targetDir, CancellationToken ct, Action<int> onChunk)
    {
        string url = $"https://huggingface.co/{spec.HfRepo}/resolve/main/{file}";
        using HttpResponseMessage response =
            await SharedClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using Stream source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using FileStream destination = new(
            Path.Combine(targetDir, file), FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);

        byte[] buffer = new byte[BufferSize];
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            onChunk(read);
        }
    }
}
