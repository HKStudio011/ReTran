using System.Text.Json;

namespace ReTran.Tests.Perf;

public sealed class AppearanceRetentionSmokeTests
{
    [Fact]
    public async Task RetentionSmoke_ABCReplaceRemoveAndObsLease_PassesAndWritesPhysicalState()
    {
        string root = Path.Combine(Path.GetTempPath(), $"retran-retention-smoke-{Guid.NewGuid():N}");
        try
        {
            int exitCode = await AppearanceVerificationHarness.RunRetentionSmokeAsync(root);
            using JsonDocument document = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Combine(root, "retention-smoke.json")));
            JsonElement evidence = document.RootElement;

            Assert.Equal(0, exitCode);
            Assert.True(evidence.GetProperty("allPassed").GetBoolean());
            Assert.True(evidence.GetProperty("lateBytesAfterReplaceRemoveMatched").GetBoolean());
            Assert.True(evidence.GetProperty("currentPreviousReadable").GetBoolean());
            Assert.True(evidence.GetProperty("evictedCopyPinnedByObs").GetBoolean());
            Assert.True(evidence.GetProperty("deletedAfterObsRelease").GetBoolean());
            Assert.Equal(3, evidence.GetProperty("physicalCopiesBeforeObsRelease").GetInt32());
            Assert.Equal(2, evidence.GetProperty("physicalCopiesAfterObsRelease").GetInt32());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
