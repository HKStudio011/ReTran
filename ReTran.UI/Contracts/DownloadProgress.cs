namespace ReTran_App.Services.Setup;

/// <summary>
/// Byte-level progress of one in-flight model download — the wizard vòng 2 inputs for % + ETA.
/// Tiến độ theo byte của một lượt tải model — đầu vào % + ETA của wizard vòng 2.
/// </summary>
/// <param name="ReceivedBytes">Bytes received so far. Số byte đã nhận.</param>
/// <param name="TotalBytes">Total bytes, or 0 when unknown. Tổng byte, hoặc 0 khi chưa biết.</param>
/// <param name="BytesPerSec">Current speed in bytes/second, or null. Tốc độ hiện tại (byte/giây), hoặc null.</param>
public sealed record DownloadProgress(long ReceivedBytes, long TotalBytes, double? BytesPerSec);
