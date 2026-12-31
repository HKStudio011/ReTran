using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReTran_App.Services.Setup;

/// <summary>
/// The single reader of the OCR engine flag from <c>core\config.json</c> — the single source of
/// truth for which OCR engine (Python sidecar or in-process ONNX) the app uses. The wizard only
/// READS this flag; it never writes the config file. Every engine-dependent gate goes through this
/// helper so the flag is never read piecemeal.
/// NOTE: this helper re-reads the JSON itself instead of calling ReTran.Core's
/// <c>CoreConfig.LoadFrom</c> because ReTran.App references ReTran.Core with
/// <c>ReferenceOutputAssembly=false</c> (deliberate App/Core code isolation — the App talks to
/// Core.exe over JSON-RPC only, never compiles against its assembly). The default path, the
/// <c>ocrEngine</c> key and the loader semantics below MUST stay in sync with
/// <c>ReTran.Core/Config/CoreConfig.cs</c>.
/// Bộ đọc duy nhất của cờ engine OCR từ <c>core\config.json</c> — nguồn sự thật duy nhất để biết
/// app dùng engine OCR nào (sidecar Python hay ONNX in-process). Wizard CHỈ ĐỌC cờ này; không bao
/// giờ ghi file cấu hình. Mọi cổng phụ thuộc engine đi qua helper này để không đọc cờ rải rác.
/// LƯU Ý: helper tự đọc JSON thay vì gọi <c>CoreConfig.LoadFrom</c> của ReTran.Core vì ReTran.App
/// reference ReTran.Core với <c>ReferenceOutputAssembly=false</c> (cách ly code App/Core có chủ
/// đích — App chỉ nói chuyện với Core.exe qua JSON-RPC, không bao giờ compile vào assembly đó).
/// Đường dẫn mặc định, khóa <c>ocrEngine</c> và ngữ nghĩa trình nạp bên dưới PHẢI đồng bộ với
/// <c>ReTran.Core/Config/CoreConfig.cs</c>.
/// </summary>
internal static class SetupOcrEngine
{
    /// <summary>
    /// Flag value selecting the in-process ONNX engine. Giá trị cờ chọn engine ONNX in-process.
    /// </summary>
    internal const string Onnx = "onnx";

    /// <summary>
    /// Default flag value — the Python sidecar engine. Giá trị cờ mặc định — engine sidecar Python.
    /// </summary>
    internal const string Sidecar = "sidecar";

    // Mirror of ReTran.Core/Config/CoreConfig.cs (JsonConfigLoader): same lenient options so a
    // config Core accepts (comments, trailing commas, case-insensitive keys) reads identically here.
    // Bản sao của ReTran.Core/Config/CoreConfig.cs (JsonConfigLoader): cùng options khoan dung để
    // cấu hình Core chấp nhận (comment, dấu phẩy thừa, khóa không phân biệt hoa thường) đọc ra
    // giống hệt nhau ở đây.
    private static readonly JsonSerializerOptions LoaderOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Minimal projection of the core config — only the engine flag the wizard needs.
    /// Chiếu tối giản của cấu hình lõi — chỉ cờ engine mà wizard cần.
    /// </summary>
    private sealed record ConfigFlags(
        [property: JsonPropertyName("ocrEngine")] string? OcrEngine);

    /// <summary>
    /// Default config file location: <c>%LOCALAPPDATA%\ReTran\core\config.json</c> — mirror of
    /// <c>CoreConfig.DefaultPath</c> (kept in sync by the note on the class).
    /// Vị trí file cấu hình mặc định: <c>%LOCALAPPDATA%\ReTran\core\config.json</c> — bản sao của
    /// <c>CoreConfig.DefaultPath</c> (giữ đồng bộ theo ghi chú trên class).
    /// </summary>
    internal static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ReTran", "core", "config.json");

    /// <summary>
    /// Reads the normalized engine flag from the given config path; a missing file, malformed or
    /// unreadable JSON, a null value, or any unknown value all normalize to <see cref="Sidecar"/>.
    /// Đọc cờ engine đã chuẩn hóa từ đường dẫn cấu hình cho trước; file thiếu, JSON sai định dạng
    /// hoặc không đọc được, giá trị null, hoặc mọi giá trị lạ đều chuẩn hóa về <see cref="Sidecar"/>.
    /// </summary>
    /// <param name="configPath">Path of the core config file. Đường dẫn file cấu hình lõi.</param>
    /// <returns><see cref="Onnx"/> when the flag selects the ONNX engine (case-insensitive), otherwise <see cref="Sidecar"/>.
    /// <see cref="Onnx"/> khi cờ chọn engine ONNX (không phân biệt hoa thường), ngược lại <see cref="Sidecar"/>.</returns>
    /// <remarks>
    /// Unlike the Core loader (which lets IO faults surface), an unreadable file degrades to
    /// <see cref="Sidecar"/>: the wizard must never crash on the flag and sidecar is the status quo.
    /// Khác trình nạp của Core (để lỗi IO lộ ra), file không đọc được suy giảm về
    /// <see cref="Sidecar"/>: wizard không bao giờ được hỏng vì cờ này và sidecar là nguyên trạng.
    /// </remarks>
    internal static string Read(string configPath)
    {
        if (!File.Exists(configPath)) return Sidecar;

        string json;
        try
        {
            json = File.ReadAllText(configPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Sidecar;
        }

        try
        {
            ConfigFlags? flags = JsonSerializer.Deserialize<ConfigFlags>(json, LoaderOptions);
            return flags?.OcrEngine is { } engine
                && engine.Equals(Onnx, StringComparison.OrdinalIgnoreCase)
                    ? Onnx
                    : Sidecar;
        }
        catch (JsonException)
        {
            return Sidecar;
        }
    }

    /// <summary>
    /// True when the flag selects the in-process ONNX engine (case-insensitive); false for
    /// <c>sidecar</c>, a missing file, or any unknown value.
    /// True khi cờ chọn engine ONNX in-process (không phân biệt hoa thường); false với <c>sidecar</c>,
    /// file thiếu, hoặc mọi giá trị lạ.
    /// </summary>
    /// <param name="configPath">Path of the core config file. Đường dẫn file cấu hình lõi.</param>
    /// <returns>Whether the ONNX engine is selected. Engine ONNX có được chọn hay không.</returns>
    internal static bool IsOnnx(string configPath) =>
        Read(configPath).Equals(Onnx, StringComparison.Ordinal);

    /// <summary>
    /// True when the flag at <see cref="DefaultPath"/> selects the in-process ONNX engine.
    /// True khi cờ tại <see cref="DefaultPath"/> chọn engine ONNX in-process.
    /// </summary>
    /// <returns>Whether the ONNX engine is selected at the default location. Engine ONNX có được chọn tại vị trí mặc định hay không.</returns>
    internal static bool IsOnnx() => IsOnnx(DefaultPath);
}
