# Data Model: Settings modal, Appearance và What’s New

## `AppearancePreference` — optional fields trên `AppSettings`

Mọi field có default để file trước feature deserialize không đổi behavior. Các `with` updates hiện có giữ nguyên chúng.

| Field | Type/default | Validation và semantics |
|---|---|---|
| `AppearanceGlass` | `string = "off"` | `off`, `transparent`, `frosted`; giá trị lạ → `off`. Off + wallpaper giữ base surface solid và blend ảnh theo `WallpaperOpacity`, chỉ tắt glass blur/translucency. |
| `AppearanceGlassStrength` | `int = 60` | Clamp `0..100`; inert khi Off. 0 = solid/no blur; 100 = tối đa 50% translucency/WebView blur 12 px. |
| `WallpaperAssetId` | `string? = null` | GUID format `N` do App sinh; null/empty/sai format/missing asset → no wallpaper. Không nhận filesystem path. |
| `WallpaperFit` | `string = "fill"` | `fill`, `fit`, `stretch`; giá trị lạ → `fill`. |
| `WallpaperOpacity` | `int = 25` | Clamp `0..100`, phần trăm wallpaper trên base fill. |
| `WallpaperBlur` | `int = 8` | Clamp `0..24` px; candidate mặc định chỉ công bố sau perf gate. |
| `WallpaperFade` | `bool = true` | Fade wallpaper về base pill/page tại edges; không làm mờ text. |
| `AppearanceRevision` | `int = 0` | Giá trị âm →0 khi sanitize. Tăng khi Glass/wallpaper thay đổi; không tăng cho theme/language/What’s New. Tràn int → lỗi update, không wrap về cache cũ. |
| `LastSeenWhatsNewVersion` | `string? = null` | Full assembly version đã dismiss/CTA; không phải display tag và không tự ghi khi render. |

`Theme` và UI language không được thêm vào `AppSettings` trong feature này: tiếp tục WebView localStorage/I18nService hiện có.

## `WallpaperAssetInfo`

| Field | Type/default | Validation và semantics |
|---|---|---|
| `Id` | `string` | GUID format `N` do App sinh; không chứa path separators. |
| `Width` | `int` | Decoded width, `1..4096` px. |
| `Height` | `int` | Decoded height, `1..4096` px. |
| `LengthBytes` | `long` | Kích thước normalized/prepared PNG, `1..67.108.864` bytes (64 MiB); input nguyên gốc tối đa 10 MB. |
| `ContentType` | `string = "image/png"` | Chỉ normalized PNG được persist/serve. |

### Asset lifecycle

`none → importing → validated → prepared(asset,blur) → active(session revision) → removed`.

- Import: temp file → signature/decode/dimensions validation → normalize → atomic move → settings update. Settings failure xóa asset mới, giữ cũ.
- Replace: cùng sequence; asset cũ chỉ bị xóa sau settings update thành công.
- Remove: clear settings trước, sau đó delete asset; file orphan không được rediscovery/load.
- Missing/corrupt ở Start: log/toast + snapshot no-wallpaper; capture tiếp tục.
- Input formats: PNG/JPEG; WebP/unsupported/sai signature/quá 10 MB hoặc 4096×4096 → reject trước settings update.
- Normalized/prepared PNG vượt 64 MiB → reject/fallback; giữ tối đa hai prepared variants/asset (tối đa 128 MiB disk cache trên asset), evict variant cũ hơn theo LRU trước khi tạo variant mới.

## `OverlayAppearanceSnapshot` — App-owned, immutable per session

| Field | Type/default | Validation và semantics |
|---|---|---|
| `Glass` | `string = "off"` | Cùng enum `AppearancePreference.AppearanceGlass`. |
| `Strength` | `int = 60` | Clamp `0..100`. |
| `Fit` | `string = "fill"` | Cùng enum `AppearancePreference.WallpaperFit`. |
| `Opacity` | `int = 25` | Clamp `0..100`. |
| `Blur` | `int = 8` | Clamp `0..24`; chọn prepared variant tương ứng. |
| `Fade` | `bool = true` | Không đổi trong session. |
| `Revision` | `int = 0` | Bắt buộc khớp session; cache/OBS URL dùng giá trị này. |
| `WallpaperAssetId` | `string? = null` | App-validated id; null → base pill/no URL. Không serialize filesystem path. |

- Tạo sau prepare và trước `core.start`; không mutate sau khi session bắt đầu.
- `PipelineController` giữ App snapshot; Core có snapshot riêng từ JSON. `frame.translated` trả effective appearance metadata + revision + `hasWallpaper`, không trả path/asset id. App chỉ ghép asset của session khi revision khớp và `hasWallpaper=true`; nếu Core fallback no-wallpaper thì App/OBS cũng fallback.
- `OverlayFrame.Appearance` optional/null → Off cho frames/tests cũ. Payload rỗng vẫn clear và không cần asset.
- Mid-session settings update tạo snapshot mới cho lần Start sau, không ghi đè snapshot hiện tại.

## `SettingsSection`

Enum UI: `Translation`, `Ocr`, `Overlay`, `Appearance`, `System`.

- Query values: `translation`, `ocr`, `overlay`, `appearance`, `system`; lạ/thiếu → `Translation`.
- Update badge → `System`; What’s New CTA → `Appearance`; manual return giữ section trước đó.
- Active section không thay Settings state generation; chỉ một lần mở mới tạo generation mới.

## `WhatsNewContent`

| Field | Type/default | Validation và semantics |
|---|---|---|
| `Version` | `string` | Full version phải khớp current version để auto/manual render nội dung chính thức. |
| `TitleKey` | `string` | Bắt buộc có trong cả vi/en i18n tables. |
| `HeroAssetPath` | `string` | Local `_content/ReTran.UI/whats-new/...`; không external URL. |
| `Features` | `IReadOnlyList<WhatsNewFeature>` | Bắt buộc 1–3 rows, mỗi row có title/body i18n keys tồn tại ở cả vi/en; rỗng/thiếu key → no-content. |

Manifest khởi tạo cho assembly version hiện tại khi implement; mọi release version bump phải cập nhật manifest cùng version fields. No-content current version → không auto-show và không render dialog rỗng.

## `WhatsNewState`

| Field | Type/default | Validation và semantics |
|---|---|---|
| `CurrentVersion` | `string` | Full `IAppUpdateService.CurrentVersion`; invalid → no auto-show. |
| `LastSeenVersion` | `string?` | Từ `AppSettings.LastSeenWhatsNewVersion`; invalid được coi chưa xem nhưng không ghi lại khi Load. |
| `SetupReady` | `bool` | `IsComplete || SkippedForSession`, và không `IsRunning`. |
| `UpdateBusy` | `bool` | `UpdateInProgress || IsFinalizing`. |
| `LlmStartupVisible` | `bool` | `Pipeline.LlmStartup is not null` theo modal state hiện có. |
| `CaptureRunning` | `bool` | `Pipeline.IsRunning`. |
| `OtherModalOpen` | `bool` | Settings/Profiles/dialog khác đang mở. |
| `Manual` | `bool = false` | Manual bỏ capture gate nhưng vẫn tránh chồng dialog bằng shell orchestration. |

### Visibility transitions

`unseen + content + version newer + all gates clear → visible → dismiss/CTA → persist seen → closed`.

- Fresh install last-seen null là eligible sau setup/skip.
- Current ≤ last-seen không auto-show; downgrade không auto-show.
- Capture/update bắt đầu khi auto dialog mở → close without seen; evaluate lại khi gate nhả.
- Mark-seen failure → close + error toast; không retry vô hạn trong cùng render cycle.
- Manual mở từ System → đóng Settings trước; close quay lại System, CTA đi Appearance.

## Cache invariants

- Prepared source key: `(WallpaperAssetId, WallpaperBlur)`; mỗi variant ≤64 MiB và tối đa hai variants/asset (≤128 MiB disk cache).
- Native render surface key: `(Revision, content width, content height, Glass, Blur)`.
- Mỗi native process tối đa hai content-sized RGBA surfaces; mọi tile/additional cache có explicit byte bound.
- 1080p acceptance: Appearance delta ≤64 MB tổng App + Core và ≤64 MB OBS decoded + GPU estimate.
- Resize/revision change dispose/revoke surface cũ theo ownership; không giữ stream/object URL sau dispose.
