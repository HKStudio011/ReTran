using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReTran.Core.Config;

/// <summary>
/// Loads core configuration from a file. M0 uses JSON (see <see cref="JsonConfigLoader"/>);
/// the loader is deliberately hidden behind this interface so YAML can be swapped in later
/// without touching any caller of <see cref="CoreConfig.LoadFrom"/>.
/// Đọc cấu hình lõi từ tệp. M0 dùng JSON (xem <see cref="JsonConfigLoader"/>); bộ nạp được
/// giấu sau giao diện này để có thể thay bằng YAML về sau mà không đụng tới nơi gọi
/// <see cref="CoreConfig.LoadFrom"/>.
/// </summary>
public interface ICoreConfigLoader
{
    /// <summary>
    /// Loads configuration from the given path, returning defaults when the file is absent.
    /// Nạp cấu hình từ đường dẫn cho trước; trả về giá trị mặc định khi tệp không tồn tại.
    /// </summary>
    CoreConfig Load(string path);
}

/// <summary>
/// JSON implementation of <see cref="ICoreConfigLoader"/> for M0.
/// Implement JSON của <see cref="ICoreConfigLoader"/> cho M0.
/// </summary>
public sealed class JsonConfigLoader : ICoreConfigLoader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <inheritdoc />
    public CoreConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            return new CoreConfig();
        }

        string json = File.ReadAllText(path);
        try
        {
            return JsonSerializer.Deserialize<CoreConfig>(json, Options) ?? new CoreConfig();
        }
        catch (JsonException)
        {
            return new CoreConfig();
        }
    }
}

/// <summary>
/// Core process configuration (OCR rate, Python interpreter path, ...).
/// Cấu hình tiến trình lõi (tốc độ OCR, đường dẫn trình thông dịch Python, ...).
/// </summary>
/// <param name="OcrEngine">OCR engine selection: <c>sidecar</c> (default) or <c>onnx</c> (in-process). Lựa chọn engine OCR: <c>sidecar</c> (mặc định) hoặc <c>onnx</c> (in-process).</param>
/// <param name="OnnxModelsDir">
/// ONNX model directory; <see langword="null"/> means the default <c>&lt;modelsRoot&gt;/official_onnx</c>.
/// Thư mục model ONNX; <see langword="null"/> nghĩa là mặc định <c>&lt;modelsRoot&gt;/official_onnx</c>.
/// </param>
public sealed record CoreConfig(
    string? PythonExe = null,
    [property: JsonPropertyName("ocrFps")] int OcrFps = 3,
    [property: JsonPropertyName("captureMonitor")] int CaptureMonitor = 0,
    [property: JsonPropertyName("captureFps")] int CaptureFps = 10,
    [property: JsonPropertyName("ocrEngine")] string OcrEngine = "sidecar",
    [property: JsonPropertyName("onnxModelsDir")] string? OnnxModelsDir = null)
{
    private static readonly ICoreConfigLoader Loader = new JsonConfigLoader();

    /// <summary>
    /// Loads core configuration from the given path, returning defaults when the file is absent or malformed.
    /// Nạp cấu hình lõi từ đường dẫn cho trước; trả về giá trị mặc định khi tệp không tồn tại hoặc sai định dạng.
    /// </summary>
    public static CoreConfig LoadFrom(string path) => Loader.Load(path);

    /// <summary>
    /// Default config file location: %LOCALAPPDATA%\ReTran\core\config.json.
    /// Vị trí tệp cấu hình mặc định: %LOCALAPPDATA%\ReTran\core\config.json.
    /// </summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ReTran", "core", "config.json");
}
