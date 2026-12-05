namespace ReTran_App.Services.Setup;

/// <summary>
/// Pure preselection rules shared by the App snapshot factory and setup components.
/// Các quy tắc preselection thuần dùng chung giữa factory snapshot của App và component setup.
/// </summary>
public static class SetupModelPreselection
{
    /// <summary>Extracts the v6 size token, or returns an unrecognized name unchanged.</summary>
    /// <remarks>Tách token cỡ v6, hoặc trả nguyên tên không nhận dạng được.</remarks>
    /// <param name="modelName">Catalog model name. Tên model trong catalog.</param>
    /// <returns>The size token or original model name. Token cỡ hoặc tên model ban đầu.</returns>
    public static string SizeToken(string modelName)
    {
        const string prefix = "PP-OCRv6_";
        if (!modelName.StartsWith(prefix, StringComparison.Ordinal)) return modelName;
        int end = modelName.LastIndexOf('_');
        return end > prefix.Length ? modelName[prefix.Length..end] : modelName;
    }

    /// <summary>Selects an installed language variant when available, otherwise the first variant.</summary>
    /// <remarks>Chọn biến thể ngôn ngữ đã cài nếu có, ngược lại chọn biến thể đầu.</remarks>
    /// <param name="choice">Language row and variants. Dòng ngôn ngữ và các biến thể.</param>
    /// <param name="installed">Currently installed model names. Tên model hiện đã cài.</param>
    /// <returns>The selected variant, or an empty string for an empty row. Biến thể được chọn, hoặc chuỗi rỗng cho dòng rỗng.</returns>
    public static string DefaultVariant(LanguageChoice choice, IReadOnlyCollection<string> installed) =>
        choice.Variants.FirstOrDefault(installed.Contains) ?? choice.Variants.FirstOrDefault() ?? string.Empty;

    /// <summary>Preselects one required OCR group from installed candidates and current settings.</summary>
    /// <remarks>Preselect một nhóm OCR bắt buộc từ ứng viên đã cài và settings hiện tại.</remarks>
    /// <param name="installed">Currently installed model names. Tên model hiện đã cài.</param>
    /// <param name="current">Current active setting, if any. Setting active hiện tại nếu có.</param>
    /// <param name="candidates">Candidates in catalog order. Ứng viên theo thứ tự catalog.</param>
    /// <returns>Installed locked selections, or a free small/first default on a clean machine. Các lựa chọn đã cài bị khoá, hoặc mặc định small/đầu tự do trên máy sạch.</returns>
    public static ModelPreselect PreselectModels(
        IReadOnlyCollection<string> installed, string? current, IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0) return new ModelPreselect([], [], string.Empty);

        var ticked = candidates.Where(installed.Contains).ToList();
        var locked = new List<string>(ticked);
        if (ticked.Count == 0)
        {
            ticked.Add(candidates.FirstOrDefault(c => SizeToken(c) == "small") ?? candidates[0]);
            locked.Clear();
        }

        string active = current is not null && ticked.Contains(current, StringComparer.Ordinal) ? current
            : ticked.FirstOrDefault(c => SizeToken(c) == "small") ?? ticked[0];
        return new ModelPreselect(ticked, locked, active);
    }

    /// <summary>Preselects optional legacy-language rows from a fresh language catalog and installed set.</summary>
    /// <remarks>Preselect các dòng ngôn ngữ legacy tuỳ chọn từ catalog ngôn ngữ và tập đã cài mới.</remarks>
    /// <param name="choices">Language rows in catalog order. Các dòng ngôn ngữ theo thứ tự catalog.</param>
    /// <param name="installed">Currently installed model names. Tên model hiện đã cài.</param>
    /// <param name="currentRec">Current recognition setting, if any. Setting recognition hiện tại nếu có.</param>
    /// <returns>Ticked and locked default variants plus the active legacy rec when selected. Các biến thể mặc định được tick/khoá và rec legacy chính khi được chọn.</returns>
    public static SetupOptionalModelPreselection PreselectLanguages(
        IReadOnlyList<LanguageChoice> choices, IReadOnlyCollection<string> installed, string? currentRec)
    {
        var ticked = new List<string>();
        foreach (LanguageChoice choice in choices)
        {
            string variant = DefaultVariant(choice, installed);
            if (installed.Contains(variant)) ticked.Add(variant);
        }

        string? active = currentRec is not null && ticked.Contains(currentRec, StringComparer.Ordinal)
            ? currentRec
            : null;
        return new SetupOptionalModelPreselection(ticked, [.. ticked], active);
    }

    /// <summary>Preselects optional LLM rows from one freshly loaded catalog.</summary>
    /// <remarks>Preselect các dòng LLM tuỳ chọn từ một catalog vừa đọc.</remarks>
    /// <param name="installed">Installed names from the current catalog. Tên đã cài theo catalog hiện tại.</param>
    /// <param name="current">Current active setting, if any. Setting active hiện tại nếu có.</param>
    /// <param name="candidates">Current catalog names in declaration order. Tên catalog hiện tại theo thứ tự khai báo.</param>
    /// <returns>Installed locked selections and a valid active pick when anything is ticked. Các lựa chọn đã cài bị khoá và active hợp lệ khi có tick.</returns>
    public static SetupOptionalModelPreselection PreselectLlmModels(
        IReadOnlyCollection<string> installed, string? current, IReadOnlyList<string> candidates)
    {
        var ticked = candidates.Where(installed.Contains).ToList();
        var locked = new List<string>(ticked);

        // A non-empty selection always has an active pick. An installed model with a missing/other
        // current setting falls back to the first locked row; returning null here would make Applying
        // skip the LlmActiveModel write and llm.models.set (BA review 2026-11-17).
        // Khi có tick luôn phải có active. Model đã cài với setting hiện tại trống/khác fallback về
        // dòng khoá đầu; trả null khiến Applying bỏ ghi LlmActiveModel và llm.models.set.
        string? active = current is not null && ticked.Contains(current, StringComparer.Ordinal)
            ? current
            : ticked.Count > 0 ? ticked[0] : null;
        return new SetupOptionalModelPreselection(ticked, locked, active);
    }
}
