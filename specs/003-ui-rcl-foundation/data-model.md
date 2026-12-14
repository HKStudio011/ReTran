# Data Model: ReTran.UI contracts

## Platform primitives

### `HostPlatform`

Enum tương thích template: `Android`, `Ios`, `MacCatalyst`, `Windows`, `Linux`, `Server`, `WebAssembly`. Giá trị không khẳng định host tồn tại.

### `PlatformGroup`

`Maui` hoặc `Blazor`. `PlatformInfo.SetPlatform` map Android/iOS/MacCatalyst/Windows/Linux → `Maui`; Server/WebAssembly → `Blazor`.

### `RenderMode`

`Server`, `WebAssembly`, `Auto`. `PlatformInfo.ResolveRenderMode` trả null trên MAUI và giữ intent trên Blazor. `PlatformRenderModes` map sang built-in `IComponentRenderMode` tương ứng.

### `PlatformInfo`

- `Group`: platform group hiện tại.
- `Platform`: concrete host hoặc null trước đăng ký.
- Static per-process; Windows MAUI set `HostPlatform.Windows` từ `DevicePlatform.WinUI` trước `MauiApp.CreateBuilder()`.
- Static tests chạy trong một collection tuần tự.

## `IAppSettingsStore`

- `Load()`: trả `AppSettings` hiện tại.
- `Update(Func<AppSettings,AppSettings>)`: atomic update theo service hiện có.
- `Changed`: event sau save/update thành công.
- Không expose `Save`, file path hoặc serialization helpers.

## Pipeline UI contract

Do `PipelineController` implement và forward cùng singleton:

- `IPipelineControl` hiện có: run state/source/start/stop/list sources/events.
- OCR: `ListOcrModelsAsync`, `DownloadOcrModelAsync`, `ApplyOcrPairIfIdleAsync`, `GetOcrConfigSchemaAsync`, `SetOcrConfigAsync`.
- LLM: `ListLlmModelsAsync`, `DownloadLlmModelAsync`, `SetLlmModelAsync`, `GetLlmRuntimeStatusAsync`, `CheckLlmRuntimeAsync`, `DownloadLlmRuntimeAsync`, `GetLlmServerStatusAsync`.
- Startup: `LlmStartup`, `LlmStartupChanged`, `CancelLlmStartupAsync(long, CancellationToken)`.
- UI error classification/constants cần cho Home; alias hiện có trên `PipelineController` giữ nguyên cho non-UI callers.

DTOs chuyển theo slice: `SourceSelection`, `MonitorInfo`, `WindowInfo`, `OcrModelInfo`, `OcrParamSpec`, `OcrConfigSetResult`, `LlmModelInfo`, `LlmRuntimeStatusInfo`, `LlmRuntimeCheckInfo`, `LlmServerStatusInfo`, `LlmStartupInfo`, `PreviewFrame`. Hai `OcrModelInfo` khác nhau không được gộp.

## Read-only seams

- Preview: `Latest`, `Changed`; không `Publish`.
- RunStats: Fps/box/translated counts và `Changed`.
- Overlay feed: `Port`, `Started`, `StartAsync`; `Started==true` không start lại.
- Floating menu: enable/disable.
- Overlay game: existing `IOverlayToggle.IsEnabled/SetEnabled`, forward cùng `OverlayWindowService`.

## Setup wizard facade

### Gate tối thiểu cho Home

- `IsComplete`
- `IsRunning`
- `SkippedForSession`
- `Changed`

Có trước Slice Home và vẫn là một phần của full facade.

### Full wizard surface

- Coordinator state/actions/flags/events mà SetupModal và Settings dùng.
- `NeedsSetup()` thay cho UI đọc `SetupState`/`SetupPaths`.
- Snapshot OCR/preselection được App tính lại mỗi lần mở màn hỏi; không cache installed state.
- Không expose SetupState, deletion journal, SetupPaths, OcrCatalogDisplay hoặc filesystem lifecycle.

## Update UI facade

- Version và feature-enabled state.
- Available release/badge/check events.
- Update progress/finalize/failure/cancel events.
- `CheckOnceAsync`, start available update và cancel.
- Chỉ expose release DTO tối thiểu cần hiển thị; không expose toàn bộ download/verify/install API.

## Profiles

### `IProfileStore`

`GetContextsAsync`, `GetEntriesAsync`, `UpdateEntryAsync`, `DeleteEntryAsync`, `DeleteContextAsync`, `ExportAsync`, `ImportAsync` và các DTO hiện có (`ProfileContextInfo`, `ProfileEntryInfo`, `ProfileImportResult`).

### `IProfileFileAdapter`

- Chọn JSON để import và đọc nội dung.
- Chọn/tạo export destination và ghi nội dung.
- Mở export folder.

App implement bằng MAUI FilePicker/filesystem/Explorer; MAUI types không xuất hiện trong UI contract.
