# Feature Specification: Settings modal, Appearance và What’s New

**Feature Branch**: `settings-appearance`

**Created**: 2026-12-07

**Status**: Ready for planning

**Input**: Hiện đại hóa Settings thành popup điều hướng theo mục, thêm Frosted + wallpaper cho WebView/menu nổi và các textbox kết quả trên preview/in-game/OBS, đồng thời giới thiệu tính năng mới một lần theo phiên bản mà không làm mất tương thích.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Quản lý Settings theo từng mục lớn (Priority: P1)

Người dùng mở Settings ở giữa màn hình, chuyển giữa Dịch & LLM, OCR, Overlay, Giao diện và Hệ thống mà không phải cuộn qua một trang dài. Họ chuyển mục trong khi đang nhập dở, quay lại và thấy nội dung vẫn còn; mọi thao tác lưu, tải model, chạy lại setup và cập nhật tiếp tục hoạt động như trước.

**Why this priority**: Đây là nền cho mọi tùy chỉnh mới và phải bảo vệ các workflow cấu hình đang hoạt động.

**Independent Test**: Mở Settings từ nút thông thường, update badge và deep-link; chuyển mục với draft chưa lưu, thao tác bằng bàn phím, đóng/mở lại và kiểm tra các hành vi cũ mà không cần bật Appearance mới.

**Acceptance Scenarios**:

1. **Given** Settings đang mở với draft chưa lưu, **When** chuyển sang mục khác rồi quay lại, **Then** draft và trạng thái tải vẫn còn, không có tác vụ tải catalog/schema lặp lại chỉ vì đổi mục.
2. **Given** người dùng đang ở một mục bất kỳ, **When** dùng Tab/Shift+Tab/Escape, **Then** focus được giữ trong dialog, Escape đóng dialog và focus quay về trigger nếu còn tồn tại.
3. **Given** một viewport hẹp, **When** mở Settings, **Then** rail chuyển thành tab ngang và nội dung/điều khiển đóng vẫn tiếp cận được.
4. **Given** update badge hoặc `/settings`, **When** kích hoạt, **Then** cùng Settings modal mở đúng mục liên quan thay vì một trang dài độc lập.
5. **Given** một lần mở Settings đã đóng, **When** mở lại, **Then** dữ liệu đã lưu được đọc lại với semantics hiện tại.

---

### User Story 2 - Tùy chỉnh giao diện và menu nổi (Priority: P2)

Người dùng chọn Light/Dark/System cho WebView, bật Off/Transparent/Frosted, điều chỉnh strength và chọn wallpaper PNG/JPEG với Fill/Fit/Stretch, opacity, blur và fade. Họ thấy preview trước khi áp dụng, còn menu nổi dùng cùng Glass + wallpaper nhưng vẫn giữ chữ tương phản tối khi WebView đang Light.

**Why this priority**: Đây là trải nghiệm tùy chỉnh chính, nhưng phải giữ cấu hình cũ an toàn và không đánh đổi khả năng đọc hay hiệu năng.

**Independent Test**: Với một bản cấu hình cũ và một wallpaper kiểm thử, bật từng chế độ, đổi mọi control, khởi động lại app và kiểm tra WebView/menu nổi mà không cần bắt đầu capture.

**Acceptance Scenarios**:

1. **Given** settings từ phiên bản trước, **When** mở app mới, **Then** Glass giữ Off và không có wallpaper/Frosted được tự bật; stored Light/Dark/System preference của WebView được giữ nguyên, còn `System` chỉ được dùng khi chưa có theme preference.
2. **Given** Frosted được chọn lần đầu, **When** dùng preset đề xuất, **Then** strength là 60%, wallpaper opacity 25%, blur candidate 8 px và fade bật; giá trị blur cuối cùng chỉ được chấp nhận sau performance gate.
3. **Given** wallpaper hợp lệ, **When** đổi Fill/Fit/Stretch/opacity/blur/fade, **Then** WebView và preview phản ánh lựa chọn; menu nổi dùng cùng vật liệu trong panel/chip.
4. **Given** WebView đang Light, **When** quan sát menu nổi, **Then** menu vẫn giữ palette tối tương phản; Light/Dark/System không đổi palette của các bề mặt kết quả.
5. **Given** ảnh sai định dạng, quá 10 MB/4096×4096, hỏng hoặc không đọc được, **When** import, **Then** app từ chối an toàn và giữ cấu hình/wallpaper cũ.
6. **Given** thao tác lưu thất bại, **When** preview đã thay đổi, **Then** giao diện quay về giá trị đã lưu gần nhất và hiển thị lỗi, không ghi defaults đè lên dữ liệu cũ.

---

### User Story 3 - Đồng bộ textbox trên preview, in-game và OBS (Priority: P3)

Người dùng bắt đầu capture và thấy cùng Glass + wallpaper trong result textbox trên annotated preview, overlay in-game và OBS. Wallpaper chỉ lộ ra bên trong pill, liền mạch theo khung nội dung; vùng ngoài pill vẫn trong suốt và hình học/chữ/tick không đổi.

**Why this priority**: Tính nhất quán trên các đầu ra là giá trị đặc thù của ReTran, nhưng phụ thuộc Appearance ở US2 và phải được kiểm chứng cẩn thận trên từng bề mặt.

**Independent Test**: Chạy một capture session với fixtures cố định, so sánh preview/native/OBS ở nhiều viewport và chế độ; đổi Appearance giữa session và xác nhận chỉ session tiếp theo thay đổi.

**Acceptance Scenarios**:

1. **Given** cùng một capture session, **When** quan sát preview/in-game/OBS, **Then** cả ba dùng cùng style snapshot và thay đổi settings giữa phiên không làm chúng lệch nhau.
2. **Given** wallpaper Fill/Fit/Stretch, **When** render nhiều textbox, **Then** mỗi pill lấy crop tương ứng vị trí của nó trong content rect và không lặp ảnh độc lập khác nhau giữa các box.
3. **Given** result pill có wallpaper, **When** quan sát vùng ngoài pill, **Then** vùng này vẫn alpha 0; text, border và corner ticks không bị blur và geometry/font-fit/pill-grow không đổi.
4. **Given** Frosted trên in-game/OBS, **When** render, **Then** blur áp cho wallpaper đã chuẩn bị trong pill, không được mô tả hoặc triển khai như blur game/scene.
5. **Given** wallpaper bị xóa/hỏng sau khi đã lưu, **When** bắt đầu session, **Then** capture vẫn chạy với base pill và lỗi được báo/ghi nhận thay vì làm pipeline dừng.
6. **Given** payload cũ hoặc thiếu appearance, **When** OBS nhận frame, **Then** nó dùng Off tương thích và vẫn giữ behavior hiện tại.
7. **Given** một session đang chạy với wallpaper và source asset bị replace/remove giữa session, **When** OBS kết nối muộn hoặc reload bằng active revision, **Then** endpoint vẫn trả đúng bytes của immutable session copy; session hiện tại không đổi style và Start tiếp theo mới dùng settings/copy mới.

---

### User Story 4 - Nhận giới thiệu tính năng mới một lần (Priority: P4)

Sau khi cài hoặc nâng cấp lên một phiên bản có nội dung giới thiệu, người dùng thấy What’s New tại thời điểm không cản setup/update/capture. Họ có thể bỏ qua hoặc mở thẳng Appearance, và luôn có thể xem lại từ Settings → Hệ thống.

**Why this priority**: Tính năng giúp người dùng khám phá thay đổi nhưng không quan trọng bằng các workflow chính và tuyệt đối không được chặn chúng.

**Independent Test**: Dùng các phiên bản giả lập và trạng thái shell để kiểm tra fresh install, upgrade, gates, dismiss, CTA và manual reopen mà không cần phát hành GitHub mới.

**Acceptance Scenarios**:

1. **Given** phiên bản hiện tại có nội dung và chưa được xem, **When** mọi startup gate đều nhả, **Then** What’s New tự mở một lần; dismiss/CTA ghi nhận version đã xem.
2. **Given** setup, update, LLM startup, capture hoặc dialog khác đang hoạt động, **When** app đánh giá auto-show, **Then** What’s New không chồng lên workflow đó và được đánh giá lại khi gate nhả.
3. **Given** người dùng chọn “Khám phá Appearance”, **When** What’s New đóng, **Then** Settings mở đúng mục Giao diện; chọn “Để sau” chỉ đóng giới thiệu.
4. **Given** What’s New đã xem hoặc app downgrade, **When** khởi động lại, **Then** không tự mở lại cho cùng version hoặc version cũ; mở thủ công vẫn hoạt động.
5. **Given** ghi trạng thái đã xem thất bại, **When** người dùng đóng, **Then** app vẫn cho đóng, báo lỗi và không khóa người dùng trong dialog.

---

### Edge Cases

- Chuyển tab trong lúc OCR/LLM catalog đang tải hoặc một save đang chạy không được tạo thêm request hoặc mất kết quả callback.
- Wallpaper 0% opacity, strength 0/100, blur 0, ảnh panorama/portrait, pill rất nhỏ và pill-grow vẫn phải có fallback đọc được.
- Asset bị replace/remove giữa session không được cung cấp arbitrary file path cho preview/OBS, không được xóa active session copy và không được làm late OBS request/reload của active revision mất wallpaper.
- Thay đổi viewport/content size chỉ được tạo lại cache theo revision/size có giới hạn, không phát sinh cache tăng vô hạn.
- Một OBS client kết nối muộn nhận style của session hiện tại; payload rỗng vẫn xóa scene như trước.
- Nếu auto What’s New đang mở mà capture/update bắt đầu từ tray, dialog tự nhường workflow và chưa bị đánh dấu là đã xem.
- Phiên bản mới không có nội dung What’s New không tạo dialog rỗng hoặc phát lại nội dung sai version.
- Lỗi môi trường OCR và acceptance UpdateModal thật không được che bởi kết quả của feature này.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Settings MUST là popup trung tâm có năm mục Dịch & LLM, OCR, Overlay, Giao diện và Hệ thống; viewport hẹp MUST chuyển rail thành tab ngang.
- **FR-002**: Chuyển mục MUST giữ draft, async state và request lifecycle; đóng/mở lại MUST đọc persisted state với semantics hiện tại.
- **FR-003**: Mọi hành vi Translation/LLM/OCR/Overlay/System, setup rerun, update và DI singleton identity hiện có MUST được giữ nguyên.
- **FR-004**: Settings MUST hỗ trợ keyboard/focus containment/restore, Escape/backdrop close, reduced motion và deep-link `/settings` tới cùng modal.
- **FR-005**: File settings cũ MUST mặc định Glass Off và không wallpaper; stored Light/Dark/System preference của WebView MUST được giữ nguyên, chỉ dùng System khi chưa có theme preference. App MUST NOT tự bật Frosted, migrate theme vào AppSettings hoặc đổi theme của native/result surfaces.
- **FR-006**: Appearance MUST cung cấp Light/Dark/System cho WebView, Glass Off/Transparent/Frosted, strength 0–100 và preset 60%; Off + wallpaper giữ base surface solid và blend ảnh theo opacity, không glass blur/translucency; menu nổi/result surfaces giữ palette tối tương phản.
- **FR-007**: Wallpaper MUST hỗ trợ PNG/JPEG tối đa 10 MB và 4096×4096, Fill/Fit/Stretch, opacity 0–100 với default 25, blur 0–24 với candidate 8 và fade default on.
- **FR-008**: Wallpaper import/replace/remove MUST validate nội dung, dùng app-owned assets, giữ mỗi normalized/prepared PNG ≤64 MiB và tối đa hai prepared variants/asset, tránh ghi đè dữ liệu cũ khi lỗi và không lưu bytes ảnh trong settings hoặc frame payload. Replace/remove MUST NOT xóa active/previous session copies.
- **FR-009**: Appearance changes MUST preview ngay trên WebView/menu nổi; lỗi lưu MUST rollback về giá trị persisted gần nhất và báo lỗi.
- **FR-010**: Preview/in-game/OBS MUST dùng cùng immutable style snapshot theo capture session; `PipelineController` MUST tạo immutable session-owned prepared wallpaper copy ≤64 MiB keyed bằng `AppearanceRevision` trước Start. Thay đổi/replace/remove giữa session chỉ áp cho session tiếp theo; resolver giữ tối đa current + previous copies và deferred cleanup tới khi scene/session/OBS references kết thúc.
- **FR-011**: Wallpaper trên result surfaces MUST layout theo content rect và chỉ lộ qua result pill; vùng ngoài pill giữ alpha 0 và các box dùng crop tương ứng vị trí.
- **FR-012**: Frosted trên native/OBS MUST làm mờ wallpaper đã chuẩn bị trong pill/panel, không làm mờ game/scene; geometry, font-fit, pill-grow, alignment, inset, text và corner ticks MUST giữ nguyên.
- **FR-013**: Blur/scaling MUST được chuẩn bị/cache ngoài frame loop với revision/size bounds; missing/corrupt source asset ở Start MUST fallback base pill và không chặn capture, còn session copy đã sở hữu MUST tiếp tục phục vụ session hiện tại.
- **FR-014**: OBS MUST tương thích payload cũ/thiếu appearance, chỉ tải wallpaper bằng revision từ app-controlled immutable session copy qua loopback, không lookup source id/blur hoặc nhận path/asset id từ Core và không gửi bytes ảnh trong SSE. Late request/reload sau replace/remove MUST vẫn nhận đúng active-session wallpaper.
- **FR-015**: What’s New MUST có nội dung local theo đúng version với 1–3 feature rows đủ cả hai ngôn ngữ, tự mở tối đa một lần sau fresh install/upgrade khi eligible và cho phép xem lại từ Settings → Hệ thống.
- **FR-016**: Auto-show MUST nhường setup/update/LLM startup/capture/dialog khác; dismiss/CTA ghi version đã xem, downgrade/no-content không auto-show và persistence failure không khóa dialog.
- **FR-017**: “Khám phá Appearance” MUST mở Settings → Giao diện; “Để sau” chỉ đóng; manual What’s New đóng xong quay lại section trước đó.
- **FR-018**: Default Off MUST giữ draw path và gần như không thêm steady-state cost; mọi blur/default được công bố MUST có performance evidence theo ngưỡng đã chốt.
- **FR-019**: Feature MUST giữ App/Core isolation và RCL boundary, không thêm host/project contracts/dependency mới hoặc sửa `getViewportSize`, PlayTranslate và setup/deletion lifecycle.
- **FR-020**: Cuối feature MUST có focused/full tests, frontend build, Release build, self-contained runtime smoke, review và SpecKit convergence; environment skips và phần chưa đo MUST được ghi rõ.

### Key Entities *(include if feature involves data)*

- **Appearance Preference**: Lựa chọn theme, Glass, strength và wallpaper được lưu giữa các lần chạy; cấu hình cũ có Glass Off/no wallpaper, stored theme được giữ và System chỉ dùng khi chưa có preference.
- **Wallpaper Asset**: Ảnh PNG do app sở hữu sau khi validate/normalize, có id, kích thước và tối đa hai source variants theo blur; replace/remove source không sở hữu session copies.
- **Capture Session Style**: Snapshot bất biến của Glass + wallpaper và revision cho một capture session, được preview/in-game/OBS dùng chung; immutable prepared copy keyed bằng revision được giữ theo current/previous retention cho late OBS reads.
- **What’s New State**: Current version, last-seen version và nội dung local tương ứng; quyết định auto/manual visibility.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% năm Settings sections giữ draft khi đổi tab và không tạo thêm catalog/schema request chỉ vì navigation; toàn bộ workflow Settings regression đạt.
- **SC-002**: 100% Settings controls tiếp cận được bằng bàn phím ở desktop/viewport hẹp; focus được khôi phục sau đóng và `/settings` mở cùng modal.
- **SC-003**: 100% file settings trước feature mở với Glass Off/no wallpaper; 100% seeded Light/Dark/System preferences được giữ qua theme init/Appearance apply/reload và chỉ absent preference fallback System; không có native/result palette đổi theo Light/Dark.
- **SC-004**: Wallpaper hợp lệ round-trip đúng mọi lựa chọn sau restart; 100% input sai signature, quá giới hạn hoặc hỏng bị từ chối mà không thay cấu hình cũ.
- **SC-005**: Trong cùng session, preview/in-game/OBS có style revision giống nhau ở mọi frame; 100% thay đổi/replace/remove giữa session chỉ xuất hiện ở session tiếp theo, active session copy không bị xóa và late OBS request/reload vẫn nhận đúng bytes; retention chỉ gồm current + previous copies và cleanup đợi references kết thúc.
- **SC-006**: Với fixtures parity, vùng ngoài pill giữ alpha 0, geometry trước/sau style không đổi và wallpaper crop khớp content rect ở viewport 16:9, vuông và resize.
- **SC-007**: Off + no wallpaper có frame-time delta ≤5%, không asset/cache mới hoặc steady growth; ba batch Core annotate liên tiếp đạt avg ≤40 ms @ ~60 box và scripted delta App + Core ≤0,5 logical core @10 fps cho mức được công bố.
- **SC-008**: Native/WebView đạt p95 ≤66,7 ms @15 fps và OBS p95 ≤100 ms @10 fps ở fixture 1920×1080/~60 box; memory delta ≤64 MB App + Core và ≤64 MB OBS tại cùng fixture.
- **SC-009**: What’s New auto-show đúng một lần cho mỗi eligible version trong 100% version/gate tests, không chồng workflow và CTA/manual return đi đúng mục.
- **SC-010**: Full C#/Node suites có 0 failures, environment skips được ghi rõ; frontend/Release/self-contained smoke chứng minh assets và wallpaper endpoint hoạt động.
- **SC-011**: Mọi mức blur công bố có số đo trong `Docs/performance.md`; không tuyên bố game + streaming pass hoặc tổng RAM <500 MB nếu chưa có evidence.
- **SC-012**: Không có UI → App/Core reference mới, duplicate singleton, external wallpaper request hoặc image bytes trong stdio/SSE; final review không còn Critical/Important và convergence không còn gap.

## Assumptions

- Phạm vi chỉ Windows MAUI host và `ReTran.UI` RCL hiện tại; không tạo Linux/Web host hoặc project contracts riêng.
- Light/Dark/System chỉ áp cho WebView; stored preference được giữ nguyên và System chỉ là fallback khi chưa có preference. Menu nổi và result surfaces giữ palette tối, còn UI language trên WebView/menu nổi giữ behavior hiện tại.
- Wallpaper trên result surfaces chỉ nằm trong textbox; không có toàn-screen wallpaper hoặc true game/scene blur.
- Preset blur 8 px là candidate, không phải giá trị được phép bỏ qua performance gate; thứ tự fallback là 8 → 4 → 2 px, nếu vẫn fail thì dừng trước merge để user quyết định.
- Open item tổng RAM do OCR sidecar vẫn được ghi nhận; memory gate của feature là delta, không xóa open item đó.
- SpecKit là nguồn spec/plan/tasks duy nhất; implementation dùng subagent-driven TDD, không tạo worktree mới trừ khi user yêu cầu.
