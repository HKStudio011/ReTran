# Contracts: ReTran.UI foundation

## 1. Project boundary

```text
ReTran.App → ReTran.UI
ReTran.UI  ↛ ReTran.App / ReTran.Core
ReTran.Tests → ReTran.App + ReTran.Core + ReTran.UI
```

- `ReTran.UI` là `Microsoft.NET.Sdk.Razor`, `net10.0`, không `UseMaui`, không Windows TFM và không `StaticWebAssetBasePath=/`.
- `SupportedPlatform=browser` chỉ là analyzer metadata.
- Core/Updater giữ `ReferenceOutputAssembly=false` và content copy hiện có; UI là assembly reference thật.
- Không tạo `ReTran.Contracts` trong feature này.

## 2. DI identity

Mọi UI-facing interface do App đăng ký bằng forwarding:

```csharp
builder.Services.AddSingleton<PipelineController>();
builder.Services.AddSingleton<IPipelineUi>(sp => sp.GetRequiredService<PipelineController>());
```

Không được tạo concrete singleton thứ hai cho interface. Read-only seams không expose mutating operations ngoài nhu cầu UI.

## 3. Transitional routing

Trong khi `Routes.razor` còn ở App:

- `AppAssembly` là App assembly.
- `AdditionalAssemblies` chứa UI assembly thông qua một UI assembly marker.

Khi Routes chuyển sang UI:

```razor
<Router AppAssembly="typeof(Routes).Assembly" NotFoundPage="typeof(Pages.NotFound)">
```

`MainPage.xaml` tạo root `ReTran.UI` Routes bằng namespace hiện có kèm `;assembly=ReTran.UI`. Không còn Router reference `MauiProgram`.

## 4. Static assets

- Vite output: `ReTran.UI/wwwroot/build/assets/main.js` và `styles.css`, tiếp tục được track.
- Host index dùng `_content/ReTran.UI/build/assets/{main.js,styles.css}`.
- Dynamic import dùng `./_content/ReTran.UI/build/assets/main.js`.
- Giữ `formats:['es']`; không đổi IIFE, copy thủ công hay thêm CI Node setup.
- `overlay-feed` và fonts ở lại App với loading behavior hiện có.

## 5. Platform

`PlatformInfo.SetPlatform(HostPlatform.Windows)` được gọi trước `MauiApp.CreateBuilder()` bằng mapping `DevicePlatform.WinUI`.

- MAUI/Hybrid → render mode null.
- Blazor Server/WASM intents → built-in Server/WebAssembly/Auto modes tương ứng.
- Không thêm host hoặc `@rendermode` cho page hiện có.

## 6. Setup/Home ordering

Gate tối thiểu (`IsComplete`, `IsRunning`, `SkippedForSession`, `Changed`) phải tồn tại trước Home. Slice SetupModal mở rộng cùng facade, không tạo contract riêng không tương thích.

## 7. Publish gate

Sau khi xác nhận publish layout thật, `Tools/Release/Test-ReleasePackage.ps1` kiểm tra:

- `ReTran.UI.dll`
- host `wwwroot/index.html`
- `wwwroot/_content/ReTran.UI/build/assets/main.js`
- `wwwroot/_content/ReTran.UI/build/assets/styles.css`

File presence không thay thế runtime smoke: self-contained app phải mở routes, drawers/modals và dynamic import trên Windows mà không còn request URL cũ.
