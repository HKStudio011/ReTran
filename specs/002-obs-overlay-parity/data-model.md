# Data Model: OBS overlay parity

## `AppSettings.OverlayCornerTicks`

- Type: `bool`, optional parameter ở cuối `AppSettings`.
- JSON: `overlayCornerTicks`, camelCase theo serializer hiện có.
- Default: `true` khi field vắng hoặc dùng `AppSettings.Default`.
- Persistence: `%LOCALAPPDATA%\ReTran\settings.json`, lưu ngay khi user thay đổi.
- Runtime: chỉ snapshot vào `core.start` tiếp theo; thay đổi giữa session không ghi đè session hiện tại.

## `core.start` overlay options

- `overlay`: object optional.
- `overlay.cornerTicks`: `bool` optional, default `true` khi `overlay` hoặc field vắng.
- Giá trị không phải boolean được coi là contract violation như các field typed khác; không coerce chuỗi `"false"`.

## `AnnotSnapshot.CornerTicks`

- Type: `bool`, optional field ở cuối record, default `true`.
- Scope: một Core session; sink phát cùng giá trị vào annotation snapshot và `frame.translated`.
- `FrameAnnotator` chỉ dùng field để quyết định bốn tick; không làm thay đổi geometry, pill hoặc text.

## `OverlayFrame.CornerTicks`

- Type: `bool`, optional field ở cuối record, default `true`.
- Nguồn: `frame.translated.cornerTicks`; payload thiếu field được đọc là `true`.
- Consumers: `OverlayLayout`/Win32 overlay và `OverlayFeedServer`.

## `DrawBox.CornerTicks`

- Type: `bool`, optional field ở cuối record, default `true`.
- Nguồn: `OverlayFrame.CornerTicks`, giữ nguyên khi map/clamp normalized box.
- Consumer: `Win32OverlayHost.DrawBoxes`; `false` chỉ bỏ `DrawTicks`.

## SSE frame payload

| Field | Type | Rule |
|---|---|---|
| `seq` | integer | Giữ semantics tăng theo payload đã enqueue. |
| `frameWidth` | integer | `>0` với frame hợp lệ; payload rỗng dùng `0`. |
| `frameHeight` | integer | `>0` với frame hợp lệ; payload rỗng dùng `0`. |
| `cornerTicks` | boolean | Lấy từ `OverlayFrame`; payload rỗng/vắng dùng `true`. |
| `boxes` | array | Giữ normalized coordinates và text fields hiện có. |

Dimensions `<=0`, thiếu hoặc không finite được renderer xử lý bằng content rect toàn viewport. Renderer không persist payload hoặc setting; nó chỉ giữ payload hợp lệ mới nhất trong page lifetime.

## Geometry

- Normalized box: `x`, `y`, `w`, `h` theo frame nguồn.
- Content rect: giữ tỷ lệ và căn giữa vùng nội dung trong viewport, tạo letterbox/pillarbox khi cần.
- Map: `contentX + x*contentW`, `contentY + y*contentH`, `w*contentW`, `h*contentH` rồi clamp như native.
- Pill inner rect: inset 4 px trái/trên/dưới, sát phải; không thay đổi normalized box gốc.
