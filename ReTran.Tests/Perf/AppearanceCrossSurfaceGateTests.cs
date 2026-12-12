using System.Text.Json;

namespace ReTran.Tests.Perf;

public sealed class AppearanceCrossSurfaceGateTests
{
    [Fact]
    public async Task CrossSurfaceGate_RequiresFullMaskPixelGoldenAndStyleSpecificOracles()
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-cross-surface-gate-{Guid.NewGuid():N}");
        try
        {
            int exitCode = await AppearanceVerificationHarness.RunCrossSurfaceFixturesAsync(root);
            using JsonDocument document = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(root, "cross-surface.json")));

            Assert.Equal(0, exitCode);
            Assert.True(document.RootElement.GetProperty("allPassed").GetBoolean());
            foreach (JsonElement result in document.RootElement.GetProperty("results").EnumerateArray())
            {
                Assert.True(result.GetProperty("fullOutsidePillAlphaPassed").GetBoolean(),
                    result.GetProperty("mode").GetString());
                Assert.True(result.GetProperty("coreNativePixelParityPassed").GetBoolean(),
                    result.GetProperty("mode").GetString());
                Assert.True(result.GetProperty("legacyGeometryTextTickPassed").GetBoolean(),
                    result.GetProperty("mode").GetString());
                Assert.True(result.GetProperty("styleSpecificOutputPassed").GetBoolean(),
                    result.GetProperty("mode").GetString());
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
