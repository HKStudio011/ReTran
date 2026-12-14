# Feature Specification: Tách ReTran.UI theo vertical slices

**Feature Branch**: `ui-rcl-foundation`

**Created**: 2026-12-04

**Status**: Ready for planning

**Input**: Tách Razor UI và frontend sang một thư viện dùng chung theo `D:\Code\template`, giữ Windows MAUI host và behavior hiện tại, đồng thời chỉ chuẩn bị tương thích PlatformInfo/PlatformRenderModes cho host khác sau này.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - UI nền tảng chạy độc lập khỏi App (Priority: P1)

Người duy trì muốn frontend và các thành phần nền tảng UI nằm trong một thư viện riêng, không phụ thuộc ngược vào ứng dụng Windows. App vẫn khởi động bình thường, theme/ngôn ngữ và dynamic module load hoạt động như trước, còn platform compatibility được khởi tạo từ host mà không tạo host mới.

**Why this priority**: Đây là điều kiện để mọi component tiếp theo di chuyển an toàn mà không tạo vòng dependency hoặc phá static assets/routing.

**Independent Test**: Chạy nền thư viện mới với host Windows, mở các route hiện có, đổi theme/ngôn ngữ, kiểm tra dynamic import và publish self-contained chứa assembly/static assets của thư viện.

**Acceptance Scenarios**:

1. **Given** nền UI mới, **When** kiểm tra dependencies, **Then** nó không tham chiếu ngược App/Core và App tham chiếu nó như một assembly thật.
2. **Given** host Windows, **When** app khởi động, **Then** platform identity được khởi tạo từ host và compatibility mapping trả kết quả đúng mà không thêm host/render mode mới.
3. **Given** UI chạy bình thường, **When** đổi theme/ngôn ngữ, **Then** cùng một ES module được nạp từ static assets của thư viện và không còn request URL cũ.
4. **Given** các components chưa chuyển hết, **When** mở route hiện có, **Then** transitional routing vẫn tìm thấy chúng và không có route nào biến mất.

---

### User Story 2 - Các màn hình nghiệp vụ giữ nguyên behavior sau khi chuyển (Priority: P2)

Người duy trì chuyển UpdateModal, LlmStartupModal, Profiles, Home, Setup và Settings sang thư viện UI. Người dùng vẫn thực hiện được các thao tác quen thuộc mà không nhận thấy thay đổi về trạng thái, dữ liệu hay vòng đời setup/update.

**Why this priority**: Đây là giá trị chính của việc tách UI: cấu trúc mới không được phá vỡ các workflow hiện có.

**Independent Test**: Kiểm thử từng màn hình sau khi chuyển bằng cùng hành vi hiện có, gồm update/cancel, LLM startup, profile import/export, source start/stop, wizard và settings.

**Acceptance Scenarios**:

1. **Given** một component dùng concrete service trước đây, **When** nó chạy từ thư viện UI, **Then** nó giao tiếp qua UI-facing contract và App forward contract đó tới cùng singleton implementation.
2. **Given** Home cần setup gate, **When** chưa có full wizard facade, **Then** gate tối thiểu đã sẵn sàng trước và vẫn giữ start/stop behavior.
3. **Given** Profiles cần chọn file/export/mở thư mục, **When** thao tác từ UI, **Then** adapter do App cung cấp thực hiện mà UI không phụ thuộc MAUI/Win32.
4. **Given** setup/settings đang có state, **When** chuyển component, **Then** answers, deferred saves, model operations, update và overlay settings không bị reset hoặc đổi semantics.

---

### User Story 3 - Toàn bộ shell và gói phát hành dùng thư viện UI (Priority: P3)

Sau khi mọi child đã chuyển, MainLayout, NotFound và Routes cũng chạy từ thư viện. Gói self-contained trên Windows mở được toàn bộ routes, drawers và modals mà không còn Razor components hay frontend build cũ trong App.

**Why this priority**: Hoàn tất ranh giới kiến trúc và đảm bảo người dùng cuối nhận được gói hoạt động đúng, không chỉ solution compile được.

**Independent Test**: Chạy app self-contained từ gói publish, mở `/`, `/settings`, `/not-found`, drawers/modals và kiểm tra console/dynamic imports/static assets.

**Acceptance Scenarios**:

1. **Given** mọi child đã ở thư viện, **When** Routes khởi tạo, **Then** router quét assembly UI thay vì `MauiProgram` và MainPage tạo root component từ UI.
2. **Given** gói self-contained, **When** mở app, **Then** assembly và static assets của UI được nạp từ layout publish mới và không còn Razor/frontend build cũ trong App.
3. **Given** publish gate, **When** kiểm tra artifacts, **Then** UI assembly, host index và `_content/ReTran.UI/build/assets/main.js/styles.css` tồn tại, còn overlay-feed và fonts giữ nguyên vị trí/behavior.

---

### Edge Cases

- Static-web-assets manifest cũ có thể giữ URL hoặc output cũ sau khi chuyển project; cần clean/rebuild thay vì copy thủ công.
- Đăng ký concrete và interface theo hai cách tạo mới có thể làm mất shared state, subscriptions và native windows.
- Setup gate phải tồn tại trước Home, trong khi full wizard facade chỉ được mở rộng ở slice SetupModal.
- Hai `OcrModelInfo` khác nhau không được gộp hoặc đổi tên trong migration.
- Static assets của OBS và fonts phải giữ nguyên vì chúng không thuộc Blazor RCL assets.
- Generated frontend output vẫn được track để CI/release hiện tại không cần Node setup mới.
- Compile thành công không đồng nghĩa route discovery, DI hay ES module runtime hoạt động.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Razor components và frontend MUST chuyển sang một thư viện UI độc lập, không tham chiếu ngược App/Core.
- **FR-002**: UI-facing contracts/DTOs và platform primitives MUST nằm trong thư viện UI; không tạo project contracts riêng trừ khi có consumer thứ ba thật sự cần.
- **FR-003**: App MUST giữ composition root, concrete services và platform implementations; mọi UI contract MUST forward tới cùng singleton implementation hiện có.
- **FR-004**: Thư viện UI MUST NOT phụ thuộc MAUI, EF Core, Win32, FilePicker, Process, SetupState hoặc SetupPaths.
- **FR-005**: Windows host MUST khởi tạo `PlatformInfo`; `PlatformRenderModes` MUST map MAUI/Hybrid thành null và Blazor intents theo built-in modes mà không thêm host hoặc `@rendermode` mới.
- **FR-006**: Vite frontend MUST giữ ES module và được nạp từ `_content/ReTran.UI`; dynamic import và script tag MUST dùng cùng module URL.
- **FR-007**: Frontend output MUST tiếp tục được track, không yêu cầu thay đổi CI/release để thêm Node.
- **FR-008**: Transitional routing MUST quét cả App và UI assemblies; Routes cuối cùng MUST quét UI assembly thay vì `MauiProgram`.
- **FR-009**: Setup gate tối thiểu MUST có trước Home; full wizard facade MUST mở rộng cùng gate đó khi chuyển SetupModal.
- **FR-010**: Mọi workflow hiện có của update, LLM startup, profiles, Home, Setup và Settings MUST giữ nguyên behavior/state/event ordering.
- **FR-011**: OBS overlay-feed và fonts MUST giữ nguyên vị trí và loading behavior.
- **FR-012**: Publish self-contained MUST chứa UI assembly và static assets đúng layout, đồng thời mở được routes/drawers/modals và dynamic import trên Windows.
- **FR-013**: Mỗi vertical slice MUST có focused verification và runtime smoke phù hợp; full C#/Node suites, frontend build và Release build MUST được chạy ở cuối feature với environment skips được ghi rõ.
- **FR-014**: Migration MUST NOT thêm capture/OCR/IPC/redraw work hoặc thay đổi App/Core process separation.

### Key Entities *(include if feature involves data)*

- **UI assembly**: Razor components, frontend, UI contracts/DTOs và platform primitives; không chứa implementation App.
- **UI-facing contracts**: Giao diện tối thiểu để Razor giao tiếp với concrete services do App sở hữu.
- **Platform identity**: Thông tin host được đăng ký một lần bởi Windows MAUI host và dùng cho compatibility mapping.
- **Static UI assets**: ES module, CSS và các file được publish dưới `_content/ReTran.UI`.
- **Singleton implementations**: Các concrete services hiện có được forward cho UI contracts mà không nhân bản state.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: 100% routes `/`, `/settings`, `/not-found` và drawers/modals dùng trong acceptance mở được từ UI assembly mới, không có lỗi DI hoặc lỗi console do missing assets.
- **SC-002**: 100% static requests cho Vite dùng `_content/ReTran.UI`; 0 request tới `build/assets/...` cũ và theme/ngôn ngữ hoạt động được sau khi đổi.
- **SC-003**: Không có reference `UI → App` hoặc `UI → Core`; mọi UI-facing implementation trong acceptance resolve về cùng singleton hiện có.
- **SC-004**: Toàn bộ behavior tests hiện có và regressions mới chạy với 0 failures; mọi environment skip được ghi rõ và không tính là pass.
- **SC-005**: Publish self-contained có đủ UI assembly/static assets và smoke trên Windows xác nhận dynamic import, theme, routes, drawers và modals hoạt động.
- **SC-006**: Không thay đổi capture/OCR/IPC cadence hoặc App/Core process isolation; không có duplicate controller/state được tạo trong DI smoke.
- **SC-007**: Sau mỗi vertical slice, solution build và focused smoke đều được ghi nhận trước khi chuyển slice tiếp theo.

## Assumptions

- Phạm vi chỉ có Windows MAUI host; enum/compatibility metadata không hứa Linux/Web đã chạy.
- Không tạo project `ReTran.Contracts`; contracts nằm trong `ReTran.UI` cho tới khi có consumer thứ ba thật sự cần tách.
- Namespace C# hiện có được giữ khi khả thi để giảm churn; assembly mới là boundary chính.
- `overlay-feed` và fonts ở lại App vì chúng không phải Blazor RCL assets.
- Migration `SettingsPanel`/`Pages/Settings` và việc giữ nguyên toàn bộ behavior Settings/appearance hiện có thuộc feature; chỉ redesign Settings popup, Appearance work mới (glass, wallpaper, display customization mới), PlayTranslate và host mới là các workstream độc lập sau feature này.
- SpecKit là nguồn spec/plan/tasks duy nhất; Superpowers dùng cho TDD, review và verification.
