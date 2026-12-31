using ReTran.Core.Ocr.Onnx;

namespace RetranCore.Tests;

/// <summary>
/// Tests for the inference.yml parser: charset decoding (YAML quote/escape handling) and the
/// det/rec pre/post parameters mapped into <see cref="InferenceConfig"/>.
/// Kiểm tra parser inference.yml: giải mã charset (xử lý quote/escape YAML) và các tham số
/// pre/post det/rec map vào <see cref="InferenceConfig"/>.
/// </summary>
public class InferenceConfigTests
{
    // Fixture yml lives in the source tree (TestData is not copied to the output directory),
    // so walk up from the test bin folder like BrandAssetTests does; Load() requires the file
    // named inference.yml, hence the copy into a temp model dir.
    // Fixture yml nằm trong source tree (TestData không được copy ra output directory), nên đi
    // lên từ thư mục bin của test như BrandAssetTests; Load() đòi file tên inference.yml,
    // nên copy vào một thư mục model tạm.
    private static string PrepareModelDir(string fixtureName)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "ReTran.Tests", "TestData", "onnx", fixtureName);
            if (File.Exists(candidate))
            {
                string dir = Path.Combine(Path.GetTempPath(), $"retran-onnx-cfg-{Guid.NewGuid():N}");
                Directory.CreateDirectory(dir);
                File.Copy(candidate, Path.Combine(dir, "inference.yml"));
                return dir;
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not find 'ReTran.Tests/TestData/onnx/{fixtureName}' above '{AppContext.BaseDirectory}'.");
    }

    [Fact]
    public void Load_DetFixture_MapsDbPostProcessAndNormalizeImage()
    {
        string dir = PrepareModelDir("inference_det_synth.yml");
        try
        {
            InferenceConfig cfg = InferenceConfig.Load(dir);

            Assert.Equal(0.2f, cfg.DetThresh);
            Assert.Equal(0.45f, cfg.DetBoxThresh);
            Assert.Equal(1.4f, cfg.DetUnclipRatio);
            // Fixture det (like the real spike yml) carries DetResizeForTest: null → 736 fallback.
            // Fixture det (như yml spike thật) có DetResizeForTest: null → fallback 736.
            Assert.Equal(736f, cfg.DetMaxSide);
            // Fixture det has no RecResizeImg → RecImgHeight is the parser default 48 (per brief).
            // Fixture det không có RecResizeImg → RecImgHeight là default 48 của parser (theo brief).
            Assert.Equal(48, cfg.RecImgHeight);
            // det yml has no character_dict → empty charset.
            // yml det không có character_dict → charset rỗng.
            Assert.Empty(cfg.Charset);
            Assert.Equal(new[] { 0.485f, 0.456f, 0.406f }, cfg.Mean);
            Assert.Equal(new[] { 0.229f, 0.224f, 0.225f }, cfg.Std);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_RecFixture_DecodesQuotedCharsetAndDefaultsMeanStd()
    {
        string dir = PrepareModelDir("inference_rec_synth.yml");
        try
        {
            InferenceConfig cfg = InferenceConfig.Load(dir);

            // Every entry decodes exactly, in file order: plain '!', double-quoted '"',
            // '''' → single quote, plain backslash, quoted space, plain 0/A/z (numeric-looking
            // entry stays a string), CJK 中.
            // Mọi entry giải mã đúng, theo thứ tự trong file: '!' trần, '"' trong nháy kép,
            // '''' → nháy đơn, backslash trần, space trong nháy đơn, 0/A/z trần (entry trông
            // như số vẫn là string), CJK 中.
            string[] expected = ["!", "\"", "'", "\\", " ", "0", "A", "z", "中"];
            Assert.Equal(expected, cfg.Charset);
            // rec yml has no NormalizeImage → mean/std default to 0.5.
            // yml rec không có NormalizeImage → mean/std default 0.5.
            Assert.Equal(new[] { 0.5f, 0.5f, 0.5f }, cfg.Mean);
            Assert.Equal(new[] { 0.5f, 0.5f, 0.5f }, cfg.Std);
            // RecImgHeight comes from RecResizeImg.image_shape[1] = 48.
            // RecImgHeight lấy từ RecResizeImg.image_shape[1] = 48.
            Assert.Equal(48, cfg.RecImgHeight);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DetAndRecFixtures_YieldDifferentCharsets()
    {
        // Review focus 1: the charset must come from each model's own inference.yml.
        // Review focus 1: charset phải đến từ inference.yml của chính từng model.
        string detDir = PrepareModelDir("inference_det_synth.yml");
        string recDir = PrepareModelDir("inference_rec_synth.yml");
        try
        {
            InferenceConfig det = InferenceConfig.Load(detDir);
            InferenceConfig rec = InferenceConfig.Load(recDir);

            Assert.Empty(det.Charset);
            Assert.NotEmpty(rec.Charset);
            Assert.NotEqual(det.Charset.Count, rec.Charset.Count);
        }
        finally
        {
            Directory.Delete(detDir, recursive: true);
            Directory.Delete(recDir, recursive: true);
        }
    }

    [Fact]
    public void Load_DirWithoutYml_Throws()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"retran-onnx-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => InferenceConfig.Load(dir));
            Assert.Contains("inference.yml", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
