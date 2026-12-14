namespace ReTran.UI.Platform;

/// <summary>
/// Groups hosts by their component rendering model.
/// Nhóm các host theo mô hình render component.
/// </summary>
public enum PlatformGroup
{
    /// <summary>
    /// MAUI or hybrid host group.
    /// Nhóm host MAUI hoặc hybrid.
    /// </summary>
    Maui,

    /// <summary>
    /// Blazor host group.
    /// Nhóm host Blazor.
    /// </summary>
    Blazor,
}
