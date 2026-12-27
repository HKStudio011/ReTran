---
description: "Canonical task tracker for Runtime Control và Result Experience"
---

# Tasks: Runtime Control và Result Experience

**Input:** [spec.md](spec.md), [plan.md](plan.md) and the three approved release plans in this directory.

**Execution rule:** This file is the only checkbox tracker. Each task's exact files, interfaces, RED/GREEN commands, review and commit steps live in the linked release plan. Do not create a competing Superpowers plan.

**Current status:** Implementation and task verification complete (T001–T014); final whole-branch review completed with all pre-merge findings addressed at HEAD `8f4402c`. T032 from feature 005 remains open and out of scope.

## Release 1 — Runtime lifecycle và session replacement

Plan: [release-1-runtime-lifecycle.md](release-1-runtime-lifecycle.md)

- [x] T001 Core preview, warmup and replace session — add mode-aware `core.start`, `core.session.replace`, asynchronous OCR warmup readiness and preview session lifecycle with focused `PipelineHostTests` RED/GREEN.
- [x] T002 App runtime state owner and actions — add `PipelineRuntimeSnapshot`, `RuntimeChanged`, StartCore/Run/Pause/Restart/ReplaceSource, keep legacy `StartAsync` compatible, and cover controller races/rollback.
- [x] T003 Home controls and source replacement — replace the single Start/Stop toggle with phase-driven controls and route source changes through `ReplaceSourceAsync`.
- [x] T004 Floating menu and tray synchronization — add runtime control zones, subscribe to the shared snapshot, route source changes/actions through the controller and remove duplicated tray lifecycle semantics.
- [x] T005 Release 1 verification gate — focused tests, full C#/Node/frontend/Release builds, runtime lifecycle evidence and diff review.

**Release 1 exit:** Start reaches preview without OCR; Run/Pause/Restart replace sessions without Core/model restart; Home, menu and tray share one state; source replacement works from both surfaces or fails with preserved state.

## Release 2 — Result box ổn định và bám game

Plan: [release-2-result-presentation.md](release-2-result-presentation.md)

- [x] T006 Measurement baseline and threshold evidence — build the deterministic 20–30 frame jitter harness and record raw/normalized/stabilized numbers before fixing constants.
- [x] T007 Stabilizer and Core composer seam — implement session-scoped `IResultFrameComposer`, track matching, smoothing, grace/snap rules and wire it before `TranslateCycleSink`.
- [x] T008 Game style sampling and setting — implement contrast-safe background/foreground sampling, bounded track cache, `ResultGameStyle` persistence and VI/EN Settings toggle.
- [x] T009 Full-cover rendering on all surfaces — cover the exact stable OCR box in Core preview, Win32 overlay and OBS, with optional colors and compatible old payloads.
- [x] T010 Release 2 parity and performance gate — cross-surface fixtures, jitter/color/performance evidence, full suites and explicit environment blockers.

**Release 2 exit:** Full-cover boxes are stable and consistent across all surfaces; adaptive colors are optional and safe; measured jitter/performance gates are recorded.

## Release 3 — Menu, toast và cache UI đồng bộ

Plan: [release-3-shell-sync.md](release-3-shell-sync.md)

- [x] T011 Immediate quick settings and shared state — apply Dst/Src/OCR FPS/capture FPS/merge changes in place with rollback; keep overlay/menu toggles on their owning services and tray/Home synchronized.
- [x] T012 Root-level toast stacking — move `.rt-toasts` outside `.rt-app`, define documented shell z tokens and prove toast visibility above Settings/Profiles/other modals without focus theft.
- [x] T013 Translation cache/profiles UI synchronization — restyle Profiles with current deck tokens/components while preserving store contract, actions and accessibility.
- [x] T014 Final verification and release readiness — full suites, frontend/Release builds, manual SpecKit convergence, independent review and user-controlled release decision.

**Release 3 exit:** Quick settings apply without Core/model restart, shell state cannot drift, toast remains above dialogs, cache UI matches the new design, and convergence/review are complete.

## Cross-release constraints

- [ ] No T032 execution or completion claim.
- [ ] No worktree, push, tag or release publication without explicit user approval.
- [ ] TDD RED evidence before each production change; skipped environment tests are never counted as passes.
- [ ] Public API/docs and VI/EN strings updated with behavior.
- [ ] Generated frontend assets rebuilt when source CSS/TS/JS changes.
- [ ] Unrelated untracked documents remain untouched.
