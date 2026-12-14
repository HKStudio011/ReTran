# Implementation Plan: Settings modal, Appearance và What’s New

> **For agentic workers:** REQUIRED SUB-SKILL: `subagent-driven-development`; implement `tasks.md` task-by-task with TDD and independent review. Checkbox state in `tasks.md` is the only execution tracker.

**Branch**: `settings-appearance` (tạo từ `master` khi bắt đầu implementation; không tạo worktree) | **Date**: 2026-12-07 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `specs/004-settings-appearance/spec.md`

## Summary

Chuyển Settings sheet thành centered modal với một state owner và năm section navigable. Mở rộng `settings.json` bằng Appearance defaults tương thích, giữ stored theme preference và thêm App-owned wallpaper assets cùng CSS/native renderers dùng chung Glass + wallpaper. Preview/in-game/OBS nhận immutable style snapshot khi `core.start`; `PipelineController` tạo session-owned prepared wallpaper copy keyed bằng `AppearanceRevision`, được preprocess/cache ngoài frame loop, giữ cho late OBS reads và chỉ clip trong result pill. What’s New dùng local versioned content và App-owned last-seen state, tách khỏi UpdateModal.

Approved design: `Docs/superpowers/specs/2026-12-07-settings-appearance-design.md`.

## Technical Context

**Language/Version**: C# / .NET 10.0, Razor Components, TypeScript strict, JavaScript ES modules

**Primary Dependencies**: Existing MAUI Blazor Hybrid, `Microsoft.AspNetCore.Components.Web`, Microsoft JSInterop, System.Drawing.Common, Vite, Tailwind v4; không thêm package/dependency mới

**Storage**: Existing `%LOCALAPPDATA%\ReTran\settings.json`; new app-owned PNG assets/cache under `%LOCALAPPDATA%\ReTran\appearance\`; theme/language giữ WebView localStorage; không đổi SQLite/setup/deletion state

**Testing**: xUnit v3/MTP, existing Razor renderer harnesses, Node `node:test`, browser/runtime smoke, GDI+ golden fixtures, quiet-window performance harness

**Target Platform**: Windows MAUI host hiện tại + headless Core process + native Win32 overlay/menu + OBS Browser Source

**Project Type**: Desktop App + shared RCL + independent Core + native/loopback render surfaces

**Performance Goals**: Off + no wallpaper delta ≤5%; Core ba batch avg ≤40 ms @~60 box; App + Core delta ≤0,5 logical core @10 fps; native/WebView p95 ≤66,7 ms @15 fps; OBS p95 ≤100 ms @10 fps; 1080p memory delta ≤64 MB App + Core và ≤64 MB OBS

**Constraints**: UI không reference App/Core; không project/host/dependency mới; không bytes ảnh trong JSON-RPC/SSE; không arbitrary file serving; mỗi normalized/prepared/session-copy PNG ≤64 MiB, tối đa hai source variants/asset và chỉ current + previous session copies được resolver giữ; cleanup phải đợi scene/session/OBS references kết thúc; không true game/scene blur; không đổi geometry/font-fit/setup lifecycle; blur 8→4→2 phải qua toàn bộ gate

**Scale/Scope**: Năm Settings sections, bốn user stories, WebView + native menu + preview + in-game + OBS, một versioned What’s New flow

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

`.specify/memory/constitution.md` là template chưa điền. `AGENTS.md` là nguồn bắt buộc: CodeGraph trước thay đổi, user approval trước code edits, interfaces nhỏ, App/Core isolation, bilingual public docs, TDD, performance evidence, không cài package tùy ý, SpecKit là nguồn duy nhất và không tạo worktree trừ khi được yêu cầu.

**Pre-design result**: PASS. Design đã được user duyệt và builder-check không còn câu hỏi quan trọng.

**Post-design result**: PASS. Không có violation cần Complexity Tracking. App/Core có DTO riêng ở JSON boundary; App adapters giữ filesystem/Win32; không tạo shared project thứ ba.

## Global Constraints

- File cũ mặc định `AppearanceGlass=off`, strength 60, wallpaper null/Fill/25/blur candidate 8/fade true; không tự bật Frosted.
- Light/Dark/System chỉ áp WebView; stored preference được giữ nguyên và System chỉ là fallback khi chưa có preference. Preservation tests thuộc theme/UI layer; native menu và result surfaces giữ palette tối tương phản.
- Preview/in-game/OBS đổi style đồng loạt ở capture session tiếp theo; WebView/native menu preview ngay. Replace/remove giữa session không được thay/xóa active session copy và late OBS reads phải còn đúng wallpaper.
- Wallpaper chỉ clip trong native panel/chip và result pill; vùng ngoài pill alpha 0; không blur game/scene.
- PNG/JPEG tối đa 10 MB/4096×4096; app normalize thành app-owned PNG. `PipelineController` tạo immutable session copy ≤64 MiB keyed bằng `AppearanceRevision`; Core chỉ nhận read-only session-copy path. Resolver giữ current + previous copies và physical cleanup đợi scene/session/OBS references kết thúc.
- Không sửa `getViewportSize`, PlayTranslate, setup/deletion lifecycle hoặc release version chỉ để test What’s New.
- Subagent-driven TDD; mỗi task có RED đúng trước production change, GREEN sau implementation và review trước khi checkbox được controller đánh dấu.
- Không push hoặc công bố game + streaming/tổng RAM pass khi chưa có user approval/evidence.

## Review Focus

- **Settings draft và singleton lifecycle:** đổi tab không được remount/reset hoặc nhân request — pinned bởi modal/navigation tests và existing `UiSettingsContractTests`.
- **Wallpaper failure/atomicity/path safety:** malformed/oversized/missing assets và save failures phải giữ dữ liệu cũ; OBS/Core không được arbitrary file read; replace/remove không được xóa active session copy — pinned bởi store/wire/late-OBS endpoint tests.
- **Session và pixel parity:** mid-session edit, resize, paragraph/pill-grow và crop mapping không được làm preview/native/OBS lệch; current + previous session copies và deferred cleanup phải giữ late reads mà không mở unbounded retention — pinned bởi ownership tests, shared fixtures và golden render tests.
- **What’s New gate/version races:** capture/update từ tray, downgrade, no-content và persistence failure không được khóa/chồng dialog — pinned bởi pure state + MainLayout integration tests với fake versions.
- **Cache/allocation/performance:** Off không được thêm hot-path work; cache bounded theo revision/size và mọi blur công bố phải qua cùng gates — pinned bởi allocation tests và `Tools/Perf` evidence.

## Project Structure

### Documentation (this feature)

```text
specs/004-settings-appearance/
├── spec.md
├── plan.md
├── research.md
├── data-model.md
├── contracts/
│   ├── README.md
│   ├── appearance-ui.md
│   └── capture-appearance.md
├── quickstart.md
├── checklists/requirements.md
└── tasks.md
```

### Source Code (repository root)

```text
ReTran.UI/
├── Components/
│   ├── Layout/MainLayout.razor             # Settings/What’s New composition
│   ├── Pages/Settings.razor                # Deep-link → shell modal
│   └── Shared/
│       ├── SettingsPanel.razor              # Single settings state owner + sections
│       ├── SettingsModal.razor              # Dialog/rail/focus semantics
│       ├── AppearanceSection.razor          # New appearance controls/preview
│       └── WhatsNewModal.razor              # Local highlights + actions
├── Contracts/
│   ├── IAppSettingsStore.cs                 # Optional appearance/version fields
│   ├── IWallpaperStore.cs                   # Stream-based App adapter contract
│   └── IWhatsNewUi.cs                       # Current/last-seen/mark-seen
├── Services/
│   ├── AppearanceRules.cs                   # Defaults/sanitize/CSS mapping helpers
│   ├── I18nStrings.cs                       # vi/en navigation/appearance/highlights
│   ├── WhatsNewCatalog.cs                   # Local exact-version content
│   ├── WhatsNewModalState.cs                # Pure eligibility/version gates
│   └── JsInteropService.cs                  # Appearance/focus module calls
├── vite-project/src/
│   ├── css/deck.css + appearance.css        # Tokens/modal/glass/wallpaper
│   └── ts/theme-manager.ts + appearance-manager.ts + modal-focus.ts
└── wwwroot/
    ├── build/                               # Tracked regenerated assets
    └── whats-new/settings-appearance.svg    # Original local illustration

ReTran.App/
├── Core/
│   ├── OverlayState.cs                      # Frame + immutable appearance snapshot
│   └── PipelineController.cs                # Session-copy prepare/lease/snapshot/wire/next-session behavior
├── Services/
│   ├── AppSettingsService.cs                # Existing atomic persistence reused
│   ├── Appearance/
│   │   ├── AppWallpaperStore.cs             # Validate/import/source prepare + immutable session copies/retention
│   │   ├── WallpaperImage.cs                # Normalize + bounded blur preprocessing
│   │   ├── OverlayAppearanceSnapshot.cs     # App session DTO/sanitize
│   │   └── WallpaperRenderCache.cs          # Bounded content-size surfaces
│   ├── FloatingMenu/FloatingMenuRenderer.cs # Same material within panel/chip
│   ├── OverlayFeed/OverlayFeedServer.cs     # Metadata + safe wallpaper endpoint
│   ├── OverlayWindow/Win32OverlayHost.cs    # Pill clipping/render order
│   └── Update/AppWhatsNewUi.cs              # Full current version + settings marker
├── MauiProgram.cs                           # Same-singleton registrations
└── wwwroot/overlay-feed/
    ├── overlay.js                           # Validated appearance + crop mapping
    └── overlay.css                          # Wallpaper layer inside pill only

ReTran.Core/Serve/
├── OverlayAppearance.cs                     # Core-owned wire DTO/snapshot/cache
├── AnnotationSnapshot.cs                    # Session style hand-off
├── PipelineHost.cs                          # Parse core.start appearance
└── FrameAnnotator.cs                        # Off path + prepared pill rendering

ReTran.Tests/
├── Architecture/UiSettingsContractTests.cs
├── AppSettingsServiceTests.cs
├── SettingsPanelSyncTests.cs
├── Appearance/                              # Rules/store/native/session/What’s New
├── Overlay/                                 # Parity/feed/native/JS regressions
└── Services/JsInteropServiceTests.cs

Tools/Perf/                                  # Repeatable appearance measurements
Docs/performance.md                          # Evidence + limitations
```

**Structure Decision**: Chỉ thêm UI contracts cho platform operations thật sự cần. Filesystem/System.Drawing/Win32/HTTP serving ở App; Core giữ headless DTO/parser/renderer riêng. `SettingsPanel` vẫn state owner; `SettingsModal` chỉ shell/navigation/focus để tránh nhân bản business logic.

## Implementation Slices

1. **US1 modal shell:** T002 viết/chạy toàn bộ navigation/accessibility/draft/request-count regressions trước production modal T003; T004 chỉ GREEN/runtime/review, chưa đổi Appearance schema.
2. **US2 Appearance:** persistence/rules/source assets/WebView/native menu, giữ stored theme preference và có thể demo mà không Start.
3. **US3 result parity:** session wire + immutable revisioned session copies/current-previous retention/native/Core/OBS + late-read regressions và performance gates.
4. **US4 What’s New:** versioned content/pure gates/shell actions với fake versions.
5. **Polish:** full verification, performance record, review, security review và convergence.

Mỗi slice có independently testable deliverable và không mở slice tiếp theo khi focused checks còn fail.

## Complexity Tracking

Không có violation. Không điền bảng justification.
