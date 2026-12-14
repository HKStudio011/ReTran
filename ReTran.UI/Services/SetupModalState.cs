namespace ReTran_App.Services.Setup;

/// <summary>
/// Pure interaction and label rules for the setup modal.
/// Các quy tắc tương tác và nhãn thuần cho setup modal.
/// </summary>
public static class SetupModalState
{
    /// <summary>Returns whether the optional LLM answer may be submitted. Trả về đáp án LLM tuỳ chọn có thể được gửi hay không.</summary>
    /// <param name="busy">Whether another setup action is running. Một thao tác setup khác có đang chạy không.</param>
    /// <param name="loading">Whether the LLM catalog is loading. Catalog LLM có đang được nạp không.</param>
    /// <returns>True only when the modal is idle and the catalog load has settled. True chỉ khi modal rảnh và catalog đã nạp xong.</returns>
    public static bool CanContinueLlm(bool busy, bool loading) => !busy && !loading;

    /// <summary>Maps running wizard steps to their camelCase i18n keys. Map các bước wizard đang chạy sang key i18n camelCase.</summary>
    /// <param name="step">Wizard step to label. Bước wizard cần nhãn.</param>
    /// <returns>The step-specific key, or the checking fallback for non-running steps. Key riêng của bước, hoặc fallback checking cho bước không chạy.</returns>
    public static string StepLabelKey(SetupStep step) => step switch
    {
        SetupStep.VerifyingFiles => "setup.step.verifyingFiles",
        SetupStep.Syncing => "setup.step.syncing",
        SetupStep.VerifyingSidecar => "setup.step.verifyingSidecar",
        SetupStep.DownloadingLlmRuntime => "setup.step.downloadingLlmRuntime",
        SetupStep.DownloadingModels => "setup.step.downloadingModels",
        SetupStep.Applying => "setup.step.applying",
        _ => "setup.checking",
    };
}
