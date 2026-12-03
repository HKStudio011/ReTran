# Feature Specification: Đồng bộ OBS overlay và tùy chọn bốn tick góc

**Feature Branch**: `obs-overlay-parity`

**Created**: 2026-12-01

**Status**: Ready for planning

**Input**: Sửa OBS overlay để hiển thị giống lớp phủ trong game; bổ sung setting bật/tắt viền bốn góc cho bản xem trước, lớp phủ trong game và OBS, áp dụng đồng loạt từ phiên capture tiếp theo.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Văn bản dịch bám đúng vị trí trên OBS (Priority: P1)

Người dùng thêm overlay vào OBS với kích thước Browser Source khác tỷ lệ khung hình capture. Họ muốn từng bản dịch xuất hiện đúng trên vùng chữ tương ứng của game, có cùng cách căn lề với lớp phủ trong game thay vì bị kéo giãn hoặc căn giữa khác biệt.

**Why this priority**: Sai vị trí và tỷ lệ làm mất giá trị chính của overlay trên stream và là lỗi đã được người dùng báo trực tiếp.

**Independent Test**: Phát một frame có tỷ lệ và vị trí box đã biết tới OBS ở nhiều kích thước viewport; đo vị trí/kích thước/căn lề của box và đối chiếu lớp phủ trong game mà không cần bật tính năng tùy chỉnh tick.

**Acceptance Scenarios**:

1. **Given** frame 1920×1080 trong viewport 1000×1000 và box `(0.5,0.5,0.5,0.5)`, **When** overlay hiển thị, **Then** box có vị trí `(500,500)` và kích thước `500×281.25` với dung sai tối đa 1 px.
2. **Given** Browser Source thay đổi kích thước nhưng chưa có frame capture mới, **When** viewport mới có hiệu lực, **Then** frame hiện tại được bố trí lại đúng tỷ lệ mà không cần chờ frame mới.
3. **Given** một bản dịch trong OBS, **When** so với lớp phủ trong game, **Then** nội dung đều căn trái/trên và pill có cùng inset, không còn kiểu căn giữa khác biệt.
4. **Given** payload cũ không có kích thước frame, **When** overlay nhận payload, **Then** nó vẫn hiển thị bằng fallback toàn viewport và không phát sinh lỗi runtime.

---

### User Story 2 - Bật/tắt đồng bộ bốn tick góc (Priority: P2)

Người dùng muốn chọn có hiển thị bốn nhánh tick ở các góc của box kết quả hay không. Một lựa chọn được lưu lại và áp dụng nhất quán cho bản xem trước trong app, lớp phủ trong game và OBS từ phiên capture tiếp theo.

**Why this priority**: Người dùng cần kiểm soát mức độ trang trí của kết quả nhưng không được làm các bề mặt hiển thị lệch nhau trong cùng một phiên.

**Independent Test**: Thay đổi lựa chọn rồi bắt đầu phiên capture mới; kiểm tra cả ba bề mặt có cùng trạng thái tick, bản dịch và pill vẫn hiển thị, đồng thời khởi động lại app vẫn giữ lựa chọn.

**Acceptance Scenarios**:

1. **Given** setting chưa từng tồn tại, **When** chạy phiên capture, **Then** tick được bật để giữ hành vi hiện tại.
2. **Given** tick đang tắt và setting đã được lưu, **When** bắt đầu phiên capture mới, **Then** cả ba bề mặt không có nhánh tick nào nhưng pill và bản dịch vẫn hiển thị.
3. **Given** setting được thay đổi giữa một phiên đang chạy, **When** phiên đó tiếp tục, **Then** cả ba bề mặt giữ nguyên trạng thái cũ; **When** phiên mới bắt đầu, **Then** cả ba cùng áp dụng giá trị mới.
4. **Given** payload cũ không mang thông tin tick, **When** OBS hiển thị, **Then** tick được coi là bật để giữ tương thích.

---

### Edge Cases

- Frame dimensions bằng 0, âm, thiếu hoặc không hợp lệ phải dùng fallback an toàn thay vì tạo giá trị vô hạn/NaN.
- Box vượt mép frame, có tọa độ âm, width/height bằng 0 hoặc sau clamp không còn diện tích phải được xử lý giống lớp phủ trong game.
- Danh sách box rỗng phải xóa nội dung cũ và không tạo tick hay pill mới.
- Resize liên tục không được tạo vòng render vô hạn hoặc chồng nhiều lượt render cho cùng một thay đổi.
- Tắt tick chỉ bỏ bốn nhánh góc, không loại bỏ pill, viền pill, văn bản hoặc thay đổi vị trí box.
- Box quá nhỏ và nội dung phải nở xuống vẫn tuân theo hành vi font-fit/pill-grow hiện có.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: OBS MUST giữ đúng tỷ lệ khung capture khi viewport khác tỷ lệ, dùng letterbox/pillarbox tương đương lớp phủ trong game.
- **FR-002**: OBS MUST map và clamp từng box theo vùng nội dung thực tế, loại bỏ box không còn diện tích sau clamp.
- **FR-003**: OBS MUST dùng cùng căn trái/trên và inset pill với lớp phủ trong game, đồng thời giữ hành vi font-fit/pill-grow hiện có.
- **FR-004**: OBS MUST bố trí lại frame hợp lệ mới nhất khi viewport thay đổi kể cả khi chưa nhận frame mới, với các lượt resize cùng thời điểm được gom hợp lý.
- **FR-005**: Payload thiếu frame dimensions MUST fallback toàn viewport; payload cũ MUST NOT gây lỗi runtime.
- **FR-006**: Người dùng MUST có một setting bật/tắt bốn tick góc được lưu qua các lần khởi động, với giá trị mặc định là bật.
- **FR-007**: Setting tick MUST áp dụng cho bản xem trước trong app, lớp phủ trong game và OBS.
- **FR-008**: Trong một phiên capture, cả ba bề mặt MUST dùng cùng trạng thái tick; thay đổi setting giữa phiên MUST chỉ có hiệu lực từ phiên capture tiếp theo.
- **FR-009**: Tắt tick MUST chỉ loại bỏ bốn nhánh góc và MUST NOT làm mất pill, viền pill hay bản dịch.
- **FR-010**: Payload OBS thiếu thông tin tick MUST được hiểu là tick bật để giữ tương thích ngược.
- **FR-011**: Payload rỗng MUST xóa nội dung cũ; payload không hợp lệ MUST NOT phá frame hợp lệ đang hiển thị.
- **FR-012**: Thay đổi render MUST giữ hiệu năng trong ngân sách annotate và overlay hiện có của dự án.

### Key Entities *(include if feature involves data)*

- **Khung capture**: Kích thước nguồn và danh sách box tương ứng, là căn cứ để giữ tỷ lệ khi hiển thị ở viewport khác.
- **Box bản dịch**: Tọa độ tương đối, kích thước, nội dung gốc/bản dịch và hình thức pill/tick liên quan.
- **Tùy chọn hiển thị tick**: Lựa chọn được lưu của người dùng, mặc định bật và được chốt theo từng phiên capture.
- **Phiên capture**: Khoảng thời gian mà cả ba bề mặt dùng cùng giá trị tick; phiên mới là thời điểm áp dụng thay đổi.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Với kịch bản frame 1920×1080, viewport 1000×1000 và box `(0.5,0.5,0.5,0.5)`, kết quả đo được là `(500,500,500,281.25)` với dung sai tối đa 1 px thay vì `500×500` như trước.
- **SC-002**: 100% kịch bản acceptance về viewport và resize giữ đúng tỷ lệ/vị trí; resize không cần frame mới và không phát sinh lỗi runtime.
- **SC-003**: Khi tick tắt, 0 nhánh tick xuất hiện trên cả ba bề mặt trong phiên mới; khi bật, mỗi box hiển thị đủ bốn nhánh, còn pill và bản dịch luôn được giữ.
- **SC-004**: Trong 100% thay đổi setting giữa phiên, không có thời điểm một bề mặt đổi trước các bề mặt còn lại; phiên tiếp theo áp dụng đồng loạt giá trị mới.
- **SC-005**: Payload cũ thiếu dimensions/tick vẫn hiển thị được với fallback và mặc định tương thích; payload rỗng xóa đúng nội dung cũ.
- **SC-006**: Toàn bộ test liên quan và full suite có 0 failures; mọi environment skip được ghi rõ và không tính là pass.
- **SC-007**: Benchmark annotate tiếp tục đạt ngân sách ≤40 ms/khung ở kịch bản hiện có; resize không tạo vòng render liên tục ngoài sự kiện frame/resize thực tế.

## Assumptions

- Phạm vi hotfix vẫn chỉ nhằm Windows host hiện tại; không liên quan việc tách RCL hoặc thêm Linux/Web host.
- Người dùng đã chọn đồng bộ cả ba bề mặt và chấp nhận thay đổi tick có hiệu lực từ phiên capture tiếp theo.
- Trạng thái mặc định là tick bật để tránh thay đổi giao diện ngoài ý muốn sau khi nâng cấp.
- Không đổi OCR, translation, font-fit, màu sắc, cadence, OCR reconciliation hoặc các tính năng PlayTranslate trong feature này.
- Quy trình dự án dùng SpecKit làm nguồn spec/plan/tasks duy nhất và Superpowers cho TDD, review và verification.
