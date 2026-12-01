# Contracts: OBS overlay parity

## 1. `core.start`

Thêm object optional; không thay đổi các field hiện có:

```json
{
  "source": { "kind": "screen", "monitor": 0 },
  "translate": { "provider": "google", "src": "auto", "dst": "vi" },
  "overlay": { "cornerTicks": false }
}
```

- Vắng `overlay` hoặc `overlay.cornerTicks` → `true`.
- `cornerTicks` phải là JSON boolean nếu hiện diện.
- Giá trị được chốt cho toàn bộ session; `core.stop` rồi `core.start` mới nhận giá trị mới.

## 2. `frame.translated`

Core bổ sung root `cornerTicks`; các field hiện có giữ nguyên:

```json
{
  "seq": 1,
  "w": 1920,
  "h": 1080,
  "cornerTicks": false,
  "boxes": [
    { "x": 0.5, "y": 0.5, "w": 0.5, "h": 0.5, "text": "HELLO", "translated": "Xin chào", "paragraph": false }
  ]
}
```

- Cùng giá trị được đưa vào `AnnotSnapshot.CornerTicks` cho preview.
- App đọc field thành `OverlayFrame.CornerTicks`; vắng field → `true`.
- Không đổi translation/cache semantics hoặc box schema.

## 3. OBS `GET /events`

Mỗi `data:` payload có contract:

```json
{
  "seq": 1,
  "frameWidth": 1920,
  "frameHeight": 1080,
  "cornerTicks": true,
  "boxes": []
}
```

### Nonempty frame

- Dimensions lấy từ `OverlayFrame.FrameWidth/FrameHeight`.
- `cornerTicks` lấy từ `OverlayFrame.CornerTicks`.
- Renderer map/clamp box theo content rect giữ tỷ lệ.

### Empty/hidden frame

```json
{ "seq": 2, "frameWidth": 0, "frameHeight": 0, "cornerTicks": true, "boxes": [] }
```

- Luôn clear nội dung cũ; dimensions 0 chọn fallback toàn viewport nhưng không có box để vẽ.

### Backward compatibility

- Thiếu/invalid dimensions → `(0,0,viewportWidth,viewportHeight)`.
- Thiếu `cornerTicks` → `true`.
- Malformed JSON → giữ scene hợp lệ cuối, không thay payload đã lưu.
- `resize` dùng payload hợp lệ mới nhất và được gom qua một `requestAnimationFrame`.

## 4. C# record compatibility

Các field `CornerTicks`/`OverlayCornerTicks` được thêm ở cuối record/constructor với default `true`, tránh thay đổi ý nghĩa positional arguments hiện có. `TranslateCycleSink` nhận cờ optional ở cuối constructor để các test/caller cũ không đổi.
