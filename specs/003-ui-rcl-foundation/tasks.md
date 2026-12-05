---
description: "Task list for ReTran.UI extraction"
---

# Tasks: Tách ReTran.UI theo vertical slices

**Input**: Design documents from `specs/003-ui-rcl-foundation/`

**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/, quickstart.md

**Tests**: TDD bắt buộc. Mỗi implementation task phải viết/chạy failing regression trước production change và ghi RED/GREEN evidence.

**Organization**: US1 tạo nền RCL/static assets, US2 chuyển feature components, US3 hoàn tất shell/publish.

## Phase 1: Setup

- [x] T001 Xác nhận branch/worktree, approved design và baseline `1197 total / 0 failed` cùng Node `36/36` trong `specs/003-ui-rcl-foundation/quickstart.md`; commit approved design và SpecKit artifacts, không sửa production code.

---

## Phase 2: Foundational — RCL và platform boundary

- [x] T002 Viết failing project-boundary/platform tests trong `ReTran.Tests/Architecture/UiProjectBoundaryTests.cs`, `ReTran.Tests/PlatformInfoTests.cs` và `ReTran.Tests/PlatformRenderModesTests.cs`; tests phải chứng minh project chưa tồn tại, Windows mapping, MAUI null, Blazor pass-through và static tests tuần tự.
- [x] T003 Tạo `ReTran.UI/ReTran.UI.csproj`, `ReTran.UI/UiAssembly.cs`, `ReTran.UI/Platform/*`, `ReTran.UI/PlatformRenderModes.cs` và `ReTran.UI/Components/_Imports.razor`; cập nhật `ReTran Project.slnx`, `ReTran.App/ReTran.App.csproj`, `ReTran.App/MauiProgram.cs`, `ReTran.Tests/ReTran.Tests.csproj` theo `data-model.md` cho `HostPlatform`, `PlatformGroup`, `RenderMode`, `PlatformInfo`; chạy T002 tests đến GREEN.
- [x] T004 Thêm transitional Router assembly scanning và UI contract smoke trong `ReTran.App/Components/Routes.razor` cùng `ReTran.Tests/Architecture/UiProjectBoundaryTests.cs`; giữ `/`, `/settings`, `/not-found` trong khi components còn ở App và chạy route smoke.

**Checkpoint**: `ReTran.App → ReTran.UI`, không `UI → App/Core`; platform compatibility chạy được và transitional routes không mất.

---

## Phase 3: User Story 1 - UI nền tảng chạy độc lập khỏi App (Priority: P1) 🎯 MVP

**Goal**: Frontend/static assets và pure UI services chạy từ RCL mà không đổi theme/ngôn ngữ/routes.

**Independent Test**: `npm run build` từ RCL, dynamic import đúng URL, route smoke và publish assets pass.

- [x] T005 [US1] Viết failing JS module-path/static asset regressions trong `ReTran.Tests/Services/JsInteropServiceTests.cs` và `ReTran.Tests/Branding/BrandAssetTests.cs`; chuyển `ReTran.App/vite-project` → `ReTran.UI/vite-project`, tracked `wwwroot/build`, `JsInteropService`, Card/OverlayLayout và pure UI helpers theo `data-model.md` cho `Static UI assets` mà không đổi ES format hoặc CI Node.
- [x] T006 [US1] Cập nhật `ReTran.App/wwwroot/index.html`, `ReTran.UI/Services/JsInteropService.cs` và `Tools/Release/Test-ReleasePackage.ps1` theo `contracts/README.md` cho `_content/ReTran.UI`; giữ `overlay-feed`/fonts trong App và chạy frontend build cùng publish asset gate.
- [x] T007 [US1] Chạy full C#/Node suites, runtime smoke theme/ngôn ngữ/routes/dynamic import và clean self-contained publish theo `specs/003-ui-rcl-foundation/quickstart.md`; commit US1 sau khi evidence sạch.

**Checkpoint**: US1 có thể demo độc lập; không còn request `build/assets/...` cũ và App vẫn chứa components nghiệp vụ qua transitional routing.

---

## Phase 4: User Story 2 - Các màn hình nghiệp vụ giữ nguyên behavior (Priority: P2)

**Goal**: Chuyển từng component với contract tối thiểu và cùng singleton implementation.

**Independent Test**: Từng component có focused regression và runtime smoke đúng workflow cũ.

- [x] T008 [US2] Viết failing update facade/modal regressions trong `ReTran.Tests/Update/UpdateUiContractTests.cs` và `ReTran.Tests/Update/*Tests.cs`; implement `ReTran.UI/Contracts/IUpdateUi.cs` theo `data-model.md` cho `Update UI facade.Version`, `Update UI facade.FeatureEnabled`, `Update UI facade.AvailableRelease`, `Update UI facade.CheckEvents`, `Update UI facade.ProgressFailureCancelEvents`, `Update UI facade.CheckOnceAsync`, `Update UI facade.StartAvailableUpdate` và `Update UI facade.CancelUpdate`; chuyển `UpdateModal.razor` và `LoggingErrorBoundary.razor` sang `ReTran.UI/Components`, forward cùng update services trong `ReTran.App/MauiProgram.cs`, rồi smoke progress/finalize/cancel.
- [x] T009 [US2] Viết failing LLM startup contract regressions trong `ReTran.Tests/LlmStartupModalStateTests.cs` và `ReTran.Tests/Architecture/UiProjectBoundaryTests.cs`; chuyển `LlmStartupModal.razor`, `LlmStartupInfo` và modal state sang RCL, đổi parameter Pipeline sang UI contract theo `data-model.md` cho `Pipeline UI contract.LlmStartup`, `Pipeline UI contract.LlmStartupChanged` và `Pipeline UI contract.CancelLlmStartupAsync(long, CancellationToken)`, giữ generation-scoped dismiss/cancel và DI identity.
- [x] T010 [US2] Viết failing profile adapter/store regressions trong `ReTran.Tests/ProfileStoreTests.cs` và `ReTran.Tests/Architecture/UiProfileAdapterTests.cs`; implement `ReTran.UI/Contracts/IProfileStore.cs` và `IProfileFileAdapter.cs` theo `data-model.md` cho `IProfileStore`, `IProfileFileAdapter`, chuyển `ProfilesPanel.razor`, để MAUI FilePicker/Explorer/export filesystem trong App adapter và smoke import/export/mở folder.
- [x] T011 [US2] Viết failing Home/setup-gate/pipeline regressions trong `ReTran.Tests/Architecture/UiHomeContractTests.cs` và `ReTran.Tests/PipelineControllerTests.cs`; thêm setup gate tối thiểu theo `data-model.md` cho `Setup wizard facade.IsComplete`, `Setup wizard facade.IsRunning`, `Setup wizard facade.SkippedForSession`, `Setup wizard facade.Changed`, `IAppSettingsStore.Load`, `IAppSettingsStore.Update`, `IAppSettingsStore.Changed`, `Pipeline UI contract.IPipelineControl`, `Read-only seams.Preview`, `Read-only seams.RunStats`, `Read-only seams.OverlayFeed`, `Read-only seams.FloatingMenu` và `Read-only seams.OverlayGame`; chuyển `Home.razor`, forward cùng singleton và smoke source start/stop, preview throttle, OBS URL, floating menu và overlay game.
- [x] T012 [US2] Viết failing full wizard facade regressions trong `ReTran.Tests/Setup/SetupCoordinatorTests.cs`, `ReTran.Tests/Setup/SetupModalStateTests.cs` và `ReTran.Tests/Architecture/UiSetupContractTests.cs`; mở rộng gate ở T011 theo `data-model.md` cho `Setup wizard facade.NeedsSetup()`, `Setup wizard facade.CoordinatorStateActions`, `Setup wizard facade.CoordinatorFlagsEvents` và `Setup wizard facade.PreselectionSnapshots` (App tính lại mỗi lần mở màn hỏi, không cache installed state); chuyển `SetupModal.razor`, giữ fresh rerun/deletion repair/preselection/artifact checks và smoke mọi wizard step mà UI không đọc SetupState/SetupPaths.
- [x] T013 [US2] Viết failing Settings regressions trong `ReTran.Tests/SettingsPanelSyncTests.cs` và `ReTran.Tests/Architecture/UiSettingsContractTests.cs`; chuyển `SettingsPanel.razor` và `Pages/Settings.razor` sang RCL, dùng lại pipeline/setup/update/settings contracts theo `data-model.md` và smoke save/deferred saves, OCR/LLM operations, update, appearance và overlay tick setting.

**Checkpoint**: Mọi feature components chạy từ RCL với behavior cũ; mỗi slice có build/test/runtime smoke và review riêng.

---

## Phase 5: User Story 3 - Shell và gói phát hành dùng thư viện UI (Priority: P3)

**Goal**: Hoàn tất MainLayout/Routes/MainPage và self-contained runtime.

**Independent Test**: App self-contained mở toàn bộ routes/drawers/modals từ RCL, không còn Razor/frontend build cũ trong App.

- [x] T014 [US3] Viết failing shell/router/root-component regressions trong `ReTran.Tests/Branding/BrandAssetTests.cs` và `ReTran.Tests/Architecture/UiProjectBoundaryTests.cs`; chuyển `MainLayout.razor`, `NotFound.razor`, `Routes.razor` sang RCL, cập nhật `ReTran.App/MainPage.xaml` theo `contracts/README.md` cho `AppAssembly=typeof(Routes).Assembly` và `;assembly=ReTran.UI`, rồi xóa transitional imports/components cũ không còn dùng.
- [x] T015 [US3] Cập nhật `Tools/Release/Test-ReleasePackage.ps1` và runtime smoke cho `ReTran.UI.dll`, `_content/ReTran.UI/build/assets/*`; clean self-contained publish và mở `/`, `/settings`, `/not-found`, drawers/modals, theme/ngôn ngữ, overlay-feed và fonts theo `specs/003-ui-rcl-foundation/quickstart.md`.
- [x] T016 [US3] Chạy full C# suite với isolated TEMP/TMP và `-maxThreads 4`, Node suite, `npm ci && npm run build` từ `ReTran.UI/vite-project`, Release solution build và package smoke theo `specs/003-ui-rcl-foundation/quickstart.md`; ghi rõ environment skips và warnings hiện có.
- [x] T017 [US3] Chạy `/speckit.converge` trên `specs/003-ui-rcl-foundation`, xử lý mọi gaps và hoàn tất independent whole-branch review trước khi trình bày integration options; không push mà chưa có user approval.

**Checkpoint**: Toàn bộ Razor/frontend ở RCL, App chỉ composition root/platform implementations; spec convergence và final review sạch.

---

## Dependencies & Execution Order

### Phase Dependencies

- **Phase 1 → Phase 2**: baseline sạch và approved design trước scaffold/tests.
- **Phase 2 → US1**: project boundary và transitional routing phải hoạt động.
- **US1 → US2**: RCL static assets và JS/DI nền phải ổn định.
- **US2**: T008/T009/T010 trước Home nếu muốn giảm contract cùng lúc; T011 tạo setup gate trước T012; T013 dùng lại contracts đã có.
- **US3**: chỉ chuyển MainLayout/Routes sau khi mọi child ở US2 đã ở RCL.

### Within Each Task

- Viết failing regression và xác nhận lỗi đúng trước production change.
- Không chuyển component tiếp theo nếu focused tests hoặc runtime smoke còn lỗi.
- Commit theo slice/logical increment; controller cập nhật canonical checkbox sau independent review.

### Parallel Opportunities

- Viết tests cho T008, T009 và T010 có thể chuẩn bị song song vì files khác nhau, nhưng implementation vẫn tuần tự để tránh DI/static churn.
- Các pure contract tests của T011 có thể chuẩn bị song song với T010; full wizard facade T012 phải đợi gate T011.

## Implementation Strategy

1. Hoàn tất Foundation và US1 để có một RCL chạy được với static assets và routes.
2. Chuyển từng feature component bằng contracts nhỏ, giữ cùng singleton và runtime smoke.
3. Hoàn tất shell/publish, full verification, convergence và independent review.
4. Migration `SettingsPanel.razor`/`Pages/Settings.razor` và việc giữ nguyên toàn bộ behavior Settings/appearance hiện có thuộc feature; không mở rộng sang redesign Settings popup, Appearance work mới (glass, wallpaper, display customization mới), PlayTranslate, Linux/Web host hoặc project Contracts riêng.
