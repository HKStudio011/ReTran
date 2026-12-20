# Feature Specification: Exclusive Fullscreen Hook — D3D11 Vertical Slice

**Feature Branch**: `fullscreen-hook-d3d11`

**Created**: 2026-12-15

**Status**: Implemented — T031 exclusive lifecycle evidence complete; awaiting T032 real-game acceptance

**Latest verification (2026-12-20)**: Windows Sandbox Exclusive/discard evidence is `PASS`: 17 assertions, 17 pass, 0 fail, 0 unrun, `t031_complete=true`, harness exit 0. The run proved real windowed-created `DISCARD` exclusive transition, exact BGRA/sequence capture, selected-HWND isolation, fake OCR/translation delivery, typed unsupported-format handling, 10 Stop→Start cycles with monotonic generations and no post-Stop frames, bounded fixture resources, exact resize, Alt-Tab continuation, typed game exit, faithful separate-Core-process loss to dormant, and bounded real-`Map` readback-stall recovery (573.4186 ms observed completion latency). Locked Rust tests passed 65/65; the seven relevant C# hook classes passed 105 total with 0 failed/skipped and the same 2 explicit live-fixture tests not run. T032 game + streaming, real sidecar, OBS raster, hosted CI/Azure signing and full budgets remain open. Skipped/not-run items are not counted as passes.

**Previous verification (2026-12-19)**: Rust 60/60; full parallel C# suite 1845 total, 0 errors, 0 failed, 2 OCR environment skips, 2 explicit not-run; frontend and Release builds pass; security and whole-branch fix waves re-reviewed clean.

**Input**: Cho phép người dùng chủ động cấp quyền capture một game D3D11 đang chạy, kể cả exclusive fullscreen, rồi đưa frame vào pipeline OCR/dịch hiện có. Consent phải theo từng executable, có allowlist/revoke; stop/restart phải an toàn. Thiết kế đã duyệt tại `Docs/superpowers/specs/2026-12-15-exclusive-fullscreen-hook-design.md`.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Capture và dịch game đang chạy (Priority: P1)

Người dùng chọn một window game đang chạy ở nguồn Game, xác nhận quyền capture và nhận kết quả OCR/dịch trong ReTran/OBS như nguồn Window hiện có, kể cả khi game chuyển sang exclusive fullscreen.

**Why this priority**: Đây là giá trị chính của feature: loại bỏ yêu cầu borderless/windowed đối với capture D3D11 được hỗ trợ.

**Independent Test**: Với fixture tạo swapchain trước khi cấp phép, người dùng chọn fixture, consent và start. Frame có màu/sequence biết trước phải đến pipeline đúng pixel và thứ tự; App/OBS nhận kết quả từ nguồn Game mà không thay OCR/translation.

**Acceptance Scenarios**:

1. **Given** game D3D11 đã chạy và đã được consent, **When** user chọn nguồn Game rồi Start, **Then** ReTran attach vào swapchain hiện có và phát frame BGRA hợp lệ qua cùng capture pipeline.
2. **Given** game đang capture, **When** nó chuyển windowed ↔ exclusive fullscreen, **Then** frame tiếp tục hoặc backend tự recover mà user không phải inject lại.
3. **Given** back buffer không thuộc định dạng được hỗ trợ, **When** capture bắt đầu, **Then** user nhận lỗi `unsupported-format`, không thấy pixel sai hoặc timeout chung không rõ nguyên nhân.
4. **Given** consumer đang chậm, **When** game render nhanh hơn ReTran, **Then** chỉ frame mới nhất được giữ, công việc cũ bị drop và bộ nhớ/hàng đợi không tăng vô hạn.

---

### User Story 2 - Quản lý quyền capture từng game (Priority: P2)

Người dùng muốn biết chính xác executable nào được phép capture bằng injection, chỉ cấp quyền sau cảnh báo rõ ràng, và có thể thu hồi quyền trong Settings.

**Why this priority**: Injection là thao tác nhạy cảm; capture không được phép vượt qua consent dù primary flow đã hoạt động.

**Independent Test**: Có thể test độc lập bằng injector giả: các trạng thái chưa consent, cancel, allow, exe update, PID reuse, permit thiếu/hết hạn/đã dùng và revoke phải cho kết quả allow/deny đúng mà không cần chạy game thật.

**Acceptance Scenarios**:

1. **Given** executable chưa có trong allowlist, **When** user chọn nó, **Then** ReTran hiển thị full path và cảnh báo injection/anti-cheat; Cancel không lưu entry và không gửi start/inject.
2. **Given** user đã consent, **When** Start được gọi, **Then** quyền được kiểm tra lại với path + SHA-256 hiện tại trước injection.
3. **Given** path/hash thay đổi, PID đã thoát hoặc HWND không thuộc PID, **When** Start được gọi, **Then** hệ thống fail closed và không inject.
4. **Given** executable đang được capture, **When** user revoke, **Then** session dừng và lần Start sau bị từ chối cho tới khi consent mới.
5. **Given** permit thiếu, hết hạn trước khi bind, đã dùng, bị revoke hoặc không khớp identity, **When** Core chuẩn bị session/injection, **Then** Core từ chối và dọn tài nguyên đã mở.

---

### User Story 3 - Stop, recovery và reattach an toàn (Priority: P3)

Người dùng có thể Stop, Start lại trong cùng game, resize/Alt-Tab hoặc đóng ReTran/game mà không làm game hoặc Core crash và không để session cũ tiếp tục ghi frame.

**Why this priority**: Tính năng chỉ dùng được trong phiên chơi thật nếu vòng đời lỗi không phá vỡ process người dùng đang chạy.

**Independent Test**: Với fixture D3D11, thực hiện stop → start, resize, Alt-Tab, mất Core và thoát game; kiểm tra process còn sống, frame cũ ngừng, session mới có generation mới và tài nguyên được dọn.

**Acceptance Scenarios**:

1. **Given** capture đang chạy, **When** user Stop, **Then** detour chỉ chuyển tới original, readback/frame mapping ngừng và DLL ở trạng thái dormant; không remote unload.
2. **Given** game vẫn mở sau Stop, **When** user Start lại, **Then** DLL đã load được tái sử dụng với session generation mới, không cài chồng hook.
3. **Given** capture đang chạy, **When** Core/App mất kết nối, **Then** heartbeat hết hạn làm hook disable capture và giải phóng tài nguyên; không tự inject lại.
4. **Given** game thoát hoặc PID được tái sử dụng, **When** Core dọn session, **Then** không có retry injection vào process thay thế.
5. **Given** resize hoặc device loss, **When** back buffer/readback không còn hợp lệ, **Then** frame cũ bị invalidate và backend recover hoặc báo terminal status rõ ràng.

---

### Edge Cases

- Game tạo swapchain trước hoặc sau injection; có nhiều swapchain nhưng chỉ HWND được chọn được capture.
- `Present` và `Present1`, game ngừng render, readback chậm, ring đầy và sequence tràn sau thời gian dài.
- Resize về kích thước nhỏ, dimensions/stride/payload không hợp lệ hoặc mapping có ABI version cũ.
- Process chạy khác architecture, thiếu quyền, elevated/protected process, game update làm hash đổi và PID reuse.
- Core/App crash khi injection hoặc copy đang diễn ra; Stop và Dispose được gọi lặp.
- Người dùng revoke khi Start đang chờ consent hoặc khi session đang chạy.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: User MUST chọn được nguồn Game từ window/process đang tồn tại; Screen và Window giữ nguyên là lựa chọn độc lập và mặc định hiện có.
- **FR-002**: Hệ thống MUST yêu cầu consent tường minh trước injection và hiển thị executable path cùng cảnh báo injection/anti-cheat.
- **FR-003**: App MUST lưu allowlist bền theo normalized full path + SHA-256 + display name + thời điểm consent + trạng thái enabled/revoked; Core MUST NOT đọc database.
- **FR-004**: App MUST kiểm tra allowlist hiện tại trước khi xin permit. Core MUST tự resolve lại PID/HWND/path/hash, giữ process handle chống PID reuse, yêu cầu permit một lần do App xin và revalidate permit + identity ngay trước injection. Permit thiếu, hết hạn trước khi bind, đã dùng, bị revoke, malformed hoặc mismatch MUST deny.
- **FR-005**: Backend MUST attach được vào D3D11 swapchain đã tồn tại trước injection và chỉ capture swapchain khớp HWND được chọn.
- **FR-006**: Vertical slice MUST hỗ trợ Windows x64 và back buffer BGRA8/SDR đã test; format khác MUST báo `unsupported-format`. Không tự elevate hoặc inject protected process.
- **FR-007**: Frame delivery MUST có version và giới hạn tối đa ba frame đang chờ, luôn ưu tiên frame mới nhất; pixel MUST NOT được đưa vào control messages giữa App và Core.
- **FR-008**: Capture MUST dùng tần số capture hiện có, mặc định 10 fps, và game rendering MUST NOT chờ readback của frame vừa được yêu cầu.
- **FR-009**: Captured frames MUST đi vào pipeline OCR/translation/preview hiện có với ownership rõ ràng và translation context theo process name.
- **FR-010**: Stop/revoke MUST disable capture, giới hạn thời gian chờ cleanup và giải phóng GPU/readback/mapping resources; DLL MAY dormant tới khi game thoát nhưng MUST NOT remote `FreeLibrary`.
- **FR-011**: Start lại trong cùng process MUST dùng session generation mới và không cài chồng hook; mỗi process chỉ có một active capture session.
- **FR-012**: Heartbeat/process exit MUST dọn session và disable capture; hệ thống MUST NOT tự inject lại vào process mới.
- **FR-013**: Resize, Alt-Tab và device loss MUST invalidate resources/frame cũ rồi recover hoặc báo lỗi rõ ràng, không crash game/Core.
- **FR-014**: Các lỗi `consent-denied`, `injection-failed`, `hook-timeout`, `unsupported-format`, `device-lost` MUST được trả về theo nguyên nhân khi đã biết, không che bằng first-frame timeout chung.
- **FR-015**: ABI reader/writer MUST validate magic, version, dimensions, stride, payload length và overflow trước khi truy cập pixel.
- **FR-016**: Chỉ fixture và game offline được user chỉ định mới được dùng cho live acceptance; feature MUST NOT bypass anti-cheat hoặc tự inject vào game online/anti-cheat.
- **FR-017**: Release package MUST chứa native DLL từ build được kiểm soát; thiếu DLL phải báo lỗi cài đặt/package và không tự tải DLL từ Internet.
- **FR-018**: Kết quả đo capture CPU, detour/readback latency, drops, FPS delta và RAM/VRAM MUST được ghi vào `Docs/performance.md`; các budget khác chưa đạt không được che giấu.

### Key Entities *(include if feature involves data)*

- **Hook allowlist entry**: Quyền do App sở hữu cho một executable, gồm path/hash/display name/consent time và enabled/revoked state.
- **Hook session**: Một lần capture theo PID + HWND với identity đã kiểm tra, generation/nonce, heartbeat, requested state và terminal status.
- **Frame slot**: Một vùng BGRA có sequence, dimensions, stride, format, timestamp và trạng thái Free/Writing/Ready/Reading.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% fixture frames được chọn để kiểm tra có đúng pixel và sequence; không có frame từ swapchain/HWND khác hoặc pixel trong control messages.
- **SC-002**: 100% lần thử chưa consent, cancel, path/hash mismatch, PID reuse, permit thiếu/hết hạn/đã dùng và Start sau revoke đều không có lần gọi injector thật/giả mới.
- **SC-003**: Sau ít nhất 10 chu kỳ stop → start trên cùng fixture, game vẫn chạy, chỉ có một active session, frame generation mới được nhận và không có pending work tăng dồn.
- **SC-004**: Trong acceptance resize/Alt-Tab/Core exit/game exit, không có crash do ReTran và không có frame mới sau terminal disable.
- **SC-005**: Capture contribution đo được dưới 2% CPU trong cấu hình acceptance; tổng App + Core + sidecar dưới 8% CPU khi game + streaming hoặc được dừng lại để user duyệt tradeoff.
- **SC-006**: Release gate phát hiện thiếu native DLL 100% số lần test và package hợp lệ chứa đúng DLL x64.
- **SC-007**: Toàn bộ C#/Rust/UI test suites liên quan có 0 failures, Release build 0 errors; mọi environment skips được ghi rõ và không tính pass.
- **SC-008**: Tài liệu acceptance nêu rõ D3D12, HDR, x86 và overlay dịch trực tiếp trong exclusive fullscreen chưa thuộc vertical slice này.

## Assumptions

- User chỉ chọn fixture/game offline mà họ có quyền thử injection và hiểu cảnh báo anti-cheat.
- Game D3D11 dùng swapchain có `OutputWindow` tương ứng với window được chọn và back buffer BGRA8/SDR thuộc tập đã test.
- Mục tiêu là capture để OCR/dịch cho App/OBS; render bản dịch trực tiếp lên exclusive surface là feature riêng.
- D3D12 sẽ dùng plan kế tiếp dựa trên ABI và kết quả D3D11; không nằm trong implementation plan này.
- Rust toolchain chỉ được bổ sung sau approval riêng; không cài system-wide như một side effect của spec/plan.
- Tổng RAM <500 MB vẫn là open item của sidecar hiện có; vertical slice không tự nhận đã giải quyết budget này.
