using System.Text.Json;

namespace ReTran.Tests.Perf;

public sealed class AppearanceMemoryDeltaTests
{
    [Fact]
    public void ComputeBaselineAdjustedDelta_SubtractsMatchedLegacyWarmMemory()
    {
        long delta = AppearanceVerificationHarness.ComputeBaselineAdjustedDelta(
            baselineWarmBytes: 61_001_728,
            currentWarmBytes: 115_281_920);

        Assert.Equal(54_280_192, delta);
    }

    [Fact]
    public void ComputeBaselineAdjustedDelta_NeverReturnsNegativeGrowth()
    {
        long delta = AppearanceVerificationHarness.ComputeBaselineAdjustedDelta(
            baselineWarmBytes: 115_281_920,
            currentWarmBytes: 61_001_728);

        Assert.Equal(0, delta);
    }

    [Fact]
    public async Task RendererBenchmark_OffNoWallpaper_UsesMeasuredCountersAndRepeatedMemoryWindows()
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-renderer-memory-{Guid.NewGuid():N}");
        try
        {
            int exitCode = await AppearanceVerificationHarness.RunRendererBenchmarkAsync("off-nowall", 0, root);
            using JsonDocument document = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(root, "renderer-off-nowall-blur0.json")));
            JsonElement off = document.RootElement.GetProperty("offNoWallpaperDelta");
            JsonElement memory = document.RootElement.GetProperty("memory");

            Assert.Equal(0, exitCode);
            Assert.Equal(0, off.GetProperty("sessionCopiesCreated").GetInt64());
            Assert.Equal(0, off.GetProperty("wallpaperCacheRequests").GetInt64());
            Assert.True(off.GetProperty("assetAndCacheWorkPassed").GetBoolean());
            Assert.Equal(3, memory.GetProperty("matchedWindows").GetArrayLength());
            Assert.False(memory.GetProperty("actualAppCoreRetainedMemoryProven").GetBoolean());
            Assert.False(memory.GetProperty("noSteadyGrowthProven").GetBoolean());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
