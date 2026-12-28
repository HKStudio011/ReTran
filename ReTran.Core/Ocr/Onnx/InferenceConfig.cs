using System.Globalization;
using YamlDotNet.RepresentationModel;

namespace ReTran.Core.Ocr.Onnx;

/// <summary>
/// Parsed <c>inference.yml</c> of one ONNX OCR model: the CTC charset plus the det/rec
/// pre/post-processing parameters the engine needs. One instance per model directory — each
/// model carries its own charset (Review Focus 1: never share a charset across models).
/// <c>inference.yml</c> của một model OCR ONNX đã parse: charset CTC cộng các tham số
/// pre/post-processing det/rec mà engine cần. Mỗi thư mục model một instance — mỗi model
/// mang charset riêng (Review Focus 1: không dùng chung charset giữa các model).
/// </summary>
/// <param name="Charset">
/// CTC decode table from the rec model's <c>PostProcess.character_dict</c>, in yml order
/// (class index = position + 1; index 0 is blank). Empty for det ymls, which carry no dict.
/// Bảng giải mã CTC lấy từ <c>PostProcess.character_dict</c> của model rec, theo thứ tự yml
/// (chỉ số class = vị trí + 1; index 0 là blank). Rỗng với yml det (không có dict).
/// </param>
/// <param name="DetThresh">DB binarization threshold (<c>thresh</c>). Ngưỡng nhị phân DB.</param>
/// <param name="DetBoxThresh">DB score threshold (<c>box_thresh</c>). Ngưỡng điểm box DB.</param>
/// <param name="DetUnclipRatio">DB unclip ratio (<c>unclip_ratio</c>). Tỉ lệ unclip DB.</param>
/// <param name="DetMaxSide">
/// Det resize limit side in pixels: the <c>DetResizeForTest</c> limit when the yml carries one,
/// otherwise 736 (every spike-verified yml ships <c>DetResizeForTest: null</c>).
/// Giới hạn cạnh resize det theo pixel: lấy từ limit của <c>DetResizeForTest</c> khi yml có,
/// ngược lại 736 (mọi yml spike đã xác minh đều có <c>DetResizeForTest: null</c>).
/// </param>
/// <param name="RecImgHeight">
/// Rec input height from <c>RecResizeImg.image_shape[1]</c>; 48 when absent.
/// Chiều cao ảnh vào rec từ <c>RecResizeImg.image_shape[1]</c>; 48 khi thiếu.
/// </param>
/// <param name="Mean">
/// Per-channel normalization mean from <c>NormalizeImage</c>; <c>[0.5, 0.5, 0.5]</c> when the
/// yml has none (rec models). The <c>scale: 1./255.</c> factor is a constant the engine applies
/// and is deliberately NOT read from the yml.
/// Mean chuẩn hóa theo kênh từ <c>NormalizeImage</c>; <c>[0.5, 0.5, 0.5]</c> khi yml không có
/// (model rec). Hệ số <c>scale: 1./255.</c> là hằng số engine áp dụng, cố ý KHÔNG đọc từ yml.
/// </param>
/// <param name="Std">
/// Per-channel normalization std from <c>NormalizeImage</c>; <c>[0.5, 0.5, 0.5]</c> when absent.
/// Std chuẩn hóa theo kênh từ <c>NormalizeImage</c>; <c>[0.5, 0.5, 0.5]</c> khi thiếu.
/// </param>
public sealed record InferenceConfig(
    IReadOnlyList<string> Charset,
    float DetThresh,
    float DetBoxThresh,
    float DetUnclipRatio,
    float DetMaxSide,
    int RecImgHeight,
    float[] Mean,
    float[] Std)
{
    // Every spike-verified yml ships DetResizeForTest: null, so the 736 min-side of the spike
    // pipeline is the fallback for the whole catalog.
    // shortcut: non-null DetResizeForTest (limit_side_len key) never seen in a real yml yet —
    // re-verify the key name when a catalog det model ships one.
    // Mọi yml spike đã xác minh đều có DetResizeForTest: null, nên cạnh 736 của pipeline spike
    // là fallback cho cả catalog.
    // shortcut: nhánh DetResizeForTest khác null (khóa limit_side_len) chưa gặp trong yml thật —
    // xác minh lại tên khóa khi một model det trong catalog có resize op.
    private const float DefaultDetMaxSide = 736f;

    private const int DefaultRecImgHeight = 48;

    /// <summary>
    /// Loads <c>inference.yml</c> from <paramref name="modelDir"/> and maps it onto the record.
    /// Đọc <c>inference.yml</c> trong <paramref name="modelDir"/> và map vào record.
    /// </summary>
    /// <param name="modelDir">
    /// Model directory holding <c>inference.yml</c> (one <see cref="OnnxModelManager"/> model dir).
    /// Thư mục model chứa <c>inference.yml</c> (một thư mục model của <see cref="OnnxModelManager"/>).
    /// </param>
    /// <returns>The parsed config. Cấu hình đã parse.</returns>
    /// <exception cref="InvalidOperationException">
    /// <c>inference.yml</c> is missing, its root is not a mapping, or a <c>DBPostProcess</c> yml
    /// lacks one of its required parameters (fail closed — a silent 0 threshold would produce
    /// garbage boxes).
    /// <c>inference.yml</c> không tồn tại, gốc không phải mapping, hoặc yml <c>DBPostProcess</c>
    /// thiếu một tham số bắt buộc (fail closed — ngưỡng 0 âm thầm sẽ ra box rác).
    /// </exception>
    public static InferenceConfig Load(string modelDir)
    {
        ArgumentNullException.ThrowIfNull(modelDir);
        string path = Path.Combine(modelDir, "inference.yml");
        if (!File.Exists(path))
        {
            throw new InvalidOperationException($"inference.yml not found in model dir: {modelDir}");
        }

        var stream = new YamlStream();
        using (StreamReader reader = new(path))
        {
            stream.Load(reader);
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
        {
            throw new InvalidOperationException($"inference.yml is not a YAML mapping: {path}");
        }

        YamlMappingNode? post = Get(root, "PostProcess") as YamlMappingNode;
        YamlMappingNode? pre = Get(root, "PreProcess") as YamlMappingNode;

        var charset = new List<string>();
        if (Get(post, "character_dict") is YamlSequenceNode dict)
        {
            foreach (YamlNode entry in dict.Children)
            {
                if (entry is YamlScalarNode { Value: { } ch })
                {
                    charset.Add(ch);
                }
                else
                {
                    throw new InvalidOperationException($"inference.yml: character_dict entry is not a scalar: {path}");
                }
            }
        }

        float? thresh = NullableFloat(post, "thresh");
        float? boxThresh = NullableFloat(post, "box_thresh");
        float? unclipRatio = NullableFloat(post, "unclip_ratio");
        string? postName = (Get(post, "name") as YamlScalarNode)?.Value;
        if (postName == "DBPostProcess")
        {
            // Fail closed: a det yml missing its parameters would silently produce garbage boxes.
            // Fail closed: yml det thiếu tham số sẽ âm thầm cho box rác.
            if (thresh is null) throw MissingParam("thresh", path);
            if (boxThresh is null) throw MissingParam("box_thresh", path);
            if (unclipRatio is null) throw MissingParam("unclip_ratio", path);
        }

        // shortcut: see DefaultDetMaxSide — DetResizeForTest is null in every verified yml.
        float detMaxSide = DefaultDetMaxSide;
        if (FindOp(pre, "DetResizeForTest") is { } resize)
        {
            detMaxSide = NullableFloat(resize, "limit_side_len") ?? DefaultDetMaxSide;
        }

        int recImgHeight = DefaultRecImgHeight;
        if (FindOp(pre, "RecResizeImg") is { } recResize
            && Get(recResize, "image_shape") is YamlSequenceNode shape)
        {
            YamlNode[] dims = [.. shape.Children];
            if (dims.Length >= 2
                && dims[1] is YamlScalarNode { Value: { } h }
                && int.TryParse(h, NumberStyles.Integer, CultureInfo.InvariantCulture, out int height))
            {
                recImgHeight = height;
            }
        }

        float[] mean = DefaultNorm();
        float[] std = DefaultNorm();
        if (FindOp(pre, "NormalizeImage") is { } normalize)
        {
            if (Get(normalize, "mean") is YamlSequenceNode meanSeq)
            {
                mean = FloatArray(meanSeq, "mean", path);
            }

            if (Get(normalize, "std") is YamlSequenceNode stdSeq)
            {
                std = FloatArray(stdSeq, "std", path);
            }
        }

        return new InferenceConfig(
            charset,
            thresh ?? 0f,
            boxThresh ?? 0f,
            unclipRatio ?? 0f,
            detMaxSide,
            recImgHeight,
            mean,
            std);
    }

    private static InvalidOperationException MissingParam(string key, string path) =>
        new($"inference.yml: DBPostProcess is missing '{key}': {path}");

    private static float[] DefaultNorm() => [0.5f, 0.5f, 0.5f];

    private static YamlNode? Get(YamlMappingNode? map, string key)
    {
        if (map is null)
        {
            return null;
        }

        foreach (KeyValuePair<YamlNode, YamlNode> pair in map.Children)
        {
            if (pair.Key is YamlScalarNode { Value: string k } && k == key)
            {
                return pair.Value;
            }
        }

        return null;
    }

    // transform_ops is a list of single-key maps (op name → op params or null); FindOp returns
    // the params mapping, or null when the op is absent or null (e.g. DetResizeForTest: null).
    // transform_ops là danh sách map một khóa (tên op → tham số op hoặc null); FindOp trả về
    // mapping tham số, hoặc null khi op không có hoặc null (vd DetResizeForTest: null).
    private static YamlMappingNode? FindOp(YamlMappingNode? pre, string name)
    {
        if (Get(pre, "transform_ops") is not YamlSequenceNode ops)
        {
            return null;
        }

        foreach (YamlNode op in ops.Children)
        {
            if (op is YamlMappingNode map)
            {
                foreach (KeyValuePair<YamlNode, YamlNode> pair in map.Children)
                {
                    if (pair.Key is YamlScalarNode { Value: string opName } && opName == name)
                    {
                        return pair.Value as YamlMappingNode;
                    }
                }
            }
        }

        return null;
    }

    private static float? NullableFloat(YamlMappingNode? map, string key)
    {
        if (map is not null
            && Get(map, key) is YamlScalarNode { Value: { } s }
            && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
        {
            return value;
        }

        return null;
    }

    private static float[] FloatArray(YamlSequenceNode seq, string key, string path)
    {
        var values = new List<float>();
        foreach (YamlNode item in seq.Children)
        {
            if (item is YamlScalarNode { Value: { } s }
                && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
            {
                values.Add(value);
            }
            else
            {
                throw new InvalidOperationException($"inference.yml: '{key}' contains a non-float entry: {path}");
            }
        }

        return [.. values];
    }
}
