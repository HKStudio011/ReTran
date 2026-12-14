# Thiết kế: Settings modal, Appearance toàn hệ thống và What’s New

- Ngày: 2026-12-07
- Trạng thái: **Đã được user duyệt**
- Nền tảng: tiếp tục trên `ReTran.UI` RCL và Windows MAUI host hiện tại; không tạo host/project contracts mới.
- Phạm vi tiếp theo sau OBS parity và RCL extraction; không bao gồm PlayTranslate.

## 1. Intent và lý do

Settings hiện là một sheet dài bên phải, trộn Dịch & LLM, OCR, Overlay, Appearance và System trong cùng `SettingsPanel.razor`. Người dùng muốn:

1. Điều hướng theo mục lớn trong một popup trung tâm nhưng giữ toàn bộ hành vi cấu hình hiện có.
2. Có Light/Dark/System, Glass Off/Transparent/Frosted và wallpaper có thể tùy chỉnh.
3. Dùng cùng phong cách thiết kế trên WebView, menu nổi desktop, annotated preview, overlay in-game và OBS.
4. Được giới thiệu tính năng mới theo trải nghiệm What’s New, thay vì âm thầm đổi giao diện sau update.

Unsloth Studio là tham chiếu trải nghiệm, không phải nguồn code hoặc assets để sao chép.

## 2. Hiện trạng đã khảo sát

- `MainLayout.razor` mở `SettingsPanel` trong `.rt-sheet` rộng tối đa 430 px; mỗi lần mở tăng `_sheetGeneration`, focus vào sheet và Escape/backdrop đóng sheet.
- `SettingsPanel.razor` giữ toàn bộ state và lifecycle của Translation/LLM, OCR, Overlay, Appearance và System. Các form có save semantics khác nhau:
  - Translation/OCR có nút lưu riêng và draft trong component.
  - Corner ticks lưu ngay, có rollback khi ghi settings thất bại.
  - Theme và UI language áp dụng ngay qua JS, lưu trong WebView `localStorage`.
- `AppSettingsService` sở hữu `%LOCALAPPDATA%\ReTran\settings.json`, cập nhật nguyên tử và fail-closed khi file cũ không đọc được trong một update.
- `ReTran.UI` không được phụ thuộc MAUI, EF, Win32, `ReTran.App` hoặc `ReTran.Core`. Platform operations cần UI contract do App implement.
- `/settings` đang là route render cùng panel dưới dạng trang dài; cần giữ deep-link nhưng chuyển nó tới cùng trải nghiệm modal.
- `UpdateModal` chỉ hiển thị tiến trình tải/cài update; không có release highlights và không phải nơi để ghép What’s New.
- Menu nổi desktop là cửa sổ native GDI+/Win32. Preview do `ReTran.Core` annotate, overlay in-game do App native render, OBS dùng Browser Source + SSE. Ba đường này không dùng chung CSS với WebView.
- Preview/in-game/OBS đã dùng chung geometry, alignment, inset và corner-tick snapshot theo capture session. Thiết kế này phải tái sử dụng ranh giới đó, không tạo style đổi lệch giữa phiên.
- OBS Browser Source không thể `backdrop-filter` trực tiếp scene/game phía dưới nó. Vì vậy Frosted trên overlay/OBS là xử lý wallpaper trong textbox, không phải blur scene thật.

## 3. Goals, non-goals và anti-goals

### Goals

- Settings popup trung tâm có rail cho **Dịch & LLM, OCR, Overlay, Giao diện, Hệ thống**; thu hẹp thành tab ngang trên viewport hẹp.
- Giữ draft và trạng thái async khi đổi mục trong cùng một lần mở; giữ save/failure/setup/update lifecycle hiện có.
- Appearance có:
  - Light/Dark/System và UI language như hiện tại.
  - Glass Off/Transparent/Frosted, strength 0–100%.
  - Wallpaper PNG/JPEG do user chọn, Fill/Fit/Stretch, opacity, blur và fade.
  - Preview trực tiếp trong shell và preview textbox trước capture session tiếp theo.
- Frosted/wallpaper áp dụng cho toàn bộ WebView chrome, panel, Settings, Profiles, sheet và menu trong WebView.
- Menu nổi native dùng cùng vật liệu trong phạm vi panel/chip.
- Preview, in-game và OBS dùng cùng style snapshot; wallpaper chỉ lộ ra **bên trong result pill/textbox**, không phủ vùng ngoài.
- What’s New tự mở tối đa một lần cho mỗi phiên bản có nội dung, có thể xem lại thủ công và có CTA tới Settings → Giao diện.
- File cũ và người dùng hiện tại giữ Solid/Off; không tự bật Frosted hoặc wallpaper sau update.
- Default Off gần như không thêm chi phí hot path; mọi mức blur được chọn phải có số đo thật.

### Non-goals

- Không tạo Linux/Web host, `ReTran.Contracts`, Liquid Glass lens, theme import/export hoặc marketplace wallpaper.
- Không làm OCR reconciliation, named capture regions, typewriter gate, session history hoặc thay đổi translation behavior trong feature này.
- Không làm mờ game/OBS scene, không composite wallpaper toàn màn hình vào video stream.
- Không đổi geometry, font-fit, pill-grow, alignment, inset, corner ticks hoặc capture cadence đã được chấp nhận.
- Không sửa lỗi `getViewportSize` tiền tồn trong feature này; giữ là bug follow-up riêng.
- Không thay setup fresh-rerun/deletion lifecycle, `setup.json`, `model-deletion.json` hoặc translation database.
- Không yêu cầu một release GitHub mới để test What’s New và không tạo update giả cho `UpdateModal`.

### Anti-goals

- Mở một section làm mất draft, chạy lại toàn bộ catalog requests hoặc tạo hai singleton controller/state.
- Settings page và modal chứa hai bản logic khác nhau.
- Ghi base64 wallpaper vào JSON-RPC/SSE hoặc blur/scale lại toàn bộ wallpaper ở mỗi box/frame.
- Nhận đường dẫn file tùy ý từ payload Core/OBS; Core chỉ đọc asset do App cấp cho session.
- Một lỗi wallpaper làm hỏng capture hoặc ghi đè settings cũ bằng defaults.
- Công bố Frosted mặc định/pass performance khi chưa có measurement; công bố manual game + streaming nếu chưa đo.
- Copy source/assets AGPL/GPL từ Unsloth Studio hoặc PlayTranslate.

## 4. Các cách đã cân nhắc và quyết định

### 4.1 Bố cục Settings

- **A — Popup trung tâm có rail: đã chọn.** Tách mục lớn rõ, phù hợp số lượng setting hiện tại, giữ draft khi đổi tab và responsive thành tab ngang.
- B — Sheet phải rộng hơn: gần code hiện tại nhưng vẫn khuyến khích danh sách dài và chiếm một bên màn hình.

### 4.2 Appearance

- A — Solid + wallpaper nhẹ: an toàn nhưng không phải visual direction user chọn.
- **B — Frosted + wallpaper: đã chọn**, vẫn giữ đủ Off/Transparent/Frosted để người dùng đổi.
- **Phạm vi: toàn bộ WebView + menu nổi native + preview + overlay in-game + OBS.** Wallpaper trên ba bề mặt kết quả chỉ nằm trong textbox.
- **Tương thích: đã chọn giữ Off cho cấu hình cũ và mặc định mới.** What’s New giới thiệu preset Frosted nhưng không tự áp dụng.
- **Theme: đã chọn Light/Dark/System chỉ áp cho WebView.** Menu nổi native và preview/in-game/OBS giữ palette tương phản tối; chỉ Glass + wallpaper được đồng bộ với các bề mặt này.

### 4.3 What’s New

- **A — Tự mở một lần + xem lại thủ công: đã chọn.** Nội dung được biên soạn và đóng gói cùng app, không lấy raw GitHub release notes.
- B — Chỉ mở thủ công: ít làm phiền nhưng không đạt mục tiêu giới thiệu tính năng sau update.

### 4.4 Style theo capture session

- **Snapshot khi `core.start`: đã chọn.** Preview, in-game và OBS đổi đồng loạt ở session tiếp theo; đổi setting giữa phiên không làm các bề mặt lệch nhau.
- Runtime RPC đổi ngay: thêm race và kênh đồng bộ mới, không cần cho feature này.
- Chỉ đổi WebView: bị loại vì user yêu cầu native menu và các bề mặt kết quả.

## 5. Settings modal

### 5.1 Bố cục và visual tokens

```text
┌──────────────────────────────── Settings ─────────────────────────────── × ┐
│ Dịch & LLM     │ Tiêu đề section hiện tại                                │
│ OCR            │ ┌──────────────── nội dung cuộn ──────────────────────┐ │
│ Overlay        │ │ Các group/control hiện có, không đổi save semantics │ │
│ Giao diện      │ │                                                      │ │
│ Hệ thống       │ └──────────────────────────────────────────────────────┘ │
└────────────────────────────────────────────────────────────────────────────┘
```

- Desktop: popup giữa màn hình, max width khoảng 960 px, max height `calc(100dvh - 48px)`; rail cố định, chỉ content cuộn.
- Viewport hẹp: rail thành tab ngang có thể cuộn; dialog vẫn trong safe padding, close/action không bị trôi khỏi màn hình.
- Giữ typeface **Be Vietnam Pro**, mono **Cascadia**, petrol/tally/data palette và radius 3/7/12 px hiện có. Không thêm font, eyebrow, gradient trang trí hay bộ card mới không phục vụ chức năng.
- Amber dùng cho active rail/focus/primary action; teal giữ cho data/tick. Mọi màu translucent đi qua tokens, không rải alpha hardcode khác nhau giữa components.

### 5.2 Một state owner, nhiều section views

- `SettingsPanel` hoặc một `SettingsDialog` mới giữ role là **state owner duy nhất** trong một lần mở. Các section chỉ nhận state/callback hoặc được render từ cùng component tree.
- Đổi section không remount state owner và không reset Translation/LLM/OCR drafts. Catalog/schema/runtime requests chạy một lần theo lifecycle hiện có, không chạy lại chỉ vì đổi tab.
- Có thể tách markup thành section components trong plan, nhưng không nhân bản injected services, polling, subscriptions hoặc save methods.
- Đóng rồi mở lại modal đọc persisted state như `_sheetGeneration` hiện tại. Không thêm dirty-close confirmation mới.
- Update badge mở thẳng **Hệ thống**; CTA What’s New mở **Giao diện**; nút Settings thông thường mở **Dịch & LLM**. Mở Profiles đóng Settings và ngược lại.
- `/settings` trở thành deep-link tới cùng modal trên shell, không còn render một trang dài độc lập. Đóng modal bỏ query/deep-link state và không tạo vòng redirect.

### 5.3 Accessibility và modal composition

- Dialog có tên, `aria-modal`, rail/tab semantics phù hợp, visible focus, keyboard navigation và `prefers-reduced-motion`.
- Khi mở: focus vào dialog hoặc active tab; Tab/Shift+Tab bị giữ trong dialog; Escape/backdrop đóng như hiện tại; khi đóng trả focus về trigger nếu còn tồn tại.
- Background không nhận tương tác trong khi modal mở. Sheet/profile, Setup, Update và LLM startup không chồng hai dialog tương tác cùng lúc.
- Setup và Update giữ priority cao hơn Settings/What’s New. Toasts vẫn hiển thị nhưng không cướp focus.

## 6. Appearance model

### 6.1 Settings và defaults

Thêm các giá trị optional vào `settings.json` để file cũ deserialize được; không lưu bytes ảnh trong JSON.

| Nhóm | Giá trị | Default khi thiếu |
|---|---|---|
| Theme | `light`, `dark`, `system` trong `localStorage` hiện có | `system` chỉ khi chưa có preference; giữ nguyên preference đã lưu |
| Glass | `off`, `transparent`, `frosted` | `off` |
| Glass strength | số nguyên 0–100 | `60`, inert khi Off |
| Wallpaper asset | id do App sinh, không phải path do user nhập | `null` |
| Wallpaper fit | `fill`, `fit`, `stretch` | `fill` |
| Wallpaper opacity | số nguyên 0–100 | `25` |
| Wallpaper blur | số nguyên 0–24 px | candidate `8`, phải qua perf gate |
| Wallpaper fade | boolean | `true` |
| What’s New | full assembly version đã xem gần nhất | `null` |

- Theme/language giữ storage và behavior hiện tại. **Stored Light/Dark/System preference không bị migrate hoặc reset; System chỉ là fallback khi chưa có theme preference.** Theme-preservation tests seed WebView storage ở theme/UI layer, không đặt trong `AppSettingsServiceTests`. **User đã chọn Light/Dark/System chỉ áp cho WebView.** Menu nổi native và preview/in-game/OBS giữ pill/text tương phản tối hiện tại và chỉ chia sẻ **glass/wallpaper**, tránh làm chữ mất tương phản trên game.
- **Localization không mở rộng trong feature này:** UI language tiếp tục đổi các control WebView; menu nổi vốn đã nhận `I18nService` nên tiếp tục dùng cùng ngôn ngữ app. Preview/in-game/OBS chỉ render source/translated text, không có chrome hoặc chuỗi UI mới cần localize và không thêm kênh resource ngôn ngữ vào Core/OBS.
- Giá trị lạ do sửa tay JSON được sanitize ở boundary: enum lạ → Off/Fill, số ngoài range → clamp, asset không tồn tại → không vẽ wallpaper. Không ghi defaults đè lên file khi chỉ Load.
- Preset đề xuất khi user bật Frosted lần đầu: strength 60%, opacity 25%, blur candidate 8 px, fade bật. What’s New chỉ mở Appearance, không tự ghi preset.

### 6.2 Glass semantics

- **Off:** giữ màu/opacity hiện tại; wallpaper vẫn có thể hiển thị theo opacity nhưng không có glass blur.
- **Transparent:** surface/pill trong suốt theo strength, không backdrop blur.
- **Frosted trên WebView:** cùng translucency như Transparent + `backdrop-filter` blur theo strength trên các surface được chỉ định.
- **Frosted trên native/OBS:** dùng biến thể wallpaper đã blur sẵn trong panel/textbox; không hứa blur game/scene. Không có wallpaper thì kết quả giống Transparent.
- Với Transparent/Frosted, strength 0 giữ surface solid và blur 0; strength 100 giảm surface alpha tối đa 50% và WebView blur tối đa 12 px. Strength 60 tương ứng alpha cơ bản 70% và blur candidate 7,2 px trước khi hiệu chỉnh bằng measurement.
- Text color, border, focus và corner ticks không bị strength làm mờ. Wells/inputs và vùng chữ dài dùng opaque tint tối thiểu để giữ contrast trong cả hai theme.

### 6.3 Wallpaper import và persistence

- RCL dùng `InputFile`; không reference MAUI `FilePicker`. Một UI contract do App implement xử lý import, đọc và xóa asset.
- Chấp nhận PNG/JPEG, tối đa 10 MB và 4096×4096 px. Kiểm tra signature/decode/dimensions, không chỉ extension. Không thêm WebP cho tới khi có decoder dùng chung cho native.
- App normalize/re-encode ảnh đã chọn thành PNG do app sở hữu dưới `%LOCALAPPDATA%\ReTran\appearance\`, tên file là id ngẫu nhiên. Mỗi normalized/prepared PNG tối đa 64 MiB; giữ tối đa hai prepared variants/asset (tối đa 128 MiB disk cache trên asset hiện hành). Không ghi đè file nguồn và không giữ path ngoài do user chọn.
- Import ghi file tạm → validate/normalize → move nguyên tử → update settings. Nếu settings update lỗi, xóa asset mới và giữ asset/settings cũ. Replace/remove chỉ đổi settings và xóa **source asset/prepared variants không còn được settings tham chiếu** sau khi update thành công; thao tác này không được xóa session copies.
- Trước mỗi `core.start`, `PipelineController` chọn prepared variant và tạo một **immutable session-owned prepared copy** dưới `%LOCALAPPDATA%\ReTran\appearance\sessions\`, keyed bằng `AppearanceRevision`. Mỗi copy là PNG ≤64 MiB, được kiểm tra trước khi gắn vào session; cùng revision phải chỉ tới cùng nội dung immutable.
- Core nhận read-only path của session copy, không biết thư mục nguồn từ input user và không ghi/xóa file. App snapshot giữ ownership/lease của copy; `OverlayFrame` chỉ cần `HasWallpaper`, không mang path hoặc asset id.
- Session-copy resolver giữ tối đa copies của **current + previous capture sessions** cho late reads. Khi một copy ra khỏi retention window, nó không nhận session/read mới; physical delete được hoãn tới khi scene/session references và các OBS responses đang mở đều kết thúc. Một file pending-delete không được quay lại resolver.
- Replace/remove giữa session chỉ áp cho session tiếp theo và không thay bytes hay xóa active session copy. OBS mở copy theo revision của frame đã xác nhận, không resolve lại `WallpaperAssetId`/blur từ latest settings, nên late request hoặc reload vẫn nhận đúng wallpaper của session đang chạy.
- WebView nhận image bằng stream/object URL có vòng đời rõ ràng; không base64 vào `AppSettings`. Revoke object URL khi thay asset/dispose. Feed server không phục vụ arbitrary path/query.

### 6.4 Preview và save behavior

- Theme/language tiếp tục áp và lưu ngay.
- Glass/wallpaper preview ngay trên WebView; slider được debounce trước khi persist để tránh ghi đĩa mỗi `input` event. Lỗi lưu khôi phục baseline gần nhất và hiện error toast như corner ticks.
- Settings → Giao diện có một preview textbox dùng cùng Fill/Fit/Stretch/opacity/blur/fade để người dùng thấy kết quả trước Start.
- Thay đổi Appearance áp ngay cho WebView và menu nổi native. Preview/in-game/OBS giữ snapshot cũ tới hết session và áp snapshot mới ở `core.start` tiếp theo; UI ghi rõ điều này.
- Asset processor tạo/cache biến thể blur theo `(asset id, blur)` ngoài frame loop. Nếu xử lý thất bại, session chạy tiếp với base pill/no wallpaper và App báo lỗi; không block capture.

## 7. Đồng bộ menu native, preview, in-game và OBS

### 7.1 Snapshot và ranh giới App/Core

Một `OverlayAppearanceSnapshot` theo session chứa mode, strength, fit, opacity, blur, fade, revision và `HasWallpaper`. Snapshot là immutable sau khi Start thành công, không chứa path/asset id và giữ retention lease tới session copy theo revision.

1. `PipelineController` đọc settings, sanitize, chuẩn bị variant và tạo immutable session-owned copy keyed bằng `AppearanceRevision` trước `core.start`.
2. Request gửi style metadata + read-only session-copy path cho Core. Không gửi bytes ảnh qua stdio; Core không có quyền mutate/delete copy.
3. Core parse vào type Core-owned, validate/clamp và giữ trong `AnnotSnapshot`; field vắng → Off để client cũ tương thích.
4. App giữ snapshot/lease tương ứng của session và gắn vào `OverlayFrame` khi nhận `frame.translated`. Core chỉ trả effective metadata + `hasWallpaper`, không trả path/asset id; App chỉ đặt `HasWallpaper` khi revision khớp và copy còn hợp lệ.
5. Native overlay và OBS chỉ đọc snapshot từ `OverlayFrame`; đổi settings hoặc replace/remove source giữa phiên không thay snapshot/copy này. OBS mở copy theo revision sau khi validate frame, không lookup source id/blur.

Không tạo assembly DTO chung mới cho Core. JSON là boundary; App/Core có test đối chiếu cùng fixtures.

### 7.2 Wallpaper mapping trong result textbox

Đây là quyết định thiết kế của agent để tránh ảnh lặp khác nhau giữa các box:

- Wallpaper được layout một lần theo **capture content rect** (preview frame dimensions hoặc native/OBS content rect sau aspect mapping).
- `Fill` = cover/crop giữa; `Fit` = contain, vùng thiếu dùng base pill color; `Stretch` = exact content rect.
- Wallpaper chỉ được clip bởi rounded path của từng result pill. Các pill lấy source crop tương ứng vị trí của mình, nên ảnh liền mạch giữa các box và vùng ngoài pill vẫn alpha 0.
- Pill-grow/resize dùng đúng pill rect cuối cùng; không thay font-fit hay geometry để hợp ảnh.
- Fade làm wallpaper nhòe về base pill color ở mép pill. Trên WebView, fade làm wallpaper nhòe về `--rt-page` ở mép shell.
- Base pill và text được vẽ theo thứ tự: base fill → wallpaper crop với opacity/fade → border/ticks → text. Không làm mờ text.

### 7.3 Native menu và overlay

- `FloatingMenuRenderer` nhận style snapshot hiện tại; panel/chip clip cùng vật liệu trong bounds nhưng giữ palette tương phản tối khi WebView đang Light. Layout, hit-test, drag và redraw throttle giữ nguyên.
- `Win32OverlayHost.DrawBoxes` nhận appearance riêng khỏi geometry; không mutate static `BoxAnnotationStyle` toàn cục.
- Cache scaled/cropped assets theo `(appearance revision, content size)` và có bound. Chỉ tạo lại khi revision/size đổi; không tạo bitmap mới cho mỗi box ở mỗi frame.
- Off đi đường render hiện tại. Missing/corrupt asset đi base pill fallback và log một lần per revision.

### 7.4 Preview Core

- `AnnotSnapshot` giữ appearance của session; `FrameAnnotator` dùng cùng thứ tự fill/crop/border/ticks/text như native.
- Blur được đọc từ immutable session copy App đã xử lý; Core không chạy blur filter trong annotate loop và không lookup source asset trong session.
- Benchmark lại chính đường `FrameAnnotator` với ~60 box cho Off, Transparent và Frosted + wallpaper.

### 7.5 OBS payload và assets

Payload mở rộng có appearance metadata nhỏ, ví dụ:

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

- Không có `blur` trong URL/payload vì session copy tại revision đã là biến thể đúng blur; URL không chứa filesystem path/asset id.
- Appearance vắng/không hợp lệ → Off; payload cũ vẫn render. Payload rỗng xóa scene như hiện tại.
- Wallpaper được serve cùng loopback origin từ immutable session copy sau khi endpoint xác nhận revision của latest frame. Server mở copy theo revision từ current/previous retention, không resolve source id/blur hoặc latest settings; content type/length giới hạn 64 MiB, cache theo revision và không external network.
- Replace/remove giữa session phải có regression chứng minh late OBS request/reload vẫn nhận đúng bytes của active revision. Copy rồi retention window chỉ bị physical-delete sau khi scene/session/open-response references kết thúc. Browser cache ảnh theo URL; SSE không mang bytes ảnh.
- `overlay.js` dùng cùng content rect, pill rect và crop mapping như native; resize gom qua `requestAnimationFrame` như hiện tại. Không dùng `backdrop-filter` để giả blur scene.

## 8. What’s New

### 8.1 Nội dung và trình bày

- Một dialog không chặn vĩnh viễn, có tiêu đề phiên bản, một hình minh họa local và một đến ba feature rows đủ cả hai ngôn ngữ: Settings theo mục, Frosted + wallpaper, style textbox đồng bộ.
- Primary action **“Khám phá Appearance”**: ghi seen, đóng What’s New, mở Settings → Giao diện.
- Secondary action **“Để sau”**: ghi seen rồi đóng; không mở lại cho cùng version.
- Không carousel/auto animation; reduced motion giữ nội dung tĩnh. Không fetch release notes hoặc tracking network.
- Settings → Hệ thống có **What’s New** để xem lại nội dung của version hiện tại. Khi mở thủ công từ Settings, đóng What’s New quay lại Settings section trước đó; CTA vẫn đi Giao diện.

### 8.2 Version và persistence

- UI contract App-owned lấy full `IAppUpdateService.CurrentVersion`, so sánh bằng version components và lưu `LastSeenWhatsNewVersion` qua `IAppSettingsStore.Update`.
- Chỉ auto show khi có content cho đúng current version và current version mới hơn last-seen; fresh install (`null`) được coi là eligible. Bỏ qua nhiều version chỉ hiện current, không xếp hàng dialog cũ. Downgrade không tự hiện lại.
- Chỉ ghi seen khi user dismiss/CTA. Nếu ghi lỗi, vẫn cho đóng, báo toast và cho phép hiện lại lần sau; không khóa user trong dialog.
- Không có content cho current version thì không auto show và không tạo dialog rỗng.

### 8.3 Auto-show gates

Auto show chỉ sau khi WebView sẵn sàng và không có bất kỳ điều kiện nào sau:

- Setup chưa hoàn tất và chưa skip cho session, hoặc setup đang chạy.
- Update đang chạy/finalizing.
- LLM startup modal đang hiện.
- Capture pipeline đang chạy.
- Settings, Profiles hoặc dialog khác đang mở.

Một helper thuần nhận snapshots và quyết định eligibility; MainLayout subscribe các state changes hiện có và evaluate lại khi gate nhả. Nếu capture/update bắt đầu khi auto What’s New đang mở, đóng nó mà không ghi seen để có thể hiện lại sau. Mở thủ công là hành động tường minh và không bị chặn bởi capture.

## 9. Performance và failure policy

- **Off + no wallpaper (bao gồm default):** cùng draw path hiện tại ngoài một snapshot/branch; không asset read hoặc per-frame allocation mới. **Off + wallpaper** vẫn dùng prepared asset/cache, giữ base panel/pill solid và blend wallpaper theo opacity nhưng không glass blur/translucency.
- **Preprocess:** decode/normalize/blur ngoài annotate/render loop; cache có giới hạn và revision rõ ràng.
- **Transport:** stdio chỉ có metadata/path; SSE chỉ có metadata; wallpaper đi file + loopback HTTP cache.
- **Core annotate:** lặp quiet-window benchmark hiện có, ~60 box, yêu cầu ba batch liên tiếp avg ≤40 ms cho từng cấu hình được công bố; scripted load ≤0,5 core @10 fps.
- **Off + no wallpaper regression:** không có asset/cache mới; frame-time delta tối đa 5% so với baseline cùng window và không có steady-state allocation/cache growth. Off + wallpaper được đo riêng ở chế độ opaque, không được gộp vào zero-cost baseline.
- **Native + WebView frame budget:** ở fixture 1920×1080, ~60 box và target 15 fps, p95 composite/render time ≤66,7 ms; OBS ở target 10 fps có p95 ≤100 ms. Ghi cả dropped frames, CPU, allocations/RSS và cache size; không có unbounded queue hoặc timer mới.
- **Appearance CPU delta:** trong scripted fixture 1920×1080, ~60 box @10 fps, phần tăng thêm của App + Core so với Off ≤0,5 logical core. Tổng footprint vẫn phải đối chiếu ngân sách <8% CPU; nếu harness có OBS thật thì tính cả process tree OBS/CEF, nếu không phải ghi rõ phần chưa chứng minh.
- **Appearance memory delta:** tại 1920×1080, cache/texture/bitmap tăng thêm ≤64 MB tổng App + Core và ≤64 MB decoded + GPU estimate cho OBS. Mỗi native process giữ tối đa hai content-sized RGBA surfaces cho wallpaper; mọi cache khác phải có byte bound. Kích thước khác được ghi số theo content size, không suy rộng giới hạn 64 MB. Gate delta không che open item tổng RAM <500 MB đã có.
- **Frosted defaults:** đo candidate blur 8 px cho wallpaper và mapping strength trên WebView2. Một mức chỉ đạt khi vượt **toàn bộ** Core/native/WebView/OBS/CPU/memory gates phù hợp trong cùng cấu hình. Nếu vượt budget, thử giảm theo bậc 8 → 4 → 2 px và chọn mức cao nhất đạt. Nếu 2 px vẫn không đạt, dừng trước merge và đưa số cho user quyết định; không âm thầm ship mức chưa đo.
- Ghi mọi số, failures và background-load caveats vào `Docs/performance.md`. Quiet-window pass không được diễn giải thành game + streaming pass.
- Wallpaper lỗi không được làm pipeline fail. Settings persistence lỗi không được ghi đè file cũ. Asset/caches phải được dispose và revoke đúng lifecycle.

## 10. Verification và acceptance

### Settings/Appearance

- Existing `UiSettingsContractTests` và runtime smokes được cập nhật nhưng vẫn chứng minh Translation/LLM/OCR/Overlay/System giữ behavior.
- Đổi tab giữ draft, không tăng catalog/schema calls; đóng/mở lại đọc persisted state.
- Keyboard/focus trap/restore, Escape/backdrop, responsive rail→tabs, reduced motion và `/settings` deep-link.
- File cũ giữ Glass Off/no wallpaper và round-trip mọi Appearance field; stored Light/Dark/System preference được giữ, System chỉ khi chưa có preference. Theme/UI tests seed storage cho init/apply/reload; AppSettings tests không sở hữu theme. Invalid enum/range/asset không crash hoặc ghi defaults khi Load.
- Import PNG/JPEG hợp lệ; reject sai signature, quá size/dimensions; replace/remove source atomic; settings failure giữ asset cũ; missing/corrupt source ở Start fallback. Replace/remove giữa session không xóa active/previous session copies.
- Fill/Fit/Stretch, opacity/fade/strength có pure fixtures và visual smoke ở cả Light/Dark trên WebView; native/result surfaces được kiểm tra giữ palette tối khi WebView đổi theme.

### Preview/native/OBS

- `core.start` snapshot và immutable session copy đúng revision; mid-session edit/replace/remove chỉ áp session tiếp theo và không xóa active copy; client cũ thiếu appearance → Off.
- Cùng fixtures cho App/Core/JS: Off, Transparent, Frosted có/không wallpaper; Fill/Fit/Stretch; fade; paragraph/pill-grow; corner ticks on/off.
- Geometry trước/sau style không đổi ở viewport 16:9, vuông, resize và content letterbox.
- Vùng ngoài pill giữ alpha 0; text/border/ticks không bị blur; ảnh liền mạch theo content rect.
- OBS payload cũ/malformed appearance an toàn; late request/reload sau replace/remove vẫn trả đúng active session-copy bytes; current + previous retention và deferred cleanup sau references; không source id/blur lookup, arbitrary file read/external request hoặc image bytes trong SSE.
- Perf evidence đạt các gate ở §9 trước khi chốt default Frosted/blur.

### What’s New

- Fresh install, upgrade, downgrade, skip nhiều version, no-content version và persistence failure.
- Mỗi version tự hiện tối đa một lần sau dismiss; các gate Setup/Update/LLM/capture/modal không chồng dialog.
- CTA mở đúng Giao diện; manual reopen/return về section đúng; hành vi này test bằng fake current versions, không cần release GitHub mới.
- `UpdateModal` giữ contract hiện tại; không tuyên bố pristine update acceptance khi chưa có release mới thật.

### Cuối feature

- Full C# suite với isolated TEMP/TMP, ghi rõ OCR environment skips; không tính skip là pass.
- Frontend strict build và toàn bộ Node overlay tests, bao gồm 36 tests hiện có + tests mới.
- Release solution build và self-contained publish/runtime smoke với RCL assets + overlay wallpaper endpoint.
- Review theo workflow, xử lý Critical/Important findings, rồi SpecKit convergence trước khi kết luận.

## 11. Slice order cho SpecKit plan

1. **Settings modal:** đổi shell/navigation/deep-link/accessibility, chưa đổi behavior hoặc appearance schema.
2. **Appearance + WebView/native menu:** settings schema, asset lifecycle, tokens, preview và native renderer.
3. **Session style cho preview/in-game/OBS:** wire snapshot, prepared assets, render parity và perf gate.
4. **What’s New:** versioned local content, persistence, gates, CTA và manual reopen.
5. **Hardening:** full/Release/self-contained verification, performance record, review và convergence.

Mỗi slice phải giữ app build/test được và có runtime acceptance riêng. Không đưa PlayTranslate vào các slice này.

## 12. Phần builder được quyết định

- Tên/sơ đồ section components và pure helpers cụ thể, miễn giữ một state owner và DI identity.
- Cách biểu diễn DTO nội bộ App/Core, cache data structure và thuật toán preprocess/blur không thêm dependency mới, miễn đúng snapshot/revision/failure semantics.
- Chi tiết CSS token values trong các giới hạn contrast/strength và cách tổ chức benchmark fixtures.
- Task breakdown nhỏ trong SpecKit plan/TDD; không được đổi scope, defaults, wallpaper clipping, next-session behavior hoặc performance gate đã chốt ở đây.
