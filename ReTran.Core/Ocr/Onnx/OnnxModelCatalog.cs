namespace ReTran.Core.Ocr.Onnx;

/// <summary>
/// One selectable ONNX OCR model: catalog name, role, language coverage, size and source.
/// Một model OCR ONNX chọn được: tên catalog, vai trò, độ phủ ngôn ngữ, kích thước và nguồn.
/// </summary>
/// <param name="Name">Registry name, e.g. <c>PP-OCRv6_small_rec</c>. Tên registry.</param>
/// <param name="Kind">Model role: <c>det</c> (detection) or <c>rec</c> (recognition). Vai trò: <c>det</c> (phát hiện) hoặc <c>rec</c> (nhận dạng).</param>
/// <param name="Langs">Lowercase language codes the model covers. Các mã ngôn ngữ viết thường mà model phủ.</param>
/// <param name="SizeMb">Approximate <c>inference.onnx</c> size, decimal MB (display only). Kích thước <c>inference.onnx</c> xấp xỉ, MB thập phân (chỉ để hiển thị).</param>
/// <param name="HfRepo">Hugging Face repo id, e.g. <c>PaddlePaddle/PP-OCRv6_small_rec_onnx</c>. Repo id Hugging Face.</param>
/// <param name="License">Model license, e.g. <c>Apache-2.0</c>. Giấy phép model.</param>
/// <param name="SourceUrl">Canonical model page. Trang model chính thống.</param>
public sealed record OnnxModelSpec(
    string Name, string Kind, IReadOnlyList<string> Langs, float SizeMb, string HfRepo, string License, string SourceUrl);

/// <summary>
/// Static ONNX OCR model catalog — pure data, no I/O. Ports the sidecar Python catalog
/// (<c>ReTran.OCR/src/retran_core/ocr/catalog.py</c>) minus <c>chinese_cht_PP-OCRv3_mobile_rec</c>,
/// which has no official ONNX. <see cref="Recommended"/> resolves a source language to a (det, rec)
/// pair: v6 unified coverage wins, otherwise the first legacy rec declaring the language, otherwise
/// the v6 small pair. Sizes are decimal MB of the official ONNX <c>inference.onnx</c> files
/// (RapidOCR byte counts, Docs/notes/2026-12-28-onnx-model-sources.md).
/// Catalog model OCR ONNX tĩnh — dữ liệu thuần, không I/O. Port từ catalog Python của sidecar
/// (<c>ReTran.OCR/src/retran_core/ocr/catalog.py</c>) trừ <c>chinese_cht_PP-OCRv3_mobile_rec</c>
/// (không có ONNX chính thức). <see cref="Recommended"/> đưa mã ngôn ngữ nguồn về một cặp
/// (det, rec): phủ v6 thắng, nếu không thì rec legacy đầu tiên khai báo ngôn ngữ đó, nếu vẫn không
/// thì cặp v6 small. Kích thước là MB thập phân của file <c>inference.onnx</c> ONNX chính thức
/// (số byte RapidOCR, Docs/notes/2026-12-28-onnx-model-sources.md).
/// </summary>
public static class OnnxModelCatalog
{
    // v6 unified Latin coverage (46) — latin_PP-OCRv5 set minus Pali (`pi`), from catalog.py.
    // Độ phủ Latin của v6 (46) — bộ latin_PP-OCRv5 trừ Pali (`pi`), lấy từ catalog.py.
    private static readonly string[] LatinLangs =
    [
        "af", "az", "bs", "ca", "cs", "cy", "da", "de", "es", "et", "eu", "fi", "fr", "ga",
        "gl", "hr", "hu", "id", "is", "it", "ku", "la", "lb", "lt", "lv", "mi", "ms", "mt",
        "nl", "no", "oc", "pl", "pt", "qu", "rm", "ro", "rs_latin", "sk", "sl", "sq", "sv",
        "sw", "tl", "tr", "uz", "vi",
    ];

    // 50 languages (zh/TC/en/ja + the 46 Latin) for the v6 small/medium tiers.
    // 50 ngôn ngữ (zh/TC/en/ja + 46 Latin) cho tier v6 small/medium.
    private static readonly string[] V6Langs = ["zh", "zh-hant", "en", "ja", .. LatinLangs];

    // Tiny covers 49: the same coverage without Japanese.
    // Tiny phủ 49: như trên nhưng không có tiếng Nhật.
    private static readonly string[] V6TinyLangs = ["zh", "zh-hant", "en", .. LatinLangs];

    private static readonly string[] CyrillicLangs =
    [
        "ru", "be", "uk", "bg", "rs_cyrillic", "mk", "mn", "ab", "ady", "kbd", "av",
        "dar", "inh", "ce", "lki", "lez", "tab", "kk", "ky", "tg", "tt", "cv", "ba", "mhr",
        "mo", "udm", "kv", "os", "bua", "xal", "tyv", "sah", "kaa", "en",
    ];

    private static readonly string[] ArabicLangs = ["ar", "fa", "ug", "ur", "ps", "ku", "sd", "bal", "en"];

    private static readonly string[] DevanagariLangs =
    [
        "hi", "mr", "ne", "bh", "mai", "anp", "bho", "mah", "sat", "new", "gom", "sa", "bgc",
        "en",
    ];

    // Default pair per design C1: v6 small balances accuracy and size.
    // Cặp mặc định theo thiết kế C1: v6 small cân bằng độ chính xác và kích thước.
    private const string DefaultDet = "PP-OCRv6_small_det";
    private const string DefaultRec = "PP-OCRv6_small_rec";

    private static OnnxModelSpec M(string name, string kind, string[] langs, float sizeMb) =>
        new(name, kind, langs, sizeMb,
            $"PaddlePaddle/{name}_onnx", "Apache-2.0", $"https://huggingface.co/PaddlePaddle/{name}_onnx");

    /// <summary>
    /// All selectable models in routing order (v6 tiers first, then legacy rec fallbacks —
    /// cyrillic before eslav so "ru" resolves to cyrillic).
    /// Toàn bộ model chọn được theo thứ tự routing (tier v6 trước, rec legacy sau —
    /// cyrillic đứng trước eslav để "ru" về cyrillic).
    /// </summary>
    public static IReadOnlyList<OnnxModelSpec> Models { get; } =
    [
        M("PP-OCRv6_tiny_det", "det", V6TinyLangs, 1.8f),
        M("PP-OCRv6_small_det", "det", V6Langs, 9.9f),
        M("PP-OCRv6_medium_det", "det", V6Langs, 62.1f),
        M("PP-OCRv6_tiny_rec", "rec", V6TinyLangs, 4.5f),
        M("PP-OCRv6_small_rec", "rec", V6Langs, 21.2f),
        M("PP-OCRv6_medium_rec", "rec", V6Langs, 76.6f),
        M("korean_PP-OCRv5_mobile_rec", "rec", ["ko", "en"], 13.5f),
        M("cyrillic_PP-OCRv5_mobile_rec", "rec", CyrillicLangs, 8.1f),
        M("arabic_PP-OCRv5_mobile_rec", "rec", ArabicLangs, 8.0f),
        M("th_PP-OCRv5_mobile_rec", "rec", ["th", "en"], 7.9f),
        M("ta_PP-OCRv5_mobile_rec", "rec", ["ta", "en"], 7.9f),
        M("te_PP-OCRv5_mobile_rec", "rec", ["te", "en"], 7.9f),
        M("devanagari_PP-OCRv5_mobile_rec", "rec", DevanagariLangs, 7.9f),
        M("el_PP-OCRv5_mobile_rec", "rec", ["el", "en"], 7.8f),
        M("eslav_PP-OCRv5_mobile_rec", "rec", ["ru", "be", "uk", "en"], 7.9f),
    ];

    /// <summary>
    /// Looks up a catalog entry by exact model name.
    /// Tra một mục catalog theo đúng tên model.
    /// </summary>
    /// <param name="name">Registry name, e.g. <c>PP-OCRv6_small_rec</c>. Tên registry.</param>
    /// <returns>The matching spec, or <see langword="null"/> when absent. Spec khớp, hoặc <see langword="null"/> khi không có.</returns>
    public static OnnxModelSpec? Spec(string name)
    {
        foreach (var m in Models)
        {
            if (m.Name == name)
            {
                return m;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the recommended (det, rec) model pair for a source language. "auto" and any
    /// v6-covered language resolve to the v6 small pair; other codes fall back to the first
    /// legacy rec declaring the language (e.g. ko → korean, ru → cyrillic); uncovered codes
    /// fall back to the v6 small pair. Det is always the v6 small tier.
    /// Trả về cặp model (det, rec) khuyến nghị cho mã ngôn ngữ nguồn. "auto" và mọi ngôn ngữ
    /// thuộc độ phủ v6 về cặp v6 small; mã khác về rec legacy đầu tiên khai báo ngôn ngữ đó
    /// (vd. ko → korean, ru → cyrillic); mã không phủ về cặp v6 small. Det luôn là tier v6 small.
    /// </summary>
    /// <param name="src">Source language code, e.g. <c>auto</c>, <c>ja</c>, <c>ko</c>. Mã ngôn ngữ nguồn.</param>
    /// <returns>(det model name, rec model name). (Tên model det, tên model rec).</returns>
    public static (string det, string rec) Recommended(string src)
    {
        string code = src.Trim().ToLowerInvariant();
        if (code == "auto" || V6Langs.Contains(code))
        {
            return (DefaultDet, DefaultRec);
        }

        // The v6 rec langs are subsets of V6Langs (already excluded above), so the first
        // match here is a legacy rec, in routing order.
        // Langs của rec v6 là tập con của V6Langs (đã loại ở trên) nên match đầu tiên ở đây
        // là rec legacy, đúng thứ tự routing.
        foreach (var m in Models)
        {
            if (m.Kind == "rec" && m.Langs.Contains(code))
            {
                return (DefaultDet, m.Name);
            }
        }

        return (DefaultDet, DefaultRec);
    }
}
