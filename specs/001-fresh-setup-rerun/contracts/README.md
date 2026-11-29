# Contracts: Fresh setup rerun

No new external API or wire format is introduced.

## Internal factory contract

`internal SetupState CreateFreshForRerun()`

- Returns a new `SetupState` bound to the current `BoundPath`.
- Keeps `Version = 1`.
- Sets `Steps = null` and `IsComplete = false`.
- Sets every answer, active choice, flavor and legacy migration field to `null`.
- Does not read or mutate `settings.json`, `model-deletion.json`, or artifacts.

## Rerun contract

`SetupCoordinator.StartAsync(force: true, CancellationToken ct = default)`

1. Runs deletion repair first; unresolved repair returns without reset. Successful repair/rollback may reconcile `settings.json` before fresh reset through the existing deletion lifecycle; fresh reset itself does not write settings.
2. Replaces and saves fresh setup state before system check.
3. Clears stale run-scoped error/download/EMA state.
4. Visits every question once; existing settings/catalog preselection remains available but cannot bypass questions.
5. Reuses valid same-version artifacts and downloads/repairs missing, invalid, or partial artifacts selected during this run. A valid but outdated llama.cpp runtime may still update when `current != latest` through the existing runtime lifecycle.
6. Writes newly confirmed wizard answers to settings at Applying, then persists new completion state; later non-force launch goes to `Done` only when artifacts remain valid.

The public method signature and all non-force resume semantics remain unchanged.
