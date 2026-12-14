namespace ReTran.UI.Platform;

/// <summary>
/// Identifies a host platform without asserting that every host is implemented.
/// Xác định nền tảng host mà không khẳng định mọi host đều đã được triển khai.
/// </summary>
public enum HostPlatform
{
    /// <summary>
    /// Android host.
    /// Host Android.
    /// </summary>
    Android,

    /// <summary>
    /// iOS host.
    /// Host iOS.
    /// </summary>
    Ios,

    /// <summary>
    /// Mac Catalyst host.
    /// Host Mac Catalyst.
    /// </summary>
    MacCatalyst,

    /// <summary>
    /// Windows host.
    /// Host Windows.
    /// </summary>
    Windows,

    /// <summary>
    /// Linux compatibility value.
    /// Giá trị tương thích cho Linux.
    /// </summary>
    Linux,

    /// <summary>
    /// Blazor Server compatibility value.
    /// Giá trị tương thích cho Blazor Server.
    /// </summary>
    Server,

    /// <summary>
    /// Blazor WebAssembly compatibility value.
    /// Giá trị tương thích cho Blazor WebAssembly.
    /// </summary>
    WebAssembly,
}
