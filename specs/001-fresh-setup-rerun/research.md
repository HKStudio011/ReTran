# Research: Fresh setup rerun

**Date**: 2026-11-29

## Decisions

### Reset wizard state, retain artifacts

- **Decision**: Replace the full `SetupState` during `StartAsync(force: true)` without factory-resetting OCR venv/models, GGUF, llama.cpp runtime, `uv.exe`, or translation data. Reuse valid same-version artifacts and repair missing/invalid/partial selections. Preserve the existing llama.cpp runtime lifecycle, so a valid but outdated runtime may update when `current != latest`.
- **Rationale**: Users need to answer the wizard again without downloading large valid same-version artifacts or losing app configuration, while still receiving intentional runtime updates.
- **Alternatives considered**: Deleting all artifacts was rejected as factory-reset scope and unnecessary network/data loss. Disabling runtime updates was rejected because it would change the existing runtime lifecycle rather than only fresh wizard semantics.

### Use one fresh-state factory

- **Decision**: Add `internal SetupState CreateFreshForRerun()` in `SetupState`, preserving only the current `BoundPath` and default `Version = 1`.
- **Rationale**: `BoundPath` is private, so the owner class must create the fresh instance. A single factory clears legacy migration fields as well as v2 answers and progress, avoiding partial reset.
- **Alternatives considered**: Resetting fields in `SetupCoordinator` was rejected because `Language`, `Tiers`, `ActiveTier`, and `ExtraLangs` can regenerate answers on load/migration and future fields could be forgotten.

### Deletion repair remains first

- **Decision**: `ResolveDeletionBeforeSetupAsync()` runs before fresh-state replacement. Unconfirmed/unreadable repair returns without reset and leaves the journal intact. Fresh reset itself does not write `settings.json`; successful deletion repair/rollback may reconcile settings before reset, and new wizard answers are written at Applying.
- **Rationale**: Deletion intent and rollback evidence are independent of setup answers. Resetting first could discard state required to reconcile the catalog/settings. Keeping settings writes in the deletion and Applying lifecycles avoids misattributing them to fresh reset.
- **Alternatives considered**: Deleting `model-deletion.json` during fresh setup was rejected as data-loss/fail-open behavior. Treating every settings write as part of fresh reset was rejected because deletion reconciliation happens before the reset.

### Preselection remains enabled

- **Decision**: Existing `settings.json` and catalog preselection stays active, while null `SetupState` answers drive every question once.
- **Rationale**: Preselection is a convenience for confirming or editing current choices, not resume evidence.
- **Alternatives considered**: Starting with blank selections was rejected by the user in favor of preselection from settings/catalog.

### Persist fresh state before system check

- **Decision**: Save the new state before `RunCheckingStep()` so a crash cannot restore previous answers or `IsComplete = true`.
- **Rationale**: Only answers confirmed during the current fresh run may be resumed.
- **Alternatives considered**: Delaying the first save was rejected because it leaves old complete state on disk during the reset window.

### SpecKit owns planning artifacts

- **Decision**: `specs/001-fresh-setup-rerun/` is the only active spec/plan/tasks source. Earlier Superpowers design/plan documents are inputs, not parallel workflows.
- **Rationale**: Prevents duplicate task lists and keeps implementation/review/convergence traceable to one acceptance model.

## No unresolved clarifications

The approved design and user decisions resolve all `NEEDS CLARIFICATION` items from the initial workflow.
