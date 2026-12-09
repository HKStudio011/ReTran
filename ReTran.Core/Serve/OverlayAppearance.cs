namespace ReTran.Core.Serve;

using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Immutable Core-owned effective appearance for one capture session, without an asset ID or wallpaper path.
/// Appearance effective bất biến do Core sở hữu cho một phiên capture, không chứa asset ID hay wallpaper path.
/// </summary>
/// <param name="Glass">Sanitized glass mode: <c>off</c>, <c>transparent</c> or <c>frosted</c>. Chế độ glass đã chuẩn hóa: <c>off</c>, <c>transparent</c> hoặc <c>frosted</c>.</param>
/// <param name="Strength">Glass strength clamped to 0 through 100. Cường độ glass được kẹp từ 0 đến 100.</param>
/// <param name="Fit">Sanitized wallpaper layout: <c>fill</c>, <c>fit</c> or <c>stretch</c>. Bố trí wallpaper đã chuẩn hóa: <c>fill</c>, <c>fit</c> hoặc <c>stretch</c>.</param>
/// <param name="Opacity">Wallpaper opacity clamped to 0 through 100. Độ mờ wallpaper được kẹp từ 0 đến 100.</param>
/// <param name="Blur">Prepared blur radius clamped to 0 through 24 pixels. Bán kính blur đã chuẩn bị được kẹp từ 0 đến 24 pixel.</param>
/// <param name="Fade">Whether wallpaper fades at its edges. Wallpaper có nhạt dần ở các cạnh hay không.</param>
/// <param name="Revision">Non-negative appearance revision. Revision appearance không âm.</param>
/// <param name="HasWallpaper">Whether the immutable session PNG decoded successfully before the session loop. PNG session bất biến có decode thành công trước session loop hay không.</param>
public sealed record OverlayAppearance(
    string Glass,
    int Strength,
    string Fit,
    int Opacity,
    int Blur,
    bool Fade,
    int Revision,
    bool HasWallpaper)
{
    private const long MaxPngBytes = 64L * 1024 * 1024;
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    internal static OverlayAppearance Off => new("off", 60, "fill", 25, 8, true, 0, false);

    internal static OverlayAppearanceRequest Parse(JsonNode? node)
    {
        if (node is not JsonObject appearance) return new OverlayAppearanceRequest(Off, null);
        return new OverlayAppearanceRequest(
            new OverlayAppearance(
                ReadString(appearance, "glass") is "transparent" or "frosted" ? ReadString(appearance, "glass") : "off",
                Math.Clamp(ReadInt(appearance, "strength", 60), 0, 100),
                ReadString(appearance, "fit") is "fit" or "stretch" ? ReadString(appearance, "fit") : "fill",
                Math.Clamp(ReadInt(appearance, "opacity", 25), 0, 100),
                Math.Clamp(ReadInt(appearance, "blur", 8), 0, 24),
                ReadBool(appearance, "fade", fallback: true),
                Math.Max(0, ReadInt(appearance, "revision", 0)),
                HasWallpaper: false),
            ReadString(appearance, "wallpaperPath") is { Length: > 0 } path ? path : null);
    }

    internal OverlayAppearance ValidateWallpaper(string? path, TextWriter stderr)
    {
        if (string.IsNullOrWhiteSpace(path)) return this with { HasWallpaper = false };
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) throw new FileNotFoundException("The session wallpaper copy was not found.", path);
            if (file.Length is < 1 or > MaxPngBytes)
                throw new InvalidDataException("The session wallpaper PNG exceeds the 64 MiB limit or is empty.");

            using var stream = new FileStream(
                file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                81920, FileOptions.SequentialScan);
            Span<byte> signature = stackalloc byte[PngSignature.Length];
            stream.ReadExactly(signature);
            if (!signature.SequenceEqual(PngSignature))
                throw new InvalidDataException("The session wallpaper is not a PNG.");

            // Force decode and clone, then dispose both images and the stream before returning. Core
            // owns no file mutation or retained lock; only effective metadata reaches the snapshot/wire.
            // Ép decode và clone rồi dispose cả hai image cùng stream trước khi trả về. Core không sở
            // hữu thao tác ghi/xóa file hay lock; chỉ metadata effective tới snapshot/wire.
            stream.Position = 0;
            using var decoded = new Bitmap(stream);
            if (decoded.Width is < 1 or > 4096 || decoded.Height is < 1 or > 4096)
                throw new InvalidDataException("The session wallpaper dimensions must be between 1 and 4096 pixels.");
            if (!ImageFormat.Png.Equals(decoded.RawFormat))
                throw new InvalidDataException("The decoded session wallpaper is not a PNG.");
            using var validated = new Bitmap(decoded);
            return this with { HasWallpaper = true };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException
            or UnauthorizedAccessException or ExternalException or OutOfMemoryException or NotSupportedException)
        {
            stderr.WriteLine($"warn: overlay appearance wallpaper disabled: {ex.Message}");
            return this with { HasWallpaper = false };
        }
    }

    internal JsonObject ToWire() => new()
    {
        ["revision"] = Revision,
        ["glass"] = Glass,
        ["strength"] = Strength,
        ["fit"] = Fit,
        ["opacity"] = Opacity,
        ["blur"] = Blur,
        ["fade"] = Fade,
        ["hasWallpaper"] = HasWallpaper,
    };

    private static string ReadString(JsonObject source, string key) =>
        source[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>() ?? string.Empty
            : string.Empty;

    private static int ReadInt(JsonObject source, string key, int fallback) =>
        source[key] is JsonValue value
            && value.GetValueKind() == JsonValueKind.Number
            && value.TryGetValue<int>(out int parsed)
            ? parsed
            : fallback;

    private static bool ReadBool(JsonObject source, string key, bool fallback) =>
        source[key] is JsonValue value && value.TryGetValue<bool>(out bool parsed) ? parsed : fallback;
}

internal sealed record OverlayAppearanceRequest(OverlayAppearance Appearance, string? WallpaperPath);
