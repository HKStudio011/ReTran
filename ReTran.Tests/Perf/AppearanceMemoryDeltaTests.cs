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
}
