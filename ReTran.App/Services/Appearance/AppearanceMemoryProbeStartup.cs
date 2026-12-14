namespace ReTran_App;

public static partial class MauiProgram
{
    static partial void StartAppearanceMemoryProbeIfCompiled(MauiApp app)
    {
        string? controlPath = Environment.GetEnvironmentVariable("RETRAN_APPEARANCE_MEMORY_CONTROL");
        if (!string.IsNullOrWhiteSpace(controlPath))
            _ = Services.Appearance.AppearanceMemoryProbe.RunAsync(controlPath, CancellationToken.None);
    }
}
