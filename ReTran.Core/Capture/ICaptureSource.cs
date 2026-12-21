namespace ReTran.Core.Capture;

/// <summary>Describes which surface to capture. Mô tả bề mặt cần chụp.</summary>
public abstract record CaptureTarget;
/// <summary>Full-screen capture of monitor by index (0 = primary). Chụp toàn màn hình theo chỉ số (0 = chính).</summary>
public sealed record ScreenTarget(int MonitorIndex) : CaptureTarget;
/// <summary>Window capture by HWND. Chụp cửa sổ theo HWND.</summary>
public sealed record WindowTarget(nint Hwnd) : CaptureTarget;

/// <summary>
/// Identifies an authorized process and window for exclusive-fullscreen hook capture.
/// Xác định process và cửa sổ đã được cấp phép cho capture hook exclusive-fullscreen.
/// </summary>
/// <param name="ProcessId">Positive process identifier resolved from the window. Process ID dương được resolve từ cửa sổ.</param>
/// <param name="Hwnd">Nonzero window owned by the process. HWND khác không thuộc process.</param>
public sealed record HookTarget(int ProcessId, nint Hwnd) : CaptureTarget;

/// <summary>Event payload carrying a freshly captured frame. Dữ liệu sự kiện mang khung hình mới chụp.</summary>
public sealed class FrameArrivedEventArgs(Frame frame) : EventArgs
{
    /// <summary>The new frame (ownership transfers to the handler). Khung hình mới (handler nhận quyền sở hữu).</summary>
    public Frame Frame { get; } = frame;
}

/// <summary>
/// A frame source (screen, window, later the M5 fullscreen-hook) pushing frames via event.
/// Nguồn khung hình (màn hình, cửa sổ, sau này là hook M5) đẩy frame qua sự kiện.
/// </summary>
public interface ICaptureSource : IDisposable
{
    /// <summary>What this source captures. Nguồn này chụp cái gì.</summary>
    CaptureTarget Target { get; }
    /// <summary>Raised on each captured frame. Kích hoạt mỗi khi có khung hình.</summary>
    event EventHandler<FrameArrivedEventArgs>? FrameArrived;
    /// <summary>Starts capture. Bắt đầu chụp.</summary>
    void Start();
    /// <summary>Stops capture. Dừng chụp.</summary>
    void Stop();
    /// <summary>Whether capture is running. Có đang chụp hay không.</summary>
    bool IsRunning { get; }
}

/// <summary>
/// Optional capture source surface for extending the first-frame wait during native bootstrap.
/// Surface tùy chọn của capture source để kéo dài thời gian chờ frame đầu trong bootstrap native.
/// </summary>
public interface ICaptureFirstFrameTimeoutSource
{
    /// <summary>Maximum first-frame wait, including the source's bootstrap budget. Thời gian chờ frame đầu tối đa, gồm budget bootstrap của source.</summary>
    TimeSpan FirstFrameTimeout { get; }
}

/// <summary>
/// Optional capture source surface for reporting a terminal failure after frames have started.
/// Surface tùy chọn của capture source để báo lỗi terminal sau khi frame đã bắt đầu.
/// </summary>
public interface ICaptureFailureSource
{
    /// <summary>Raised once for a terminal capture failure. Kích hoạt một lần khi capture gặp lỗi terminal.</summary>
    event EventHandler<CaptureFailedEventArgs>? Failed;
}

/// <summary>
/// Describes a terminal capture failure without collapsing its known reason.
/// Mô tả lỗi capture terminal mà không làm mất nguyên nhân đã biết.
/// </summary>
/// <param name="reason">Stable reason suffix such as <c>device-lost</c>. Hậu tố nguyên nhân ổn định như <c>device-lost</c>.</param>
/// <param name="message">Diagnostic message for logs. Thông điệp chẩn đoán cho log.</param>
public sealed class CaptureFailedEventArgs(string reason, string message) : EventArgs
{
    /// <summary>Stable capture-error reason suffix. Hậu tố nguyên nhân capture-error ổn định.</summary>
    public string Reason { get; } = reason;

    /// <summary>Diagnostic failure message. Thông điệp lỗi chẩn đoán.</summary>
    public string Message { get; } = message;
}
