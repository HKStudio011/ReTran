using ReTran.Tests.Perf;

return args switch
{
    ["--serve", ..] => await AppearanceVerificationHarness.RunFixtureCoreAsync(),
    ["renderer", var mode, var blur, var evidenceRoot] =>
        await AppearanceVerificationHarness.RunRendererBenchmarkAsync(mode, int.Parse(blur), evidenceRoot),
    ["cross-surface", var evidenceRoot] =>
        await AppearanceVerificationHarness.RunCrossSurfaceFixturesAsync(evidenceRoot),
    ["native-window", var mode, var blur, var evidenceRoot] =>
        await AppearanceVerificationHarness.RunNativeWindowBenchmarkAsync(mode, int.Parse(blur), evidenceRoot),
    ["retention-smoke", var evidenceRoot] =>
        await AppearanceVerificationHarness.RunRetentionSmokeAsync(evidenceRoot),
    _ => throw new ArgumentException(
        "Usage: appearancebench --serve | renderer <off-nowall|off-wall|transparent|frosted> <blur> <evidenceRoot> | cross-surface <evidenceRoot> | native-window <off-nowall|off-wall|transparent|frosted> <blur> <evidenceRoot> | retention-smoke <evidenceRoot>"),
};
