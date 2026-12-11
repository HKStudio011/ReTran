using ReTran.Tests.Perf;

return args switch
{
    ["--serve", ..] => await AppearanceVerificationHarness.RunFixtureCoreAsync(),
    ["renderer", var mode, var blur, var evidenceRoot] =>
        await AppearanceVerificationHarness.RunRendererBenchmarkAsync(mode, int.Parse(blur), evidenceRoot),
    ["cross-surface", var evidenceRoot] =>
        await AppearanceVerificationHarness.RunCrossSurfaceFixturesAsync(evidenceRoot),
    _ => throw new ArgumentException(
        "Usage: appearancebench --serve | renderer <off-nowall|off-wall|transparent|frosted> <blur> <evidenceRoot> | cross-surface <evidenceRoot>"),
};
