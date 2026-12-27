# Feature Specification: Runtime Control và Result Experience

**Feature Branch**: `runtime-control-result-experience`

**Created**: 2026-12-21

**Status**: Đã duyệt bởi user ngày 2026-12-21

**Input**: Tách công việc sau v0.5.0 thành ba release: (1) lifecycle runtime và thay session khi đổi nguồn, (2) result box phủ kín, bám màu game và ổn định giữa các khung, (3) đồng bộ menu nổi, toast và UI cache dịch. T032 real-game acceptance của fullscreen hook tạm thời được bỏ qua, không được đánh dấu hoàn thành.

## 1. Intent và lý do

Hiện `PipelineController.StartAsync` vừa khởi động Core/nạp model local vừa gọi `core.start`, còn `IPipelineControl` chỉ có `IsRunning`, `StartAsync` và `StopAsync`. Menu nổi có một row `Start/Stop`; đổi nguồn khi pipeline đang chạy chỉ ghi settings và giữ nguyên session cũ nên OCR tiếp tục capture HWND cũ. UI Home, menu nổi, tray, Settings và profiles/cache đang đọc/ghi trạng thái ở nhiều chỗ, dễ lệch nhau.

Phần result hiện vẽ pill inset trong box OCR trên ba đường render riêng (Core preview, Win32 overlay và OBS). Mỗi chu kỳ OCR chạy detection độc lập rồi thay toàn bộ snapshot; không có bước khớp box giữa các khung, nên cùng một text có thể lệch nhẹ giữa các lần. User muốn box kết quả giống Google Translate khi dịch hình ảnh: phủ kín chữ gốc, đúng vị trí/kích thước vùng game và có thể dùng màu nền/chữ bám theo vùng hiển thị trong game.

## 2. Goals

- Tách rõ ba khái niệm: **Core ready** (process + model đã nạp), **pipeline running** (capture/OCR/dịch đang chạy) và **pipeline paused/stopped** (Core giữ ready nhưng không chạy OCR).
- Thay nút Start/Stop một trạng thái bằng control state rõ ràng: Khởi động, Chạy, Tạm dừng, Khởi động lại, Dừng.
- Đổi cửa sổ/màn hình từ **cả Home lẫn menu nổi khi pipeline đang chạy** sẽ tự thay session sang nguồn mới mà giữ Core và model đã nạp; thay thất bại phải giữ hoặc khôi phục phiên cũ và báo lỗi rõ.
- Một state owner duy nhất cho runtime/settings được Home, menu nổi, tray, Settings và status bar cùng đọc; action từ bất kỳ surface nào cũng đi qua cùng controller/service.
- Result box phủ kín vùng chữ gốc, dùng đúng vị trí/kích thước vùng OCR đã ổn định trên preview, overlay in-game và OBS.
- Thêm bước tiền xử lý trong Core để ổn định box giữa các khung và lấy màu nền/chữ từ vùng ảnh thật; không sao logic này vào từng renderer.
- Thêm setting bật/tắt **màu kết quả bám game**. Full-cover và ổn định box là hành vi mặc định; setting này mặc định tắt với cấu hình cũ để không đổi đột ngột giao diện.
- Đưa toast stack ra khỏi stacking context hiện tại để luôn nổi trên Settings/Profiles/modal khác.
- Đồng bộ UI cache dịch/profiles với ngôn ngữ thị giác của Settings modal mới.

## 3. Non-goals và anti-goals

- Không chạy, sửa hay tuyên bố T032; không thay acceptance evidence của fullscreen hook.
- Không đổi OCR engine, model, prompt, translation provider hay schema cache dịch.
- Không thay App/Core isolation, JSON-RPC ownership hoặc translation cache semantics hiện có.
- Không thêm dependency mới, không tạo project/contract song song ngoài RCL boundary hiện tại.
- Không lấy màu từ ngoài khung hình đã capture hoặc từ pixel chưa được phép đọc.
- Không làm mượt box bằng cách đóng băng hoàn toàn giao diện đang chuyển động; box phải theo được khi game/UI di chuyển thật.
- Không vá z-index toast bằng cách tăng số mà không sửa nguyên nhân stacking context.
- Không tự ý release, push hoặc tạo tag; mỗi plan chỉ hoàn tất khi đã verify và được user quyết định phát hành.

## 4. Các hướng đã cân nhắc

### 4.1 Cách tổ chức release

**A — Một release lớn:** đủ ba nhóm nhưng diff rộng, khó review/rollback và phải chờ toàn bộ lifecycle + rendering + shell mới dùng được. Loại.

**B — Ba release xếp lớp, đã chọn:** R1 runtime/session, R2 result presentation, R3 menu/shell/cache. Mỗi release có demo và test độc lập; R3 dùng state owner từ R1.

**C — Sửa riêng từng renderer cho result:** ít hợp đồng mới hơn nhưng nhân bản logic ổn định/màu sắc vào Core, Win32 và OBS, dễ lệch và khó đo. Loại.

### 4.2 Điểm đặt ổn định result

**A — Stabilizer + style sampler trong Core, trước `TranslateCycleSink.Publish`: đã chọn.** Core đang giữ frame gốc và là nơi duy nhất tạo snapshot chung cho preview/overlay/OBS. Một seam này cho cả ba surface cùng box/style đã ổn định.

**B — Làm mượt ở App/OBS sau khi nhận frame:** chỉ sửa một phần đường hiển thị, không có frame gốc để lấy màu và phải duplicate logic. Loại.

### 4.3 Đổi nguồn khi đang chạy

**A — Tự thay session, giữ Core/model: đã chọn.** Đúng yêu cầu “đổi từ menu hoặc app”; tránh nạp lại model không cần thiết.

**B — Chỉ đánh dấu pending rồi chờ nút Khởi động lại:** an toàn hơn nhưng người dùng vẫn thấy OCR chạy cửa sổ cũ, đúng vấn đề đang báo cáo. Loại.

## 5. Thiết kế Release 1 — Runtime lifecycle và session replacement

### 5.1 State owner

`PipelineController` trở thành state owner duy nhất của runtime. Interface UI-facing được mở rộng tối thiểu thành một snapshot bất biến, ví dụ:

- `CoreState`: `Stopped | Starting | Ready | StartingSession | Running | Paused | Stopping | Error`
- `IsCoreReady`, `IsPipelineRunning`, `ActiveSource`, `PendingSource`, `BusyAction`, `Error`
- event state change một chỗ để Home, menu nổi, tray và status bar re-render.

Không tạo singleton thứ hai. `IPipelineControl`/`IPipelineUi` chỉ thêm member thật sự cần cho Home và menu; Core RPC contract mở rộng theo nhu cầu, không expose process transport cho UI.

### 5.2 Actions

- **Khởi động**: start Core process, sync model/settings và nạp model cần preload; xong chuyển `Ready` và bắt đầu preview nếu có frame. Nút đổi thành **Dừng** để dừng Core và giải phóng model/session.
- **Chạy**: khi `Ready`, tạo/replacement session capture-OCR với source hiện tại; khi đang chạy nút đổi thành **Tạm dừng**.
- **Tạm dừng**: dừng capture/OCR nhưng giữ Core/model; chạy lại tiếp tục không nạp lại model.
- **Khởi động lại**: thay session tại chỗ; nếu cần khôi phục lỗi mới restart Core. Không yêu cầu người dùng bấm Stop rồi Start để đổi cửa sổ.
- **Dừng**: dừng session và Core, xóa state chạy nhưng giữ settings/cache.

Mọi action phải idempotent theo generation, chặn double-click và không để response cũ ghi đè state mới.

### 5.3 Đổi nguồn từ Home và menu nổi

- `SelectSource` không còn chỉ persist rồi chờ Start kế tiếp khi đang chạy.
- Nếu Core ready và pipeline đang chạy/paused: gọi `ReplaceSourceAsync(selection)` để dừng session cũ, tạo session mới với cùng Core/model.
- Nếu Core chưa ready: chỉ lưu source pending, sẽ dùng khi bấm Chạy/Khởi động.
- Khi replace thất bại: giữ source cũ nếu có thể, báo lỗi và không làm mất Core/model đã nạp.
- Home và menu nổi cùng gọi một action; không nhân bản logic hook consent/rollback.

## 6. Thiết kế Release 2 — Result box và ổn định khung

### 6.1 Full-cover geometry

- Box result phủ toàn bộ vùng OCR gốc, bỏ inset pill hiện tại.
- Vị trí/kích thước dùng box OCR đã ổn định, map nhất quán qua preview, native overlay và OBS.
- Chữ vẫn font-fit/truncate theo box; không thay performance geometry đã đo ngoài phạm vi cần cho full-cover.
- Glass/wallpaper hiện có được giữ; khi bật màu bám game, màu sampler là nền/chữ mặc định của box và appearance policy vẫn quyết định hiệu ứng trong suốt.

### 6.2 ResultBoxStabilizer

Thêm module thuần-test được trong Core, đặt giữa OCR spot và translation/annotation snapshot:

1. Khớp box qua các khung bằng text đã normalize + hình học (centroid/IoU), không chỉ theo text vì cùng text có thể xuất hiện nhiều nơi.
2. Giữ track ngắn khi box biến mất vài chu kỳ để tránh nhấp nháy.
3. Làm mượt x/y/w/h bằng EMA hoặc median 3–5 mẫu; snap khi text đổi, box vượt ngưỡng di chuyển/kích thước hoặc source thay đổi.
4. Giữ cỡ chữ và padding ổn định theo track, không tính lại hoàn toàn theo từng frame.
5. Xuất cùng một danh sách box đã ổn định cho `AnnotationSnapshot` và `frame.translated`.

### 6.3 Game style sampler

- Mẫu màu nền từ viền quanh box trong frame đã capture; mẫu màu chữ từ vùng bên trong box và chọn cặp có độ tương phản đủ đọc.
- Nền gradient/động hoặc mẫu nhiễu có giới hạn: fallback về màu solid/dominant an toàn, không chặn pipeline.
- Color sampling chạy ngoài hot path per-box nhiều lần; cache theo track/revision và có bound.
- Setting mới chỉ điều khiển màu bám game; mặc định tắt với settings cũ. Full-cover và stabilization luôn bật.

### 6.4 Đo trước khi chốt tham số

Ghi 20–30 khung tĩnh với cùng text, lưu raw quad, normalized box và stabilized box; đo jitter p95, số box miss/merge, thời gian stabilize và annotate. Giữ ngân sách hiện có ≤40 ms/khung @ ~60 box và không làm tổng footprint vượt budget. Nếu smoothing làm box滞后 khi game chuyển động thật, phải chỉnh ngưỡng trên bằng evidence, không tăng dần bằng cảm giác.

## 7. Thiết kế Release 3 — Menu, toast và cache UI

### 7.1 Menu nổi đồng bộ

- Menu dùng cùng runtime snapshot/actions với Home: Khởi động/Dừng, Chạy/Tạm dừng, Khởi động lại, nguồn, overlay và các setting quick.
- Mọi toggle/setting ghi qua service owner hiện có rồi phát event; UI chỉ mirror, không giữ state song song.
- Setting quick có thể áp live hoặc thay session tại chỗ nếu Core an toàn; không yêu cầu restart Core/model cho những thay đổi đã chứng minh được. Setting nào cần session mới phải hiển thị rõ.

### 7.2 Toast stacking

- Đưa `.rt-toasts` ra ngang cấp với Settings/Profiles/modal thay vì nằm trong `.rt-app` có `z-index: 1`.
- Đặt thứ tự stacking có tài liệu rõ: toast trên mọi dialog thường, nhưng không cướp focus và không chặn tương tác ngoài ý muốn.
- Kiểm soát bằng DOM/computed-style test hoặc runtime smoke, không chỉ đổi con số.

### 7.3 Cache dịch UI

- Đồng bộ `ProfilesPanel`/profiles sheet với visual language của Settings modal mới: spacing, typography, button, input, empty/error state và responsive.
- Giữ nguyên store contract, import/export, delete flow và semantics cache hiện tại.

## 8. Testing và verification

- TDD cho lifecycle state machine, replace source từ Home/menu, failure rollback, double action và stale generation.
- Unit/pure tests cho track matching, smoothing, snap, grace period, color sampling fallback và parity giữa Core/native/OBS.
- Regression cho toast stacking, Settings/Profiles z-order và shared state giữa Home/menu/tray.
- Focused tests trong lúc phát triển; trước khi kết luận mỗi release chạy full C#/Node suites, frontend build và Release solution build theo quy tắc repo.
- Runtime smoke thật với fixture capture tĩnh và chuyển cửa sổ; không dùng code-reading thay bằng chứng hành vi load/run.
- Không tính skipped OCR environment tests là pass; ghi rõ blocker nếu thiếu artifact/game.

## 9. Quyết định đã chốt với user

1. Bỏ qua T032 trong đợt này.
2. Chia ba release như mục 4.1B.
3. Đổi cửa sổ khi đang chạy sẽ tự thay session, giữ Core/model, áp dụng từ cả Home lẫn menu nổi.
4. Result box phủ kín chữ gốc.
5. Full-cover và stabilizer là mặc định; setting chỉ bật/tắt màu nền/chữ bám game, mặc định tắt với cấu hình cũ.

## 10. Điều builder được phép quyết định

- Tên chính xác của state enum/snapshot, action interface và RPC mở rộng, miễn một state owner và không lộ transport.
- Thuật toán matching/smoothing cụ thể và ngưỡng ban đầu, sau khi hiệu chỉnh bằng phép đo 20–30 khung.
- Cách sampling màu tối giản nhất đạt độ tương phản và ngân sách; không thêm dependency nếu không cần.
- Tách component CSS riêng cho Profiles miễn không nhân bản business state.

## 11. Assumptions

- Phạm vi vẫn là Windows MAUI host, `ReTran.UI` RCL và Core hiện tại.
- Core process có thể giữ model khi session capture/OCR được thay; nếu một nguồn/hook không cho phép, action phải báo lỗi rõ thay vì âm thầm restart Core.
- Màu bám game chỉ là quyết định hiển thị; không thay OCR, translation hay cache.
- Mỗi release chỉ được phát hành sau khi user duyệt riêng.
