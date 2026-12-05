# Thiết kế: Tách ReTran.UI thành Razor Class Library theo vertical slices

- Ngày: 2026-12-04
- Trạng thái: **Đã được user duyệt**
- Hướng đã chọn trước đó: **B — tách RCL từng bước**
- Phạm vi nền tảng: Windows MAUI host hiện tại; chỉ chuẩn bị tương thích cho host khác sau này

## 1. Intent và lý do

ReTran hiện giữ Razor components, frontend Vite và concrete application services trong cùng `ReTran.App`. Muốn có UI độc lập theo mẫu `D:\Code\template` nhưng vẫn giữ behavior, MAUI host và App/Core process separation hiện tại.

Mục tiêu là tạo một boundary rõ:

```text
ReTran.App (composition root + platform implementations)
    └──> ReTran.UI (Razor + frontend + UI contracts/DTOs + platform primitives)

ReTran.Core và ReTran.Updater giữ nguyên cách tham chiếu content, ReferenceOutputAssembly=false.
```

`ReTran.UI` không được reference `ReTran.App` hoặc `ReTran.Core`. UI contracts, DTOs và platform primitives nằm ngay trong `ReTran.UI`; assembly này không chứa dependency MAUI/EF/Win32.

## 2. Goals

- Toàn bộ Razor components và Vite frontend chuyển sang `ReTran.UI` theo các vertical slices có thể build/test sau từng bước.
- `ReTran.App` chỉ còn composition root, MAUI/Win32, EF/persistence, concrete services và platform adapters.
- Có `PlatformInfo` và `PlatformRenderModes` trong UI theo template, nhưng chỉ để tương thích.
- Giữ ES module, theme/language behavior, route/drawers/modals, setup lifecycle, update flow và overlay/OBS behavior.
- Publish self-contained có RCL assemblies và static assets đúng `_content/ReTran.UI`.
- Mỗi slice có regression và runtime smoke; không dựa chỉ vào “file có tồn tại”.

## 3. Non-goals và anti-goals

### Non-goals

- Không tạo Linux/WebAssembly/Blazor Server host và không thêm TFM mới.
- Không thêm `@rendermode` vào page hiện có hoặc hứa rằng Linux/Web đã chạy.
- Không làm Settings popup, Glass, wallpaper, OCR reconciliation hoặc tính năng PlayTranslate trong feature này.
- Không đổi namespace hàng loạt hoặc gộp hai `OcrModelInfo` khác nhau.
- Không thay đổi OCR, translation, setup answers, fresh-rerun/deletion lifecycle, overlay layout hay JSON-RPC contracts ngoài UI boundary.
- Không bỏ tracking `wwwroot/build` và không sửa CI/release để thêm Node ở feature này.

### Anti-goals

- Vòng reference `App → UI → App`.
- Hai singleton controller/state khác nhau do đăng ký concrete và interface theo kiểu tạo mới hai lần.
- RCL phụ thuộc MAUI, `RetranDbContext`, EF, `FilePicker`, `Process`, Win32, `SetupState` hoặc `SetupPaths`.
- Route biến mất trong giai đoạn chuyển tiếp hoặc static asset 404.
- Copy thủ công static assets của RCL vào App thay cho static-web-assets pipeline.
- Đổi IIFE/global JS của template làm hỏng `IJSObjectReference` và named exports hiện có.
- Đánh giá migration thành công chỉ bằng compile hoặc file presence mà không mở app/module thật.

## 4. Các cách đã cân nhắc

### A — Chỉ chia component trong `ReTran.App`

Ít việc nhất và rủi ro thấp, nhưng không đạt yêu cầu tách UI như template và không tạo khả năng dùng lại UI ở host khác sau này.

### B — Tách RCL theo vertical slices — **đã chọn**

Mỗi slice chuyển một phần độc lập, có build/test/runtime smoke. Contract được thêm theo nhu cầu thật của component, giảm rủi ro interface bloat và lỗi lớn khó review.

Trade-off: cần giữ transitional routing/DI trong nhiều bước và kỷ luật không để hai implementation lệch trong cùng giai đoạn.

### C — Chuyển toàn bộ Components + services một lượt

Ít trạng thái trung gian nhưng diff lớn, dễ tạo circular reference, mất route/state và rất khó review. Không chọn.

## 5. Project và namespace

### `ReTran.UI/Contracts` và `ReTran.UI/Platform`

- Không tạo project contracts riêng; chỉ tách ra khi một consumer thứ ba thật sự cần dùng chúng mà không nên reference toàn bộ UI.
- `ReTran.UI/Contracts` chứa UI-facing DTO/interfaces cần thiết; `ReTran.UI/Platform` chứa platform primitives.
- Các DTO hiện có được chuyển nguyên full namespace khi khả thi để giảm churn; contract mới dùng namespace `ReTran.UI.Contracts` hoặc namespace tương ứng đã chốt trong plan chi tiết.

### `ReTran.UI`

- `Microsoft.NET.Sdk.Razor`, `net10.0`, không `UseMaui`, không Windows TFM.
- Tham chiếu `Microsoft.AspNetCore.Components.Web` cùng phiên bản .NET 10 phù hợp và logging abstractions nếu component yêu cầu.
- `SupportedPlatform=browser` chỉ là analyzer metadata, không phải host WebAssembly.
- Không đặt `StaticWebAssetBasePath=/`.
- Có `InternalsVisibleTo("ReTran.Tests")` cho các internal helpers hiện được test.

### Namespace

- **Không đổi namespace C# hàng loạt trong migration.** Assembly mới là boundary; không trộn namespace modernization với RCL extraction.
- `ReTran.App/Components/**` chuyển sang `ReTran.UI/Components/**` với namespace Razor hiện có được giữ nếu không có lý do bắt buộc phải đổi.
- `ReTran.UI/Components/_Imports.razor` có using độc lập; `_Imports` không được kế thừa từ App.
- Static URL dùng assembly name `ReTran.UI`, nên là `_content/ReTran.UI` bất kể namespace type.

### Solution references

```text
ReTran.App      → ReTran.UI (assembly reference thật)
ReTran.UI       → không reference App/Core
ReTran.Tests    → App + Core + UI (direct references)
```

Không thêm metadata `ReferenceOutputAssembly=false`, `OutputItemType=Content` hoặc copy target của Core/Updater vào hai project mới.

## 6. Contract boundaries

Contracts được thêm theo slice, giữ tối thiểu. App implement và đăng ký forwarding tới cùng singleton.

### Pipeline/UI

Một UI-facing contract do `PipelineController` implement, tận dụng `IPipelineControl` khi phù hợp và chỉ thêm API Razor đang dùng:

- Run state/source/start/stop/list sources và events hiện có.
- OCR/LLM model/runtime/server methods mà Home, Settings và LlmStartupModal thực dùng.
- `LlmStartup`, `LlmStartupChanged`, `CancelLlmStartupAsync(long, ct)`.
- Error classification/constant cần cho UI; giữ alias hiện có trên `PipelineController` cho non-UI callers.

Không expose `ICorePeer`, process transport hoặc serialization seams.

### Read-only state/control seams

- Preview: `Latest`, `Changed`; không expose `Publish`.
- RunStats: Fps/box/translated counts và `Changed`.
- Overlay feed: `Port`, `Started`, `StartAsync`; giữ behavior “already started”.
- Floating menu: enable/disable.
- Overlay game: dùng lại `IOverlayToggle`, forward cùng `OverlayWindowService`.
- `IAppSettingsStore`: `Load`, `Update(Func<AppSettings,AppSettings>)`, `Changed`; không expose `Save` hay file path.

### Setup wizard

Một facade App-owned quanh `SetupCoordinator` và helper hiện có:

- **Slice 5 bắt đầu bằng gate tối thiểu** mà `Home` cần: `IsComplete`, `IsRunning`, `SkippedForSession` và `Changed` để giữ `PipelineGate.CanStartPipeline` và UI updates. Slice 6 mở rộng cùng facade thành full wizard contract.
- State/actions/flags/events mà SetupModal và Settings thực dùng.
- `NeedsSetup()` thay cho UI đọc `SetupState`/`SetupPaths`.
- Snapshot OCR/preselection được App tính lại mỗi lần mở màn hỏi; không cache installed state và không bỏ cheap startup probe.

Không chuyển `SetupState`, deletion journal, `SetupPaths`, `OcrCatalogDisplay` hoặc filesystem lifecycle vào Contracts.

### Update UI

Một facade quanh `UpdateFeature`, `IAppUpdateService`, `UpdateCheckService`, `UpdateCoordinator`:

- Version/feature state, release badge/check events, progress/failure/cancel events.
- Check once, start available update, cancel.
- Chỉ expose DTO tối thiểu cần hiển thị; không đưa toàn bộ download/verify/install API vào RCL.

### Profiles

- `IProfileStore` với đúng store methods và DTO hiện có.
- Một App-owned file adapter cho import JSON, export destination và mở export folder.
- `FilePicker`, `FileResult`, `DevicePlatform`, `Process.Start("explorer.exe")` không xuất hiện trong UI contract.

### DI identity

Mọi registration theo mẫu:

```csharp
builder.Services.AddSingleton<PipelineController>();
builder.Services.AddSingleton<IPipelineUi>(sp => sp.GetRequiredService<PipelineController>());
```

Không dùng `AddSingleton<IPipelineUi, PipelineController>()` song song với `AddSingleton<PipelineController>()`.

## 7. Platform compatibility

### Contracts

```text
ReTran.UI/Platform/
├── HostPlatform.cs
├── PlatformGroup.cs
├── RenderMode.cs
└── PlatformInfo.cs
```

- Enum có thể chứa Android/iOS/MacCatalyst/Windows/Linux/Server/WebAssembly như template; giá trị enum không hứa host tồn tại.
- `PlatformInfo` là static per-process, không lan sang `ReTran.Core.exe`.
- Windows host gọi `PlatformInfo.SetPlatform(HostPlatform.Windows)` trước `MauiApp.CreateBuilder()`, map từ `DevicePlatform.WinUI`.
- Unknown MAUI platform ném `NotSupportedException` như template.

### UI

`ReTran.UI/PlatformRenderModes.cs` map `RenderMode.Server/WebAssembly/Auto` sang built-in .NET render modes khi group là Blazor, và `null` khi MAUI/Hybrid.

- Không áp `@rendermode` cho page hiện có.
- Có tests cho Windows mapping, MAUI null và Blazor pass-through.
- Static mutable platform tests chạy trong một collection tuần tự để tránh nhiễu song song.

## 8. Frontend và static assets

### Chuyển sang UI

```text
ReTran.App/vite-project/**       → ReTran.UI/vite-project/**
ReTran.App/wwwroot/build/**      → ReTran.UI/wwwroot/build/**
```

- Giữ `formats: ['es']`, fixed `assets/main.js` và `assets/styles.css`.
- Giữ output được track để CI/release hiện tại không cần Node setup mới.
- `npm ci && npm run build` chạy từ `ReTran.UI/vite-project`.
- `JsInteropService` chuyển sang UI và dùng `./_content/ReTran.UI/build/assets/main.js` cho dynamic import.

### Giữ trong App

```text
ReTran.App/wwwroot/index.html
ReTran.App/wwwroot/app.css
ReTran.App/wwwroot/overlay-feed/**
ReTran.App/wwwroot/fonts/**
```

- `overlay-feed` do App tự đọc file, không phải Blazor static asset.
- Fonts giữ URL `/fonts/...` hiện có, tránh thay font loading ngoài phạm vi.
- Host `index.html` đổi Vite CSS/JS sang `_content/ReTran.UI/build/assets/...`.
- Không thêm `ReTran.UI.styles.css` nếu không có scoped CSS bundle thật.

### Transitional routing

Trong khi Routes còn ở App, Router quét cả App assembly và RCL assembly qua `AdditionalAssemblies` bằng một UI assembly marker. Khi Routes chuyển sang UI:

```razor
<Router AppAssembly="typeof(Routes).Assembly" ...>
```

Không còn dùng `typeof(MauiProgram).Assembly` trong RCL. `MainPage.xaml` trỏ `ComponentType` tới RCL Routes với `;assembly=ReTran.UI` tường minh.

## 9. Vertical slices và acceptance

Mỗi slice phải giữ app build được và có focused tests + runtime smoke phù hợp trước khi chuyển slice tiếp theo.

### Slice 1 — Nền RCL, platform và static assets

- Tạo hai projects/solution references, `_Imports`, UI assembly marker.
- Move Card/OverlayLayout, i18n/toast/JsInterop và pure helpers không phụ thuộc App.
- Move Vite/build output và đổi host/static URL, PlatformInfo/PlatformRenderModes.
- Transitional Router quét cả hai assemblies.
- Acceptance: theme/language và dynamic import hoạt động; routes cũ vẫn mở; publish có UI assembly và `_content` assets.

### Slice 2 — `UpdateModal` + `LoggingErrorBoundary`

- Thêm update facade tối thiểu; chuyển hai component đầu tiên có business contract.
- Acceptance: update progress/finalize/cancel và error boundary đúng behavior; Drawer/modal composition vẫn hoạt động.

### Slice 3 — `LlmStartupModal`

- Đổi parameter Pipeline sang UI contract; chuyển `LlmStartupInfo`/modal state.
- Acceptance: visible/dismiss/cancel đúng generation; không giữ modal sau khi startup kết thúc.

### Slice 4 — `ProfilesPanel`

- Tách profile store contract khỏi App file adapter.
- Acceptance: list/search/update/delete/export/import/mở folder dùng đúng EF store và MAUI adapter; UI không reference MAUI.

### Slice 5 — `Home`

- Thêm pipeline/settings/preview/stats/feed/toggle contracts và **setup gate tối thiểu** (`IsComplete`, `IsRunning`, `SkippedForSession`, `Changed`) ngay từ slice này.
- Acceptance: `/` source selection, start/stop gate, preview throttle, OBS URL, floating menu và overlay game giữ behavior; `Started==true` không start feed lần nữa.

### Slice 6 — `SetupModal`

- **Mở rộng setup gate ở Slice 5 thành full wizard facade/snapshot** trước khi chuyển markup.
- Acceptance: mọi wizard step, skip, rerun, preselection, deletion repair và artifact validation giữ nguyên; UI không đọc SetupState/filesystem trực tiếp.

### Slice 7 — `SettingsPanel` và `Pages/Settings.razor`

- Dùng lại pipeline/setup/update/settings contracts đã có.
- Acceptance: tất cả save/deferred behavior, OCR/LLM model operations, update, appearance và overlay tick setting hoạt động; `/settings` render trong RCL.

### Slice 8 — `MainLayout`, `NotFound`, `Routes`, `MainPage`

- Chuyển shell chỉ sau khi mọi child đã ở UI.
- Acceptance: `/`, `/settings`, `/not-found`, settings/profiles drawers và ba modal đều render từ RCL; App không còn Razor components cũ hoặc Router reference `MauiProgram`.

## 10. Testing và publish gates

- C# tests hiện có tiếp tục chạy trên App/Core implementation; thêm direct UI reference và `InternalsVisibleTo` tương đương.
- Platform mapping/render-mode tests và JS module path test dùng fake `IJSRuntime`.
- Brand asset tests cập nhật source paths từ App sang UI; các mirror sync tests không được trôi dữ liệu.
- Contract tests cho mọi facade mới, tập trung behavior thay vì chỉ compile interface.
- Runtime smoke sau mỗi slice vì repo không có bUnit route/DI tests: routes, drawers, modal, dynamic import và console errors.
- `Tools/Release/Test-ReleasePackage.ps1` bổ sung gate cho `ReTran.UI.dll`, host index và `_content/ReTran.UI/build/assets/{main.js,styles.css}` sau khi xác nhận layout publish thật.
- Chạy full C# suite, Node suite, frontend build và Release solution build ở cuối feature; ghi rõ environment skips.
- Smoke self-contained Release trên Windows: mở `/`, `/settings`, đổi theme/language, kiểm tra dynamic import và không còn request URL `build/assets/...` cũ.

## 11. Performance và an toàn

- Không thêm capture/OCR/IPC hay redraw nào; mọi thay đổi chỉ là assembly/DI/static-assets boundary.
- Forward cùng singleton để tránh duplicate state, subscriptions, native windows và Core connections.
- Không cache setup installed state và không làm UI poll thêm ngoài cadence hiện có.
- So sánh startup/module load và publish size trước/sau nếu có regression quan sát được; không suy ra hiệu năng chỉ từ assembly count.
- Không đổi performance evidence hiện có của OBS/annotator. Nếu có thay đổi render path ngoài dự kiến, dừng slice và mở defect riêng thay vì che bằng refactor.

## 12. Điều builder được phép quyết định

- Tên cụ thể của từng interface/DTO adapter theo pattern hiện có, miễn giữ đúng contract surface tối thiểu.
- Chia file contract theo feature hay theo type, miễn không tạo dependency ngược hoặc duplicate DTO.
- Chọn UI assembly marker và cách khai `AdditionalAssemblies` trong giai đoạn chuyển tiếp.
- Chọn smoke harness phù hợp nhất hiện có; không thêm dependency/browser framework mới chỉ để chứng minh UI.
- Sửa static-web-assets manifest bằng clean `obj` khi cần thiết, không thêm copy target thủ công thay cho Razor SDK.
