---

description: "Task list for Exclusive Fullscreen Hook — D3D11 Vertical Slice"
---

# Tasks: Exclusive Fullscreen Hook — D3D11 Vertical Slice

**Input**: Design documents from `specs/005-fullscreen-hook-d3d11/`

**Prerequisites**: `spec.md`, `plan.md`, `research.md`, `data-model.md`, `contracts/`, `quickstart.md`, and the approved design at `Docs/superpowers/specs/2026-12-15-exclusive-fullscreen-hook-design.md`

**Tests**: TDD is required. Test tasks capture RED; their paired implementation task completes the minimum code, focused GREEN, and one commit containing both test and implementation files. Do not commit a standalone RED task to the PR.

## Phase 1: Setup (Shared Infrastructure)

**Purpose**: Establish the approved Rust build boundary without changing production behavior

- [x] T001 After separate Rust toolchain approval, record `rustc --version`/`cargo --version`, then scaffold the `windows`-only cdylib in `ReTran.OCR/hook/Cargo.toml`, `ReTran.OCR/hook/rust-toolchain.toml`, `ReTran.OCR/hook/src/lib.rs`, generate `ReTran.OCR/hook/Cargo.lock`, ignore `ReTran.OCR/hook/target/` and `ReTran.Core/native/retran_hook.dll` in `.gitignore`, and prove the empty crate with `cargo test --locked`

---

## Phase 2: Foundational (Blocking Prerequisites)

**Purpose**: Pin the cross-language ABI, durable consent, identity inspection, and PipelineHost authorization before any native detour

### Rust ABI producer tests

- [x] T002 Add failing tests in `ReTran.OCR/hook/src/protocol.rs` and `ReTran.OCR/hook/src/ring.rs` for `layout_matches_abi_v1`, checked resize arithmetic, `Free→Writing→Ready→Reading→Free`, full-ring drop without reclaiming `Reading`, sequence wrap rejection, and the deterministic 2×2 vector consumed from `ReTran.OCR/hook/src/bin/abi_vector.rs`; run Cargo RED

### Rust ABI producer implementation

- [x] T003 Implement ABI v1 constants/validation and the SPSC producer in `ReTran.OCR/hook/Cargo.toml` (add `rlib` beside `cdylib` for library reuse), `ReTran.OCR/hook/src/protocol.rs`, `ReTran.OCR/hook/src/ring.rs`, and `ReTran.OCR/hook/src/bin/abi_vector.rs` according to `contracts/hook-abi.md`; cite and implement `FrameMapHeader.Magic`, `FrameMapHeader.AbiVersion`, `FrameMapHeader.HeaderBytes`, `FrameMapHeader.Generation`, `FrameMapHeader.Nonce`, `FrameMapHeader.Width`, `FrameMapHeader.Height`, `FrameMapHeader.Stride`, `FrameMapHeader.Format`, `FrameMapHeader.SlotCount`, `FrameMapHeader.SlotHeaderBytes`, `FrameMapHeader.SlotStrideBytes`, `FrameMapHeader.MappingBytes`, `FrameSlotHeader.Sequence`, `FrameSlotHeader.State`, `FrameSlotHeader.Format`, `FrameSlotHeader.Width`, `FrameSlotHeader.Height`, `FrameSlotHeader.Stride`, `FrameSlotHeader.PayloadBytes`, `FrameSlotHeader.TimestampQpc`, and `FrameSlotHeader.PayloadOffset` exactly as `data-model.md`; generate and commit the intentional golden vector `ReTran.Tests/Hook/Fixtures/abi-v1-2x2.bin`, run Cargo GREEN and commit T002+T003

### C# ABI consumer tests

- [x] T004 Add failing `AbiVector_MatchesRustFixture`, malformed version/dimensions/stride/payload/overflow rejection, latest-ready selection, stale/duplicate discard, owned-pixel copy, slot-free, and `Reading` protection tests in `ReTran.Tests/Hook/HookProtocolTests.cs` and `ReTran.Tests/Hook/HookFrameRingTests.cs`, reading the shared `ReTran.Tests/Hook/Fixtures/abi-v1-2x2.bin`; run focused C# RED

### C# ABI consumer implementation

- [x] T005 Implement checked layout parsing and latest-ready consumption in `ReTran.Core/Capture/Hook/HookProtocol.cs` and `ReTran.Core/Capture/Hook/HookFrameRing.cs`, covering every constrained header/slot field in `data-model.md` and producing the same 2×2 vector assertions as Rust; run focused C# GREEN and commit T004+T005

### Allowlist persistence tests

- [x] T006 [P] Add failing grant/check/list/revoke, path-case normalization, exact 64-lowercase-hex hash mismatch, changed-hash deny, migration-on-temp-SQLite, and revoke-preserves-translations tests in `ReTran.Tests/Hook/HookAllowlistTests.cs`; run RED

### Allowlist persistence implementation

- [x] T007 [P] Implement `HookAllowlistEntry.Id`, `HookAllowlistEntry.PathKey`, `HookAllowlistEntry.ExecutablePath`, `HookAllowlistEntry.Sha256`, `HookAllowlistEntry.DisplayName`, `HookAllowlistEntry.ConsentedAtUtc`, and `HookAllowlistEntry.Enabled` exactly as `data-model.md` in `ReTran.App/Data/HookAllowlistEntry.cs`, `ReTran.App/Data/RetranDbContext.cs`, and `ReTran.App/Services/HookAllowlist.cs`, generate the EF `AddHookAllowlist` migration under `ReTran.App/Migrations/` with the existing `dotnet ef` 10.0.5 tool, register the singleton in `ReTran.App/MauiProgram.cs`, run GREEN, and commit T006+T007

### Inspection and permit tests

- [x] T008 [P] Add failing `Inspect_DoesNotInject`, `Authorize_DoesNotInjectOrMutateOcr`, invalid HWND/PID, dead PID/PID reuse, architecture/access failure, exact `hook.authorize`/`hook.revoke` wire shapes, nonzero permit, `BindAfter60Seconds_Denies`, `BoundPermit_DoesNotExpireDuringSession`, duplicate-bind, identity mismatch, malformed permit, and revoke deny tests in `ReTran.Tests/Hook/HookSessionManagerTests.cs`; assert every deny has zero injector calls and no nested Core→App consent call, then run RED

### Inspection and permit implementation

- [x] T009 [P] Implement `HookTarget.ProcessId`, `HookTarget.Hwnd`, `HookProcessIdentity.ProcessId`, `HookProcessIdentity.Hwnd`, `HookProcessIdentity.ExecutablePath`, `HookProcessIdentity.Sha256`, `HookProcessIdentity.DisplayName`, `HookConsentPermit.PermitId`, `HookConsentPermit.ProcessId`, `HookConsentPermit.Hwnd`, `HookConsentPermit.PathKey`, `HookConsentPermit.Sha256`, `HookConsentPermit.IssuedAtUtc`, `HookConsentPermit.ExpiresAtUtc`, `HookConsentPermit.Bound`, and `HookConsentPermit.Revoked` exactly as `data-model.md`, plus `HookCaptureException`, `ICaptureFailureSource`/`CaptureFailedEventArgs`, and inspect/authorize/revoke/permit-bind orchestration in `ReTran.Core/Capture/ICaptureSource.cs`, `ReTran.Core/Capture/Hook/HookProcessIdentity.cs`, `HookProcessInspector.cs`, `HookConsentPermit.cs`, and `HookSessionManager.cs`; register `hook.inspect`, `hook.authorize`, and `hook.revoke` in `ReTran.Core/Program.cs`, run GREEN, and commit T008+T009

### PipelineHost hook authorization tests

- [x] T010 Add failing `HookStart_BindsPermitBeforeOcrMutationWithoutNestedRpc`, missing/expired/used/revoked permit denial, valid prepared-source handoff, later-OCR-failure disposal+permit release, PID/HWND/permit parse validation, process-name context, no standalone CLI hook bypass, early typed fatal-reason preservation, and `LateHookFailure_PublishesTypedReasonAndCancelsLoops` tests in `ReTran.Tests/PipelineHostTests.cs`, `ReTran.Tests/OcrLoopTests.cs`, and `ReTran.Tests/ContextKeyTests.cs`; run RED

### PipelineHost hook authorization implementation

- [x] T011 Keep production fail-closed when the prepared-hook factory is absent (default wiring remains T016); add the optional prepared-hook factory and `HookTarget` + permit flow to `ReTran.Core/Serve/PipelineHost.cs` before OCR mutation with disposal+permit release on every later failure, subscribe/unsubscribe `ICaptureFailureSource.Failed` so late errors publish once and cancel both loops, add `ContextKey.FromProcess` in `ReTran.Core/Serve/ContextKey.cs`, preserve `HookCaptureException` reasons in `ReTran.Core/Cli/OcrLoop.cs`, keep Screen/Window behavior unchanged, run GREEN, and commit T010+T011

**Checkpoint**: Both ABI sides, durable allowlist, fail-closed identity/consent, and PipelineHost handoff pass without a native detour or real injection

---

## Phase 3: User Story 1 - Capture và dịch game đang chạy (Priority: P1) 🎯 MVP

**Goal**: Attach D3D11 to an already-running consented fixture and deliver correct BGRA frames through the existing pipeline

**Independent Test**: A fixture creates its swapchain before injection and produces known pixels/sequences; only the selected HWND reaches Core and the existing translation notification path

### D3D11 fixture baseline

- [x] T012 [US1] Create the dependency-free-except-`windows` renderer in `ReTran.OCR/hook/src/bin/d3d11_fixture.rs` with windowed/exclusive modes, `Present`/`Present1` selection, deterministic BGRA color+sequence frames, resize/device-error controls, and a local JSON report; build/run it without ReTran and commit the self-checking fixture

### D3D11 backend tests

- [x] T013 [US1] Add failing `ExistingSwapchain_ConsentedHwnd_IsCaptured`, `OtherSwapchain_IsNeverPublished`, `BusyReadback_DropsCaptureTick`, `PresentFailure_StillCallsOriginal`, `Present1_UsesOriginalReturn`, `UnsupportedFormat_IsTerminal`, and `Panic_DisablesBackendWithoutUnwind` tests in `ReTran.OCR/hook/src/d3d11.rs`, `control.rs`, and `dll.rs`; run Cargo RED

### D3D11 backend implementation

- [x] T014 [US1] Implement minimal DllMain/session worker, in-process vtable discovery using a hidden hook-owned helper window rather than the game HWND, consented-HWND filtering, original-preserving Present/Present1/ResizeBuffers detours, three-slot staging+event-query readback, and PID-stable bootstrap/control handshake in `ReTran.OCR/hook/src/dll.rs`, `control.rs`, and `d3d11.rs`; enforce `BackendApi`/`BackendState`/`TerminalStatus` from `data-model.md`, run Cargo GREEN, and commit T013+T014

### Core live-source tests

- [x] T015 [US1] Add failing control/frame-map generation, full/stale mapping, heartbeat, bounded Stop/Dispose, identity-change/final-permit-deny-before-injection, `InjectionTimeout_LateLoadStaysDormant`, late typed-failure event, full-path injection failure, and explicit fixture pixel/sequence tests in `ReTran.Tests/Hook/HookCaptureSourceTests.cs` and `ReTran.Tests/Hook/D3D11FixtureTests.cs`; mark only the real-fixture tests as explicit live tests and capture unit RED without injecting

### Core live-source implementation

- [x] T016 [US1] Complete `HookSessionManager.PrepareSourceAsync` and default PipelineHost wiring alongside the real source; implement ACL, PID-stable bootstrap control objects, dual-generation frame objects and resize handshake in `ReTran.Core/Capture/Hook/HookSharedMemory.cs`, covering `HookSessionControl.Generation`, `HookSessionControl.Nonce`, `HookSessionControl.CaptureFps`, `HookSessionControl.RequestedState`, `HookSessionControl.BackendApi`, `HookSessionControl.BackendState`, `HookSessionControl.TerminalStatus`, `HookSessionControl.RequiredWidth`, `HookSessionControl.RequiredHeight`, `HookSessionControl.FrameMapGeneration`, `HookSessionControl.FrameMapReady`, `HookSessionControl.CoreHeartbeatQpc`, `HookSessionControl.HookHeartbeatQpc`, and `HookSessionControl.LastErrorHResult` exactly as `data-model.md`; implement checked `CreateRemoteThread+LoadLibraryW` with timeout/late-load disabled-state handling in `ProcessInjector.cs`, final identity/bound-permit revalidation and the `ICaptureSource`/`ICaptureFailureSource` reader/lifecycle in `HookCaptureSource.cs`, and the self-checked Cargo→staging build in `Tools/Hook/BuildHook.ps1`; run unit GREEN then windowed fixture pixel/sequence tests and commit T015+T016

### App pipeline contract tests

- [x] T017 [P] [US1] Add failing `HookStart_ChecksAllowlistBeforeAuthorize`, `HookStart_SendsProcessIdHwndAndPermit`, early inspect/precheck, allowlist re-check plus authorize after local-LLM-ready and immediately before `core.start`, malformed/missing permit deny, permit revoke on rollback, existing Screen/Window unchanged, and hook-HWND active-anchor tests in `ReTran.Tests/PipelineControllerTests.cs` and `ReTran.Tests/Architecture/UiHomeContractTests.cs`; add concurrent allowlist serialization, tracker-clear, and unknown-path revoke regressions in `ReTran.Tests/Hook/HookAllowlistTests.cs`; run RED

### App pipeline contract implementation

- [x] T018 [P] [US1] Extend `SourceSelection.UseWindow`, `SourceSelection.Monitor`, `SourceSelection.HwndHex`, `SourceSelection.UseHook`, and `SourceSelection.ProcessId` in `ReTran.UI/Contracts/PipelineDtos.cs` exactly as `data-model.md`, implement early current-allowlist precheck, post-LLM-ready re-check plus `hook.authorize` immediately before permit start JSON, permit revoke on rollback, pending/active hook identity with matching-path cancellation/stop seams in `ReTran.App/Core/PipelineController.cs`, preserving all existing three-argument callers and Screen/Window behavior; serialize shared `DbContext` access with one gate and clear tracking after writes in `ReTran.App/Services/HookAllowlist.cs`, run GREEN and commit T017+T018

### D3D11 vertical-slice acceptance

- [x] T019 [US1] Implement the explicit local-only orchestration in `Tools/Hook/Test-D3D11Fixture.ps1`, then prove pre-existing-swapchain capture, selected-HWND isolation, BGRA sequence correctness, unsupported-format reporting, and the existing `frame.translated` path using fake OCR/translator test doubles rather than an external provider; record windowed/exclusive results under `%LOCALAPPDATA%\Temp\opencode\retran-hook\` and commit the harness. Live evidence also permits focused `ReTran.OCR/hook/src/bin/d3d11_fixture.rs` fixes for correct exclusive creation (`ALLOW_MODE_SWITCH` + initial windowed state) and a startup-only non-BGRA format case; no production hook behavior may be changed to make acceptance easier

**Checkpoint**: US1 captures and translates a consented D3D11 fixture without changing OCR/translation contracts or sending pixels through stdio

---

## Phase 4: User Story 2 - Quản lý quyền capture từng game (Priority: P2)

**Goal**: Let users inspect, explicitly allow, list, and revoke per-executable hook consent

**Independent Test**: Fake inspection/injection proves Cancel/Allow/hash-change/revoke behavior with zero unintended `core.start` or injector calls

### Consent-service tests

- [x] T020 [US2] Add failing inspect allowed-state, explicit-grant upsert, changed-hash re-consent, durable-disable-before-Core-revoke, revoke-matching-pending-start cancellation, revoke-matching-active-stop ordering, revoke-other-no-stop, cleanup-failure-keeps-entry-denied, and DB-error fail-closed tests in `ReTran.Tests/Hook/HookConsentServiceTests.cs` and `ReTran.Tests/PipelineControllerTests.cs`; run RED

### Consent-service implementation

- [x] T021 [US2] Implement the exact DTO/interface from `contracts/hook-ipc.md` in `ReTran.UI/Contracts/IHookConsentService.cs` and `ReTran.App/Services/HookConsentService.cs`, use the concrete `PipelineController` only as the App-side inspect/permit/pending/active-session seam, disable the durable row before requesting permit revocation plus matching cancellation/rollback or stop, and preserve denial when cleanup fails, register the UI+App singletons in `ReTran.App/MauiProgram.cs`, run GREEN, and commit T020+T021

### Consent/revoke UI tests

- [x] T022 [US2] Add failing Game-option/window-required, full-path+anti-cheat dialog, Cancel-no-side-effect, Allow-then-start, changed-hash prompt, Settings Capture list/revoke, VI/EN text, and active-revoke tests in `ReTran.Tests/Architecture/UiHomeContractTests.cs` and `ReTran.Tests/Architecture/UiSettingsContractTests.cs`; run RED

### Consent/revoke UI implementation

- [x] T023 [US2] Add Game to the existing selector and explicit dialog flow in `ReTran.UI/Components/Pages/Home.razor`, create `ReTran.UI/Components/Shared/HookConsentDialog.razor`, add the allowlist/revoke card to the existing Capture section in `ReTran.UI/Components/Shared/SettingsPanel.razor`, add VI/EN keys in `ReTran.UI/Services/I18nStrings.cs`, run GREEN, and commit T022+T023

### Consent UI acceptance

- [x] T024 [US2] Run the fake-injection smoke in `Tools/Hook/Test-D3D11Fixture.ps1` for Cancel, Allow, changed hash, wrong PID/HWND, missing/expired/used permit, and revoke; verify no unintended start/injection and that Screen/Window still start, then record the results without capturing/sending screenshots

**Checkpoint**: US2 is independently enforceable and every real/native path requires a current allowlist decision plus a valid bound Core permit

---

## Phase 5: User Story 3 - Stop, recovery và reattach an toàn (Priority: P3)

**Goal**: Disable capture safely and recover from repeated lifecycle failures without crashing either process

**Independent Test**: Fixture heartbeat/readback/resize/process-exit faults and ten Stop → Start cycles leave no active writer, stacked hook, or growing pending work

### Lifecycle regression tests

- [x] T025 [US3] Add failing `CoreHeartbeatTimeout_DisablesWriter`, `StopDuringReadback_DoesNotPublish`, `Restart_DoesNotStackHooks`, `ResizeBeyondCapacity_UsesNewGeneration`, `GameExit_CleansSource`, `DisposeTwice_IsSafe`, and panic-at-FFI tests in `ReTran.OCR/hook/src/control.rs`, `dll.rs`, `d3d11.rs`, `ReTran.Tests/Hook/HookCaptureSourceTests.cs`, and `ReTran.Tests/Hook/D3D11FixtureTests.cs`; run Rust+C# RED

### Lifecycle implementation

- [x] T026 [US3] Implement bounded heartbeat/disable/drain/dormant/restart and frame-map replacement behavior in `ReTran.OCR/hook/src/control.rs`, `dll.rs`, `d3d11.rs`, `ReTran.Core/Capture/Hook/HookSharedMemory.cs`, `ProcessInjector.cs`, and `HookCaptureSource.cs`, without remote `FreeLibrary` or automatic reinjection; run Rust+C# GREEN and commit T025+T026

### Lifecycle acceptance

- [x] T027 [US3] Extend and run `Tools/Hook/Test-D3D11Fixture.ps1 -Mode Exclusive -RestartCycles 10` for resize, Alt-Tab, readback stall, Core loss, game exit, and ten stop/restart cycles; require live process evidence, generation monotonicity, no post-Stop frame, and bounded resources in the local JSON report

**Checkpoint**: US3 meets dormant-DLL and recovery acceptance with empirical process/frame evidence

---

## Phase 6: Polish & Cross-Cutting Concerns

**Purpose**: Ship the native artifact deliberately, measure the real budget, and verify/converge the whole feature

- [x] T028 Add release-gate missing/wrong-architecture self-checks, then update `ReTran.Core/ReTran.Core.csproj`, `Tools/Release/Test-ReleasePackage.ps1`, `.github/workflows/ci.yml`, and `.github/workflows/release.yml` to Cargo test/build explicitly, merge/require x64 `native/retran_hook.dll`, preserve App payload hashes, and sign the DLL when existing Azure signing is enabled; run CI-equivalent and negative package tests before committing
- [x] T029 Add the assert-based measurement driver in `Tools/Perf/Hook/Measure-Hook.ps1`, implement `HookSessionControl.LastPresentCompletedSequence` and `HookSessionControl.LastReadbackSequence` exactly as `data-model.md`, run a 60-second fixture and user-approved offline game + streaming acceptance where available, record CPU/detour/readback/drops/FPS/RAM/VRAM/mapping sizes and every unmeasured case in `Docs/performance.md`, and stop for user tradeoff if capture ≥2% or total CPU ≥8%
- [x] T030 Run every command in `specs/005-fullscreen-hook-d3d11/quickstart.md`, the full C# suite with isolated TEMP/TMP, `npm run build --prefix ReTran.UI/vite-project`, Release solution build, focused security review, whole-branch review, and `/speckit.converge`; update `specs/005-fullscreen-hook-d3d11/spec.md` status/tasks and fix all Critical/Important findings before requesting PR approval

## Dependencies & Execution Order

### Phase Dependencies

- **Setup**: T001 requires separate Rust toolchain approval.
- **Foundational**: T002–T011 blocks all user stories. T004/T005 depend on T003's golden ABI fixture and must stay sequential after Rust ABI delivery. T006/T008 and T007/T009 may pair in parallel when separate workers do not touch shared files.
- **US1**: T012 → T013/T014 → T015/T016 → T019. T017/T018 depends on T011 and may run in parallel with T012–T016, but T019 needs both tracks.
- **US2**: T020/T021 → T022/T023 → T024, all after T018 and T007.
- **US3**: T025/T026 → T027, after US1 native/source integration.
- **Polish**: T028 after T016, T029 after T027, T030 after every desired acceptance task.

### Within Each User Story

- Test tasks precede implementation; paired files enter the same GREEN commit.
- Fixture/native code precedes live injection; fake-inspection consent tests precede UI/native activation.
- No skipped, unrun, or environment-blocked acceptance is reported as PASS.

## Parallel Opportunities

- T006/T007 (App persistence) can parallel T008/T009 (Core inspection/permit). T004/T005 stay after T003 because they consume its golden fixture.
- T017/T018 (App pipeline) can parallel T012–T016 (Rust fixture/backend/Core source) after T011.
- Do not run tasks touching `PipelineController.cs`, the same Razor file, the same Rust module, or shared test fixtures concurrently.

## Implementation Strategy

### MVP First

1. Complete T001–T011 and prove zero-injection foundation tests.
2. Complete T012–T019 for the D3D11 capture/translation vertical slice.
3. Complete T020–T024 so the feature is safe and usable from actual UI.
4. Complete T025–T027 for lifecycle evidence before performance/package claims.
5. Finish T028–T030 and request PR review only after convergence.

### Commit Guidance

- Pair each RED test task with its implementation task in one focused GREEN commit; T012/T019/T028/T029 have their own self-check/evidence commits.
- Stage only files named by the current task. Keep unrelated untracked Docs and all generated artifacts out of commits.
- Use focused commits such as `feat(hook): add shared frame protocol`, `feat(hook): add d3d11 capture backend`, `feat(app): add per-game hook consent`, and `build(hook): package native capture dll`.

## Acceptance Traceability

- **FR-001/FR-005/FR-007/FR-008/FR-009**: T002–T005, T010–T019.
- **FR-002/FR-003/FR-004/FR-016**: T006–T011, T017–T024.
- **FR-006/FR-014/FR-015**: T002–T005, T008–T016, T019.
- **FR-010/FR-011/FR-012/FR-013**: T025–T027.
- **FR-017**: T016 and T028.
- **FR-018**: T027–T030.
- **SC-001 through SC-008**: T002–T030, with unmeasured/skipped criteria explicitly open rather than assumed.

## Phase 7: Convergence

- [x] T031 After explicit user approval on a compatible interactive desktop, extend and run `Tools/Hook/Test-D3D11Fixture.ps1 -Mode Exclusive -RestartCycles 10` to prove pre-existing-swapchain BGRA/sequence correctness, selected-HWND isolation, fake OCR/translator delivery, typed unsupported-format handling, windowed↔exclusive resize/Alt-Tab/readback-stall recovery, Core loss/game exit, and ten Stop→Start cycles with monotonic generations, no post-Stop frames or stacked hooks, and bounded resources; record all results and environment limits under `%LOCALAPPDATA%\Temp\opencode\retran-hook\` per US1/AC1-4, US3/AC1-5, SC-001, SC-003, SC-004, T019, T027 (partial)
  - **2026-12-20 evidence status:** authoritative Windows Sandbox run is `PASS`, exit 0: 17 assertions, 17 pass, 0 fail, 0 unrun; `t031_complete=true`. Evidence: `C:\Users\trucn\AppData\Local\Temp\opencode\retran-sandbox-evidence\harness-evidence`; summary SHA-256 `DB6AC14B734268EF0696A0E5C4CC10D9A9D45A3571E04771507EE4D7AEC48487`; fixture SHA-256 `21A1C3D9B73103850420AC56DB9D397D50D2F907FBCF37213081970C6349A1A3`, matching the current rebuilt fixture.
  - **Measured environment/result:** Windows 10.0.26100 x64, .NET 10.0.16, 1536×832×32 desktop at 32 Hz; `-Mode Exclusive -RestartCycles 10 -SwapEffect discard` reached real windowed-created `DISCARD` fullscreen, exact BGRA/sequence capture, selected-HWND isolation, fake translation, typed unsupported-format handling, 10 Stop→Start cycles with generations 1–10 and distinct nonces, no post-Stop frames/notifications, one loaded hook module, bounded resource change (−7 handles, +1,646,592 bytes), exact 1536×832→1280×720 resize, real foreground change, typed game-exit `capture-error:hook-timeout`, separate-Core-process loss to dormant without terminal status or new frames, and a bounded real-`Map` readback stall with 573.4186 ms observed completion latency followed by exact-frame recovery.
  - **Stimulus integrity:** Core loss killed a separate Core host process while the authorized fixture and injected hook remained alive; the readback stall used the documented bounded test-only delay immediately before the real `ID3D11DeviceContext::Map` call. No harness control-status write, device-error substitution, swap-effect switch, remote `FreeLibrary`, App↔Core stdio pixels, or scope expansion was used.
  - **Sandbox launch limitation:** the installed Windows Sandbox app 0.8.114.0 did not execute `.wsb` `LogonCommand` even though mapped folders and RDP logon worked; a minimal probe confirmed the same failure. The official runner was therefore launched from the mapped guest Startup folder without changing its arguments or evidence root. This is an environment workaround, not a change to the acceptance harness.
  - **Focused verification:** locked Rust 65/65 pass; ReTran.Core/test Debug builds passed with 0 errors; seven relevant C# hook classes passed 105 total with 0 failed/skipped and the same 2 explicit live-fixture tests not run under `-parallelMode none`. The first serial invocation exposed a cleanup-test synchronization race; after the test was made to wait for the final released/disposed state, the targeted test passed 5/5 and the seven-class run passed four consecutive times. Existing `NU1903` dependency warnings remain visible and were not introduced by this wave.
- [ ] T032 With a user-approved offline D3D11 game on a compatible desktop, run App + Core + real OCR sidecar + OBS Browser Source while gaming and streaming, verify OBS raster/output locally, measure capture CPU, detour/readback p50/p95, drops, FPS delta, total App + Core + sidecar CPU, total RAM, VRAM and mapping sizes, record every result and unmeasured budget in `Docs/performance.md`, and stop for user tradeoff if capture ≥2% or total CPU ≥8% per FR-018, SC-005, T029 (partial)
