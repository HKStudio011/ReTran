# Release 1 — Runtime Lifecycle và Session Replacement

> Implement with `subagent-driven-development` or `executing-plans`. This is one release; complete T001–T005 and its verification gate before Release 2.

**Goal:** Separate Core readiness from OCR execution, keep preview running while OCR is idle, and replace the capture session in place when the source changes from Home or the floating menu.

**Architecture:** Core learns explicit `preview`/`full` session modes, a replace operation and OCR warmup readiness. `PipelineController` publishes one `PipelineRuntimeSnapshot` and lifecycle actions; existing callers keep a compatibility `StartAsync` path. Home, floating menu and tray consume the same snapshot/actions instead of maintaining parallel state.

## Interfaces

### `ReTran.UI/Contracts/PipelineRuntimeState.cs` (create)

```csharp
public enum PipelineRuntimePhase
{
    Stopped,
    Starting,
    Ready,       // Core + models ready; preview session running, OCR idle
    Running,     // full capture/OCR/translation session
    Paused,      // preview session running, OCR idle
    Stopping,
    Error
}

public sealed record PipelineRuntimeSnapshot(
    PipelineRuntimePhase Phase,
    bool IsBusy,
    SourceSelection? ActiveSource,
    SourceSelection? PendingSource,
    string? Error);
```

`Ready` and `Paused` both keep preview alive. `IsRunning` remains available during migration and is exactly `Phase == Running`.

### `IPipelineControl` additions

```csharp
PipelineRuntimeSnapshot Runtime { get; }
event Action? RuntimeChanged;
Task StartCoreAsync(SourceSelection source, CancellationToken ct);
Task RunAsync(CancellationToken ct);
Task PauseAsync(CancellationToken ct);
Task RestartAsync(CancellationToken ct);
Task ReplaceSourceAsync(SourceSelection source, CancellationToken ct);
```

Existing `StartAsync(SourceSelection, ct)` remains as the compatibility full-session entry and shares the same private preparation/state machine; it is not a second implementation.

### Core JSON-RPC additions

- `core.start` accepts optional `"mode": "preview" | "full"`; omitted means `full`. Response includes `"mode"`.
- `core.session.replace` accepts the same object as `core.start`, stops the current session and starts the replacement without restarting the Core process or stopping an already-ready LLM host.
- `core.warmup.start {det,rec}` validates/sets the pair and starts the existing tiny-image OCR warmup in the background; returns `{accepted, attempt}`.
- `core.warmup.status` returns `{state:"idle"|"loading"|"ready"|"error", attempt, error}`.
- `core.stop` cancels warmup and session as it does today.

## Tasks

### Task T001: Core preview, warmup and replace session

**Files:**
- Modify: `ReTran.Core/Serve/PipelineHost.cs`
- Modify: `ReTran.Core/Program.cs`
- Test: `ReTran.Tests/PipelineHostTests.cs`
- Test: `ReTran.Tests/LlmStartTests.cs` when startup interaction changes

**Produces:** mode-aware `core.start`, `core.session.replace`, `core.warmup.start/status`, preview session runner and warmup generation state.

- [ ] **Step 1: Write failing Core tests**

Add tests named:
- `Start_PreviewMode_CapturesAndAnnotates_WithoutOcrSpot`
- `Start_PreviewMode_EmitsNoFrameTranslated`
- `Replace_ModeFullToPreview_KeepsCoreProcessAndStopsOldSession`
- `Replace_ModePreviewToFull_ReusesReadyLlmHost`
- `Replace_Failure_DoesNotLeaveTwoSessions`
- `Warmup_StartIsIdempotentForActivePair_StatusBecomesReady`
- `Warmup_ErrorIsReportedAndStopCancelsIt`
- `Start_FullModeRemainsDefaultAndCompatible`

Use the existing fake source/sidecar/notifier patterns. Assert sidecar `ocr.spot` call count, frame notification counts, session disposal and process identity where the fake exposes it.

- [ ] **Step 2: Run focused RED**

Run:

```powershell
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "PipelineHostTests" -- --filter-method "*Preview*"
```

Also run the new warmup/replace methods. Expected: failure because mode/replace/warmup do not exist.

- [ ] **Step 3: Implement minimum Core change**

- Parse `mode` with `full` default; validate it as an enum-like string.
- Extract common source/session preparation so preview and full share source creation, failure subscription, annotation handler and cleanup.
- Preview mode creates no `OcrPipeline`/`TranslateCycleSink`, does not call OCR and starts a lightweight capture session whose annotation loop keeps running until cancel/failure.
- Add warmup state with monotonic generation, idempotent active-pair start, ready/error status and cancellation on `core.stop`.
- Add `ReplaceAsync` that acknowledges the old session stop, starts the new session and rolls back to the previous session only when that session can still be restored; otherwise report a clear error. Never restart the Core process or stop a ready LLM host for a normal replacement.
- Register new methods in `Program.cs` without changing existing method names.

- [ ] **Step 4: Run focused GREEN**

Run the new tests plus:

```powershell
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "PipelineHostTests"
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "LlmStartTests"
```

- [ ] **Step 5: Review and commit**

Commit only T001 files with a message such as `feat(core): add preview sessions and runtime replacement`.

### Task T002: App runtime state owner and actions

**Files:**
- Create: `ReTran.UI/Contracts/PipelineRuntimeState.cs`
- Modify: `ReTran.UI/Contracts/IPipelineControl.cs`
- Modify: `ReTran.App/Core/PipelineController.cs`
- Modify: `ReTran.App/Services/WhatsNewRuntimeSmoke/RuntimeSmokePipeline.cs`
- Test: `ReTran.Tests/PipelineControllerTests.cs`
- Test: `ReTran.Tests/Architecture/UiHomeContractTests.cs` for contract presence

**Consumes:** T001 Core RPCs.

**Produces:** `Runtime`, `RuntimeChanged`, `StartCoreAsync`, `RunAsync`, `PauseAsync`, `RestartAsync`, `ReplaceSourceAsync`, compatibility `StartAsync`.

- [ ] **Step 1: Write failing controller tests**

Add tests for:
- `StartCore_LoadsModelsAndEntersReadyWithPreview`
- `Run_ReplacesPreviewWithFullWithoutCoreRestart`
- `Pause_ReplacesFullWithPreviewAndKeepsModels`
- `Restart_ReplacesCurrentModeAndSource`
- `ReplaceSource_FromReadyOrRunning_UsesSameCoreAndUpdatesActiveSource`
- `ReplaceSource_Failure_PreservesUsablePreviousState`
- `DoubleAction_IsRejectedOrCoalescedWithoutStaleGenerationWrite`
- `CoreExit_PublishesErrorAndClearsRunningState`
- `LegacyStartAsync_StillCompletesFullSession`

Assert RPC order and that model warmup/LLM readiness completes before `Ready`/`Running` is published.

- [ ] **Step 2: Run focused RED**

```powershell
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "PipelineControllerTests"
```

- [ ] **Step 3: Implement minimum App change**

- Refactor `StartFlowAsync` into shared preparation with a requested session mode; do not duplicate hook consent, wallpaper preparation, LLM startup or rollback logic.
- Publish `PipelineRuntimeSnapshot` under the existing gate and raise one `RuntimeChanged` event after every transition.
- `StartCoreAsync` starts Core, syncs settings/models, waits for OCR warmup and local LLM readiness, starts preview and enters `Ready`.
- `RunAsync`/`PauseAsync` replace the current session with `full`/`preview` and update `Running`/`Paused`.
- `RestartAsync` re-runs the current mode with `ActiveSource`, falling back to `PendingSource`/persisted settings only when no session exists.
- `ReplaceSourceAsync` persists nothing itself; callers persist first, then request replacement. On success commit source/state; on failure preserve or restore the previous usable source and publish `Error` only when the runtime cannot continue safely.
- Keep `IsRunning`/`ActiveSource`/existing events forwarding to the new snapshot during migration.

- [ ] **Step 4: Run focused GREEN**

Run `PipelineControllerTests` plus existing overlay/update stopper tests that consume `IPipelineControl`.

- [ ] **Step 5: Review and commit**

Commit only T002 files, e.g. `feat(app): add shared runtime lifecycle state`.

### Task T003: Home controls and source replacement

**Files:**
- Modify: `ReTran.UI/Components/Pages/Home.razor`
- Modify: `ReTran.UI/Services/I18nStrings.cs`
- Test: `ReTran.Tests/Architecture/UiHomeContractTests.cs`
- Runtime smoke: existing Windows app harness or manual checklist recorded in the task report

**Consumes:** T002 runtime actions/snapshot.

- [ ] **Step 1: Write failing UI contract tests**

Require:
- one primary button whose label/action follows `Runtime.Phase`;
- Restart and Stop controls visible when a Core session exists;
- source selection commits settings then calls `ReplaceSourceAsync` while Core is ready;
- no local duplicate running state that can diverge from `Pipeline.Runtime`;
- VI/EN strings for `Khởi động`, `Chạy`, `Tạm dừng`, `Khởi động lại`, `Dừng`, `Đang khởi động`, `Đang thay nguồn`.

- [ ] **Step 2: Run focused RED**

```powershell
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "UiHomeContractTests"
```

- [ ] **Step 3: Implement minimum Home change**

Replace the single toggle with the phase-driven control group. Keep hook consent flow in the controller path; Home must not bypass it. Source change while `Ready`/`Running`/`Paused` persists the selection and calls `ReplaceSourceAsync`; while `Starting`/`Stopping` it is disabled or stored as pending without racing an action.

- [ ] **Step 4: Run focused GREEN and runtime smoke**

Run UI contract tests, then exercise Start → preview → Run → Pause → source change → Restart → Stop with a screen and a window source. Record measured state transitions and any environment blocker.

- [ ] **Step 5: Review and commit**

Commit only T003 files, e.g. `feat(ui): drive Home from shared runtime state`.

### Task T004: Floating menu and tray synchronization

**Files:**
- Modify: `ReTran.App/Services/FloatingMenu/FloatingMenuService.cs`
- Modify: `ReTran.App/Services/FloatingMenu/FloatingMenuLayout.cs`
- Modify: `ReTran.App/Services/FloatingMenu/FloatingMenuRenderer.cs`
- Modify: `ReTran.App/Services/Tray/TrayIconService.cs`
- Modify: `ReTran.App/Services/Tray/AppTrayActions.cs`
- Modify: `ReTran.UI/Services/I18nStrings.cs`
- Test: `ReTran.Tests/FloatingMenu/FloatingMenuServiceTests.cs`
- Test: `ReTran.Tests/FloatingMenu/FloatingMenuLayoutTests.cs`
- Test: `ReTran.Tests/FloatingMenu/FloatingMenuRendererTests.cs`
- Test: `ReTran.Tests/Tray/TrayIconServiceTests.cs`

**Consumes:** T002 runtime actions/snapshot and existing settings owner services.

- [ ] **Step 1: Write failing menu/tray tests**

Require:
- menu subscribes to `RuntimeChanged` and draws from `Runtime`, not a private running bool;
- primary action maps phase to Start/Run/Pause; Restart and Stop are separate hit zones;
- selecting a source while Core is ready persists then calls `ReplaceSourceAsync`;
- failed replacement shows the existing menu error line and notifier path without changing ActiveSource incorrectly;
- tray commands and status use the same controller actions/state;
- overlay/menu toggles continue to persist through their owning services and redraw from `SettingsStore.Changed`.

- [ ] **Step 2: Run focused RED**

```powershell
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "FloatingMenuServiceTests" --filter-class "FloatingMenuLayoutTests" --filter-class "FloatingMenuRendererTests" --filter-class "TrayIconServiceTests"
```

- [ ] **Step 3: Implement minimum menu/tray change**

Add a runtime control row with three zones: primary, restart, stop. Keep collapsed chip behavior and drag/hit-test rules. Replace `StartPipelineAsync`/`StopPipelineAsync` call sites with controller actions. `SelectSource` persists and requests replacement when a session exists; otherwise it only stores the pending source. Tray no longer duplicates start/stop semantics.

- [ ] **Step 4: Run focused GREEN and runtime smoke**

Run the four test classes, then verify menu and Home show the same phase after actions from either surface, and tray status cannot drift after Core exit.

- [ ] **Step 5: Review and commit**

Commit only T004 files, e.g. `feat(menu): share runtime controls across surfaces`.

### Task T005: Release 1 verification gate

**Files:**
- Modify: `Docs/performance.md` only if a measured runtime change affects documented numbers
- Modify: this `tasks.md`

- [ ] Run focused Release 1 tests again.
- [ ] Run full C# suite with isolated TEMP/TMP per repo rules.
- [ ] Run frontend build even if unchanged, to prove tracked assets are not accidentally stale.
- [ ] Run Release solution build.
- [ ] Run `git diff --check` and review the committed diff for T032, worktree, push or unrelated file changes.
- [ ] Record Start→preview→Run→Pause→source replacement→Restart→Stop evidence, including model load counts where observable.
- [ ] Do not mark Release 1 complete while any focused test is skipped without an explicit environment blocker.

## Release 1 Acceptance

- Start loads Core/models, enters `Ready`, and preview runs without OCR calls.
- Run/Pause/Restart change session mode without restarting Core or reloading a ready model.
- Home and floating menu show the same state and can drive every action.
- Changing source from either surface replaces the session automatically; failure does not silently continue reporting the old source as current.
- Existing legacy `StartAsync` callers remain compatible.
- T032 remains untouched and open.
