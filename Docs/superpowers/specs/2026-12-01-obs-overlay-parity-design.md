# Thiết kế: Đồng bộ OBS với overlay game và tùy chọn bốn tick góc

- Ngày: 2026-12-01
- Trạng thái: **Chờ user duyệt**
- Phạm vi: hotfix độc lập trước khi tách `ReTran.UI`.
- Quyết định của user: nút bật/tắt tick áp dụng cho **cả preview Core, overlay game và OBS**.

## 1. Bằng chứng và nguyên nhân gốc

Harness tạm chạy nguyên `overlay.html`, `overlay.css` và `overlay.js` hiện tại với frame giả lập 1920×1080, viewport 1000×1000 và box `(x=0.5, y=0.5, w=0.5, h=0.5)`:

| Kết quả | OBS hiện tại | `OverlayLayout` native |
|---|---:|---:|
| X / Y | 500 / 500 | 500 / 500 |
| Width | 500 | 500 |
| Height | **500** | **281.25** |
| Căn nội dung | **center / center** | **Near / Near** |

Bốn test `ReTran.Tests.OverlayLayoutTests` chạy pass, xác nhận native là reference đang hoạt động đúng.

Nguyên nhân:

1. `OverlayFeedServer.ComposePayload` chỉ gửi `seq` và `boxes`, thiếu kích thước frame nên JS không thể tính letterbox/pillarbox.
2. `overlay.js` map phần trăm trực tiếp lên toàn viewport, khác `OverlayLayout.ContentRect` native.
3. `.pill` đang căn giữa và không dùng inset 4 px của `BoxAnnotationStyle` native.
4. OBS render theo viewport hiện tại nhưng không render lại khi resize nếu chưa có frame mới.

## 2. Mục tiêu và ngoài phạm vi

### Mục tiêu

- OBS giữ đúng tỷ lệ frame, vị trí/clamp box, căn trái-trên và inset giống overlay game.
- Một setting `OverlayCornerTicks` dùng chung cho cả ba bề mặt; mặc định `true` để giữ behavior hiện tại.
- Trong cùng một phiên capture, cả ba bề mặt dùng cùng giá trị tick.
- Tương thích payload cũ: thiếu frame dimensions thì fallback toàn viewport; thiếu cờ tick thì coi là `true`.

### Ngoài phạm vi

- Không tách RCL, không làm Settings popup/Appearance trong hotfix này.
- Không đổi OCR, translation, box-fit, màu pill, font, reconciliation hoặc capture cadence.
- Không thêm RPC runtime để đổi style giữa phiên.
- Không tùy chỉnh màu/kích thước riêng của tick.

## 3. Các cách đã cân nhắc

1. **Chỉ sửa OBS:** nhỏ nhất nhưng không đáp ứng quyết định đồng bộ cả ba bề mặt.
2. **Đổi style ngay trong phiên qua RPC mới:** cần thêm control channel và xử lý race giữa Core/App/OBS; chưa cần thiết cho một tick trang trí.
3. **Một cờ theo phiên capture — đã chọn:** đọc setting khi `core.start`, truyền cùng giá trị tới Core preview và `OverlayFrame`; overlay game/OBS tiêu thụ cùng snapshot đó. UI ghi rõ “áp dụng từ phiên capture tiếp theo”.

## 4. Thiết kế

### 4.1 Setting và UI hiện tại

- Thêm `AppSettings.OverlayCornerTicks = true` với default cho file settings cũ và round-trip JSON.
- Trong `SettingsPanel` hiện tại, thêm nhóm **Overlay** với checkbox bật/tắt bốn tick góc và hint “Áp dụng cho preview, overlay game và OBS từ phiên capture tiếp theo”.
- Lưu qua `AppSettingsService.Update`; không restart pipeline và không ghi Core state trực tiếp.
- Khi tách Settings popup sau, nhóm này trở thành mục Overlay độc lập mà không đổi schema.

### 4.2 Contract theo phiên capture

- `PipelineController` snapshot `OverlayCornerTicks` khi dựng `core.start`.
- Request `core.start` có `overlay.cornerTicks`; vắng key → `true` để client cũ không đổi behavior.
- Core parse cờ vào `StartSpec`, đưa vào snapshot annotate và phát cùng cờ trên `frame.translated` của session.
- `OverlayFrame` mang cùng cờ (field optional mặc định `true`) do `PipelineController` đọc từ `frame.translated`; như vậy Core là nguồn state duy nhất cho cả ba bề mặt.
- Đổi checkbox giữa phiên chỉ được lưu; không làm các bề mặt lệch nhau. Giá trị mới áp dụng đồng loạt ở `core.start` tiếp theo.

### 4.3 Preview Core và overlay game

- `AnnotSnapshot` giữ cờ tick của session; `FrameAnnotator.DrawBoxes` chỉ gọi `DrawTicks` khi cờ bật.
- `OverlayLayout` chuyển cờ từ `OverlayFrame` sang dữ liệu render; `Win32OverlayHost.DrawBoxes` chỉ vẽ tick khi cờ bật.
- Pill/text và toạ độ native hiện có không đổi. Cờ tắt chỉ bỏ bốn nhánh góc, không bỏ viền pill.

### 4.4 OBS payload và renderer

`ComposePayload` bổ sung ở root:

```json
{
  "seq": 1,
  "frameWidth": 1920,
  "frameHeight": 1080,
  "cornerTicks": true,
  "boxes": []
}
```

Payload rỗng dùng dimensions `0` và `cornerTicks=true`; không có box nên không tạo khác biệt hiển thị.

JavaScript:

- Lưu payload hợp lệ mới nhất và render bằng một hàm dùng chung cho SSE và resize.
- Tính content rect bằng `scale = min(vw/frameWidth, vh/frameHeight)`, giống `OverlayLayout.ContentRect`.
- Map và clamp từng box trong content rect; bỏ box có width/height ≤ 0.
- Khi dimensions vắng/không hợp lệ, fallback `(0, 0, vw, vh)` theo native.
- `resize` được gom qua một `requestAnimationFrame`; không tạo vòng render liên tục.
- Chỉ tạo bốn `.tick` khi `cornerTicks !== false`; mỗi frame mới vẫn thay scene như hiện tại.

CSS/fit:

- Pill dùng inset native: 4 px trái/trên/dưới, sát phải.
- Text dùng `text-align:left`, `align-items:flex-start`, `justify-content:flex-start`.
- Font-fit đo trên inner width/height sau inset, thay vì toàn box; giữ thuật toán shrink/grow hiện có.
- Không thay đổi màu, border pill hay font family.

## 5. Regression và acceptance

### Automated

- Settings: default file cũ và round-trip `OverlayCornerTicks`.
- `PipelineController`: `core.start` mang cờ; frame App giữ đúng cờ của session; đổi setting giữa phiên không làm lệch session hiện tại.
- Core parse: vắng key → `true`, nhận `false`; snapshot/annotator tắt đúng tick.
- `OverlayLayout`/Win32 render: cờ tắt không tạo tick, pill vẫn hiện.
- `OverlayFeedServerTests`: payload có dimensions và cờ đúng; payload rỗng tương thích.
- Lặp lại harness trước fix làm regression: sau fix, box 1000×1000 phải là `(500,500,500,281.25)`, pill căn trái/trên; đổi viewport vẫn đúng sau resize; `cornerTicks=false` không còn `.tick`.

### Manual/performance

- Kiểm tra viewport 16:9, viewport vuông và Browser Source có letterbox/crop.
- Bật/tắt rồi start session mới: preview Core, overlay game và OBS cùng trạng thái.
- Full C# suite, frontend build và Release solution build.
- Chạy annotate benchmark sau khi đổi `FrameAnnotator`; không được vượt budget 40 ms/khung ở kịch bản hiện có. JS chỉ thêm phép tính tuyến tính theo box và render theo resize/frame.

## 6. Quan hệ với thiết kế cũ

Thiết kế này thay phần “không đồng bộ căn lề native/web” và “không thêm settings UI” ở `2026-11-13-overlay-text-fit-design.md` **chỉ cho phạm vi nêu trên**. Các quyết định font-fit/pill-grow của spec đó vẫn giữ nguyên.
