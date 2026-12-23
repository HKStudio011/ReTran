using System.Text.Json.Nodes;
using ReTran.Core.Capture;
using ReTran.Core.Serve.Results;
using Frame = ReTran.Core.Capture.Frame;

namespace RetranCore.Tests;

public class ResultFrameComposerTests
{
    [Fact]
    public void Composer_PreservesSpotTextScoreAndParagraphShape()
    {
        using Frame frame = FrameFromBgra(1000, 500);
        JsonObject original = Result(
            text: "HELLO WORLD",
            x: 100d,
            y: 50d,
            right: 400d,
            bottom: 250d,
            paragraph: true);
        original["elapsed_ms"] = 7;
        original["new_texts"] = new JsonArray("HELLO WORLD");
        original["diagnostics"] = new JsonObject { ["source"] = "fixture" };
        JsonObject originalSpot = Assert.Single(original["spots"]!.AsArray())!.AsObject();
        originalSpot["confidence"] = 0.87;

        ResultFrameComposer composer = new();
        JsonObject composed = composer.Compose(
            frame,
            original,
            new ResultCompositionOptions(AdaptiveStyle: false));

        Assert.NotSame(original, composed);
        Assert.Equal(7, composed["elapsed_ms"]!.GetValue<int>());
        Assert.Equal("HELLO WORLD", Assert.Single(composed["new_texts"]!.AsArray())!.GetValue<string>());
        Assert.Equal("fixture", composed["diagnostics"]!["source"]!.GetValue<string>());

        JsonObject spot = Assert.Single(composed["spots"]!.AsArray())!.AsObject();
        Assert.Equal("HELLO WORLD", spot["text"]!.GetValue<string>());
        Assert.Equal(0.87, spot["confidence"]!.GetValue<double>(), 10);
        Assert.True(spot["paragraph"]!.GetValue<bool>());
        Assert.Equal(0.9, spot["score"]!.GetValue<double>(), 10);
        JsonArray box = Assert.IsType<JsonArray>(spot["box"]);
        Assert.Equal(4, box.Count);
        Assert.Equal(0.1d, box[0]!.AsArray()[0]!.GetValue<double>() / 1000d, 10);
        Assert.Equal(0.1d, box[0]!.AsArray()[1]!.GetValue<double>() / 500d, 10);
        Assert.Equal(0.3d, (box[1]!.AsArray()[0]!.GetValue<double>() - box[0]!.AsArray()[0]!.GetValue<double>()) / 1000d, 10);
        Assert.Equal(0.4d, (box[2]!.AsArray()[1]!.GetValue<double>() - box[0]!.AsArray()[1]!.GetValue<double>()) / 500d, 10);
        Assert.DoesNotContain("backgroundColor", spot);
        Assert.DoesNotContain("textColor", spot);
    }

    [Fact]
    public void AdaptiveStyleTrue_EmitsValidatedSampledColors()
    {
        using Frame frame = FrameWithBox(100, 100, background: (255, 255, 255), box: (0, 0, 0));
        ResultFrameComposer composer = new();

        JsonObject composed = composer.Compose(
            frame,
            Result("X", 20d, 20d, 60d, 60d),
            new ResultCompositionOptions(AdaptiveStyle: true));

        JsonObject spot = Assert.Single(composed["spots"]!.AsArray())!.AsObject();
        Assert.Equal("#FFFFFF", spot["backgroundColor"]!.GetValue<string>());
        Assert.Equal("#000000", spot["textColor"]!.GetValue<string>());
    }

    [Fact]
    public void AdaptiveStyleFalse_EmitsNoColorFields_EvenWhenInputContainsThem()
    {
        using Frame frame = FrameFromBgra(100, 100);
        JsonObject original = Result("X", 10d, 10d, 30d, 30d);
        JsonObject originalSpot = Assert.Single(original["spots"]!.AsArray())!.AsObject();
        originalSpot["backgroundColor"] = "#123456";
        originalSpot["textColor"] = "#654321";
        ResultFrameComposer composer = new();

        JsonObject composed = composer.Compose(
            frame,
            original,
            new ResultCompositionOptions(AdaptiveStyle: false));

        JsonObject spot = Assert.Single(composed["spots"]!.AsArray())!.AsObject();
        Assert.DoesNotContain("backgroundColor", spot);
        Assert.DoesNotContain("textColor", spot);
    }

    [Fact]
    public void SourceReplacement_DoesNotReusePreviousTracks()
    {
        using Frame frame = FrameFromBgra(1000, 500);
        ResultFrameComposer previous = new();
        previous.Compose(frame, Result("SAME", 100d, 50d, 300d, 150d), new ResultCompositionOptions(false));

        ResultFrameComposer replacement = new();
        JsonObject composed = replacement.Compose(
            frame,
            Result("SAME", 600d, 50d, 800d, 150d),
            new ResultCompositionOptions(false));

        JsonObject spot = Assert.Single(composed["spots"]!.AsArray())!.AsObject();
        JsonArray box = Assert.IsType<JsonArray>(spot["box"]);
        Assert.Equal(0.6d, box[0]!.AsArray()[0]!.GetValue<double>() / 1000d, 10);
    }

    private static Frame FrameFromBgra(int width, int height) =>
        Frame.FromBgra(width, height, new byte[width * height * 4]);

    private static Frame FrameWithBox(
        int width, int height,
        (byte B, byte G, byte R) background,
        (byte B, byte G, byte R) box)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                (byte B, byte G, byte R) = x is >= 20 and < 60 && y is >= 20 and < 60 ? box : background;
                int offset = (y * width + x) * 4;
                pixels[offset] = B;
                pixels[offset + 1] = G;
                pixels[offset + 2] = R;
                pixels[offset + 3] = 255;
            }
        }

        return Frame.FromBgra(width, height, pixels);
    }

    private static JsonObject Result(
        string text, double x, double y, double right, double bottom, bool paragraph = false)
    {
        JsonArray box =
        [
            new JsonArray(x, y),
            new JsonArray(right, y),
            new JsonArray(right, bottom),
            new JsonArray(x, bottom),
        ];
        JsonObject spot = new()
        {
            ["box"] = box,
            ["text"] = text,
            ["score"] = 0.9,
        };
        if (paragraph) spot["paragraph"] = true;
        return new JsonObject
        {
            ["spots"] = new JsonArray(spot),
            ["elapsed_ms"] = 1,
            ["new_texts"] = new JsonArray(text),
        };
    }
}
