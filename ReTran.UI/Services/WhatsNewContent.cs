namespace ReTran_App.Services;

/// <summary>
/// Identifies the localized title and body for one What's New feature row.
/// Xác định tiêu đề và nội dung đã bản địa hóa cho một dòng tính năng What's New.
/// </summary>
/// <param name="TitleKey">The feature title key present in both vi/en tables. Key tiêu đề tính năng có trong cả bảng vi/en.</param>
/// <param name="BodyKey">The feature body key present in both vi/en tables. Key nội dung tính năng có trong cả bảng vi/en.</param>
public sealed record WhatsNewFeature(string TitleKey, string BodyKey);

/// <summary>
/// Describes the local What's New content for one exact full assembly version.
/// Mô tả nội dung What's New cục bộ cho một full assembly version chính xác.
/// </summary>
/// <param name="Version">The exact full assembly version. Full assembly version chính xác.</param>
/// <param name="TitleKey">The dialog title key present in both vi/en tables. Key tiêu đề dialog có trong cả bảng vi/en.</param>
/// <param name="HeroAssetPath">The local ReTran.UI illustration asset path. Đường dẫn asset minh họa cục bộ của ReTran.UI.</param>
/// <param name="Features">One to three localized feature rows. Một đến ba dòng tính năng đã bản địa hóa.</param>
public sealed record WhatsNewContent(
    string Version,
    string TitleKey,
    string HeroAssetPath,
    IReadOnlyList<WhatsNewFeature> Features);
