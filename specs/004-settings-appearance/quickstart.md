# Quickstart: Validate Settings modal, Appearance và What’s New

## Prerequisites

- Approved design `Docs/superpowers/specs/2026-12-07-settings-appearance-design.md` và SpecKit artifacts trong `specs/004-settings-appearance`.
- Bắt đầu implementation trên branch `settings-appearance` từ `master` hiện tại; không tạo worktree mới.
- .NET SDK 10.0.x, Node.js 24; không thêm package/dependency và không tạo OCR `.venv` để che environment skips.
- Baseline merged gần nhất: C# 1281 total/0 failed, Node overlay 36/36; chạy lại baseline nếu tree thay đổi trước implementation.
- Bốn tài liệu untracked tiền tồn không được xóa/sửa; chỉ thêm design/SpecKit artifacts của feature này.

## RED theo từng task

1. Viết regression cụ thể trước production change theo `tasks.md`.
2. Chạy focused test và ghi lỗi đúng: API/field/component chưa tồn hoặc behavior hiện tại còn sai. Test pass ngay phải được xem lại.
3. Không scaffold production trước failing test của deliverable đó. Không sửa test để chấp nhận behavior sai sau khi đã thấy RED.

Focused runner sau build:

```powershell
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" `
  -class "AppSettingsServiceTests" -class "UiSettingsContractTests" `
  -noAutoReporters -noLogo -noColor
```

Thay/expand `-class` theo task; Node overlay tests:

```powershell
node --test "ReTran.Tests/Overlay/overlay-renderer.test.cjs"
```

## GREEN theo từng user story

### US1 — Settings modal

- T002 viết/chạy toàn bộ navigation, keyboard/focus/reduced-motion/responsive, draft/request-count regressions trước production modal ở T003; T004 chỉ xác nhận GREEN/runtime/review.
- Năm sections điều hướng được; đổi tab giữ draft và không tăng catalog/schema calls.
- Update badge → System, CTA/deep-link → đúng section; `/settings` không còn trang dài.
- Keyboard/focus trap/restore, Escape/backdrop, responsive tabs và reduced motion đạt.
- Existing Settings runtime tests chứng minh save/deferred save/model operations/update/setup rerun không đổi.

### US2 — Appearance WebView + native menu

- File cũ có Glass Off/no wallpaper; stored Light/Dark/System preference được giữ nguyên và chỉ thiếu preference mới fallback System. Preservation tests nằm ở theme/UI layer với seeded storage, không nằm trong `AppSettingsServiceTests`; ApplyAppearance chỉ tăng revision khi thực sự đổi.
- PNG/JPEG hợp lệ round-trip; normalized/prepared PNG ≤64 MiB và tối đa hai variants/asset; invalid/oversized/missing/save failure giữ asset/settings cũ.
- Fill/Fit/Stretch/opacity/blur/fade và preview đúng; menu native giữ palette tối khi WebView Light.
- Không có MAUI/System.Drawing/Win32 reference trong `ReTran.UI` và không base64 settings.

### US3 — Preview/in-game/OBS parity

- `PipelineController` tạo immutable session-owned prepared copy ≤64 MiB keyed bằng `AppearanceRevision` trước `core.start`; Core chỉ nhận read-only session-copy path và Core effective metadata quyết định App snapshot; revision mismatch/missing → Off.
- Mid-session edit/replace/remove không thay snapshot hoặc active session copy; Start tiếp theo dùng revision/copy mới. Resolver giữ current + previous session copies và deferred cleanup tới khi scene/session/OBS references kết thúc.
- Sau replace/remove giữa session, late OBS request/reload với active revision vẫn nhận đúng bytes của session copy; endpoint mở theo revision, không lookup source asset id/blur hoặc latest settings.
- Golden fixtures chứng minh geometry không đổi, crop đúng content rect, ngoài pill alpha 0 và text/ticks không blur.
- OBS payload cũ an toàn; endpoint revision mismatch/path attempt →404; SSE không có bytes ảnh.

### US4 — What’s New

- Fake versions kiểm tra fresh/upgrade/downgrade/skip/no-content/persistence failure.
- Setup/update/LLM/capture/modal gates không chồng dialog; tray capture đóng auto dialog mà không mark seen.
- CTA → Appearance, Later → close, manual close → System; không cần release GitHub mới.

## Performance gate

Dùng fixture 1920×1080/~60 box, giữ mọi batch kể cả fail và ghi background-load admission vào `Docs/performance.md`:

1. Off + no wallpaper baseline: frame-time delta ≤5%, không asset/cache/steady growth. Off + wallpaper được đo riêng với base surface solid và wallpaper blend theo opacity.
2. Core annotate: ba batch liên tiếp avg ≤40 ms; scripted App + Core Appearance delta ≤0,5 logical core @10 fps.
3. Native/WebView p95 ≤66,7 ms @15 fps; OBS p95 ≤100 ms @10 fps.
4. Memory delta tại 1080p ≤64 MB App + Core và ≤64 MB OBS decoded + GPU estimate; caches có byte bound.
5. Đo blur 8 → 4 → 2 px; chỉ chọn mức cao nhất vượt toàn bộ gates liên quan. Nếu 2 px fail, dừng trước merge và báo user.

Quiet-window pass không được ghi là game + streaming pass. Open item tổng RAM OCR sidecar vẫn giữ nguyên.

## Full verification

```powershell
$testTemp = Join-Path $env:LOCALAPPDATA "Temp\opencode\settings-appearance-tests"
New-Item -ItemType Directory -Force $testTemp | Out-Null
$env:TEMP = $testTemp
$env:TMP = $testTemp
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" `
  -maxThreads 4 -noAutoReporters -noLogo -noColor -longRunning 30
node --test "ReTran.Tests/Overlay/overlay-renderer.test.cjs"
dotnet build "ReTran Project.slnx" -c Release
```

Frontend từ `ReTran.UI/vite-project`:

```powershell
npm ci
npm run build
```

Expected: C#/Node 0 failures, Release 0 errors, tracked build assets cập nhật. Ghi rõ OCR environment skips; không tính skipped tests là pass.

## Runtime/publish acceptance

1. Clean self-contained publish theo release workflow hiện có; không đổi version hoặc tạo release chỉ để test.
2. Mở app: Settings/deep-link/drawers/modals, theme/language, wallpaper restart và native menu.
3. Chạy capture fixture: preview/in-game/OBS cùng revision/style; replace/remove giữa session rồi gửi late OBS request/reload cho active revision và xác nhận vẫn đúng bytes; Start mới dùng revision/copy mới, current + previous retention và deferred cleanup đúng references; OBS wallpaper URL tải từ loopback và không external request.
4. Dùng fake version harness cho What’s New auto/gates/CTA/manual; giữ UpdateModal exclusion nếu không có release mới thật.
5. Kiểm tra RCL build assets + original What’s New illustration + overlay-feed trong gói publish.
6. Ghi commands/results và mọi phần chưa kiểm tra; không suy runtime acceptance từ file presence.

## Convergence

Chạy `/speckit.analyze` trước implementation và xử lý findings. Sau implementation/review, chạy `/speckit.converge` để đối chiếu current code với spec/plan/tasks/acceptance; xử lý mọi gap trước kết luận. Không push mà chưa có user approval.
