# Implementation Plan: Tách ReTran.UI theo vertical slices

**Branch**: `ui-rcl-foundation` | **Date**: 2026-12-04 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `specs/003-ui-rcl-foundation/spec.md`

## Summary

Chuyển Razor components và Vite frontend sang một `ReTran.UI` Razor Class Library duy nhất, giữ App làm composition root và Core làm headless process. UI-facing contracts/DTOs và platform primitives nằm trong `ReTran.UI`, App implement/forward chúng tới cùng singleton. Tám vertical slices chuyển dần components với transitional routing và static-web-assets pipeline của Razor SDK. Migration `SettingsPanel`/`Pages/Settings` và việc giữ nguyên toàn bộ behavior Settings/appearance hiện có thuộc phạm vi; chỉ redesign Settings popup, Appearance work mới (glass, wallpaper, display customization mới) và host Linux/Web nằm ngoài phạm vi.

Approved design: `Docs/superpowers/specs/2026-12-04-ui-rcl-foundation-design.md`.

## Technical Context

**Language/Version**: C# / .NET 10.0, Razor Components, TypeScript strict, JavaScript ES modules

**Primary Dependencies**: MAUI Blazor Hybrid, Microsoft.AspNetCore.Components.Web, Vite, Tailwind v4, Microsoft JSInterop; không thêm dependency ngoài RCL requirements

**Storage**: Existing `%LOCALAPPDATA%\ReTran` settings/database/files; không thay đổi storage schema

**Testing**: xUnit v3, Node `node:test`, focused contract tests, runtime smoke, clean self-contained publish smoke

**Target Platform**: Windows MAUI host hiện tại; chỉ compatibility metadata cho host khác sau này

**Project Type**: Desktop App + shared Razor UI library + independent headless Core

**Performance Goals**: Không thêm capture/OCR/IPC/redraw; không duplicate singleton/subscriptions/native windows; giữ cadence hiện có

**Constraints**: Không tạo `ReTran.Contracts`; UI không reference App/Core; giữ ES module và tracked output; không đổi CI Node; giữ overlay-feed/fonts trong App; setup gate trước Home; SpecKit là nguồn duy nhất

**Scale/Scope**: Một project RCL mới, tám vertical slices, UI contracts theo nhu cầu, solution/test/release-gate updates

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

`.specify/memory/constitution.md` là template chưa điền. `AGENTS.md` vẫn bắt buộc: CodeGraph trước thay đổi, TDD, interfaces nhỏ, doc comments song ngữ, không cài package tùy ý, ghi rõ environment skips, implementation trên worktree và independent review trước merge.

**Post-design result**: PASS. Một project RCL là cấu trúc tối thiểu đáp ứng yêu cầu; project Contracts riêng bị loại vì chưa có consumer thứ ba.

## Review Focus

- **Duplicate singleton/state**: concrete và interface phải resolve cùng instance — DI contract tests và runtime smoke tại mỗi slice.
- **Route loss trong chuyển tiếp**: Router phải quét cả App và UI trước khi Routes chuyển — route smoke `/`, `/settings`, `/not-found` sau mỗi component move.
- **Static manifest/module stale**: phải dùng `_content/ReTran.UI` và cùng module cache — JS path tests, frontend build, clean publish và browser console checks.
- **Home thiếu setup gate**: gate tối thiểu phải có trước Slice Home — `PipelineGate` tests và Home start/stop smoke.
- **Platform leaks vào RCL**: FilePicker/Process/EF/Win32/SetupState phải ở App adapter — project dependency checks và Profiles/Setup contract tests.
- **Static PlatformInfo song song**: platform tests phải tuần tự để tránh nhiễu shared state — collection configuration và full-suite verification.

## Project Structure

### Documentation (this feature)

```text
specs/003-ui-rcl-foundation/
├── spec.md              # User stories và acceptance outcomes
├── plan.md              # Technical plan này
├── research.md          # Decisions và rejected alternatives
├── data-model.md        # Contracts/DTOs/platform entities
├── contracts/           # Project/DI/routing/static-assets contracts
├── quickstart.md        # RED/GREEN và full verification guide
├── checklists/
│   └── requirements.md  # Spec quality checklist đã pass
└── tasks.md             # Generated bởi /speckit.tasks
```

### Source Code (repository root)

```text
ReTran.UI/                       # Project RCL duy nhất được tạo
├── ReTran.UI.csproj
├── Components/                  # Components chuyển dần từ App
├── Contracts/                   # UI-facing interfaces + DTOs theo slice
├── Platform/                    # HostPlatform, PlatformGroup, RenderMode, PlatformInfo
├── PlatformRenderModes.cs
├── Services/                    # JsInterop và pure UI services/helpers
├── vite-project/                # Vite + TS + Tailwind chuyển từ App
└── wwwroot/build/               # Tracked ES module + CSS

ReTran.App/
├── Components/                  # Chỉ phần chưa chuyển; rỗng ở Slice 8
├── MainPage.xaml                # RootComponent → RCL Routes ở Slice 8
├── MauiProgram.cs               # Platform init + DI forwarding
├── Services/                    # Concrete implementations/adapters ở lại App
└── wwwroot/
    ├── index.html               # Vite URLs → _content/ReTran.UI
    ├── overlay-feed/            # Giữ nguyên
    └── fonts/                   # Giữ nguyên

ReTran.Tests/                    # Direct UI reference + contract/platform tests
Tools/Release/Test-ReleasePackage.ps1
```

**Structure Decision**: Một RCL chứa cả UI contracts và presentation để tránh project thứ ba không cần thiết. Core/Updater references giữ nguyên content-only; App chỉ thêm assembly reference tới UI.

## Complexity Tracking

Không có violation. Một project mới là yêu cầu trực tiếp. Không tách Contracts, không tạo host mới, không thêm DI framework hay UI framework thay thế.
