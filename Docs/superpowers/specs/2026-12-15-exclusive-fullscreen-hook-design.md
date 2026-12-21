# Exclusive Fullscreen Game Capture — Rust D3D11 → D3D12

- **Ngày:** 2026-12-15
- **Trạng thái:** Approved for subagent-driven implementation — D3D11 vertical slice with single-use Core permit
- **Hướng đã chọn:** Rust cdylib inject vào process game; D3D11 trước, D3D12 sau; dùng chung ABI/shared-memory protocol và một `ICaptureSource` ở Core.
- **Phạm vi tài liệu:** thiết kế và acceptance. Chưa tạo Rust project, chưa sửa production code, chưa cài toolchain.

## 1. Bối cảnh

ReTran hiện capture Screen bằng DXGI và Window bằng `PrintWindow`/DWM. Game overlay ngoài process chỉ đè được khi game chạy borderless/windowed. Chế độ exclusive fullscreen cần lấy back buffer ngay trong render pipeline của game, nên giữ nguyên hai nguồn hiện tại không đáp ứng được yêu cầu.

Kiến trúc đã có sẵn các ranh giới phù hợp:

- App sở hữu UI, `settings.json` và SQLite (`RetranDbContext`).
- Core sở hữu capture pipeline và implement `ICaptureSource`.
- App ↔ Core dùng JSON-RPC; khung OCR/preview đã đi qua shared memory, không đi qua stdio.
- `ICaptureSource`, `PipelineHost` và `OcrLoop` đã cho phép thêm một nguồn frame mới mà không đổi OCR/translation.

## 2. Goals

1. Capture game D3D11/D3D12 đang chạy, kể cả exclusive fullscreen, sau khi user cho phép rõ ràng.
2. Consent theo từng executable, có allowlist trong App và revoke được; không tự inject.
3. Dùng chung một Core capture source, protocol và vòng đời session cho D3D11/D3D12.
4. Không làm block `Present` chờ GPU readback; frame mới nhất thắng, frame cũ bị drop khi consumer chậm.
5. Stop/restart, resize, Alt-Tab và device loss không được làm crash game hoặc Core.
6. Đo thật trên fixture và game offline được user chỉ định; ghi số vào `Docs/performance.md`.

## 3. Non-goals

- Không bypass, che giấu hook hoặc vô hiệu hóa anti-cheat; không inject vào game online/anti-cheat để thử khi chưa có cho phép riêng.
- Không inject vào protected process, không tự nâng quyền admin, không hỗ trợ kernel driver.
- Không thay đổi OCR, translation, OBS Browser Source hay overlay renderer ngoài việc nhận thêm nguồn Game.
- Không tạo JSON-RPC peer mới cho Rust và không gửi pixel qua App ↔ Core stdio.
- Giai đoạn đầu chỉ hỗ trợ **Windows x64**, back buffer **BGRA8/SDR**. HDR tone mapping và x86 là việc riêng sau khi đo nhu cầu.
- Không tự động launch game, không inject vào mọi process D3D và không giữ hàng đợi frame không giới hạn.

## 4. Kiến trúc tổng thể

```text
ReTran App
  ├─ Game/window picker
  ├─ Consent dialog + allowlist SQLite + revoke
  └─ core.start { source: { kind: "hook", processId, hwnd }, ... }
                    │ JSON-RPC stdio
                    ▼
ReTran.Core
  ├─ HookSession / ProcessInspector
  │    ├─ kiểm tra PID, HWND, exe path, SHA-256, architecture
  │    ├─ validate hook.authorize permit (fail closed)
  │    └─ ProcessInjector → CreateRemoteThread + LoadLibraryW(full path)
  ├─ HookCaptureSource : ICaptureSource
  │    └─ đọc versioned shared-memory ring → owned BGRA Frame
  └─ OcrLoop / OCR shared memory / preview / translation hiện có
                    ▲
                    │ control + frame shared memory, named events
                    ▼
Game process
  └─ retran_hook.dll (Rust cdylib)
       ├─ common session/control/ring ABI
       ├─ D3D11 Present/Present1 backend — phase 1
       └─ D3D12 Present/Present1 backend — phase 2
```

Rust DLL không được App hoặc UI điều khiển trực tiếp. Core là chủ sở hữu duy nhất của injection session và là điểm duy nhất đưa frame vào pipeline.

## 5. Consent, allowlist và trust boundary

### 5.1 Identity được cho phép

Allowlist không dùng riêng process name hoặc PID vì PID có thể tái sử dụng và tên file có thể giả. Mỗi entry do App lưu trong SQLite gồm:

- full executable path đã normalize, không phân biệt hoa thường theo Windows;
- SHA-256 của executable tại thời điểm consent;
- display name và thời điểm consent;
- trạng thái enabled/revoked tối thiểu phục vụ UI.

Khi path hoặc hash đổi — ví dụ game update hoặc exe bị thay — consent cũ không còn hiệu lực và user phải xác nhận lại. Dùng EF Core migration trong database App hiện có; Core không mở database.

### 5.2 Luồng cho phép

1. User chọn một window/process cụ thể ở nguồn **Game (hook)**.
2. App gọi `hook.inspect` read-only để Core resolve PID, exe path và hash. Nếu chưa có allowlist entry hợp lệ, App mở dialog hiển thị exe path và cảnh báo injection/anti-cheat. Chỉ nút cho phép tường minh mới lưu entry; Cancel không tạo side effect.
3. Sau khi App xác nhận entry enabled khớp path + hash trong SQLite, App gọi `hook.authorize`. Core tự resolve lại identity từ PID/HWND, giữ process handle để phát hiện PID reuse, kiểm tra x64/quyền truy cập rồi cấp một permit ngẫu nhiên, chỉ dùng cho một lần start và phải bind trong 60 giây. `hook.authorize` không tạo mapping và không inject.
4. App gửi `core.start` với `processId`, `hwnd` và `permit`, không gửi DLL path do user kiểm soát. Trước OCR config mutation, Core validate và bind permit vào prepared source. Permit thiếu, hết hạn trước khi bind, đã dùng, bị revoke hoặc identity mismatch đều **deny**.
5. Sau mọi start prerequisite, `HookCaptureSource.Start` chạy trên background capture thread, revalidate PID/HWND/path/hash và kiểm tra permit đã bound chưa bị revoke ngay trước khi tạo mapping/inject. Permit đã bound chỉ hết hiệu lực khi stop/revoke, không hết hạn giữa một session đang chạy.
6. Core kiểm tra lại x64, quyền truy cập và loại process tại điểm inject cuối. Không có chế độ CLI hook bỏ qua permit.

Permit thay cho Core → App consent callback vì JSON-RPC server hiện dispatch từng inbound request tuần tự: một outbound consent call chờ response ngay trong `core.start` có thể tự deadlock. App vẫn là trust boundary cho durable consent; Core bắt buộc permit và tự kiểm tra identity tại cả authorize và injection. Permit không nhằm chống một user/admin độc hại đã kiểm soát máy hoặc viết trực tiếp vào stdin của Core.

Revoke entry trong Settings phải disable entry trong SQLite trước để chặn mọi Start mới, sau đó vô hiệu permit và cancel một Start đang chờ hoặc stop session active của target đó. Nếu Core cleanup lỗi/không liên lạc được, entry vẫn giữ trạng thái disabled và UI báo rõ cleanup chưa chứng minh; heartbeat lo phần disable cuối khi mất kết nối. Xóa entry không xóa translation cache.

## 6. Injection và vòng đời DLL

### 6.1 Đường dẫn và khởi tạo

- Source Rust nằm tại `ReTran.OCR/hook/` theo layout đã có trong kiến trúc; build artifact không commit.
- Release đặt DLL tại `native/retran_hook.dll` cạnh `ReTran.Core.exe`. Core resolve absolute path từ thư mục cài đặt của chính nó và gọi `LoadLibraryW` bằng full path; không nhận arbitrary DLL path từ JSON-RPC.
- Injector dùng `CreateRemoteThread` + `LoadLibraryW`, kiểm tra mọi Win32 result và timeout có giới hạn. Lỗi quyền, process thoát, architecture mismatch đều dọn handle/mapping và trả trạng thái rõ ràng.
- `DllMain` chỉ làm công việc tối thiểu, đăng ký thread call notifications khi cần và chuyển initialization sang worker sau khi rồi loader lock. Không tạo D3D device, load phụ thuộc nặng hoặc chờ Core trong `DllMain`.

### 6.2 Attach vào game đã chạy

Không bắt buộc user launch game từ ReTran. Backend tạo temporary device/swapchain/queue trong chính game process để lấy đúng DXGI/D3D vtable của process, cài detour rồi giải phóng temporary objects. Discovery swapchain phải được tạo trên **hidden helper window do hook worker sở hữu**, không tạo trên HWND game vì flip model chỉ cho một swapchain trên một HWND; helper được hủy sau discovery và không bao giờ là capture target. Detour chọn swapchain có `OutputWindow` khớp HWND đã consent, vì vậy hook có thể attach vào swapchain được tạo **trước** lúc injection.

Mỗi process chỉ có một active ReTran session. Guard bằng named mutex cùng session generation; lần inject lặp phải attach vào control session hiện có hoặc báo đã active, không cài chồng hook.

### 6.3 Stop và unload

Khi `core.stop`, process bị revoke hoặc Core mất kết nối:

1. Đánh dấu capture disabled để mọi detour chỉ chuyển ngay tới original function.
2. Ngừng copy mới, chờ các readback đã submit theo timeout có giới hạn, giải phóng GPU/readback resources và đóng frame mapping phía hook.
3. Core đóng mapping/events/process handles và dừng reader thread.

**Bản đầu không `FreeLibrary` từ xa.** Sau khi disable, detour và DLL nằm dormant tới khi game thoát; lần Start sau tái sử dụng DLL đã load với session generation mới. Remote unload khi một thread game còn trong detour là nguy cơ crash không chấp nhận được. Do đó acceptance là “stop vô hiệu hóa capture an toàn và reattach được”, không tuyên bố DLL đã được unload.

Game thoát thì OS thu hồi DLL/resources. Core phát hiện qua process handle + heartbeat, dọn session và không tự inject lại vào PID mới.

## 7. Shared-memory ABI

### 7.1 Kênh và bảo mật

Core tạo các object theo PID với random session nonce trước injection:

- control mapping/event có tên ổn định theo PID: protocol version, session generation, nonce, PID, HWND, capture FPS, requested state, heartbeat và terminal status;
- frame mapping/event có tên chứa cả session generation và frame-map generation: fixed-size header + ba frame slots;
- named event báo frame và control state, có wait timeout;
- named mutex theo PID chống hai active session cùng process.

Control mapping/event ổn định theo PID là bootstrap mà `LoadLibraryW` có thể tìm thấy mà không cần exported start API. Core giữ session mutex, đọc generation hợp lệ cuối rồi tăng bằng checked arithmetic (object mới bắt đầu 1), tạo nonce mới, reset control khi backend cũ đã dormant và signal control event. DLL lần đầu mở object bằng PID; DLL dormant được đánh thức bằng cùng event, validate generation/nonce mới và không cài thêm detour. Object frame dùng cả hai generation để không reopen nhầm mapping cũ cùng kích thước.

Object ACL chỉ cho current user/process cần thiết. Nonce trong header ngăn session cũ bị nhầm với session mới khi PID reuse. Cả Rust và C# validate magic, ABI version, header size, dimensions, row pitch, payload length và integer overflow trước khi đọc/ghi pixel.

### 7.2 Frame ring

Mỗi slot chứa metadata (`sequence`, `width`, `height`, `stride`, `format`, `timestamp`) và pixel BGRA. Ring là single-producer/single-consumer với atomic slot states:

```text
Free → Writing → Ready → Reading → Free
```

- Producer chỉ chiếm slot `Free`; nếu không có slot thì drop lần capture đó.
- Consumer chọn `Ready` có sequence mới nhất, copy vào owned `Frame` rồi trả slot `Free` ngay; không giữ mapping trong OCR/translation.
- Mọi state publish dùng acquire/release ordering phù hợp; sequence không được phát trước khi pixel ghi xong.
- Không có unbounded queue và không retry vô hạn. Frame/preview tiếp tục dùng cơ chế shared memory hiện có sau khi rồi hook ring.

Ba slot 1080p chiếm khoảng **24 MiB** pixel payload; 4K khoảng **95 MiB**, chưa tính staging/readback resources. Core kiểm soát kích thước mapping và từ chối kích thước vượt giới hạn đã validate.

## 8. D3D11 — phase 1

### 8.1 Hook surface

- `IDXGISwapChain::Present` và `Present1` để bao phủ hai đường present phổ biến.
- `ResizeBuffers` để invalidate dimensions/readback ring và chờ frame hợp lệ mới.
- Detour luôn giữ nguyên calling convention, tham số và return value của original. Mọi lỗi capture đi qua status và không được nuốt/mutate kết quả Present của game.

### 8.2 Copy không chờ trong Present

1. Tới capture deadline, chọn một staging texture còn free và `CopySubresourceRegion` back buffer vào staging.
2. Đánh dấu completion bằng event query cho slot đó; không `Map` blocking ngay tại Present.
3. ở các lần Present sau, poll query với no-flush. Chỉ khi GPU báo xong mới `Map(READ)`, copy pixel vào shared-memory slot và `Unmap`.
4. Nếu query chưa xong hoặc không có slot free, bỏ capture tick; game vẫn Present bình thường. Readback chậm không được tạo unbounded pending work.

Phase 1 chấp nhận `DXGI_FORMAT_B8G8R8A8_UNORM` và biến thể SDR tương thích đã test. Format HDR/không hỗ trợ phải báo `unsupported-format`, không im lặng xuất pixel sai và không giả capture về màn hình khác.

## 9. D3D12 — phase 2

D3D12 dùng lại consent, injection, control ABI, ring, `HookCaptureSource` và toàn bộ App UI. Chỉ thêm backend render riêng:

- Hook `Present`, `Present1`, `ResizeBuffers` và `ID3D12CommandQueue::ExecuteCommandLists`.
- `ExecuteCommandLists` cần thiết để nhận diện direct command queue của cùng D3D12 device; không giả định lấy queue trực tiếp từ swapchain.
- Back buffer được copy bằng command list do hook sở hữu vào readback heap ring. Fence trên game queue và wait trên hook queue bảo đảm thứ tự GPU; CPU chỉ đọc slot có fence đã complete.
- Present không chờ fence của frame vừa submit. Nếu chưa có queue association, fence chậm hoặc readback ring full thì skip capture tick.
- Giữ explicit resource-state transitions và reference lifetime cho device/queue/swapchain. Device removal/resize phải invalidate backend trước khi dùng lại resources.

D3D12 không được đánh dấu hỗ trợ chỉ vì D3D11 đã pass; cần fixture và acceptance riêng.

## 10. Core và App integration

### Core

- Thêm `HookTarget` chứa PID + HWND và `HookCaptureSource` implement `ICaptureSource`; không thay `ScreenTarget`/`WindowTarget`.
- `PipelineHost.ParseStart` nhận `source.kind = "hook"` và validate PID/HWND. Consent/identity inspection chạy async trước khi tạo session.
- `HookCaptureSource.Start` chỉ dùng prepared session đã được consent; reader thread độc lập JSON-RPC loop, `Stop` có timeout và `Dispose` idempotent.
- Trạng thái terminal như `consent-denied`, `injection-failed`, `hook-timeout`, `unsupported-format`, `device-lost` được map thành lỗi pipeline rõ ràng. Không biến lỗi hook thành first-frame timeout chung nếu đã biết nguyên nhân.
- Translation context dùng process name giống Window capture; overlay local anchor theo HWND của game. Khi game vẫn exclusive fullscreen, App/OBS vẫn hiển thị kết quả như hiện có; cửa sổ overlay ngoài process không được hứa là đè lên exclusive surface.

### App

- Thêm lựa chọn **Game (hook)** dựa trên window picker hiện có, consent dialog và mục Settings để xem/revoke allowlist.
- Giữ Screen/Window mặc định; không tự chuyển user sang hook và không lưu consent chỉ trong memory.
- Không đổi setup wizard cho tính năng này. Thiếu native DLL được báo như lỗi cài đặt/package, không tự tải DLL từ Internet.

## 11. Failure behavior

| Tình huống | Hành vi bắt buộc |
|---|---|
| Chưa consent, revoke, path/hash đổi | Không inject; báo `consent-denied`/`consent-required` |
| PID thoát/PID reuse, HWND không thuộc PID | Hủy start hoặc stop session; không inject vào process thay thế |
| Architecture/quyền không hợp lệ | Fail closed, dọn handle/mapping; không auto-elevate |
| ABI hoặc dimensions sai | Từ chối mapping/frame, báo lỗi; không đọc ngoài vùng hợp lệ |
| GPU/readback chậm | Drop capture tick; không block vô hạn trong Present |
| Resize/device lost | Invalidate resources, dừng frame cũ; recover hoặc terminal status rõ ràng |
| Core/App crash | Heartbeat hết hạn → hook disable capture và giải phóng resources; DLL dormant |
| Game crash/thoát | Core dọn session; không retry injection tự động |
| Panic/lỗi ở FFI boundary | Không unwind qua FFI; gọi original khi có thể, disable backend và báo status |

## 12. Testing và phân phase

### Phase 0 — duyệt design và plan

- User duyệt các tradeoff: x64 + BGRA8/SDR trước, DLL dormant sau Stop, D3D11 trước D3D12.
- Chuẩn hóa SpecKit spec/plan/tasks từ tài liệu này.
- Chỉ sau approval riêng mới thêm/cài Rust toolchain; không cài system-wide trong thiết kế này.

### Phase 1 — protocol và consent

- Rust tests cho slot states, sequence ordering, drop khi full, resize và malformed metadata.
- C# tests cho ring reader, bounds/overflow, heartbeat, stop/dispose và latest-frame behavior.
- App/Core contract tests: deny mặc định, path/hash mismatch, PID reuse, permit thiếu/hết hạn/đã dùng/bị revoke và không injection khi deny.
- Dùng fake injector/backend cho unit tests; tests không inject vào process ngoài fixture.

### Phase 2 — D3D11 vertical slice

- Tạo fixture x64 nhỏ dùng cùng Windows bindings, vẽ màu/sequence biết trước; chạy windowed trước rồi exclusive fullscreen trong môi trường test được user cho phép.
- Fixture khởi động **trước** injection để chứng minh attach vào swapchain đã tồn tại.
- Verify pixel/sequence, Present1, resize, Alt-Tab, stop → reattach, Core exit và game exit.
- Hoàn tất App consent/allowlist + Core `HookCaptureSource` để có vertical slice thật trước khi mở D3D12.

### Phase 3 — D3D12

- Fixture D3D12 tương đương; thêm queue association, fence/readback và resource lifetime tests.
- Chạy lại toàn bộ protocol/App/Core regressions để chứng minh hai backend dùng chung contract.

### Phase 4 — acceptance thật

- Chỉ dùng fixture và game offline do user chỉ định/cho phép từng process.
- Test một D3D11 và một D3D12 game nếu có sẵn; không mua/tải game hay gỡ anti-cheat để test.
- Chạy full C# suite, Rust tests, frontend tests nếu UI thay đổi và Release solution build.
- Ghi rõ mọi môi trường/game chưa test; skipped test không tính pass.

## 13. Performance gate

- Capture cadence dùng `captureFps` hiện có, mặc định 10 fps; OCR vẫn throttle độc lập khoảng 3 fps và overlay 10–15 fps.
- Không gửi pixel qua stdio; không encode thêm một bản JPEG/PNG riêng cho hook trước khi vào pipeline hiện có.
- Đo riêng CPU phía game do hook, CPU Core reader và tổng App + Core + sidecar khi game + streaming.
- Ghi p50/p95 thời gian trong detour, readback latency, số frame drop, game FPS trước/sau, RAM/VRAM và kích thước mappings.
- Giữ hard budget hiện có: capture <2% CPU, tổng footprint <8% CPU khi gaming + streaming; vượt budget phải dừng để user quyết định tradeoff.
- Tổng RAM <500 MB vẫn là open item do sidecar Paddle hiện đã vượt; không dùng kết quả hook để tuyên bố tổng RAM đã đạt.

## 14. Rủi ro chính và cách kiểm soát

| Rủi ro | Kiểm soát |
|---|---|
| Anti-cheat coi injection là vi phạm | Consent rõ, allowlist từng exe, chỉ test fixture/game offline được duyệt; không bypass |
| Crash game do detour/unload | DllMain tối thiểu, FFI boundary an toàn, không remote FreeLibrary, fixture stop/restart bắt buộc |
| Attach vào game đã chạy không tìm thấy swapchain | Lấy vtable trong process bằng temporary objects và match `OutputWindow`; test fixture tạo swapchain trước injection |
| GPU sync làm giảm FPS | D3D11 query/readback ring; D3D12 game-queue fence + hook-queue wait; không chờ frame vừa submit trong Present |
| Frame corruption do ABI/race | Versioned layout, atomics acquire/release, bounds checks, pixel/sequence fixture tests |
| Consent cấp nhầm cho exe khác | Re-resolve path + SHA-256 từ PID, process handle chống PID reuse, permit một lần fail closed |
| Scope D3D12 kéo dài | Chia backend sau D3D11 vertical slice; không thay protocol/UI ở phase 2 |

## 15. Acceptance để gọi tính năng hoàn tất

1. Không consent thì không có injection; consent/revoke/path-hash change đều có regression evidence.
2. D3D11 và D3D12 fixture exclusive fullscreen xuất đúng BGRA frames qua cùng `ICaptureSource` và pipeline dịch được như nguồn Window.
3. Stop không crash game và capture ngừng thật; Start lại trong cùng game tạo session mới thành công; DLL dormant được ghi rõ.
4. Resize, Alt-Tab, device loss, Core exit và game exit không để reader/handle/pending work mất kiểm soát.
5. Game offline được user chọn chạy ổn định; số performance thật được ghi vào `Docs/performance.md` và không che các budget chưa đạt.
6. Không tuyên bố hỗ trợ x86, HDR, mọi game/anti-cheat hoặc overlay ngoài process đè lên exclusive fullscreen khi chưa có implementation và evidence.
