# Quickstart: Validate OBS overlay parity

## Prerequisites

- Worktree `obs-overlay-parity` từ `origin/master` tại `42fb3d7`.
- .NET SDK 10.0.x và Node.js 24; không cài package mới.
- Baseline đã chạy: 1169 total, 0 failed; 4 runner skips và 2 environment early exits do thiếu OCR `.venv`.
- Không dùng state/settings thật của user cho test.

## RED

1. Viết Node renderer regressions và C# contract/render tests theo `tasks.md` trước production changes.
2. Chạy renderer test:

```powershell
node --test "ReTran.Tests/Overlay/overlay-renderer.test.cjs"
```

Expected: FAIL vì OBS hiện stretch box theo viewport, luôn tạo tick và không render lại theo frame-aware geometry sau resize.

3. Build và chạy focused C# tests:

```powershell
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" `
  -class "ReTran.Tests.AppSettingsServiceTests" `
  -class "ReTran.Tests.PipelineControllerTests" `
  -class "RetranCore.Tests.PipelineHostTests" `
  -class "RetranCore.Tests.TranslateCycleSinkTests" `
  -class "RetranCore.Tests.AnnotationSnapshotTests" `
  -class "RetranCore.Tests.FrameAnnotatorTests" `
  -class "ReTran.Tests.OverlayLayoutTests" `
  -class "ReTran.Tests.Win32OverlayHostRenderTests" `
  -class "ReTran.Tests.OverlayFeedServerTests" `
  -noAutoReporters -noLogo -noColor
```

Expected: failures chứng minh `overlay.cornerTicks`, `frame.translated.cornerTicks`, SSE dimensions/flag và render off chưa tồn tại. Nếu namespace của một class khác, dùng exact full name do test discovery báo; không coi `Total: 0` là pass.

## GREEN

Implement từng task theo TDD rồi lặp lại hai lệnh trên. Expected: tất cả focused tests pass. Node test phải chứng minh:

- Reference box `(500,500,500,281.25)` trong viewport 1000×1000.
- Fallback dimensions, clamp, malformed payload và empty scene.
- Resize burst chỉ giữ một callback và dùng payload hợp lệ mới nhất.
- `cornerTicks=false` không tạo `.tick`; mặc định/vắng field tạo bốn tick.

## Browser acceptance

Dùng lại harness đã tái hiện lỗi với nguyên OBS assets:

1. Frame 1920×1080, viewport 1000×1000, box `(0.5,0.5,0.5,0.5)` → geometry `(500,500,500,281.25)` ±1 px.
2. Computed pill là căn trái/trên, inset 4 px; không còn `text-align:center`.
3. Resize Browser Source khi chưa có frame mới → box vẫn đúng content rect.
4. `cornerTicks=false` → 0 tick; payload thiếu flag → 4 tick/box; pill/text không đổi.
5. Kiểm tra thêm viewport 16:9 và OBS thật; không có NaN/Infinity trong style.

## Full verification

```powershell
$testTemp = Join-Path $env:LOCALAPPDATA "Temp\opencode\obs-overlay-parity-tests"
New-Item -ItemType Directory -Force $testTemp | Out-Null
$env:TEMP = $testTemp
$env:TMP = $testTemp
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" -noAutoReporters -noLogo -noColor -longRunning 30
node --test "ReTran.Tests/Overlay/overlay-renderer.test.cjs"
dotnet build "ReTran Project.slnx" -c Release
dotnet run --project "Tools/Perf/annotbench/annotbench.csproj"
```

Expected:

- Full C# suite 0 failures; ghi riêng mọi OCR environment skip và không tính là pass.
- Node tests 0 failures; Release build 0 errors.
- `annotbench` 63-box average ≤40 ms/khung; ghi số đo thực tế, không suy từ code.
- Frontend `npm ci && npm run build` từ `ReTran.App/vite-project` nếu UI build artifacts thay đổi.

## Convergence

Chạy `/speckit.converge` sau implementation để đối chiếu code với `spec.md`, `plan.md`, `tasks.md` và acceptance criteria. Xử lý mọi requirement gap trước review/PR. `/speckit.analyze` chỉ là consistency check trước implementation.
