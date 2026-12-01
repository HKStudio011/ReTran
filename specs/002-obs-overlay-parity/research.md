# Research: Đồng bộ OBS overlay

## R1 — Root cause đã được tái hiện

**Decision**: Sửa OBS ở geometry/alignment layer, không sửa OCR hay `OverlayLayout` native.

**Evidence**: Harness dùng nguyên OBS assets với viewport 1000×1000, frame 1920×1080 và box `(0.5,0.5,0.5,0.5)` cho kết quả OBS `500×500`, trong khi contract native là `500×281.25`. Browser đo `text-align`, `align-items`, `justify-content` đều `center`; native dùng `Near/Near`. Bốn `OverlayLayoutTests` pass.

**Alternatives rejected**: Chỉ chỉnh CSS text-align không giải quyết stretched geometry; thay OCR coordinates sẽ phá cả ba bề mặt đang dùng normalized box.

## R2 — Một nguồn cờ tick theo session

**Decision**: App gửi `overlay.cornerTicks` trong `core.start`; Core lưu vào session sink và phát `cornerTicks` trên `frame.translated` cùng annotation snapshot.

**Rationale**: Preview, App overlay và OBS đọc cùng giá trị từ một Core session. Không cần App giữ thêm một session field trùng với Core và không thể xảy ra OBS đổi trước preview.

**Alternatives rejected**: App gắn cờ riêng sau khi nhận frame tạo hai nguồn state; đọc `AppSettings` trực tiếp ở mỗi renderer làm thay đổi giữa session gây lệch bề mặt.

## R3 — Áp dụng từ session tiếp theo

**Decision**: Setting được lưu ngay nhưng chỉ đọc khi dựng `core.start`; không thêm RPC đổi style runtime.

**Rationale**: Đây là semantics user đã chọn. Nó giữ session snapshot nhất quán và tránh race giữa annotation loop, App overlay và Browser Source.

**Alternatives rejected**: Restart pipeline tự động làm gián đoạn capture/OCR; runtime style RPC thêm lifecycle mới không cần thiết cho tick trang trí.

## R4 — OBS geometry và fallback

**Decision**: SSE gửi `frameWidth`, `frameHeight`, `cornerTicks`; JS tính content rect bằng `min(vw/fw, vh/fh)`, clamp box và render lại payload mới nhất khi resize.

**Rationale**: Đây là cùng công thức `OverlayLayout.ContentRect`. Payload cũ thiếu dimensions fallback toàn viewport; thiếu tick mặc định `true`.

**Alternatives rejected**: Stretch theo viewport là lỗi hiện tại; chỉ recompute khi có SSE mới để Browser Source giữ geometry cũ sau resize.

## R5 — Pill và text parity

**Decision**: OBS dùng inset 4 px trái/trên/dưới, sát phải; text căn trái/trên; font-fit đo trên inner dimensions.

**Rationale**: Đồng bộ `BoxAnnotationStyle.InnerRect` và `CreateTextFormat` native mà không thay đổi thuật toán shrink/grow đã được duyệt trước.

**Alternatives rejected**: Giữ center sẽ vi phạm yêu cầu “giống lớp phủ trong game”; viết lại font-fit là ngoài phạm vi.

## R6 — Regression không dependency mới

**Decision**: Dùng xUnit hiện có cho C# và Node `node:test`/`vm` với fake DOM cho `overlay.js`; browser harness kiểm tra CSS/tích hợp thật.

**Rationale**: Node test có thể RED ở geometry, resize, malformed payload và tick on/off mà không thêm package hoặc thay đổi production module format.

**Alternatives rejected**: Chỉ test thủ công không giữ regression; thêm Playwright/jsdom là dependency không cần thiết cho static script nhỏ.

## R7 — Compatibility

**Decision**: Field mới được thêm ở cuối positional records/constructor với default `true`; JSON fields đều optional.

**Rationale**: Các caller/test cũ tiếp tục compile và giữ behavior tick bật; client cũ không gửi `overlay` vẫn start được.

**Alternatives rejected**: Chèn field giữa `AppSettings` hoặc bắt buộc JSON key sẽ phá source/wire compatibility.

## R8 — Performance

**Decision**: Chỉ thêm branch khi vẽ tick và phép tính tuyến tính theo box; resize được gom bằng một `requestAnimationFrame`.

**Rationale**: Không thêm capture, OCR, allocation đáng kể hay vòng render liên tục. `annotbench` phải giữ 63-box average ≤40 ms và Node test chứng minh resize burst chỉ giữ một callback.
