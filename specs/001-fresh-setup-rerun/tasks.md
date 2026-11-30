---

description: "Task list for Fresh setup rerun"
---

# Tasks: Fresh setup khi chạy lại wizard từ Settings

**Input**: Design documents from `specs/001-fresh-setup-rerun/`

**Prerequisites**: `plan.md`, `spec.md`, `research.md`, `data-model.md`, `contracts/README.md`, `quickstart.md`

**Tests**: TDD is explicitly required. Write regression tests first, capture RED, implement minimal production changes, then focused GREEN and full verification.

## Phase 1: Setup (Shared Infrastructure)

**Purpose**: Confirm the approved SpecKit artifact set and implementation boundaries

- [x] T001 Verify `specs/001-fresh-setup-rerun/spec.md`, `plan.md`, `research.md`, `data-model.md`, `contracts/README.md`, and `quickstart.md` cover FR-001 through FR-011 with no remaining clarification markers

## Phase 2: Foundational (Blocking Prerequisites)

**Purpose**: Define the exact reset and regression contract before changing production behavior

- [x] T002 Add `CreateFreshForRerun_PreservesOnlyBoundPathAndVersion` to `ReTran.Tests/Setup/SetupStateTests.cs`: populated legacy+v2 state must reset every answer/progress field, keep `Version = 1`, and save/reload at the same bound path
- [x] T003 Update all five force-rerun call sites in `ReTran.Tests/Setup/SetupCoordinatorTests.cs` for the new contract: first pause is `ChoosingOcrModels`, fresh fields are null, every question must be answered before pipeline, and settings/artifacts are unchanged
- [x] T004 Add `Rerun_CrashAfterFreshStart_DoesNotRestoreOldAnswers` and `Rerun_UnconfirmedDeletion_DoesNotResetStateOrJournal` to `ReTran.Tests/Setup/SetupCoordinatorTests.cs`, covering crash resume and pending deletion invariants

**Checkpoint**: Factory and all fresh/deletion/crash regressions are defined before production edits

---

## Phase 3: User Story 1 - Chạy lại wizard như lần đầu (Priority: P1) 🎯 MVP

**Goal**: Settings rerun replaces old wizard state and opens every question once, while preselection and valid artifacts remain available.

**Independent Test**: Complete state with legacy and v2 answers is reset; user confirms det/rec → languages → LLM and only then reaches pipeline. `settings.json` is unchanged and only missing/partial artifacts are downloaded.

### Tests for User Story 1 (TDD) ⚠️

- [x] T005 [US1] Run `dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false`, then run `ReTran.Tests.dll -class "SetupStateTests" -class "SetupCoordinatorTests" -noAutoReporters -noLogo -noColor`; capture RED for the new factory and fresh-rerun contract before production edits
- [x] T006 [US1] Implement `internal SetupState CreateFreshForRerun()` in `ReTran.App/Services/Setup/SetupState.cs`, preserving only current `BoundPath` and default `Version = 1`, with `Steps = null`, `IsComplete = false`, and all answers/legacy/flavor fields null
- [x] T007 [US1] Update `StartAsync(force: true)` in `ReTran.App/Services/Setup/SetupCoordinator.cs` to keep deletion repair first, save `CreateFreshForRerun()` before system check, clear stale error/download/EMA state, preserve non-force resume behavior, and document fresh semantics in bilingual XML comments
- [x] T008 [US1] Run the focused `SetupStateTests` + `SetupCoordinatorTests` command again and confirm all fresh/preselection/deletion/crash/artifact regressions pass without changing `settings.json`, `model-deletion.json`, or artifact deletion code

**Checkpoint**: Fresh wizard works independently from other setup features and all US1 acceptance scenarios pass

---

## Phase 4: Polish & Cross-Cutting Concerns

**Purpose**: Make the workflow explicit to future agents and verify the whole branch

- [x] T009 Update `ReTran.App/Components/Shared/SettingsPanel.razor` comments only if they still describe preserve-answers behavior, then update `AGENTS.md` after **Data & Persistence** with data ownership, deletion-first order, fresh reset, preselection, crash semantics, artifact preservation and verification commands
- [x] T010 Commit the implementation and documentation in focused commits with `git diff --cached --check`, staging only intended files, including `specs/001-fresh-setup-rerun/` and the approved design
- [x] T011 Run the full C# suite with isolated TEMP/TMP plus `dotnet build "ReTran Project.slnx" -c Release`; require 0 test failures and 0 build errors, explicitly recording OCR environment skips
- [ ] T012 Run `/speckit.converge` on current code and `specs/001-fresh-setup-rerun/`, resolve every Critical/Important finding before PR, and perform an independent whole-branch review with final evidence

## Dependencies & Execution Order

- T001 → T002/T003/T004 (test contract must exist first)
- T005 (RED) → T006 → T007 → T008 (focused GREEN)
- T009 → T010 → T011 → T012 (documentation/commit then full verification and convergence)

## Parallel Opportunities

- T002 and T003 can be prepared in parallel because they modify different test files; T004 depends on the same coordinator test file as T003 and must not run concurrently with it.
- No production implementation begins before T005's RED is recorded.

## Implementation Strategy

### MVP First (User Story 1 Only)

1. Complete Setup + Foundational regressions.
2. Capture RED.
3. Implement the factory and force semantics.
4. Confirm every question, deletion, crash and artifact invariant with focused GREEN.
5. Document the workflow and complete full verification/convergence before PR.

### Commit Guidance

- Commit Task 1 implementation separately from documentation when practical.
- Keep `AGENTS.md`, SpecKit artifacts and design docs in the documentation commit.
- Do not include generated `bin`, `obj`, `wwwroot/build`, test output, or unrelated untracked plans.

## Acceptance Traceability

- FR-001/FR-002/FR-003: T002–T007.
- FR-004/FR-008/FR-010: T003, T007–T008.
- FR-005/FR-007: T004, T007–T008, T012.
- FR-006: T003 and T008.
- FR-009: T007.
- FR-011: T009–T012.
- SC-001 through SC-007: T002–T012.
