using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReTran.Core.Ocr.Onnx;

/// <summary>
/// Tracks installed ONNX OCR models and the active det/rec pair for the in-process ONNX engine.
/// <c>installed</c> is derived from the filesystem: the model directory exists, is non-empty, and no
/// <c>&lt;name&gt;.partial</c> marker sits next to it. Downloads run on background tasks (the marker
/// makes the in-progress state visible to <see cref="List"/>), at most one download per model runs at
/// a time, concurrent downloads of different models are allowed, and the active pair can never be
/// deleted. Mirrors the sidecar ModelManager contract (<c>ReTran.OCR/src/retran_core/ocr/models.py</c>)
/// with a Hugging Face downloader.
/// Theo dõi các model OCR ONNX đã cài và cặp det/rec đang hoạt động cho engine ONNX in-process.
/// <c>installed</c> được suy từ filesystem: thư mục model tồn tại, không rỗng, và không có marker
/// <c>&lt;name&gt;.partial</c> cạnh nó. Tải chạy trên task nền (marker làm trạng thái đang-tải hiển
/// được trong <see cref="List"/>), mỗi model tối đa một lượt tải cùng lúc, các model khác nhau tải
/// đồng thời được, và cặp đang hoạt động không bao giờ bị xoá. Gương hợp đồng ModelManager của
/// sidecar (<c>ReTran.OCR/src/retran_core/ocr/models.py</c>) với downloader từ Hugging Face.
/// </summary>
/// <param name="modelsDir">
/// Directory holding the model directories (<c>&lt;modelsDir&gt;/&lt;name&gt;</c>) and the
/// <c>.partial</c> markers. Thư mục chứa các thư mục model (<c>&lt;modelsDir&gt;/&lt;name&gt;</c>)
/// và các marker <c>.partial</c>.
/// </param>
/// <param name="downloader">
/// Optional download implementation; defaults to <see cref="HuggingFaceOnnxModelDownloader"/>.
/// Tests inject a fake so they never touch the network. Triển khai tải tuỳ chọn; mặc định là
/// <see cref="HuggingFaceOnnxModelDownloader"/>. Test inject bản giả để không đụng network.
/// </param>
public sealed class OnnxModelManager
{
    private const string PartialSuffix = ".partial";

    private readonly string _modelsDir;
    private readonly IOnnxModelDownloader _downloader;
    private readonly object _gate = new();
    private readonly HashSet<string> _downloading = new();
    private readonly Dictionary<string, ProgressState> _progress = new();
    private readonly Dictionary<string, string> _downloadErrors = new();
    private string _det;
    private string _rec;

    /// <summary>
    /// Creates a manager over one model directory; the active pair starts at the catalog default
    /// (<c>Recommended("auto")</c>). Tạo manager cho một thư mục model; cặp đang hoạt động bắt đầu
    /// ở cặp mặc định của catalog (<c>Recommended("auto")</c>).
    /// </summary>
    public OnnxModelManager(string modelsDir, IOnnxModelDownloader? downloader = null)
    {
        ArgumentNullException.ThrowIfNull(modelsDir);
        _modelsDir = modelsDir;
        _downloader = downloader ?? new HuggingFaceOnnxModelDownloader();
        (_det, _rec) = OnnxModelCatalog.Recommended("auto");
    }

    /// <summary>
    /// Root directory this manager reads and writes model files under — the directory an engine
    /// is pointed at as its <c>modelsDir</c>. Thư mục gốc nơi manager này đọc/ghi file model —
    /// thư mục engine nhận làm <c>modelsDir</c>.
    /// </summary>
    public string ModelsDir => _modelsDir;

    /// <summary>
    /// Returns every catalog entry with filesystem-derived state, in catalog order, plus the active
    /// pair. Trả về mọi mục catalog kèm trạng thái suy từ filesystem, theo thứ tự catalog, cùng cặp
    /// đang hoạt động.
    /// </summary>
    /// <returns>
    /// <c>{"catalog": [{name, kind, langs, sizeMb, installed, inUse, downloading, downloadError?,
    /// progress?, sourceUrl, license}], "active": {"det": ..., "rec": ...}}</c>. <c>downloadError</c>
    /// retains the latest background failure until a retry or delete clears it; <c>progress</c>
    /// (<c>receivedBytes</c>/<c>totalBytes</c>/<c>bytesPerSec</c>) appears only while a download is
    /// running and reporting bytes.
    /// <c>downloadError</c> giữ lỗi nền gần nhất đến khi lượt tải lại hoặc xoá dọn nó;
    /// <c>progress</c> chỉ xuất hiện khi có lượt tải đang chạy và báo byte.
    /// </returns>
    public JsonObject List()
    {
        HashSet<string> downloading;
        Dictionary<string, ProgressState> progress;
        Dictionary<string, string> errors;
        string det, rec;
        lock (_gate)
        {
            downloading = new(_downloading);
            progress = new(_progress);
            errors = new(_downloadErrors);
            det = _det;
            rec = _rec;
        }

        var catalog = new JsonArray();
        foreach (OnnxModelSpec spec in OnnxModelCatalog.Models)
        {
            var langs = new JsonArray();
            foreach (string lang in spec.Langs) langs.Add(lang);

            var entry = new JsonObject
            {
                ["name"] = spec.Name,
                ["kind"] = spec.Kind,
                ["langs"] = langs,
                ["sizeMb"] = JsonValue.Create(spec.SizeMb),
                ["installed"] = JsonValue.Create(IsInstalled(spec.Name)),
                ["inUse"] = JsonValue.Create(spec.Name == det || spec.Name == rec),
                ["downloading"] = JsonValue.Create(downloading.Contains(spec.Name)),
                ["sourceUrl"] = spec.SourceUrl,
                ["license"] = spec.License,
            };
            if (errors.TryGetValue(spec.Name, out string? error))
            {
                entry["downloadError"] = error;
            }
            if (progress.TryGetValue(spec.Name, out ProgressState? state))
            {
                entry["progress"] = new JsonObject
                {
                    ["receivedBytes"] = JsonValue.Create(state.ReceivedBytes),
                    ["totalBytes"] = JsonValue.Create(state.TotalBytes),
                    ["bytesPerSec"] = state.BytesPerSec is double speed ? JsonValue.Create(speed) : null,
                };
            }
            catalog.Add(entry);
        }

        return new JsonObject
        {
            ["catalog"] = catalog,
            ["active"] = new JsonObject { ["det"] = det, ["rec"] = rec },
        };
    }

    /// <summary>
    /// Starts downloading one model on a background task; never blocks. Writes the
    /// <c>&lt;name&gt;.partial</c> marker synchronously (so <see cref="List"/> immediately reports
    /// the model as not installed while the download runs). The marker is removed only on success; a
    /// failed download keeps it and records <c>downloadError</c>, and a retry clears the leftovers
    /// first. Calling this for a model that is already installed or currently downloading is a no-op.
    /// Khởi động tải một model trên task nền; không bao giờ block. Ghi marker
    /// <c>&lt;name&gt;.partial</c> đồng bộ (để <see cref="List"/> báo ngay model chưa cài khi đang
    /// tải). Marker chỉ bị xoá khi thành công; tải thất bại giữ marker và ghi <c>downloadError</c>,
    /// còn lượt tải lại dọn leftover trước. Gọi với model đã cài hoặc đang tải là no-op.
    /// </summary>
    /// <param name="name">Catalog model name, e.g. <c>PP-OCRv6_small_rec</c>. Tên model trong catalog.</param>
    /// <exception cref="InvalidOperationException">The model is not in the catalog. Model không có trong catalog.</exception>
    public void Download(string name)
    {
        OnnxModelSpec spec = Find(name);
        lock (_gate)
        {
            if (_downloading.Contains(name) || IsInstalled(name)) return;
            _downloadErrors.Remove(name);
            Directory.CreateDirectory(_modelsDir);
            File.WriteAllText(MarkerPath(name), string.Empty);
            _downloading.Add(name);
        }
        _ = Task.Run(() => RunDownloadAsync(name, spec));
    }

    /// <summary>
    /// Deletes one model's files from the cache. Idempotent for models that are not installed, but
    /// refuses to delete a model that is part of the active pair or is currently downloading.
    /// Xoá file của một model khỏi cache. Idempotent với model chưa cài, nhưng từ chối xoá model
    /// thuộc cặp đang hoạt động hoặc đang tải.
    /// </summary>
    /// <param name="name">Catalog model name. Tên model trong catalog.</param>
    /// <exception cref="InvalidOperationException">
    /// The model is unknown, is part of the active pair, or a download of it is still running.
    /// Model không có trong catalog, thuộc cặp đang hoạt động, hoặc đang có lượt tải chạy.
    /// </exception>
    public void Delete(string name)
    {
        Find(name);
        if (name == _det || name == _rec)
        {
            throw new InvalidOperationException($"model in use: '{name}' is part of the active pair");
        }
        lock (_gate)
        {
            if (_downloading.Contains(name))
            {
                throw new InvalidOperationException($"model '{name}' is being downloaded");
            }
        }
        string dir = ModelDir(name);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        File.Delete(MarkerPath(name));
        lock (_gate) _downloadErrors.Remove(name);
    }

    /// <summary>
    /// Switches the active det/rec pair. The models do not need to be installed yet (engine wiring
    /// happens elsewhere); this only updates the state this manager reports.
    /// Đổi cặp det/rec đang hoạt động. Model không cần đã cài (wiring engine ở nơi khác); phương
    /// thức này chỉ cập nhật trạng thái mà manager báo cáo.
    /// </summary>
    /// <param name="det">Catalog name of the detection model (must be a <c>det</c> model). Tên model phát hiện trong catalog (phải là model <c>det</c>).</param>
    /// <param name="rec">Catalog name of the recognition model (must be a <c>rec</c> model). Tên model nhận dạng trong catalog (phải là model <c>rec</c>).</param>
    /// <exception cref="InvalidOperationException">
    /// A name is not in the catalog or its kind does not match the slot. Tên không có trong catalog
    /// hoặc kind không khớp slot.
    /// </exception>
    public void SetPair(string det, string rec)
    {
        Find(det, kind: "det");
        Find(rec, kind: "rec");
        _det = det;
        _rec = rec;
    }

    /// <summary>
    /// Returns the recommended (det, rec) pair for the requested source language. Trả về cặp
    /// (det, rec) khuyến nghị cho mã ngôn ngữ nguồn được yêu cầu.
    /// </summary>
    /// <param name="params">
    /// JSON object with a non-empty string <c>src</c> language code, e.g. <c>{"src": "ja"}</c>.
    /// Object JSON với mã ngôn ngữ <c>src</c> là chuỗi không rỗng.
    /// </param>
    /// <returns><c>{"det": ..., "rec": ...}</c> as resolved by <see cref="OnnxModelCatalog.Recommended"/>.</returns>
    /// <exception cref="InvalidOperationException">
    /// <c>src</c> is missing or not a non-empty string. <c>src</c> thiếu hoặc không phải chuỗi không rỗng.
    /// </exception>
    public JsonObject Recommend(JsonNode? @params)
    {
        string src = RequireSrc(@params);
        (string det, string rec) = OnnxModelCatalog.Recommended(src);
        return new JsonObject { ["det"] = det, ["rec"] = rec };
    }

    /// <summary>
    /// Returns whether a model is installed: its directory exists, is non-empty, and no
    /// <c>.partial</c> marker sits next to it. Trả về model đã cài hay chưa: thư mục tồn tại, không
    /// rỗng, và không có marker <c>.partial</c> cạnh nó.
    /// </summary>
    /// <param name="name">Catalog model name. Tên model trong catalog.</param>
    public bool IsInstalled(string name)
    {
        if (File.Exists(MarkerPath(name))) return false;
        string dir = ModelDir(name);
        if (!Directory.Exists(dir)) return false;
        try
        {
            return Directory.EnumerateFileSystemEntries(dir).Any();
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task RunDownloadAsync(string name, OnnxModelSpec spec)
    {
        string dir = ModelDir(name);
        try
        {
            // Leftovers of a failed attempt would make the model look cached: always start clean.
            // Leftover của lượt thất bại sẽ khiến model trông như đã cache: luôn bắt đầu sạch.
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            await _downloader
                .DownloadAsync(spec, dir, CancellationToken.None,
                    (received, total) => ReportProgress(name, spec, received, total))
                .ConfigureAwait(false);
            File.Delete(MarkerPath(name));
        }
        catch (Exception ex)
        {
            // Keep the marker so partial files never count as installed; retain the reason.
            // Giữ marker để file dở không bao giờ được tính là đã cài; lưu lý do.
            lock (_gate) _downloadErrors[name] = ex.Message;
            Console.Error.WriteLine($"ocr.models.download failed for '{name}': {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                _downloading.Remove(name);
                _progress.Remove(name);
            }
        }
    }

    private void ReportProgress(string name, OnnxModelSpec spec, long receivedBytes, long totalBytes)
    {
        long total = totalBytes > 0 ? totalBytes : (long)(spec.SizeMb * 1024f * 1024f);
        lock (_gate)
        {
            // Late callback after the download finished: the entry is already gone.
            // Callback đến muộn sau khi tải xong: mục trạng thái đã bị xoá.
            if (!_downloading.Contains(name)) return;
            double? speed = null;
            if (_progress.TryGetValue(name, out ProgressState? previous))
            {
                double elapsed = (Stopwatch.GetTimestamp() - previous.LastTick) / (double)Stopwatch.Frequency;
                speed = elapsed > 0 && receivedBytes > previous.ReceivedBytes
                    ? (receivedBytes - previous.ReceivedBytes) / elapsed
                    : previous.BytesPerSec;
            }
            _progress[name] = new ProgressState(receivedBytes, total, speed, Stopwatch.GetTimestamp());
        }
    }

    private static OnnxModelSpec Find(string name, string? kind = null)
    {
        OnnxModelSpec spec = OnnxModelCatalog.Spec(name)
            ?? throw new InvalidOperationException($"unknown model: {name}");
        if (kind is not null && spec.Kind != kind)
        {
            throw new InvalidOperationException($"model '{name}' is a {spec.Kind} model, expected a {kind} model");
        }
        return spec;
    }

    private static string RequireSrc(JsonNode? @params)
    {
        if (@params is JsonObject obj && obj["src"] is JsonValue value
            && value.GetValueKind() == JsonValueKind.String)
        {
            string src = value.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(src)) return src;
        }
        throw new InvalidOperationException("missing or invalid 'src' (non-empty language code string)");
    }

    private string ModelDir(string name) => Path.Combine(_modelsDir, name);

    private string MarkerPath(string name) => Path.Combine(_modelsDir, name + PartialSuffix);

    private sealed record ProgressState(long ReceivedBytes, long TotalBytes, double? BytesPerSec, long LastTick);
}
