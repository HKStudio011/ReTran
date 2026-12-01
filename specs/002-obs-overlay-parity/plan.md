# Implementation Plan: Đồng bộ OBS overlay và tùy chọn bốn tick góc

**Branch**: `obs-overlay-parity` | **Date**: 2026-12-01 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `specs/002-obs-overlay-parity/spec.md`

## Summary

Sửa OBS bằng cách gửi frame dimensions và trạng thái tick trên cùng một session contract, sau đó map box theo content rect giữ tỷ lệ như native. `AppSettings.OverlayCornerTicks` được truyền qua `core.start`; Core phát cờ trong `frame.translated` để preview, App overlay và OBS dùng chung một nguồn state. Renderer OBS giữ payload mới nhất, map/clamp box, căn trái/trên và render lại khi resize; thay đổi setting chỉ áp dụng từ session tiếp theo.

Approved brainstorming design: `Docs/superpowers/specs/2026-12-01-obs-overlay-parity-design.md`.

## Technical Context

**Language/Version**: C# / .NET 10.0; JavaScript ES2015+ tương thích OBS CEF; Node.js 24 cho test không dependency

**Primary Dependencies**: ReTran.App/Core JSON-RPC hiện có, MAUI Blazor Hybrid, GDI+, SSE/HttpListener; không thêm package

**Storage**: `%LOCALAPPDATA%\ReTran\settings.json`; không thay đổi SQLite hoặc Core state files

**Testing**: xUnit v3 self-hosted runner, Node `node:test` + `vm`, browser harness thật, focused tests rồi full suite và Release build

**Target Platform**: Windows desktop và OBS Browser Source; không thêm Linux/Web host

**Project Type**: Desktop App + headless Core + static Browser Source overlay

**Performance Goals**: Giữ annotate ≤40 ms/khung ở benchmark 63 box; render chỉ theo SSE/resize, gom resize bằng một `requestAnimationFrame`

**Constraints**: TDD RED/GREEN; tick mặc định bật; cả ba bề mặt cùng giá trị trong một session; thay đổi setting chỉ áp dụng từ session tiếp theo; payload cũ dùng fallback an toàn; không thêm runtime style RPC; SpecKit là nguồn plan/tasks duy nhất

**Scale/Scope**: 4 file Core, 10 file App/renderer, một setting UI và các test liên quan; không tách RCL hoặc thay đổi OCR/translation

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

`.specify/memory/constitution.md` là template chưa điền nên không có constitution gate bổ sung. `AGENTS.md` vẫn bắt buộc: khảo sát CodeGraph trước thay đổi, TDD, giữ interface nhỏ, doc comments song ngữ cho public API, đo annotate budget, ghi rõ environment skips, implementation trên worktree và review trước PR.

**Post-design result**: PASS; không có Complexity Tracking. Contract mới là optional/defaulted nên không phá client cũ hoặc các positional constructor call hiện có.

## Review Focus

- Dimensions `0`, âm hoặc không phải finite number phải fallback, không tạo `NaN`/`Infinity` trong style — Node renderer tests.
- Box âm/vượt mép và box rỗng sau clamp phải có behavior giống native — Node geometry tests và `OverlayLayoutTests`.
- Malformed SSE phải giữ frame hợp lệ cuối; payload rỗng phải clear — Node renderer tests.
- Resize burst chỉ được giữ một callback và phải dùng payload hợp lệ mới nhất — Node renderer tests.
- Client/payload cũ và các positional record constructor cũ phải giữ behavior tick bật — optional/default contract tests và full C# suite.
- Đổi setting giữa session không được làm một bề mặt đổi trước hai bề mặt còn lại — `PipelineHostTests` và `PipelineControllerTests`.

## Project Structure

### Documentation (this feature)

```text
specs/002-obs-overlay-parity/
├── spec.md              # User stories, requirements và measurable outcomes
├── plan.md              # Technical plan này
├── research.md          # Root-cause evidence và quyết định
├── data-model.md        # Session/frame/setting fields và defaults
├── contracts/           # core.start, frame.translated và SSE contracts
├── quickstart.md        # RED/GREEN, browser và full verification
├── checklists/
│   └── requirements.md  # Spec quality checklist đã pass
└── tasks.md             # Generated bởi /speckit.tasks
```

### Source Code (repository root)

```text
ReTran.Core/Serve/
├── PipelineHost.cs          # Parse overlay.cornerTicks và truyền theo session
├── TranslateCycleSink.cs    # Phát cờ trên frame.translated và annotation snapshot
├── AnnotationSnapshot.cs    # Snapshot có CornerTicks mặc định true
└── FrameAnnotator.cs        # Điều kiện vẽ tick cho preview

ReTran.App/
├── Services/AppSettingsService.cs
├── Services/I18nStrings.cs
├── Components/Shared/SettingsPanel.razor
├── Core/PipelineController.cs
├── Core/OverlayState.cs
├── Services/OverlayWindow/
│   ├── OverlayLayout.cs
│   └── Win32OverlayHost.cs
├── Services/OverlayFeed/OverlayFeedServer.cs
└── wwwroot/overlay-feed/
    ├── overlay.js
    └── overlay.css

ReTran.Tests/
├── AppSettingsServiceTests.cs
├── PipelineControllerTests.cs
├── PipelineHostTests.cs
├── TranslateCycleSinkTests.cs
├── AnnotationSnapshotTests.cs
├── FrameAnnotatorTests.cs
└── Overlay/
    ├── OverlayLayoutTests.cs
    ├── Win32OverlayHostRenderTests.cs
    ├── OverlayFeedServerTests.cs
    └── overlay-renderer.test.cjs  # Node VM/DOM regression, không dependency
```

**Structure Decision**: Giữ project và renderer hiện có. Core là nguồn duy nhất của cờ tick theo session; App chỉ chuyển tiếp cờ, còn OBS nhận thêm dimensions qua SSE. Không tạo project, package hoặc runtime RPC mới.

## Complexity Tracking

Không có violation. Optional fields ở cuối record/constructor giữ tương thích source và JSON; Node test dùng built-in modules thay vì thêm test framework.
