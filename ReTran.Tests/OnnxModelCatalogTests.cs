using ReTran.Core.Config;
using ReTran.Core.Ocr.Onnx;

namespace RetranCore.Tests;

/// <summary>
/// Tests for the static ONNX OCR model catalog and the engine-selection config flags.
/// Kiểm tra catalog model ONNX tĩnh và các flag cấu hình chọn engine OCR.
/// </summary>
public class OnnxModelCatalogTests
{
    [Fact]
    public void CoreConfig_DefaultEngine_IsSidecar()
    {
        var cfg = new CoreConfig();

        Assert.Equal("sidecar", cfg.OcrEngine);
        Assert.Null(cfg.OnnxModelsDir);
    }

    [Fact]
    public void CoreConfig_Parses_EngineFlags()
    {
        string p = Path.Combine(Path.GetTempPath(), "retran-test-onnx-cfg.json");
        File.WriteAllText(p, "{\"ocrEngine\": \"onnx\", \"onnxModelsDir\": \"D:/models\"}");
        try
        {
            var cfg = CoreConfig.LoadFrom(p);
            Assert.Equal("onnx", cfg.OcrEngine);
            Assert.Equal("D:/models", cfg.OnnxModelsDir);
        }
        finally
        {
            File.Delete(p);
        }
    }

    [Fact]
    public void Models_HasExactly16Entries()
    {
        // Brief lists 6 v6 + 9 legacy = 15 by name (the "16" count in the brief is off by one).
        // Brief liệt kê 6 v6 + 9 legacy = 15 theo tên (số "16" trong brief bị lệch một).
        Assert.Equal(15, OnnxModelCatalog.Models.Count);
    }

    [Fact]
    public void Models_ExcludesChineseChtV3()
    {
        Assert.Null(OnnxModelCatalog.Spec("chinese_cht_PP-OCRv3_mobile_rec"));
    }

    [Fact]
    public void Spec_V6SmallRec_ReturnsExpectedMetadata()
    {
        var spec = OnnxModelCatalog.Spec("PP-OCRv6_small_rec");

        Assert.NotNull(spec);
        Assert.Equal("rec", spec.Kind);
        Assert.Equal("Apache-2.0", spec.License);
        Assert.Equal("PaddlePaddle/PP-OCRv6_small_rec_onnx", spec.HfRepo);
        Assert.Contains("huggingface.co/PaddlePaddle/PP-OCRv6_small_rec_onnx", spec.SourceUrl);
    }

    [Fact]
    public void Spec_UnknownName_ReturnsNull()
    {
        Assert.Null(OnnxModelCatalog.Spec("nope_PP-OCRv9_rec"));
    }

    [Fact]
    public void Recommended_Auto_ReturnsV6SmallPair()
    {
        Assert.Equal(("PP-OCRv6_small_det", "PP-OCRv6_small_rec"), OnnxModelCatalog.Recommended("auto"));
    }

    [Fact]
    public void Recommended_Ru_ReturnsCyrillicRec()
    {
        Assert.Equal(("PP-OCRv6_small_det", "cyrillic_PP-OCRv5_mobile_rec"), OnnxModelCatalog.Recommended("ru"));
    }

    [Fact]
    public void Recommended_Ko_ReturnsKoreanRec()
    {
        Assert.Equal(("PP-OCRv6_small_det", "korean_PP-OCRv5_mobile_rec"), OnnxModelCatalog.Recommended("ko"));
    }

    [Fact]
    public void Recommended_V6Lang_ReturnsV6SmallPair()
    {
        Assert.Equal(("PP-OCRv6_small_det", "PP-OCRv6_small_rec"), OnnxModelCatalog.Recommended("ja"));
    }

    [Fact]
    public void Recommended_CaseAndWhitespace_IsNormalized()
    {
        Assert.Equal(("PP-OCRv6_small_det", "cyrillic_PP-OCRv5_mobile_rec"), OnnxModelCatalog.Recommended(" RU "));
    }

    [Fact]
    public void Recommended_UncoveredLang_FallsBackToV6SmallPair()
    {
        Assert.Equal(("PP-OCRv6_small_det", "PP-OCRv6_small_rec"), OnnxModelCatalog.Recommended("xx"));
    }
}
