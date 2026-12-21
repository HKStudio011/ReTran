# Runtime Control và Result Experience Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use `subagent-driven-development` or `executing-plans` to implement `tasks.md` task-by-task. SpecKit is the sole spec/plan/task source; do not create a competing Superpowers plan.

**Goal:** Deliver three independently testable releases: shared runtime lifecycle with in-place session replacement; stable full-cover result boxes with optional game-matched colors; and synchronized menu/toast/cache UI.

**Architecture:** `PipelineController` remains the single App-side runtime state owner and exposes one runtime snapshot/actions to Home, floating menu and tray. Core gains preview/full session modes and warmup readiness while the process and loaded models stay alive. Result boxes are stabilized and styled once in Core before `TranslateCycleSink` publishes the shared snapshot, so preview, native overlay and OBS consume the same geometry/color contract.

**Tech Stack:** C#/.NET 10, MAUI Blazor Hybrid/Razor, Win32/GDI+, System.Drawing.Common, JSON-RPC, Vite/TypeScript/CSS, xUnit v3, Node `node:test`.

**Spec:** [spec.md](spec.md) — approved 2026-12-21.

**Release plans:**
- [Release 1 — Runtime lifecycle và session replacement](release-1-runtime-lifecycle.md)
- [Release 2 — Result box ổn định và bám game](release-2-result-presentation.md)
- [Release 3 — Menu, toast và cache UI đồng bộ](release-3-shell-sync.md)

## Global Constraints

- T032 của `specs/005-fullscreen-hook-d3d11` remains open and out of scope; do not run, mark complete or claim game+streaming acceptance.
- Work on branch `runtime-control-result-experience` from current `master`; do not create a worktree. Do not push without explicit user approval.
- TDD is mandatory: focused RED first, minimum production change, focused GREEN, runtime smoke where behavior crosses processes/UI, then review and commit only named files.
- Keep App/Core isolation and `ReTran.UI` RCL boundary. UI does not reference App/Core concrete services; Core does not open the App database.
- No new package/dependency. Reuse existing JSON-RPC, GDI+, CSS, settings, overlay and test patterns.
- Public C# APIs use bilingual English/Vietnamese XML documentation. New UI strings exist in both VI and EN.
- Preserve translation cache semantics, setup/deletion lifecycle, OCR engine behavior and existing appearance/wallpaper ownership.
- Performance gates remain: annotate ≤40 ms/frame at ~60 boxes; UI/overlay throttling unchanged; stabilization and color sampling must be measured, not assumed cheap.
- Generated `wwwroot/build` assets are tracked and regenerated when frontend source changes.
- Untracked docs outside this feature remain untouched. Never stage `bin/obj`, test output, user settings or databases.

## Review Focus

- **Lifecycle races:** double Start/Run/Pause/Restart, stale LLM/warmup generations, Core exit during action, and replacement failure must not leave phantom running state or unload models unnecessarily. Owner: Release 1 T001–T005; tests in `PipelineHostTests`, `PipelineControllerTests`, `FloatingMenuServiceTests`, `UiHomeContractTests`.
- **Preview without OCR:** preview session must emit annotated frames while sidecar OCR is not invoked; Run/Pause must switch modes without restarting Core or reloading an already-ready model. Owner: Release 1 T001–T003.
- **Source replacement from both surfaces:** selecting a window in Home or floating menu must replace the active session and preserve hook consent/permit rules; failure keeps or restores a usable previous session. Owner: Release 1 T003–T005.
- **Result geometry/color drift:** raw detector jitter, duplicate text, moving UI, gradient/low-contrast backgrounds and adaptive-style fallback must not produce flicker, unreadable text or per-surface mismatch. Owner: Release 2 T006–T010.
- **Shell state and stacking:** Home/menu/tray must mirror one runtime/settings source; toast must remain above Settings/Profiles/LLM/Setup modals without stealing focus; Profiles restyle must preserve cache behavior. Owner: Release 3 T011–T014.

## Project Structure

### Documentation (this feature)

```text
specs/006-runtime-control-result-experience/
├── spec.md
├── plan.md
├── release-1-runtime-lifecycle.md
├── release-2-result-presentation.md
├── release-3-shell-sync.md
└── tasks.md
```

### Source files by responsibility

```text
ReTran.UI/
├── Contracts/
│   ├── IPipelineControl.cs              # runtime snapshot + lifecycle actions
│   ├── IPipelineUi.cs                   # UI-facing extension only where needed
│   ├── IAppSettingsStore.cs             # ResultGameStyle setting
│   └── PipelineRuntimeState.cs          # new phase/session-mode snapshot
├── Components/
│   ├── Pages/Home.razor                 # start/run/pause/restart/stop + source replacement
│   ├── Layout/MainLayout.razor          # root-level toast stack and status sync
│   └── Shared/
│       ├── SettingsPanel.razor          # game result style toggle
│       └── ProfilesPanel.razor          # cache UI restyle, same behavior
└── vite-project/src/css/
    ├── deck.css                         # toast/profiles stacking and visual tokens
    └── appearance.css                   # existing material tokens, unchanged ownership

ReTran.App/
├── Core/
│   ├── PipelineController.cs            # single runtime state owner/actions
│   └── OverlayState.cs                  # optional result style per box
├── Services/
│   ├── FloatingMenu/                    # runtime controls, live settings, shared state
│   ├── OverlayFeed/OverlayFeedServer.cs # style metadata to OBS
│   ├── OverlayWindow/                   # full-cover native rendering
│   └── Tray/                            # tray actions/status from same controller
└── MauiProgram.cs                       # same-singleton registrations only if contract grows

ReTran.Core/
├── Serve/
│   ├── PipelineHost.cs                  # preview/full session modes, warmup readiness, replace
│   ├── Results/                         # new stabilizer + game style sampler module
│   ├── TranslateCycleSink.cs            # publish enriched stable boxes
│   ├── AnnotationSnapshot.cs            # optional background/text colors
│   ├── FrameAnnotator.cs                # full-cover preview rendering
│   └── BoxAnnotationStyle.cs            # shared full-cover geometry helpers
└── Cli/OcrLoop.cs                       # optional result composer seam with frame access

ReTran.Tests/
├── PipelineHostTests.cs
├── PipelineControllerTests.cs
├── FloatingMenu/
├── Overlay/
├── Architecture/
├── Results/                             # new stabilizer/sampler tests
└── FrameAnnotatorTests.cs / TranslateCycleSinkTests.cs
```

**Structure Decision:** Result stabilization lives in one Core module because only Core owns the captured frame and the shared snapshot seam. App/UI modules consume the resulting contract instead of duplicating tracking or color logic. Runtime state remains in `PipelineController`; no second controller/service is introduced.

## Execution Contract

1. Implement one release plan at a time; do not start the next release while its predecessor has focused failures.
2. Every task follows RED → minimum GREEN → focused regression → review → commit.
3. Runtime smoke is required for lifecycle, source replacement, preview and result rendering; code-reading alone is not completion evidence.
4. Before declaring a release complete: full C#/Node suites as applicable, frontend build, Release solution build, `git diff --check`, and `Docs/performance.md` update when rendering/stabilization changes hot-path cost.
5. Skipped OCR environment tests are not passes. Record blockers rather than weakening assertions.
