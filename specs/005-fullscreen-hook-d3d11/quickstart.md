# Quickstart: Exclusive Fullscreen Hook — D3D11 Vertical Slice

## Prerequisites

- User approved this plan/execution method and separately approved Rust toolchain installation.
- Windows x64, .NET SDK 10, existing project Node/uv setup; Rust stable MSVC recorded with `rustc --version` and `cargo --version`.
- Live injection is limited to the repository fixture or a game/process explicitly approved by the user. Do not use online/anti-cheat games for acceptance.
- No command below downloads a native hook at runtime or modifies real user consent/settings. Tests use isolated DB/temp paths.

## 1. Rust protocol/backend tests

```powershell
cargo test --manifest-path "ReTran.OCR/hook/Cargo.toml" --locked
cargo build --manifest-path "ReTran.OCR/hook/Cargo.toml" --release --locked
pwsh "Tools/Hook/BuildHook.ps1"
```

Expected: all protocol/ring/control/backend unit tests pass, release DLL is produced, and `BuildHook.ps1` stages `ReTran.Core/native/retran_hook.dll` as an ignored build artifact.

## 2. Focused C# contract tests

```powershell
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
$tests = "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll"
dotnet $tests -class "HookProtocolTests" -class "HookFrameRingTests" -class "HookAllowlistTests" -class "HookSessionManagerTests" -class "HookConsentServiceTests" -class "PipelineHostTests" -class "PipelineControllerTests" -class "UiHomeContractTests" -class "UiSettingsContractTests" -noAutoReporters -noLogo -noColor
```

Expected: 0 failures. Unit tests use fake inspectors/injectors/backends and must make zero real injection attempts.

## 3. D3D11 fixture integration

Build the fixture/DLL, then run the explicit harness:

```powershell
pwsh "Tools/Hook/Test-D3D11Fixture.ps1" -Mode Windowed
```

Expected: fixture starts before injection; only its HWND is captured; the deterministic BGRA sequence reaches `HookCaptureSource`; unsupported format/readback-full cases produce their named result.

After the user explicitly approves the exclusive fixture on the test desktop:

```powershell
pwsh "Tools/Hook/Test-D3D11Fixture.ps1" -Mode Exclusive -RestartCycles 10
```

Expected: windowed ↔ exclusive and ten stop/restart cycles complete without fixture/Core crash, stacked hooks, new frames after Stop, or growing pending work. DLL remains dormant after Stop and is reclaimed only when fixture exits.

No screenshot or frame evidence is sent to an external provider. Reports and process/metric evidence stay under `%LOCALAPPDATA%\Temp\opencode\retran-hook\`.

## 4. Consent UI and revoke

Run focused `HookConsentServiceTests`, `PipelineControllerTests`, `UiHomeContractTests`, and `UiSettingsContractTests`, then the local UI smoke with fake injection:

1. Select Game → fixture window; Cancel produces no DB row and no `core.start`/injector call.
2. Allow creates one enabled path/hash entry; Start sends the Game contract.
3. Changing path/hash requires consent again.
4. Revoke stops only the matching active hook and denies the next Start; Screen/Window are unaffected.

## 5. Performance and package evidence

```powershell
pwsh "Tools/Perf/Hook/Measure-Hook.ps1" -Mode Exclusive -Seconds 60
pwsh "Tools/Release/Test-ReleasePackage.ps1" -OutputDir "publish" -CorePublishDir "publish-core"
```

Record capture/game/Core/App/sidecar CPU, detour/readback p50/p95, drops, game FPS delta, RAM/VRAM and mapping sizes in `Docs/performance.md`. Do not claim game + streaming or total RAM acceptance without measuring them.

The release gate must include `native/retran_hook.dll`, validate its x64 machine type, and fail a negative fixture where it is missing.

## 6. Full verification

Use isolated TEMP/TMP:

```powershell
$testTemp = Join-Path $env:LOCALAPPDATA "Temp\opencode\retran-hook-tests"
New-Item -ItemType Directory -Force $testTemp | Out-Null
$env:TEMP = $testTemp
$env:TMP = $testTemp

dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet $tests -noAutoReporters -noLogo -noColor -longRunning 30
npm run build --prefix "ReTran.UI/vite-project"
dotnet build "ReTran Project.slnx" -c Release
cargo test --manifest-path "ReTran.OCR/hook/Cargo.toml" --locked
```

Expected: 0 test failures and 0 build errors. Record OCR environment skips explicitly; skipped live/game/OCR cases are not passes. Finish with focused security review, whole-branch review, and `/speckit.converge` against this directory before requesting PR approval.
