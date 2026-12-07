# Capture và OBS Appearance Contracts

## `core.start`

App mở rộng object `overlay` hiện có, giữ `cornerTicks`:

```json
{
  "overlay": {
    "cornerTicks": true,
    "appearance": {
      "revision": 3,
      "glass": "frosted",
      "strength": 60,
      "fit": "fill",
      "opacity": 25,
      "blur": 8,
      "fade": true,
      "wallpaperPath": "C:\\Users\\...\\AppData\\Local\\ReTran\\appearance\\prepared\\<id>-8.png"
    }
  }
}
```

- `wallpaperPath` chỉ có khi App prepare thành công; nó là read-only app-owned path, không phải path nguyên gốc do user nhập.
- Missing `appearance` → Off/defaults. Unknown enum/range được Core sanitize theo `data-model.md`; path null/empty/missing/corrupt → `hasWallpaper=false`, không fail Start.
- Core validate asset decode trước session loop nhưng không ghi/move/delete file. Không giữ file lock sau khi prepared bitmap đã load.
- Nếu prepare App thất bại, App gửi appearance với `wallpaperPath=null` và vẫn Start trừ khi lỗi khác ngoài phạm vi.

## `frame.translated` — effective Core appearance

Core thêm object metadata, không path/asset id:

```json
{
  "w": 1920,
  "h": 1080,
  "cornerTicks": true,
  "appearance": {
    "revision": 3,
    "glass": "frosted",
    "strength": 60,
    "fit": "fill",
    "opacity": 25,
    "blur": 8,
    "fade": true,
    "hasWallpaper": true
  },
  "boxes": []
}
```

- Metadata là giá trị **effective** sau Core sanitize/fallback.
- Missing appearance → App dùng Off để tương thích Core/frame cũ.
- App chỉ chấp nhận metadata có revision khớp session; mismatch → Off và log một lần per session.
- App ghép `WallpaperAssetId` từ session chỉ khi revision khớp và `hasWallpaper=true`; Core không thể chọn asset khác.

## `OverlayFrame`

```csharp
public sealed record OverlayAppearanceSnapshot(
    string Glass,
    int Strength,
    string Fit,
    int Opacity,
    int Blur,
    bool Fade,
    int Revision,
    string? WallpaperAssetId);

public sealed record OverlayFrame(
    int FrameWidth,
    int FrameHeight,
    DateTime TimestampUtc,
    IReadOnlyList<OverlayBox> Boxes,
    bool CornerTicks = true,
    OverlayAppearanceSnapshot? Appearance = null);
```

- Optional parameter mới đặt cuối để existing constructors/tests giữ behavior.
- `Appearance=null` → Off. Snapshot immutable và không chứa path.
- `PipelineController` là nơi duy nhất ghép Core effective metadata với App-owned asset id.

## OBS `/events` payload

```json
{
  "seq": 1,
  "frameWidth": 1920,
  "frameHeight": 1080,
  "cornerTicks": true,
  "appearance": {
    "revision": 3,
    "glass": "frosted",
    "strength": 60,
    "fit": "fill",
    "opacity": 25,
    "fade": true,
    "wallpaperUrl": "/appearance/wallpaper?revision=3"
  },
  "boxes": []
}
```

- `wallpaperUrl` chỉ có khi `OverlayFrame.Appearance.WallpaperAssetId` non-null.
- `blur` không cần trong payload vì URL trỏ prepared variant đúng blur.
- Appearance vắng/invalid → Off; boxes/dimensions/cornerTicks validation hiện có không đổi.
- Empty frame tiếp tục clear scene và không tạo wallpaper request chỉ để render nền.

## `GET /appearance/wallpaper?revision=N`

- Loopback same-origin như overlay page.
- Server lấy appearance từ latest `OverlayFrame` snapshot, không đọc global latest settings để thay session giữa chừng.
- Nếu snapshot không có asset hoặc `N != snapshot.Revision` → `404`.
- Server resolve id/blur qua `AppWallpaperStore`; query không nhận id/path. Chỉ `image/png`, `Content-Length` tối đa 64 MiB và `Cache-Control: private, max-age=31536000, immutable` cho đúng revision.
- File/stream được dispose sau response; stalled client không block publisher. Không external redirect/request.
- Browser dùng wallpaper làm layer clip bên trong `.pill`, với background size/position tính từ content rect và pill rect; `body/stage` vẫn transparent.

## Mapping và render order

1. Tính content rect bằng logic parity hiện có.
2. Layout wallpaper vào content rect: Fill=cover/center crop; Fit=contain + base fill; Stretch=exact.
3. Tính pill rect bằng font-fit/pill-grow hiện có.
4. Render: base pill → wallpaper crop với opacity/fade → border/ticks → text.
5. Vùng ngoài rounded pill không có wallpaper và giữ alpha 0; text/geometry không phụ thuộc image decode.

Off + no wallpaper bỏ các bước wallpaper/cache và giữ draw path hiện tại. Off + wallpaper giữ base pill solid và blend crop theo opacity với prepared asset, nhưng không áp glass blur/translucency.
