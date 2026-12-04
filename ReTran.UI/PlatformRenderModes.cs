using Microsoft.AspNetCore.Components;
using ReTran.UI.Platform;

namespace ReTran.UI;

/// <summary>
/// Exposes built-in Blazor render modes and no explicit render mode for MAUI hosts.
/// Cung cấp các render mode Blazor có sẵn và không trả render mode tường minh cho host MAUI.
/// </summary>
public static class PlatformRenderModes
{
    /// <summary>
    /// Gets Interactive Server on Blazor, or <see langword="null"/> on MAUI.
    /// Lấy Interactive Server trên Blazor, hoặc <see langword="null"/> trên MAUI.
    /// </summary>
    public static IComponentRenderMode? Server =>
        PlatformInfo.ResolveRenderMode(RenderMode.Server);

    /// <summary>
    /// Gets Interactive WebAssembly on Blazor, or <see langword="null"/> on MAUI.
    /// Lấy Interactive WebAssembly trên Blazor, hoặc <see langword="null"/> trên MAUI.
    /// </summary>
    public static IComponentRenderMode? WebAssembly =>
        PlatformInfo.ResolveRenderMode(RenderMode.WebAssembly);

    /// <summary>
    /// Gets Interactive Auto on Blazor, or <see langword="null"/> on MAUI.
    /// Lấy Interactive Auto trên Blazor, hoặc <see langword="null"/> trên MAUI.
    /// </summary>
    public static IComponentRenderMode? Auto =>
        PlatformInfo.ResolveRenderMode(RenderMode.Auto);
}
