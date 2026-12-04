namespace ReTran_App.Services.OverlayFeed;

/// <summary>
/// Exposes the loopback OBS overlay feed state and its existing start control.
/// Expose trạng thái feed overlay OBS loopback và thao tác start hiện có.
/// </summary>
public interface IOverlayFeed
{
    /// <summary>Gets the requested or actually bound loopback port. Lấy cổng loopback được yêu cầu hoặc đã bind thật.</summary>
    int Port { get; }

    /// <summary>Gets whether the feed bound a port successfully. Cho biết feed đã bind cổng thành công hay chưa.</summary>
    bool Started { get; }

    /// <summary>Starts the feed when it has not already started. Start feed khi nó chưa được start.</summary>
    /// <param name="ct">Lifetime token for the listener. Token vòng đời của listener.</param>
    /// <returns>A task that completes once the listener is listening. Task hoàn tất khi listener đã lắng nghe.</returns>
    Task StartAsync(CancellationToken ct);
}
