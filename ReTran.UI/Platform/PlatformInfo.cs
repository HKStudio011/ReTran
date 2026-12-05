using Microsoft.AspNetCore.Components;
using BlazorRenderMode = Microsoft.AspNetCore.Components.Web.RenderMode;

namespace ReTran.UI.Platform;

/// <summary>
/// Stores the host platform identity for the current UI process.
/// Lưu danh tính nền tảng host cho tiến trình UI hiện tại.
/// </summary>
public static class PlatformInfo
{
    /// <summary>
    /// Gets the platform group selected for this process.
    /// Lấy nhóm nền tảng đã chọn cho tiến trình này.
    /// </summary>
    public static PlatformGroup Group { get; private set; }

    /// <summary>
    /// Gets the concrete host platform, or <see langword="null"/> before registration.
    /// Lấy nền tảng host cụ thể, hoặc <see langword="null"/> trước khi đăng ký.
    /// </summary>
    public static HostPlatform? Platform { get; private set; }

    /// <summary>
    /// Registers the concrete host and selects its platform group.
    /// Đăng ký host cụ thể và chọn nhóm nền tảng tương ứng.
    /// </summary>
    /// <param name="platform">The host platform to register. Nền tảng host cần đăng ký.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="platform"/> is not a defined host.
    /// Được ném khi <paramref name="platform"/> không phải host đã định nghĩa.
    /// </exception>
    public static void SetPlatform(HostPlatform platform)
    {
        Group = platform switch
        {
            HostPlatform.Android or HostPlatform.Ios or HostPlatform.MacCatalyst
                or HostPlatform.Windows or HostPlatform.Linux => PlatformGroup.Maui,
            HostPlatform.Server or HostPlatform.WebAssembly => PlatformGroup.Blazor,
            _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, null),
        };
        Platform = platform;
    }

    /// <summary>
    /// Resolves a render mode intent for Blazor and returns no explicit render mode for MAUI hosts.
    /// Phân giải ý định render mode cho Blazor và không trả render mode tường minh cho host MAUI.
    /// </summary>
    /// <param name="renderMode">The requested render mode intent. Ý định render mode mong muốn.</param>
    /// <returns>
    /// The matching built-in component render mode on Blazor; otherwise <see langword="null"/>.
    /// Render mode component có sẵn tương ứng trên Blazor; nếu không thì <see langword="null"/>.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown on Blazor when <paramref name="renderMode"/> is not defined.
    /// Được ném trên Blazor khi <paramref name="renderMode"/> không được định nghĩa.
    /// </exception>
    public static IComponentRenderMode? ResolveRenderMode(RenderMode renderMode)
    {
        if (Group != PlatformGroup.Blazor)
            return null;

        return renderMode switch
        {
            RenderMode.Server => BlazorRenderMode.InteractiveServer,
            RenderMode.WebAssembly => BlazorRenderMode.InteractiveWebAssembly,
            RenderMode.Auto => BlazorRenderMode.InteractiveAuto,
            _ => throw new ArgumentOutOfRangeException(nameof(renderMode), renderMode, null),
        };
    }
}
