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
      "wallpaperPath": "C:\\Users\\...\\AppData\\Local\\ReTran\\appearance\\sessions\\3.png"
    }
  }
}
```

- Trước request, `PipelineController` tạo immutable session-owned prepared copy keyed bằng `AppearanceRevision`, mỗi PNG ≤64 MiB. `wallpaperPath` chỉ có khi prepare copy thành công; nó là read-only app-owned session-copy path, không phải source asset hay path nguyên gốc do user nhập.
- Cùng revision phải chỉ tới cùng bytes immutable. Replace/remove sau Start không được ghi/xóa copy này; App giữ ownership/lease độc lập với source `WallpaperAssetId`.
- Missing `appearance` → Off/defaults. Unknown enum/range được Core sanitize theo `data-model.md`; path null/empty/missing/corrupt → `hasWallpaper=false`, không fail Start.
- Core validate session-copy decode trước session loop nhưng không ghi/move/delete file. Không giữ file lock sau khi prepared bitmap đã load.
- Nếu prepare App thất bại, App gửi appearance với `wallpaperPath=null` và vẫn Start trừ khi lỗi khác ngoài phạm vi. Copy chưa được session sở hữu sau Start failure phải được cleanup mà không ảnh hưởng current/previous copies.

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
- App chỉ đặt `HasWallpaper=true` khi revision khớp, Core trả `hasWallpaper=true` và session copy tương ứng còn hợp lệ; Core không thể chọn path/asset khác.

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
    bool HasWallpaper);

public sealed record OverlayFrame(
    int FrameWidth,
    int FrameHeight,
    DateTime TimestampUtc,
    IReadOnlyList<OverlayBox> Boxes,
    bool CornerTicks = true,
    OverlayAppearanceSnapshot? Appearance = null);
```

- Optional parameter mới đặt cuối để existing constructors/tests giữ behavior.
- `Appearance=null` → Off. Snapshot immutable, không chứa path/asset id và được liên kết với retention lease của session copy theo `Revision`.
- `PipelineController` là nơi duy nhất ghép Core effective metadata với App-owned session copy; `HasWallpaper` chỉ true khi cả Core và copy lease đều hợp lệ.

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

- `wallpaperUrl` chỉ có khi `OverlayFrame.Appearance.HasWallpaper=true`.
- `blur` không cần trong payload vì URL trỏ immutable session copy của prepared variant đúng blur.
- Appearance vắng/invalid → Off; boxes/dimensions/cornerTicks validation hiện có không đổi.
- Empty frame tiếp tục clear scene và không tạo wallpaper request chỉ để render nền.

## `GET /appearance/wallpaper?revision=N`

- Loopback same-origin như overlay page.
- Server lấy appearance từ latest `OverlayFrame` snapshot, không đọc global latest settings để thay session giữa chừng.
- Nếu `HasWallpaper=false` hoặc `N != snapshot.Revision` → `404`.
- Sau validation, server mở immutable session copy theo `N` từ App-owned session-copy resolver; query không nhận id/path và server không resolve source id/blur qua latest settings. Core cũng không trả path/asset id.
- Resolver giữ current + previous session copies cho late/in-flight reads. Copy ra khỏi retention window thì ngừng read mới; physical delete đợi scene/session references và open responses kết thúc.
- Replace/remove source asset giữa session không được làm request/reload của active revision mất ảnh: response phải đọc cùng session-copy bytes dù source id không còn tồn tại.
- Chỉ `image/png`, `Content-Length` tối đa 64 MiB và `Cache-Control: private, max-age=31536000, immutable` cho đúng revision.
- File/stream được dispose sau response; stalled client không block publisher. Không external redirect/request.
- Browser dùng wallpaper làm layer clip bên trong `.pill`, với background size/position tính từ content rect và pill rect; `body/stage` vẫn transparent.

## Mapping và render order

1. Tính content rect bằng logic parity hiện có.
2. Layout wallpaper vào content rect: Fill=cover/center crop; Fit=contain + base fill; Stretch=exact.
3. Tính pill rect bằng font-fit/pill-grow hiện có.
4. Render: base pill → wallpaper crop với opacity/fade → border/ticks → text.
5. Vùng ngoài rounded pill không có wallpaper và giữ alpha 0; text/geometry không phụ thuộc image decode.

Off + no wallpaper bỏ các bước wallpaper/cache và giữ draw path hiện tại. Off + wallpaper giữ base pill solid và blend crop theo opacity với prepared asset, nhưng không áp glass blur/translucency.
