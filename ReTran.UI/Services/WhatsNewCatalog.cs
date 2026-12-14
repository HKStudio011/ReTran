namespace ReTran_App.Services;

/// <summary>
/// Provides exact-version local What's New content without fetching release notes.
/// Cung cấp nội dung What's New cục bộ theo đúng version mà không tải release notes.
/// </summary>
public static class WhatsNewCatalog
{
    private static readonly WhatsNewContent[] Manifest =
    [
        new(
            "0.4.0.0",
            "whatsNew.settingsAppearance.title",
            "_content/ReTran.UI/whats-new/settings-appearance.svg",
            [
                new(
                    "whatsNew.settingsAppearance.sections",
                    "whatsNew.settingsAppearance.sections.body"),
                new(
                    "whatsNew.settingsAppearance.frosted",
                    "whatsNew.settingsAppearance.frosted.body"),
                new(
                    "whatsNew.settingsAppearance.synchronizedResults",
                    "whatsNew.settingsAppearance.synchronizedResults.body"),
            ]),
    ];

    /// <summary>
    /// Finds valid content whose version exactly matches the current full assembly version.
    /// Tìm nội dung hợp lệ có version khớp chính xác full assembly version hiện tại.
    /// </summary>
    /// <param name="currentVersion">The current full assembly version. Full assembly version hiện tại.</param>
    /// <returns>The matching content, or null for an invalid version, no entry, or invalid metadata. Nội dung tương ứng, hoặc null khi version không hợp lệ, không có entry hoặc metadata không hợp lệ.</returns>
    public static WhatsNewContent? Find(string currentVersion)
    {
        WhatsNewContent? content = Manifest.FirstOrDefault(candidate =>
            string.Equals(candidate.Version, currentVersion, StringComparison.Ordinal));

        return WhatsNewModalState.HasValidMetadata(
            currentVersion,
            content,
            I18nStrings.Vi,
            I18nStrings.En)
            ? content
            : null;
    }
}
