# Data Model: Fresh setup rerun

## `SetupState` (`setup.json`)

### Progress fields (reset)

- `Steps`: completed/failed step markers; fresh = `null`.
- `IsComplete`: fresh = `false`.
- `Version`: schema version; preserved at `1`.
- `BoundPath`: private save destination; preserved so `Save()` writes to the same file.

### Answer fields (reset to `null`)

- `Flavor`: OCR flavor, recalculated by system check.
- `Dets`, `ActiveDet`: det selections and active det.
- `Recs`, `ActiveRec`: rec selections and active rec.
- `Langs`, `ActiveLang`: legacy language selections and active language rec.
- `LlmModels`, `ActiveLlm`: LLM selections and active LLM.

`Langs = []` or `LlmModels = []` after answering means “asked, none selected”; `null` means “not asked”. The fresh factory uses `null` for every answer.

### Legacy migration fields (reset to `null`)

- `Language`, `Tiers`, `ActiveTier`, `ExtraLangs`.

These fields must be cleared or migration can recreate old answers on load.

## `AppSettings` (`settings.json`)

Unchanged by fresh setup. Used for current app behavior and for optional preselection in the wizard. Applying newly confirmed answers may update settings through existing Applying behavior, not through reset.

## `ModelDeletionIntent` (`model-deletion.json`)

Independent deletion state machine and rollback evidence. `ResolveDeletionBeforeSetupAsync()` must complete before fresh reset. Pending/unreadable intent prevents reset and preserves this journal; successful existing lifecycle code decides when to delete it.

## Artifact validation

| Artifact | Validation |
|---|---|
| OCR venv | `ReTran.OCR/.venv/Scripts/python.exe` exists. |
| OCR models | Selected det/rec/language models exist under `ReTran.OCR/models/official_models/<name>` and no `.partial` exists. |
| GGUF | `%LOCALAPPDATA%\ReTran\llm\models\<name>.gguf` exists and no `.partial` exists. |
| llama.cpp runtime | `llm/runtime/runtime.json` has valid `tag`/`flavor`, and `llm/runtime/<flavor>/<tag>/llama-server.exe` exists. |
| uv | `runtimes/win-x64/uv.exe` exists beside the app. |

Valid artifacts are reused. Only missing, invalid, or partial artifacts selected by fresh answers are downloaded/repaired.

## Run-scoped UI state

Fresh run clears stale `Error`, `_downloads`, and `_emaBps`, in addition to existing checklist/flavor-switch reset. It does not reset `settings.json`, artifacts, or deletion evidence.
