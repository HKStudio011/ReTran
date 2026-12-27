# Release 3 — Menu, Toast và Cache UI Đồng Bộ

> Implement with `subagent-driven-development` or `executing-plans`. Complete T011–T014 after Release 1; it may share integration review with Release 2 but must not depend on unreleased result-color fields.

**Goal:** Make floating-menu quick settings apply without a Core/model restart, keep app/menu/tray state synchronized from one source, move toast rendering above every shell modal, and bring the translation-cache UI into the current visual language.

**Architecture:** Existing owners remain: `PipelineController` for runtime, `OverlayWindowService`/`FloatingMenuService` for their toggles, and `AppSettingsService` for persisted values. Menu/Home actions call those owners and mirror their events. Quick settings that affect a session use Release 1's in-place replacement with rollback on failure. Toast moves out of `.rt-app`'s stacking context; Profiles keeps its store contract and only changes presentation.

## Tasks

### Task T011: Immediate quick settings and shared state

**Files:**
- Modify: `ReTran.App/Services/FloatingMenu/FloatingMenuService.cs`
- Modify: `ReTran.UI/Components/Pages/Home.razor`
- Modify: `ReTran.UI/Components/Shared/SettingsPanel.razor` only where a control must mirror runtime state
- Modify: `ReTran.App/Services/Tray/AppTrayActions.cs` and `TrayIconService.cs` only if a command still duplicates lifecycle logic
- Modify: `ReTran.UI/Services/I18nStrings.cs`
- Test: `ReTran.Tests/FloatingMenu/FloatingMenuServiceTests.cs`
- Test: `ReTran.Tests/Architecture/UiHomeContractTests.cs`
- Test: `ReTran.Tests/Tray/TrayIconServiceTests.cs`

**Consumes:** Release 1 `Runtime`, `ReplaceSourceAsync` and existing settings events.

- [ ] **Step 1: Write failing synchronization tests**

Require:
- Dst, Src, OCR FPS, capture FPS and merge-lines changes persist, then replace the current session with the same `ActiveSource` so Core/models are not restarted;
- replacement failure restores the previous persisted values and keeps the menu/status showing the session that is actually running;
- overlay and floating-menu toggles continue through their owning services and do not replace a session;
- Home quick Dst uses the same apply path as the menu;
- tray status and commands reflect `Runtime.Phase`, including Core exit;
- `SettingsStore.Changed` from any surface redraws/re-renders the others without writing a duplicate value.

- [ ] **Step 2: Run focused RED**

```powershell
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "FloatingMenuServiceTests" --filter-class "UiHomeContractTests" --filter-class "TrayIconServiceTests"
```

- [ ] **Step 3: Implement minimum apply/rollback path**

Add one private menu helper that captures the previous settings, persists the change, calls `ReplaceSourceAsync(Runtime.ActiveSource)` when a session exists, and restores the previous values on failure. Serialize menu-originated replacements so rapid stepper clicks cannot interleave. Home uses the controller path directly. Do not introduce a second settings cache.

- [ ] **Step 4: Run focused GREEN and runtime smoke**

Run the listed tests. Then change each quick setting while preview/full are running and verify Home, menu and tray show the same values/state; verify a failed apply rolls back and reports through the existing error line/toast path.

- [ ] **Step 5: Review and commit**

Commit only T011 files, e.g. `feat(menu): apply quick settings in place`.

### Task T012: Root-level toast stacking

**Files:**
- Modify: `ReTran.UI/Components/Layout/MainLayout.razor`
- Modify: `ReTran.UI/vite-project/src/css/deck.css`
- Test: `ReTran.Tests/Architecture/UiSettingsContractTests.cs` or a new focused `UiShellStackingTests.cs`
- Runtime smoke: existing Windows WebView harness/manual DOM check

- [ ] **Step 1: Write failing stacking regression**

Add a source/DOM contract test proving:
- `.rt-toasts` is rendered outside `.rt-app`, as a sibling of Settings/Profiles/What's New shells;
- its CSS stacking value is above every documented shell layer (recommended single token: `--rt-z-toasts: 100`);
- the toast stack remains `aria-live="polite"` and does not gain focus or capture pointer events outside each toast;
- Settings, Profiles, LLM startup, Setup and Update still keep their relative priority among themselves.

- [ ] **Step 2: Run focused RED**

```powershell
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "UiSettingsContractTests"
```

- [ ] **Step 3: Implement minimum stacking change**

Move the toast stack after the modal/sheet markup and outside `.rt-app`. Replace isolated z-index numbers with documented tokens for shell layers. Do not change toast lifetime, severity or notifier behavior. Regenerate tracked frontend assets.

- [ ] **Step 4: Run focused GREEN and runtime smoke**

Open Settings and Profiles, trigger an error toast, then trigger LLM startup/setup/update if fixtures allow. Verify the toast remains visible above each layer and Escape/focus behavior is unchanged.

- [ ] **Step 5: Review and commit**

Commit only T012 files, e.g. `fix(ui): render toasts above shell modals`.

### Task T013: Translation cache/profiles UI synchronization

**Files:**
- Modify: `ReTran.UI/Components/Shared/ProfilesPanel.razor`
- Modify: `ReTran.UI/Components/Layout/MainLayout.razor` only for the profiles shell wrapper
- Modify: `ReTran.UI/vite-project/src/css/deck.css`
- Modify: `ReTran.UI/Services/I18nStrings.cs` only if new labels are required
- Test: `ReTran.Tests/Architecture/UiProfileAdapterTests.cs`
- Test: `ReTran.Tests/ProfileStoreTests.cs` remains unchanged unless a contract regression is found

- [ ] **Step 1: Write failing visual/behavior contract tests**

Require:
- Profiles uses the same typography, spacing, buttons, inputs, cards, empty/error states and responsive rules as the new Settings shell;
- context selector, search, entry editing, two-step delete, export/import and open-folder actions keep current handlers and i18n keys;
- no store contract, cache key or session hint semantics changes;
- loading, empty, load-failure and action-failure states remain accessible.

- [ ] **Step 2: Run focused RED**

```powershell
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" --filter-class "UiProfileAdapterTests"
```

- [ ] **Step 3: Implement minimum presentation change**

Replace inline layout styles with shared deck classes/tokens. Keep the existing sheet/dialog behavior and `ProfilesPanel` state owner; do not duplicate cache logic in `MainLayout`. Preserve long-text wrapping and action confirmation windows.

- [ ] **Step 4: Run focused GREEN and runtime smoke**

Run profile tests and open Profiles from the topbar while Settings is closed/open. Verify search/edit/delete/export/import controls are reachable by keyboard and visually consistent in Light/Dark and narrow viewport.

- [ ] **Step 5: Review and commit**

Commit only T013 files, e.g. `feat(ui): align cache profiles with current shell`.

### Task T014: Final verification and release readiness

**Files:**
- Modify: `Docs/performance.md` only if Release 3 changes a measured path
- Modify: this `tasks.md`
- Review: full feature diff against `spec.md`, all three release plans and `tasks.md`

- [ ] Run focused T011–T013 tests.
- [ ] Run full C# suite with isolated TEMP/TMP and all applicable Node tests.
- [ ] Run `npm ci && npm run build` from `ReTran.UI/vite-project`; confirm tracked output changes are intentional.
- [ ] Run Release solution build.
- [ ] Run `git diff --check`; confirm no T032, worktree, push, tag, user settings, database or unrelated untracked doc changes.
- [ ] Perform SpecKit convergence manually: every FR/SC in `spec.md` maps to implemented behavior or an explicitly recorded blocker.
- [ ] Run one independent review of the complete feature; resolve Critical/Important findings before presenting release options.
- [ ] Present Release 1/2/3 status and let the user decide branching/merge/publish; do not push or create tags automatically.

## Release 3 Acceptance

- Quick settings from the floating menu and Home apply through the same owned path without restarting Core or reloading ready models; failure rolls back consistently.
- Home, floating menu and tray cannot display conflicting runtime/settings state.
- Toasts remain above Settings, Profiles and other shell modals without stealing focus.
- Translation-cache UI matches the current design while preserving all cache behavior.
- Full verification and convergence are recorded; release/publish remains a user decision.
