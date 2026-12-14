namespace ReTran_App.Core;

/// <summary>
/// Identifies the top-level section displayed by the Settings UI.
/// Xác định mục cấp cao nhất được hiển thị trong giao diện Settings.
/// </summary>
public enum SettingsSection
{
    /// <summary>Translation and LLM settings. Cài đặt Dịch và LLM.</summary>
    Translation,

    /// <summary>OCR engine and model settings. Cài đặt engine và model OCR.</summary>
    Ocr,

    /// <summary>Overlay display settings. Cài đặt hiển thị overlay.</summary>
    Overlay,

    /// <summary>Application appearance settings. Cài đặt giao diện ứng dụng.</summary>
    Appearance,

    /// <summary>System, update, and setup settings. Cài đặt hệ thống, cập nhật và setup.</summary>
    System,
}

/// <summary>
/// Converts between Settings sections and their stable deep-link query values.
/// Chuyển đổi giữa các mục Settings và giá trị query deep-link ổn định của chúng.
/// </summary>
public static class SettingsNavigation
{
    /// <summary>
    /// Parses a Settings query value, defaulting to Translation for a missing or unknown value.
    /// Đọc giá trị query Settings, mặc định về Translation khi giá trị bị thiếu hoặc không được hỗ trợ.
    /// </summary>
    /// <param name="value">The query value to parse. Giá trị query cần đọc.</param>
    /// <returns>The matching section or Translation. Mục tương ứng hoặc Translation.</returns>
    public static SettingsSection Parse(string? value) => value switch
    {
        "translation" => SettingsSection.Translation,
        "ocr" => SettingsSection.Ocr,
        "overlay" => SettingsSection.Overlay,
        "appearance" => SettingsSection.Appearance,
        "system" => SettingsSection.System,
        _ => SettingsSection.Translation,
    };

    /// <summary>
    /// Converts a Settings section to its stable lowercase query value.
    /// Chuyển một mục Settings thành giá trị query chữ thường ổn định của mục đó.
    /// </summary>
    /// <param name="section">The section to convert. Mục cần chuyển đổi.</param>
    /// <returns>The lowercase query value. Giá trị query chữ thường.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="section"/> is not a declared section.
    /// Được ném khi <paramref name="section"/> không phải là một mục đã khai báo.
    /// </exception>
    public static string ToQueryValue(SettingsSection section) => section switch
    {
        SettingsSection.Translation => "translation",
        SettingsSection.Ocr => "ocr",
        SettingsSection.Overlay => "overlay",
        SettingsSection.Appearance => "appearance",
        SettingsSection.System => "system",
        _ => throw new ArgumentOutOfRangeException(nameof(section), section, "Unknown Settings section."),
    };
}
