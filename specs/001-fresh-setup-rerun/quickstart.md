# Quickstart: Validate fresh setup rerun

## Prerequisites

- Worktree `fresh-setup-rerun` based on `origin/master`.
- .NET SDK 10.0.x and existing repository packages.
- No change to `settings.json`, `model-deletion.json`, OCR models, GGUF, runtime, or uv artifacts outside the test fixtures.

## RED

1. Add the factory and fresh-rerun regressions from `tasks.md` without production changes.
2. Run:

```powershell
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" -class "SetupStateTests" -class "SetupCoordinatorTests" -noAutoReporters -noLogo -noColor
```

Expected: failure because `CreateFreshForRerun` is absent and/or force currently preserves answers and reaches `Done` before every question is answered.

## GREEN

Implement the factory and force semantics, then run the same command. Expected: all `SetupStateTests` and `SetupCoordinatorTests` pass.

Validate specifically:

- Full reset including legacy fields; only `BoundPath` and `Version` survive.
- Every question is visited before pipeline, despite preselection.
- Unconfirmed deletion leaves previous answers and journal intact.
- Crash after fresh reset does not restore pre-reset answers.
- Valid same-version artifacts are reused and missing/partial artifacts are repaired after fresh answers; a valid llama.cpp runtime may still update when `current != latest`.

## Full verification

Use an isolated TEMP/TMP directory:

```powershell
$testTemp = Join-Path $env:LOCALAPPDATA "Temp\opencode\retran-setup-tests"
New-Item -ItemType Directory -Force $testTemp | Out-Null
$env:TEMP = $testTemp
$env:TMP = $testTemp
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" -noAutoReporters -noLogo -noColor -longRunning 30
dotnet build "ReTran Project.slnx" -c Release
```

Expected: all tests run with 0 failures and Release build has 0 errors. Record OCR environment skips explicitly instead of counting them as passes.

## Convergence

Run `/speckit.converge` after implementation and compare the current code to `spec.md`, `plan.md`, and `tasks.md`. It must report no remaining requirement gaps before opening the PR. `/speckit.analyze` is the earlier artifact-consistency analysis, not post-implementation convergence.
