using System.Text.Json.Nodes;
using ReTran_App.Services.Setup;

/// <summary>
/// Tests the pure UI state and download-failure rules used by the Setup modal.
/// Kiểm thử các quy tắc thuần về trạng thái UI và lỗi tải mà Setup modal sử dụng.
/// </summary>
public class SetupModalStateTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("catalog")]
    public void FindFailedDownload_OnlyReturnsNeededFailedIdleModel(string? arrayKey)
    {
        JsonArray entries =
        [
            new JsonObject
            {
                ["name"] = "unrelated",
                ["downloading"] = false,
                ["downloadError"] = "ignore this model",
            },
            new JsonObject
            {
                ["name"] = "needed-busy",
                ["downloading"] = true,
                ["downloadError"] = "still retrying",
            },
            new JsonObject
            {
                ["name"] = "needed-done",
                ["installed"] = true,
                ["downloading"] = false,
            },
            new JsonObject
            {
                ["name"] = "needed-failed",
                ["installed"] = false,
                ["downloading"] = false,
                ["downloadError"] = "disk full",
            },
        ];
        JsonNode list = arrayKey is null ? entries : new JsonObject { [arrayKey] = entries };

        Assert.Null(SetupModelSelection.FindFailedDownload(
            list, arrayKey, ["needed-busy", "needed-done"]));

        (string Name, string Error)? failed = SetupModelSelection.FindFailedDownload(
            list, arrayKey, ["needed-busy", "needed-done", "needed-failed"]);

        Assert.NotNull(failed);
        Assert.Equal("needed-failed", failed.Value.Name);
        Assert.Equal("disk full", failed.Value.Error);
    }

    [Fact]
    public void LlmCatalog_LoadedEmpty_CanContinueWithoutAutoAnswer()
    {
        Assert.True(SetupModalState.CanContinueLlm(busy: false, loading: false));
        Assert.False(SetupModalState.CanContinueLlm(busy: false, loading: true));
        Assert.False(SetupModalState.CanContinueLlm(busy: true, loading: false));
    }

    [Theory]
    [InlineData(SetupStep.VerifyingFiles, "setup.step.verifyingFiles")]
    [InlineData(SetupStep.Syncing, "setup.step.syncing")]
    [InlineData(SetupStep.VerifyingSidecar, "setup.step.verifyingSidecar")]
    [InlineData(SetupStep.DownloadingLlmRuntime, "setup.step.downloadingLlmRuntime")]
    [InlineData(SetupStep.DownloadingModels, "setup.step.downloadingModels")]
    [InlineData(SetupStep.Applying, "setup.step.applying")]
    public void StepLabelKey_PreservesEveryRunningWizardStep(SetupStep step, string expected)
    {
        Assert.Equal(expected, SetupModalState.StepLabelKey(step));
    }

    [Fact]
    public void StepLabelKey_NonRunningStepsUseCheckingFallback()
    {
        Assert.Equal("setup.checking", SetupModalState.StepLabelKey(SetupStep.Checking));
        Assert.Equal("setup.checking", SetupModalState.StepLabelKey(SetupStep.ChoosingOcrModels));
        Assert.Equal("setup.checking", SetupModalState.StepLabelKey(SetupStep.Done));
        Assert.Equal("setup.checking", SetupModalState.StepLabelKey(SetupStep.Failed));
    }
}
