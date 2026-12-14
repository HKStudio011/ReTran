# Research: Settings modal, Appearance và What’s New

Không còn `NEEDS CLARIFICATION`. Các quyết định dưới đây lấy từ approved design, builder check và CodeGraph/source survey ngày 2026-12-07.

## R1 — Một Settings state owner

**Decision**: `SettingsPanel` giữ business state/requests/save methods; `SettingsModal` chỉ sở hữu dialog shell, active section và focus behavior. Sections được ẩn/hiện trong cùng component tree, không remount khi đổi tab.

**Rationale**: Panel hiện có nhiều async catalogs, baselines và subscriptions. Tách state theo tab sẽ tạo duplicate requests và mất draft.

**Alternatives rejected**: Một component độc lập per section với service state mới; conditional remount mỗi tab; giữ sheet dài.

## R2 — `/settings` là deep-link tới modal

**Decision**: Route `/settings` chuyển hướng client-side tới `/?settings=<section>`; MainLayout mở cùng modal và close loại bỏ query bằng replace navigation.

**Rationale**: Giữ deep-link mà không duy nhất một trang dài hay hai logic Settings.

**Alternatives rejected**: Xóa route; giữ full page song song; render modal lồng trong route `/settings` và MainLayout.

## R3 — Appearance fields phẳng, optional trong `AppSettings`

**Decision**: Thêm optional fields có defaults vào record hiện có; sanitize tại UI/pipeline boundary, không mutate file khi Load. `AppearanceRevision` tăng chỉ khi Glass/wallpaper thay đổi.

**Rationale**: Tương thích System.Text.Json hiện có và các `with` updates giữ fields mới. Revision cho phép asset URL/cache ổn định theo session.

**Alternatives rejected**: Base64 trong JSON; SQLite mới; nested required object khiến file cũ khó tương thích; theme migration bắt buộc từ localStorage.

## R4 — Theme và localization giữ ranh giới hiện tại

**Decision**: Light/Dark/System chỉ WebView và stored `retran-theme` preference được giữ nguyên. `System` chỉ là fallback khi chưa có preference; Appearance import/default không migrate hoặc ghi đè Light/Dark/System đã lưu. Preservation được kiểm ở theme/UI tests với seeded storage, không phải AppSettings tests. Menu native và result surfaces giữ palette tối. UI language tiếp tục WebView + `I18nService` của menu native; không gửi language resources sang Core/OBS.

**Rationale**: User đã chọn ngoại lệ này để giữ contrast, tương thích preference hiện có và tránh mở rộng theme/resource protocol.

**Alternatives rejected**: Reset mọi cấu hình cũ về System; migrate theme vào AppSettings; theme toàn bộ surfaces cần resolved-theme IPC và contrast matrix lớn hơn; localize translated result text như UI chrome là sai semantics.

## R5 — Stream-based wallpaper adapter, App-owned files

**Decision**: RCL nhận file bằng `InputFile`, giao stream cho `IWallpaperStore`; App validate/decode/normalize PNG/JPEG thành app-owned PNG. UI đọc bằng stream/object URL. `PipelineController` tạo immutable session copy keyed bằng `AppearanceRevision` và chỉ gửi read-only path của copy đó trong `core.start`.

**Rationale**: Không đưa MAUI FilePicker/path APIs vào RCL, không base64 settings, không phục vụ arbitrary path và tách source-asset deletion khỏi session đang chạy.

**Alternatives rejected**: localStorage/IndexedDB làm source of truth; WebP cần decoder native chưa có; Core đọc trực tiếp path user chọn hoặc source prepared variant có thể bị replace/remove xóa; package xử lý ảnh mới.

## R6 — Blur preprocess và revisioned cache

**Decision**: App tạo biến thể blur theo `(asset id, blur)` ngoài frame loop, mỗi normalized/prepared PNG ≤64 MiB và tối đa hai variants/asset. Mỗi session copy cũng ≤64 MiB và được key bằng `AppearanceRevision`; resolver chỉ giữ current + previous session copies, còn physical delete được hoãn tới khi scene/session/OBS references kết thúc. App/Core scale/cache theo `(revision, content size)` với byte bounds. Browser cache theo revisioned loopback URL.

**Rationale**: Blur/crop mỗi box/frame sẽ phá 40 ms annotate budget và gây allocations/RSS không kiểm soát; copy tách ownership giúp late OBS reads sống độc lập với replace/remove.

**Alternatives rejected**: CSS/GDI blur mỗi pill; gửi PNG qua SSE/stdio; unbounded tile/session cache; xóa ngay file mà scene/OBS còn tham chiếu; blur game/scene mà OBS không thể nhận qua backdrop-filter.

## R7 — Spatial wallpaper mapping

**Decision**: Wallpaper layout theo capture content rect; mỗi pill dùng source crop tại vị trí pill. Fill=cover, Fit=contain với base fill ở vùng thiếu, Stretch=exact. Fade về base pill color tại pill edges.

**Rationale**: Ảnh liền mạch giữa các box và crop mapping có thể dùng chung cho App/Core/JS.

**Alternatives rejected**: Lặp cùng một cover image trong từng box; wallpaper toàn viewport; thay geometry để hợp ảnh.

## R8 — Immutable style snapshot khi `core.start`

**Decision**: `PipelineController` prepare/sanitize snapshot và session copy, gửi metadata + read-only session-copy path cho Core, rồi gắn App-owned snapshot/retention lease vào `OverlayFrame`. Core chỉ trả effective metadata + `hasWallpaper`; App/OBS không nhận path/asset id từ Core và không resolve lại source asset.

**Rationale**: Giữ App/Core isolation và đảm bảo preview/in-game/OBS không lệch hoặc mất wallpaper khi settings/assets đổi giữa phiên.

**Alternatives rejected**: Runtime RPC style changes; mỗi surface tự Load settings; Core là owner của OBS asset URL; App/OBS resolve source bằng asset id/blur sau mỗi frame.

## R9 — Backward-compatible OBS contract

**Decision**: Root payload có optional `appearance`; vắng/invalid → Off. `/appearance/wallpaper?revision=N` xác nhận revision theo latest session snapshot rồi mở immutable session copy tương ứng, không nhận path và không lookup source asset id/blur. Replace/remove giữa session không được làm late request của active revision mất ảnh.

**Rationale**: Client cũ vẫn hoạt động; browser kết nối muộn/reload nhận đúng session style ngay cả khi source asset đã thay/xóa, và payload rỗng vẫn clear scene.

**Alternatives rejected**: Endpoint filesystem chung; ảnh data URI trong mỗi payload; global latest settings hoặc `AppWallpaperStore` source lookup khiến session cũ đổi/mất wallpaper giữa chừng.

## R10 — What’s New độc lập UpdateModal

**Decision**: `IWhatsNewUi` đọc full current version từ existing update service và last-seen từ settings. `WhatsNewCatalog` chứa local exact-version content; pure gate helper quyết định auto-show. Không fetch GitHub notes.

**Rationale**: UpdateModal chỉ là progress/finalize; content có thể test bằng fake versions và không cần release mới.

**Alternatives rejected**: Ghép highlights vào download modal; auto-show khi setup/capture đang chạy; hiện mọi version bị bỏ qua; đánh seen ngay khi render.

## R11 — Blur là candidate có hard stop

**Decision**: Đo 8 px rồi 4/2 nếu cần. Một mức chỉ pass khi toàn bộ Core/native/WebView/OBS/CPU/memory gates liên quan đạt; nếu 2 px vẫn fail thì dừng trước merge để user quyết định.

**Rationale**: Default Off tương thích không cho phép suy ra Frosted/wallpaper đạt budget.

**Alternatives rejected**: Chọn 8 px từ mockup; chỉ đo Core rồi suy ra OBS; âm thầm giảm blur hoặc chấp nhận regression.

## R12 — Không tạo plan/workstream song song

**Decision**: `specs/004-settings-appearance` là nguồn duy nhất. Không sửa `getViewportSize`, không đưa PlayTranslate vào feature và không tạo worktree mới.

**Rationale**: Theo `AGENTS.md` và approved scope. Branch `settings-appearance` được tạo khi implementation bắt đầu.

**Alternatives rejected**: Superpowers implementation plan cạnh tranh; sửa bug tiền tồn trong cùng diff lớn.
