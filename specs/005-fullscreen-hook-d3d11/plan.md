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

## Complexity Tracking

No constitution violations. Dynamic frame-map generation is retained instead of preallocating 4K buffers because it bounds memory to the current swapchain size. D3D12 is deliberately excluded rather than hiding an untested second backend behind the same delivery.
