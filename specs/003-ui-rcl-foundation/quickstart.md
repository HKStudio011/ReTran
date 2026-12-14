# Quickstart: Validate ReTran.UI extraction

## Prerequisites

- Worktree `ui-rcl-foundation` từ `468391c`.
- .NET SDK 10.0.x và Node.js 24; không thêm dependency ngoài RCL requirements.
- Baseline: C# 1197 total/0 failed với `-maxThreads 4`, Node 36/36; giữ nguyên environment exclusions.
- Bốn file untracked trong checkout master không thuộc worktree này và không được thay đổi.

## RED theo từng slice

1. Viết contract/runtime regression trước production change theo `tasks.md`.
2. Chạy focused test tương ứng và ghi lỗi đúng do API/project/component chưa tồn tại hoặc behavior còn thiếu.
3. Không scaffold project/production trước khi có failing test cho slice đó. Nếu test pass ngay, kiểm tra lại nó đang test behavior nào.

Ví dụ nền:

- Project/reference tests: `ReTran.UI` chưa tồn tại.
- Platform tests: `PlatformInfo`/`PlatformRenderModes` chưa có.
- JS interop test: import vẫn là `./build/assets/main.js` thay vì RCL URL.
- Setup gate test: UI chưa expose gate tối thiểu cần cho Home.

## GREEN theo từng slice

Implement tối thiểu rồi chạy lại focused tests và runtime smoke:

- `/`, `/settings`, `/not-found` không mất route trong chuyển tiếp.
- Dynamic import/theme/ngôn ngữ hoạt động từ `_content/ReTran.UI`.
- Concrete và interface resolve cùng singleton.
- Component vừa chuyển giữ nguyên behavior và không có MAUI/App dependency trong RCL.

Không chuyển slice tiếp theo nếu focused tests hoặc smoke còn lỗi.

## Full verification

```powershell
$testTemp = Join-Path $env:LOCALAPPDATA "Temp\opencode\ui-rcl-foundation-tests"
New-Item -ItemType Directory -Force $testTemp | Out-Null
$env:TEMP = $testTemp
$env:TMP = $testTemp
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" -maxThreads 4 -noAutoReporters -noLogo -noColor -longRunning 30
node --test "ReTran.Tests/Overlay/overlay-renderer.test.cjs"
dotnet build "ReTran Project.slnx" -c Release
```

Sau Slice 1, frontend build chạy từ `ReTran.UI/vite-project`:

```powershell
npm ci
npm run build
```

Expected: 0 failures, Release 0 errors; mọi environment skip được ghi rõ. Không tạo OCR `.venv` để che skips.

## Publish/runtime acceptance

1. Clean self-contained publish App + Core và chạy `Tools/Release/Test-ReleasePackage.ps1 -ExpectedTag v0.3.0` theo quickstart release hiện có.
2. Xác nhận `ReTran.UI.dll`, host index và `_content/ReTran.UI/build/assets/main.js/styles.css`.
3. Mở app Windows từ gói publish:
   - `/`, `/settings`, `/not-found` render từ UI.
   - Settings/profiles drawers và Update/LlmStartup/Setup modals hoạt động.
   - Theme/ngôn ngữ/dynamic import hoạt động; không có request `build/assets/...` cũ hoặc console missing asset errors.
   - `overlay-feed` và fonts vẫn load.
4. Ghi lại commands/results và các màn chưa kiểm tra được; không suy ra manual acceptance từ file presence.

## Convergence

Chạy `/speckit.converge` sau implementation để đối chiếu current code với spec/plan/tasks và acceptance. Xử lý mọi gap trước independent whole-branch review. `/speckit.analyze` chỉ là consistency check trước implementation.
