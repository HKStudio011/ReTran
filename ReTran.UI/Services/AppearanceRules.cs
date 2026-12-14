namespace ReTran_App.Services;

/// <summary>
/// Describes one requested glass and wallpaper preference update without persistence metadata.
/// Mô tả một yêu cầu cập nhật tùy chọn glass và wallpaper, không bao gồm metadata persistence.
/// </summary>
/// <param name="Glass">Requested glass mode: <c>off</c>, <c>transparent</c> or <c>frosted</c>. Chế độ glass yêu cầu: <c>off</c>, <c>transparent</c> hoặc <c>frosted</c>.</param>
/// <param name="Strength">Requested glass strength, clamped to 0..100 when applied. Cường độ glass yêu cầu, được kẹp trong 0..100 khi áp dụng.</param>
/// <param name="WallpaperAssetId">Requested wallpaper asset ID in GUID <c>N</c> format, or <see langword="null"/> for no wallpaper. ID asset wallpaper yêu cầu ở định dạng GUID <c>N</c>, hoặc <see langword="null"/> nếu không dùng wallpaper.</param>
/// <param name="Fit">Requested wallpaper fit: <c>fill</c>, <c>fit</c> or <c>stretch</c>. Kiểu hiển thị wallpaper yêu cầu: <c>fill</c>, <c>fit</c> hoặc <c>stretch</c>.</param>
/// <param name="Opacity">Requested wallpaper opacity percentage, clamped to 0..100 when applied. Phần trăm độ mờ wallpaper yêu cầu, được kẹp trong 0..100 khi áp dụng.</param>
/// <param name="Blur">Requested wallpaper blur in pixels, clamped to 0..24 when applied. Độ blur wallpaper yêu cầu tính bằng pixel, được kẹp trong 0..24 khi áp dụng.</param>
/// <param name="Fade">Whether wallpaper fades into the base surface at its edges. Có làm wallpaper nhạt dần vào nền ở các cạnh hay không.</param>
public sealed record AppearancePreferenceUpdate(
    string Glass,
    int Strength,
    string? WallpaperAssetId,
    string Fit,
    int Opacity,
    int Blur,
    bool Fade);

/// <summary>
/// Normalizes persisted appearance preferences and applies revisioned appearance-only updates.
/// Chuẩn hóa tùy chọn appearance đã lưu và áp dụng cập nhật riêng appearance có revision.
/// </summary>
public static class AppearanceRules
{
    /// <summary>
    /// Returns settings with valid appearance values while preserving unrelated fields and performing no disk I/O.
    /// Trả về settings với giá trị appearance hợp lệ, giữ nguyên các field không liên quan và không thực hiện I/O đĩa.
    /// </summary>
    /// <param name="settings">Settings to sanitize. Settings cần chuẩn hóa.</param>
    /// <returns>
    /// A sanitized copy; positive revisions are unchanged and negative revisions become zero.
    /// Bản đã chuẩn hóa; revision dương được giữ nguyên và revision âm trở thành zero.
    /// </returns>
    public static AppSettings SanitizeAppearance(AppSettings settings) =>
        WithAppearance(settings, new AppearancePreferenceUpdate(
            settings.AppearanceGlass,
            settings.AppearanceGlassStrength,
            settings.WallpaperAssetId,
            settings.WallpaperFit,
            settings.WallpaperOpacity,
            settings.WallpaperBlur,
            settings.WallpaperFade)) with
        {
            AppearanceRevision = Math.Max(0, settings.AppearanceRevision),
        };

    /// <summary>
    /// Applies a sanitized appearance update and increments the revision only for an effective appearance change.
    /// Áp dụng cập nhật appearance đã chuẩn hóa và chỉ tăng revision khi appearance thực sự thay đổi.
    /// </summary>
    /// <param name="current">Current settings whose unrelated fields are preserved. Settings hiện tại, có các field không liên quan được giữ nguyên.</param>
    /// <param name="update">Requested appearance values. Các giá trị appearance yêu cầu.</param>
    /// <returns>The unchanged current record for a no-op, or the updated record with its revision incremented by one. Record hiện tại không đổi nếu là no-op, hoặc record đã cập nhật với revision tăng một.</returns>
    /// <exception cref="OverflowException">Thrown when an effective change would increment <see cref="AppSettings.AppearanceRevision"/> beyond <see cref="int.MaxValue"/>. Ném khi một thay đổi thực tế làm <see cref="AppSettings.AppearanceRevision"/> tăng vượt <see cref="int.MaxValue"/>.</exception>
    public static AppSettings ApplyAppearance(
        AppSettings current,
        AppearancePreferenceUpdate update)
    {
        AppSettings updated = WithAppearance(current, update);
        if (IsAppearanceEqual(current, updated)) return current;
        return updated with { AppearanceRevision = checked(current.AppearanceRevision + 1) };
    }

    /// <summary>
    /// Compares only glass and wallpaper preferences, excluding revision and unrelated settings.
    /// Chỉ so sánh tùy chọn glass và wallpaper, loại trừ revision và các settings không liên quan.
    /// </summary>
    /// <param name="left">First settings record. Record settings thứ nhất.</param>
    /// <param name="right">Second settings record. Record settings thứ hai.</param>
    /// <returns><see langword="true"/> when all seven appearance preference fields are equal. <see langword="true"/> khi cả bảy field tùy chọn appearance bằng nhau.</returns>
    public static bool IsAppearanceEqual(AppSettings left, AppSettings right) =>
        string.Equals(left.AppearanceGlass, right.AppearanceGlass, StringComparison.Ordinal)
        && left.AppearanceGlassStrength == right.AppearanceGlassStrength
        && string.Equals(left.WallpaperAssetId, right.WallpaperAssetId, StringComparison.Ordinal)
        && string.Equals(left.WallpaperFit, right.WallpaperFit, StringComparison.Ordinal)
        && left.WallpaperOpacity == right.WallpaperOpacity
        && left.WallpaperBlur == right.WallpaperBlur
        && left.WallpaperFade == right.WallpaperFade;

    /// <summary>
    /// Determines whether a preview must open a new prepared stream instead of reusing its current Blob.
    /// Xác định preview có phải mở prepared stream mới thay vì tái sử dụng Blob hiện tại hay không.
    /// </summary>
    internal static bool NeedsWallpaperReload(AppSettings previous, AppSettings next) =>
        !string.Equals(previous.WallpaperAssetId, next.WallpaperAssetId, StringComparison.Ordinal)
        || previous.WallpaperBlur != next.WallpaperBlur;

    private static AppSettings WithAppearance(
        AppSettings settings,
        AppearancePreferenceUpdate update) =>
        settings with
        {
            AppearanceGlass = NormalizeGlass(update.Glass),
            AppearanceGlassStrength = Math.Clamp(update.Strength, 0, 100),
            WallpaperAssetId = NormalizeAssetId(update.WallpaperAssetId),
            WallpaperFit = NormalizeFit(update.Fit),
            WallpaperOpacity = Math.Clamp(update.Opacity, 0, 100),
            WallpaperBlur = Math.Clamp(update.Blur, 0, 24),
            WallpaperFade = update.Fade,
        };

    private static string NormalizeGlass(string? value) => value switch
    {
        "off" => "off",
        "transparent" => "transparent",
        "frosted" => "frosted",
        _ => "off",
    };

    private static string NormalizeFit(string? value) => value switch
    {
        "fill" => "fill",
        "fit" => "fit",
        "stretch" => "stretch",
        _ => "fill",
    };

    private static string? NormalizeAssetId(string? value) =>
        Guid.TryParseExact(value, "N", out _) ? value : null;
}
