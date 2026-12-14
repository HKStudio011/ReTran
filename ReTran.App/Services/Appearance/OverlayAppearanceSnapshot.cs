using ReTran_App.Services;

namespace ReTran_App.Services.Appearance;

/// <summary>
/// Immutable App-owned appearance for one capture session; it contains no source asset ID or filesystem path.
/// Appearance bất biến do App sở hữu cho một phiên capture; không chứa asset ID nguồn hay đường dẫn filesystem.
/// </summary>
/// <param name="Glass">Glass mode: <c>off</c>, <c>transparent</c> or <c>frosted</c>. Chế độ glass: <c>off</c>, <c>transparent</c> hoặc <c>frosted</c>.</param>
/// <param name="Strength">Glass strength from 0 through 100. Cường độ glass từ 0 đến 100.</param>
/// <param name="Fit">Wallpaper layout: <c>fill</c>, <c>fit</c> or <c>stretch</c>. Cách bố trí wallpaper: <c>fill</c>, <c>fit</c> hoặc <c>stretch</c>.</param>
/// <param name="Opacity">Wallpaper opacity percentage from 0 through 100. Phần trăm độ mờ wallpaper từ 0 đến 100.</param>
/// <param name="Blur">Prepared wallpaper blur radius from 0 through 24 pixels. Bán kính blur wallpaper đã chuẩn bị từ 0 đến 24 pixel.</param>
/// <param name="Fade">Whether wallpaper fades at its edges. Wallpaper có nhạt dần ở các cạnh hay không.</param>
/// <param name="Revision">Appearance revision shared with the immutable session copy. Revision appearance dùng chung với session copy bất biến.</param>
/// <param name="HasWallpaper">True only when Core and the App session-copy lease both accept the wallpaper. Chỉ đúng khi cả Core và lease session copy của App cùng chấp nhận wallpaper.</param>
public sealed record OverlayAppearanceSnapshot(
    string Glass,
    int Strength,
    string Fit,
    int Opacity,
    int Blur,
    bool Fade,
    int Revision,
    bool HasWallpaper)
{
    internal static OverlayAppearanceSnapshot Off => new("off", 60, "fill", 25, 8, true, 0, false);

    internal static OverlayAppearanceSnapshot FromSettings(AppSettings settings)
    {
        AppSettings sanitized = AppearanceRules.SanitizeAppearance(settings);
        return new OverlayAppearanceSnapshot(
            sanitized.AppearanceGlass,
            sanitized.AppearanceGlassStrength,
            sanitized.WallpaperFit,
            sanitized.WallpaperOpacity,
            sanitized.WallpaperBlur,
            sanitized.WallpaperFade,
            sanitized.AppearanceRevision,
            HasWallpaper: false);
    }

    internal static OverlayAppearanceSnapshot Sanitize(
        string glass,
        int strength,
        string fit,
        int opacity,
        int blur,
        bool fade,
        int revision,
        bool hasWallpaper) =>
        new(
            glass is "transparent" or "frosted" ? glass : "off",
            Math.Clamp(strength, 0, 100),
            fit is "fit" or "stretch" ? fit : "fill",
            Math.Clamp(opacity, 0, 100),
            Math.Clamp(blur, 0, 24),
            fade,
            Math.Max(0, revision),
            hasWallpaper);
}
