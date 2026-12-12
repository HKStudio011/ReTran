namespace ReTran_App.Services;

/// <summary>
/// Evaluates What's New visibility using only supplied version, content, and shell state.
/// Đánh giá hiển thị What's New chỉ bằng version, nội dung và trạng thái shell được cung cấp.
/// </summary>
public static class WhatsNewModalState
{
    private const string HeroPrefix = "_content/ReTran.UI/whats-new/";

    /// <summary>
    /// Determines whether valid current-version content can open under the supplied shell gates.
    /// Xác định nội dung hợp lệ của version hiện tại có thể mở với các gate shell được cung cấp hay không.
    /// </summary>
    /// <param name="state">The current shell snapshot. Snapshot shell hiện tại.</param>
    /// <param name="content">The candidate current-version content, if any. Nội dung candidate của version hiện tại, nếu có.</param>
    /// <returns>True for an eligible automatic request or an explicit manual request; otherwise false. True cho yêu cầu tự động đủ điều kiện hoặc yêu cầu thủ công trực tiếp; ngược lại là false.</returns>
    public static bool ShouldAutoShow(WhatsNewState state, WhatsNewContent? content) =>
        ShouldAutoShow(state, content, I18nStrings.Vi, I18nStrings.En);

    internal static bool ShouldAutoShow(
        WhatsNewState state,
        WhatsNewContent? content,
        IReadOnlyDictionary<string, string> vi,
        IReadOnlyDictionary<string, string> en)
    {
        if (state is null
            || !HasValidMetadata(state.CurrentVersion, content, vi, en)
            || !Version.TryParse(state.CurrentVersion, out Version? current)
            || !state.SetupReady
            || state.UpdateBusy
            || state.LlmStartupVisible
            || state.OtherModalOpen)
        {
            return false;
        }

        if (state.Manual) return true;
        if (state.CaptureRunning) return false;
        if (state.LastSeenVersion is null) return true;

        return !Version.TryParse(state.LastSeenVersion, out Version? lastSeen)
            || current > lastSeen;
    }

    internal static bool HasValidMetadata(
        string currentVersion,
        WhatsNewContent? content,
        IReadOnlyDictionary<string, string> vi,
        IReadOnlyDictionary<string, string> en)
    {
        if (content is null
            || !Version.TryParse(currentVersion, out _)
            || !Version.TryParse(content.Version, out _)
            || !string.Equals(content.Version, currentVersion, StringComparison.Ordinal)
            || !HasLocalizedText(content.TitleKey, vi, en)
            || !HasLocalizedText("whatsNew.heroAlt", vi, en)
            || !HasLocalHero(content.HeroAssetPath)
            || content.Features is null
            || content.Features.Count is < 1 or > 3)
        {
            return false;
        }

        return content.Features.All(feature =>
            feature is not null
            && HasLocalizedText(feature.TitleKey, vi, en)
            && HasLocalizedText(feature.BodyKey, vi, en));
    }

    private static bool HasLocalizedText(
        string key,
        IReadOnlyDictionary<string, string> vi,
        IReadOnlyDictionary<string, string> en) =>
        !string.IsNullOrWhiteSpace(key)
        && vi.TryGetValue(key, out string? viText)
        && !string.IsNullOrWhiteSpace(viText)
        && en.TryGetValue(key, out string? enText)
        && !string.IsNullOrWhiteSpace(enText);

    private static bool HasLocalHero(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && path.StartsWith(HeroPrefix, StringComparison.Ordinal)
        && path.EndsWith(".svg", StringComparison.Ordinal)
        && path.Length > HeroPrefix.Length + ".svg".Length
        && !path.Contains("..", StringComparison.Ordinal)
        && !path.Contains('\\')
        && !path.Contains(':');
}
