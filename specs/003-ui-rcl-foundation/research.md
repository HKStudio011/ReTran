# Research: Tách ReTran.UI

## R1 — Không tạo `ReTran.Contracts`

**Decision**: UI contracts/DTOs và platform primitives nằm trong `ReTran.UI`.

**Rationale**: Chỉ App và UI dùng chúng; App đã reference UI nên project thứ ba không thêm giá trị. `ReTran.Core` là headless process và không thể đóng vai trò shared UI library như CreatorFlow.Core.

**Alternatives rejected**: Đưa contracts vào Core phá process isolation; tạo Contracts riêng là over-engineering khi chưa có consumer thứ ba.

## R2 — Một RCL duy nhất, App là composition root

**Decision**: `ReTran.App → ReTran.UI`, UI không reference App/Core. Concrete services và platform adapters ở App; UI nhận contracts/DTOs từ chính UI.

**Rationale**: Tránh vòng reference và giữ App/Core process separation.

**Alternatives rejected**: RCL reference MAUI/App để dùng trực tiếp services sẽ tạo coupling và vòng dependency.

## R3 — Tám vertical slices

**Decision**: Nền → UpdateModal → LlmStartupModal → Profiles → Home → SetupModal → Settings → MainLayout/Routes.

**Rationale**: Mỗi slice có build/test/runtime smoke và contract chỉ xuất hiện khi cần. MainLayout/Routes chuyển cuối sau khi mọi child đã ở RCL.

**Alternatives rejected**: Chuyển toàn bộ một lượt tạo diff lớn, dễ mất route/state và khó review.

## R4 — Setup gate trước Home

**Decision**: Slice Home nhận `IsComplete`, `IsRunning`, `SkippedForSession`, `Changed`; Slice SetupModal mở rộng cùng facade thành full wizard.

**Rationale**: Home cần `PipelineGate.CanStartPipeline` trước khi full facade tồn tại. Đây là kết quả builder check.

**Alternatives rejected**: Hoãn toàn bộ setup contract tới Slice SetupModal khiến Home thiếu dependency.

## R5 — DI identity

**Decision**: Mọi interface forward bằng `sp.GetRequiredService<Concrete>()` tới cùng singleton.

**Rationale**: Tránh duplicate run state, event subscriptions, native windows và Core connections.

**Alternatives rejected**: `AddSingleton<IContract, Concrete>()` song song với `AddSingleton<Concrete>()` tạo hai instances.

## R6 — Static assets và ES module

**Decision**: Chuyển Vite/build output sang RCL, giữ tracked output và `formats:['es']`; script tag và dynamic import cùng dùng `_content/ReTran.UI/build/assets/main.js`.

**Rationale**: Razor SDK pack static assets, còn `IJSObjectReference` tiếp tục gọi named exports. Không cần sửa CI Node hoặc copy target.

**Alternatives rejected**: IIFE/global của template phá JSInterop; ignore output buộc thay đổi CI/release ngoài phạm vi.

## R7 — OBS và fonts ở lại App

**Decision**: Không chuyển `overlay-feed` hoặc fonts vào RCL.

**Rationale**: Overlay feed do App tự đọc file ngoài Blazor; fonts dùng absolute `/fonts/...` hiện có. Giữ chúng tránh thay đổi không liên quan.

## R8 — Namespace modernization không thuộc migration

**Decision**: Giữ namespace C#/Razor hiện có khi khả thi; assembly mới là boundary.

**Rationale**: Giảm diff và rủi ro behavior changes. Hai `OcrModelInfo` khác nhau không được gộp.

## R9 — Platform chỉ compatibility

**Decision**: `PlatformInfo` trong `ReTran.UI/Platform`, `PlatformRenderModes` trong `ReTran.UI`; Windows đăng ký `HostPlatform.Windows` trước builder. Không áp `@rendermode` hay thêm host.

**Rationale**: Đáp ứng yêu cầu template mà không hứa Linux/Web đã chạy. Static tests chạy tuần tự.

## R10 — Runtime smoke là bắt buộc

**Decision**: Mỗi slice có focused tests và runtime smoke; publish cuối kiểm tra self-contained trên Windows.

**Rationale**: Repo không có bUnit route/DI coverage; compile không phát hiện route loss, missing assets hay ES module failure.

**Alternatives rejected**: Chỉ dựa vào full unit suite/file presence.
