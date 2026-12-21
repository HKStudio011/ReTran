# Exclusive Fullscreen Hook D3D11 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement `tasks.md` task-by-task. SpecKit is the sole spec/plan/task source; do not create a competing Superpowers plan.

**Goal:** Deliver an authorized D3D11 Game capture source that attaches to an already-running x64 process, transports bounded BGRA frames into the existing pipeline, and survives stop/restart without remote DLL unload.

**Architecture:** App owns consent and the SQLite allowlist, then obtains a single-use Core permit after an enabled path/hash match. Core re-inspects identity, validates/binds that permit before OCR mutation, revalidates permit + identity immediately before injection, owns process/shared-memory lifecycle, and exposes `HookCaptureSource : ICaptureSource`. One Rust cdylib keeps common control/ring code separate from its D3D11 detour/readback backend; Present schedules GPU copies and polls earlier completions instead of waiting for the frame just submitted.

**Tech Stack:** C#/.NET 10, MAUI Blazor Hybrid/Razor, EF Core/SQLite, Rust stable MSVC cdylib, official `windows` crate, xUnit v3, Cargo tests, Win32/DXGI/D3D11.

**Spec:** [spec.md](spec.md)
**Approved design:** `Docs/superpowers/specs/2026-12-15-exclusive-fullscreen-hook-design.md`
**Branch:** `fullscreen-hook-d3d11` | **Date:** 2026-12-15

## Global Constraints

- Implementation starts only after the user approves this plan and chooses an execution method. Rust toolchain installation requires a separate explicit approval; never install it as a setup side effect.
- Do not create a worktree. Do not commit directly to `master`, push, or merge without user approval; integration is through a reviewed PR.
- TDD is mandatory: write focused failing tests, record RED, implement the minimum production change, record focused GREEN, then commit only the task's files.
- Windows x64 + tested BGRA8/SDR only. D3D12, HDR, x86, and translated rendering inside exclusive fullscreen are follow-up features.
- No remote `FreeLibrary`; Stop disables capture and leaves the DLL dormant until game exit. Reattach uses a new session generation without stacked hooks.
- No automatic elevation, protected-process injection, anti-cheat bypass, arbitrary DLL path, automatic game launch, or live injection without per-target user consent.
- Only the official `windows` Rust crate may be added; commit `Cargo.lock`. Reuse existing C#/EF/JSON/Win32 patterns and built-in SHA-256/random APIs.
- Pixel payloads never cross App ↔ Core stdio. Frame memory is bounded to three slots with latest-frame-wins and checked arithmetic.
- Public C# documentation remains bilingual English then Vietnamese; public Rust items use rustdoc including unsafe requirements.
- Keep unrelated untracked documents untouched. Never stage Cargo `target`, .NET `bin/obj`, test evidence, native DLL build output, or user settings/databases.
- SpecKit artifacts in this directory are the only tracking source. Do not duplicate this plan under `Docs/superpowers/plans/`.

## Review Focus

- **Already-running/multiple swapchains:** only the consented HWND may be captured even when its swapchain predates injection. Owner: T012–T016; test `ExistingSwapchain_ConsentedHwnd_IsCaptured` and `OtherSwapchain_IsNeverPublished`.
- **Consent race/PID reuse:** denial, revoke, exe update, dead PID, missing/expired/used permit, or identity mismatch must produce zero new injector calls and no orphaned session. Owner: T006–T011 and T020–T024; tests named in `HookAllowlistTests`, `HookSessionManagerTests`, `PipelineHostTests`, `PipelineControllerTests`.
- **Detour/FFI safety:** every Present/Present1 path preserves original args/return, contains Rust panic, and never waits for the current readback. Owner: T013–T016; tests `PresentFailure_StillCallsOriginal`, `Panic_DisablesBackendWithoutUnwind`, `BusyReadback_DropsCaptureTick`.
- **Cross-process ABI/race:** aligned atomics, acquire/release publication, resize, malformed dimensions, overflow, and a full ring must not expose torn pixels or unbounded allocation. Owner: T002–T005 and T025–T027; tests in `protocol.rs`, `ring.rs`, `HookProtocolTests`, `HookFrameRingTests`.
- **Crash/reattach lifecycle:** Core loss or game exit during pending GPU work must disable the writer; ten Stop → Start cycles must not stack detours or grow pending work. Owner: T025–T027; fixture acceptance in `Tools/Hook/Test-D3D11Fixture.ps1`.
- **Packaging drift:** normal .NET tests need no native artifact, but CI/release must fail rather than silently omit or substitute the x64 DLL. Owner: T028; release-gate negative test in `Tools/Release/Test-ReleasePackage.ps1`.

## Technical Context

**Language/Version:** C#/.NET 10; Rust stable `x86_64-pc-windows-msvc`, recorded at implementation time after toolchain approval
**Primary Dependencies:** Existing ReTran.App/Core/UI, EF Core, `MemoryMappedFile`/Win32 interop; new Rust `windows` crate only
**Storage:** Existing App-owned `%LOCALAPPDATA%\ReTran\retran.db`; per-process named control/frame mappings and events; no Core DB
**Testing:** Cargo unit tests, xUnit v3 focused/full suites, local D3D11 fixture integration, release-package gate, measured offline acceptance
**Target Platform:** Windows x64, D3D11 BGRA8/SDR, .NET `net10.0-windows*`
**Project Type:** Polyglot Windows desktop capture feature
**Performance Goals:** Default capture 10 fps; capture contribution <2% CPU; total App + Core + sidecar <8% CPU while gaming + streaming; no Present wait on current readback
**Constraints:** Three frame slots; 24 MiB payload at 1080p and 95 MiB at 4K; existing total RAM <500 MB remains an open sidecar issue
**Scale/Scope:** One consent/allowlist flow, one Core source, one Rust D3D11 backend and fixture, CI/release packaging. D3D12 uses a later plan

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

`.specify/memory/constitution.md` is an unfilled template, so there are no additional project-specific constitution gates. `AGENTS.md` remains mandatory: explicit implementation/toolchain approval, TDD, consent/allowlist, performance evidence, no worktree, no unapproved push, and no unverified completion claims.

**Post-design result:** No violation. The Rust crate is required by the approved design; no second IPC peer, database, UI framework, detour framework, or generic capture plugin system is introduced.

## Project Structure

### Documentation (this feature)

```text
specs/005-fullscreen-hook-d3d11/
├── spec.md
├── plan.md
├── research.md
├── data-model.md
├── contracts/
│   ├── README.md
│   ├── hook-ipc.md
│   └── hook-abi.md
├── quickstart.md
├── checklists/requirements.md
└── tasks.md
```

### Source Code (repository root)

```text
ReTran.OCR/hook/                       # New Rust cdylib + test fixture
├── Cargo.toml / Cargo.lock / rust-toolchain.toml
└── src/
    ├── lib.rs                        # Module boundaries, no render logic
    ├── protocol.rs                   # Shared constants, validation, status values
    ├── ring.rs                       # SPSC producer and slot atomics
    ├── control.rs                    # Session control, heartbeat, named objects
    ├── dll.rs                        # Minimal DllMain + dormant/restart worker
    ├── d3d11.rs                      # Vtable detours and nonblocking readback ring
    └── bin/
        ├── d3d11_fixture.rs          # Known pixel/sequence renderer
        └── abi_vector.rs             # Deterministic cross-language ABI vector

ReTran.Core/Capture/Hook/
├── HookProtocol.cs                   # ABI constants and checked layout arithmetic
├── HookFrameRing.cs                  # Validated latest-ready consumer
├── HookProcessIdentity.cs            # PID/HWND/path/hash value and error types
├── HookProcessInspector.cs           # Win32 identity/architecture/process handle
├── HookConsentPermit.cs              # Single-use, bind-expiry, revoke state
├── HookSessionManager.cs             # Inspect + authorize + prepared source factory
├── HookSharedMemory.cs               # ACL, control/frame mappings, generation, events
├── ProcessInjector.cs                # Full-path LoadLibraryW remote thread only
└── HookCaptureSource.cs              # ICaptureSource, resize handshake, heartbeat, Stop

ReTran.Core/
├── Capture/ICaptureSource.cs          # HookTarget + optional late-failure event surface
├── Cli/OcrLoop.cs                    # Preserve typed capture fatal reasons
├── Serve/PipelineHost.cs             # Hook parse/prepare/dispose/context; no hook CLI bypass
├── Serve/ContextKey.cs               # Process-name context for HookTarget
└── Program.cs                        # Register hook.inspect/authorize/revoke; no nested consent callback

ReTran.App/
├── Data/HookAllowlistEntry.cs        # App-owned durable consent
├── Data/RetranDbContext.cs           # DbSet + unique normalized path key
├── Migrations/                       # EF-generated AddHookAllowlist migration
├── Services/HookAllowlist.cs         # Grant/check/list/revoke, no Core/UI dependency
├── Services/HookConsentService.cs    # UI consent orchestration and active revoke
└── Core/PipelineController.cs        # Inspect, permit authorize/revoke, core.start hook JSON

ReTran.UI/
├── Contracts/PipelineDtos.cs         # Optional UseHook/ProcessId on SourceSelection
├── Contracts/IHookConsentService.cs  # UI-facing DTO/service
├── Components/Pages/Home.razor       # Game source + consent entry point
├── Components/Shared/HookConsentDialog.razor
├── Components/Shared/SettingsPanel.razor # Capture-section allowlist/revoke
└── Services/I18nStrings.cs           # Existing VI/EN string catalog pattern

ReTran.Tests/
├── Hook/Fixtures/abi-v1-2x2.bin      # Intentional cross-language golden vector
├── Hook/HookProtocolTests.cs
├── Hook/HookFrameRingTests.cs
├── Hook/HookAllowlistTests.cs
├── Hook/HookSessionManagerTests.cs
├── Hook/HookCaptureSourceTests.cs
├── Hook/HookConsentServiceTests.cs
├── Hook/D3D11FixtureTests.cs         # Explicit live-fixture category, never implicit injection
├── PipelineHostTests.cs / PipelineControllerTests.cs / ContextKeyTests.cs
└── Architecture/UiHomeContractTests.cs / UiSettingsContractTests.cs

Tools/
├── Hook/BuildHook.ps1                # Cargo release build → Core native staging
├── Hook/Test-D3D11Fixture.ps1        # Explicit local-only integration orchestration
├── Perf/Hook/Measure-Hook.ps1        # CPU/latency/drop/FPS/RAM evidence
└── Release/Test-ReleasePackage.ps1   # Merge/require native/retran_hook.dll

.github/workflows/ci.yml              # Cargo test/build before .NET tests
.github/workflows/release.yml         # Build/package/sign native DLL
ReTran.Core/ReTran.Core.csproj         # Copy staged native DLL on publish
```

**Structure Decision:** Reuse the existing App/Core/UI boundaries and one Rust crate. Protocol, process authorization, native capture, and UI consent are separate because each has an independent test seam; no additional production project, IPC peer, detour library, or shared database service is added.

## Task Execution Contract

`tasks.md` is the actionable task list. For every implementation task:

1. Add the named tests and run the focused command to capture the expected RED.
2. Implement only the interfaces/files consumed or produced by that task.
3. Run the same tests to GREEN; for live fixture tasks, require explicit user/target approval and record the environment.
4. Update public docs and contracts if behavior changed, run `git diff --cached --check`, and commit only named files.
5. Do not start dependent work when RED was caused by a broken fixture or when a test remains unrun/skipped silently.

## T031 Sandbox Harness Extension (proposed 2026-12-19)

**Intent:** Make T031 runnable in Windows Sandbox without weakening the acceptance claim. The current harness proves windowed capture and basic exclusive setup, but it does not implement `-RestartCycles`, does not select a swap effect, and does not create the exclusive swapchain windowed-before-transition as T019/T031 require.

**Goals:**
- Keep `Tools/Hook/Test-D3D11Fixture.ps1` as the single explicit live-fixture harness; add no parallel acceptance system.
- Add `-RestartCycles` (default and minimum 10 for Exclusive) and an explicit `-SwapEffect` value recorded in every summary. Never fall back silently between swap effects.
- Make Exclusive selected-fixture startup use the existing `--set-fullscreen` diagnostic path: windowed swapchain + `ALLOW_MODE_SWITCH`, then `SetFullscreenState(TRUE)`, then `GetFullscreenState` readback.
- Report the fixture's actual creation/transition state and effective swap effect; keep the decoy windowed and prove selected-HWND isolation.
- Add live T031 evidence for Stop→Start generations, no post-Stop frames, no stacked hooks, bounded fixture resources, resize/Alt-Tab stimuli, and game exit where the environment can exercise them.
- Run in Windows Sandbox with mapped host .NET/PowerShell/runtime artifacts and copy evidence to the host before disposal.

**Non-goals:** No production hook behavior change, no D3D12/HDR/x86, no automatic swap-effect fallback, no silent skip, no game/anti-cheat injection, and no T032 game+streaming claim.

**Constraints and observed environment:** Windows Sandbox GPU reports a 1536×832 desktop. Direct exclusive `FLIP_DISCARD` can report `GetFullscreenState=false` when a decoy exists; after windowed transition, `FLIP_DISCARD` Present returned `0x887A0001`, while `DISCARD` and `SEQUENTIAL` reached real fullscreen with exact BGRA/sequence self-checks. The clean Sandbox image also lacks `VCRUNTIME140.dll`, so the runner must stage it beside the fixture. These are environment limits to record, not reasons to relax assertions.

**Approaches considered:**
1. Extend the existing harness and fixture reporting (chosen): smallest change that keeps SpecKit as the sole source and produces reusable evidence.
2. Keep a temporary probe-only result: fastest, but cannot prove the required lifecycle and would leave T031 open.
3. Wait for a physical compatible desktop: avoids sandbox swap-effect limits but does not use the approved sandbox and leaves the work blocked.

**Design decisions left to the builder:** exact Win32 stimulus for Alt-Tab and the bounded resource threshold, provided the summary records measured values and any scenario that cannot be exercised remains explicitly unrun rather than passing. Core-loss and readback-stall coverage must reuse the existing typed failure surfaces; if a faithful live stimulus is not available in Sandbox, record the limitation and keep the corresponding T031 requirement open.

### T031 implementation plan

#### Task 1: Report the fixture's real exclusive transition

**Files:**
- Modify: `ReTran.OCR/hook/src/bin/d3d11_fixture.rs` (existing uncommitted `--set-fullscreen` diagnostic)

**Interfaces:**
- Produces: `fn initially_windowed(config: &Config) -> bool`; ready/report JSON `windowed_at_creation` reflects the actual swapchain descriptor, not only the requested mode.

- [ ] Add failing Rust test `initially_windowed_reflects_set_fullscreen_transition`: windowed=true; exclusive direct=false; exclusive with `--set-fullscreen`=true.
- [ ] Run `cargo test --manifest-path "ReTran.OCR/hook/Cargo.toml" --locked initially_windowed_reflects_set_fullscreen_transition` and confirm RED because the helper does not exist.
- [ ] Implement `initially_windowed` and use it in `FIXTURE_READY` and report JSON. Keep direct-exclusive behavior unchanged.
- [ ] Run the focused test, then `cargo test --manifest-path "ReTran.OCR/hook/Cargo.toml" --locked`.
- [ ] Commit the diagnostic and reporting fix separately, with no exclusive acceptance claim.

#### Task 2: Add explicit harness controls and exclusive transition arguments

**Files:**
- Modify: `Tools/Hook/Test-D3D11Fixture.ps1`
- Test: same script, argument-validation runs before artifact/injection work

**Interfaces:**
- Consumes: Task 1's honest `windowed_at_creation`.
- Produces: `-RestartCycles [int]` default 10; `-SwapEffect { flip-discard | discard | sequential }` default `flip-discard`; selected exclusive fixture arguments include `--set-fullscreen --swap-effect <value>`.

- [ ] Add failing validation checks: `-Mode Exclusive -RestartCycles 9` must name `RestartCycles` and require at least 10; `-Mode Windowed -SwapEffect discard` must reject a non-flip effect. Run both with `pwsh -File ...` and confirm current failure is an unknown-parameter/binding error rather than the intended validation.
- [ ] Add the parameters and top-level validation before evidence/artifact/injection work.
- [ ] Pass `--set-fullscreen` and the selected swap effect only to the exclusive selected fixture; keep decoy and unsupported-format fixtures windowed with their current defaults.
- [ ] Parse/record `swap_effect` from `FIXTURE_READY`; update the pre-existing-swapchain assertion to require actual windowed creation plus mode switch for the exclusive transition, and require effective swap effect equality.
- [ ] Add `requested_restart_cycles`, `requested_swap_effect`, and environment/fixture hash to the summary. No fallback or retry with another effect.
- [ ] Re-run both validation commands and confirm the intended messages. Run `-Mode Windowed` only if a live windowed rerun is approved; otherwise record it unrun.
- [ ] Commit harness controls separately.

#### Task 3: Add ten Stop→Start lifecycle cycles

**Files:**
- Modify: `Tools/Hook/Test-D3D11Fixture.ps1`

**Interfaces:**
- Consumes: Task 2 parameters and `HookSharedMemory` control layout (generation at offset 32, requested state at 20, backend state at 64, terminal status at 68, frame generation at 80, latest sequence at 112).
- Produces: assertion `lifecycle.stop_start_cycles` and per-cycle evidence: generation, nonce change, frame generation, latest sequence, backend/terminal state, fixture PID/HWND, module presence, handle count and working set.

- [ ] Refactor the existing authorized start/stop path into reusable private helpers without changing production code: create manager/host/permits per cycle, wait for at least three exact fake-OCR frames, stop, and return a cycle evidence object.
- [ ] Run ten cycles against the same exclusive selected fixture. Assert PID/HWND remain unchanged, generation strictly increases, nonce changes, each cycle reaches active backend state with terminal status 0, stop reaches dormant/error/terminal state, and `retran_hook.dll` remains loaded as the only hook module while the control mapping remains valid for the same PID.
- [ ] After each stop, record the fake-OCR frame count, wait one second, and assert no new frame/notification is delivered.
- [ ] Sample fixture handles/working set before and after cycles; record every sample. Fail on monotonic growth beyond a fixed tolerance (initially 32 handles or 16 MiB); do not raise the tolerance silently after a failure.
- [ ] Add `lifecycle.no_post_stop_frames` and `lifecycle.bounded_resources` assertion names/results. Run the harness in Sandbox with `-SwapEffect discard`; keep `flip-discard` results as recorded environment evidence, not silent fallback.
- [ ] Commit lifecycle harness changes separately.

#### Task 4: Add live resize/Alt-Tab/game-exit stimuli where faithfully possible

**Files:**
- Modify: `Tools/Hook/Test-D3D11Fixture.ps1`
- Test: Sandbox run evidence

**Interfaces:**
- Consumes: Task 3 session helpers and existing Win32 P/Invoke patterns in the harness.
- Produces: assertions `stimulus.resize`, `stimulus.alt_tab`, `lifecycle.game_exit`, plus explicit `unrun` reasons for Core-loss/readback-stall if no faithful live stimulus exists.

- [ ] Add a controlled resize path using the fixture's existing `--resize-at` controls or `SetWindowPos` on the selected HWND, resizing from the current desktop mode to 1280×720. Assert the fixture does not crash and frames are either exact at the new size or replaced by an existing typed recovery/failure; never accept a generic timeout as success.
- [ ] Add Alt-Tab stimulus by foregrounding the decoy HWND with `SetForegroundWindow`. Assert the selected fixture remains alive, capture continues or recovers through the existing typed path, and no second hook session appears.
- [ ] Add game-exit stimulus by closing the selected fixture while its session is active and asserting the existing process-exit/heartbeat path reports a typed reason and does not re-inject.
- [ ] If Core-loss or readback-stall cannot be stimulated faithfully without changing production behavior or writing control status by hand, record both as unrun with the exact reason. Do not mark T031 complete while any required item is unrun.
- [ ] Commit stimulus changes separately.

#### Task 5: Sandbox execution, evidence copy and convergence

**Files:**
- Modify only if needed: `Tools/Hook/Test-D3D11Fixture.ps1`, `specs/005-fullscreen-hook-d3d11/tasks.md`, `Docs/performance.md`
- Temporary host-only runner: `%LOCALAPPDATA%\Temp\opencode\retran-sandbox\` (not committed)

- [ ] Build Rust release fixture/DLL, stage `ReTran.Core/native/retran_hook.dll`, and build `ReTran.Core` Debug output.
- [ ] Run the mapped-folder Sandbox runner with `-Mode Exclusive -RestartCycles 10 -SwapEffect discard`; capture console, summary, assertions, processes, frames, notifications and core stderr on the host before disposal.
- [ ] If `discard` exposes a production failure, stop and diagnose it; do not switch to `sequential` or edit production hook behavior merely to obtain a pass.
- [ ] Record exact Sandbox GPU/display/swap-effect limits and any unrun scenario in the task evidence. Update `tasks.md`/`Docs/performance.md` only from measured results.
- [ ] Run focused Rust tests and the relevant C# hook test classes. Full-suite/Release verification remains subject to the existing project gates.
- [ ] Review the diff, then mark T031 complete only if every required assertion passed; otherwise keep it open with precise remaining gaps.

**Task 5 execution result (2026-12-20):** The authoritative Windows Sandbox run completed with `INCOMPLETE`, exit 1 by design: 17 assertions, 15 pass, 0 fail, 2 unrun (`lifecycle.core_loss`, `lifecycle.readback_stall`), and `t031_complete=false`. The run used `-Mode Exclusive -RestartCycles 10 -SwapEffect discard` on Windows 10.0.26100 x64 with a 1520×823×32 desktop at 32 Hz; the selected pre-existing swapchain transitioned from windowed creation to real `DISCARD` fullscreen. Evidence: `C:\Users\trucn\AppData\Local\Temp\opencode\retran-sandbox-evidence\harness-evidence` (summary SHA-256 `8ecfee79dc969ca382ce198627d86ea52c1fb2770387314d9faa642fc1498a1f`; fixture SHA-256 `c419175c45acdd1569ad1fa05a5c1a30c7b28e67995308c700d0280691719ce2`, matching the current rebuilt fixture). The host-only Sandbox runner/evidence remains outside the repository.

T031 remains open. `lifecycle.core_loss` is unrun because the harness hosts Core in-process (`core_process_started=false`) and no existing surface stops only the Core peer/heartbeat while keeping the harness and hook alive. `lifecycle.readback_stall` is unrun because `--device-error-at` simulates device-removal HRESULTs, not a real blocked/delayed GPU readback or `Map`. The smallest next decision is either to approve a production/test-seam change that provides faithful Core-loss and readback-stall stimuli, or to record an explicit spec/plan tradeoff accepting these two requirements as unverified; do not substitute manual control writes, device-error simulation, or a different swap effect.

Focused verification after the run: locked Rust tests passed 61/61; Core Debug build passed with 0 warnings/0 errors; the seven relevant C# hook classes passed 102 tests with 2 explicit live-fixture tests not run under `-parallelMode none`. The first parallel focused invocation exposed two timing-sensitive `HookCaptureSourceTests` assertions; the isolated class and final serial invocation passed, so the failures were not counted as passes and no production/hook source was changed for this task.

### Final-review fix wave result (2026-12-20)

The approved race + T031 stimulus wave is complete. C# now revalidates the stable control handshake immediately before frame-map publication and disposes an unpublished replacement; Rust classifies a smaller published map as `FrameMapCapacity` and re-enters `ResizeRequired` instead of treating it as terminal. The harness now runs a separate Core host for faithful Core loss and uses a bounded, inert, test-covered delay immediately before the real `Map` for readback stall. No manual control write, device-error substitution, swap-effect switch, remote unload, stdio pixel path, or scope expansion was used.

The authoritative Windows Sandbox run is `PASS`, exit 0: 17/17 assertions passed, `t031_complete=true`, with `-Mode Exclusive -RestartCycles 10 -SwapEffect discard`. Evidence summary SHA-256 is `DB6AC14B734268EF0696A0E5C4CC10D9A9D45A3571E04771507EE4D7AEC48487`; fixture SHA-256 is `21A1C3D9B73103850420AC56DB9D397D50D2F907FBCF37213081970C6349A1A3`. Measured highlights: 10 cycles with generations 1–10 and distinct nonces; no post-Stop frames; −7 handles/+1,646,592 bytes; exact 1536×832→1280×720 resize; separate-Core loss remained in the same session, dormant without terminal status, with no new frames and one hook module; readback stall measured 573.4186 ms and recovered with exact frames.

The installed Windows Sandbox app 0.8.114.0 did not execute `.wsb` `LogonCommand`; a minimal mapped-folder probe proved the same environment-level failure while mapped folders and RDP logon worked. The unchanged official runner was launched from the mapped guest Startup folder, preserving `C:\Evidence` and the exact arguments. This workaround is recorded as an environment limitation, not acceptance evidence by itself.

Fresh focused verification after the wave: locked Rust 65/65; Debug builds 0 errors; seven relevant C# hook classes 105 total, 0 failed/skipped, and 2 explicit live-fixture tests not run. The first serial invocation exposed a cleanup-test synchronization race; the test now waits for the final released/disposed state, after which the targeted test passed 5/5 and the seven-class run passed four consecutive times. Existing `NU1903` warnings remain. T032 remains open.

## Complexity Tracking

No constitution violations. Dynamic frame-map generation is retained instead of preallocating 4K buffers because it bounds memory to the current swapchain size. D3D12 is deliberately excluded rather than hiding an untested second backend behind the same delivery.
