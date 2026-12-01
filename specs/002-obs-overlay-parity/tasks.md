---
description: "Task list for OBS overlay parity"
---

# Tasks: Đồng bộ OBS overlay và tùy chọn bốn tick góc

**Input**: Design documents from `specs/002-obs-overlay-parity/`

**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/, quickstart.md

**Tests**: TDD bắt buộc theo user request và `quickstart.md`. Mọi test mới phải có RED evidence trước production change.

**Organization**: US1 sửa geometry/alignment OBS và là MVP độc lập; US2 thêm setting tick đồng bộ cả ba bề mặt.

## Phase 1: Setup (Shared Infrastructure)

- [ ] T001 Xác nhận branch/worktree, approved design và baseline `1169 total / 0 failed / 6 environment skips` theo `specs/002-obs-overlay-parity/quickstart.md`.

---

## Phase 2: Foundational (Blocking Prerequisites)

**Purpose**: Thêm các field optional dùng chung mà không thay đổi behavior hiện có.

- [ ] T002 Viết failing default/round-trip tests cho `AppSettings.OverlayCornerTicks`, `OverlayFrame.CornerTicks` và `AnnotSnapshot.CornerTicks` theo `data-model.md` trong `ReTran.Tests/AppSettingsServiceTests.cs`, `ReTran.Tests/OverlayStateTests.cs` và `ReTran.Tests/AnnotationSnapshotTests.cs`; chạy từng test để ghi RED.
- [ ] T003 Implement các optional field ở cuối record với default `true` trong `ReTran.App/Services/AppSettingsService.cs`, `ReTran.App/Core/OverlayState.cs` và `ReTran.Core/Serve/AnnotationSnapshot.cs`, theo `data-model.md` cho `AppSettings.OverlayCornerTicks`, `OverlayFrame.CornerTicks` và `AnnotSnapshot.CornerTicks`; giữ positional compatibility và chạy lại tests đến GREEN.

**Checkpoint**: Các model có field mới nhưng toàn bộ behavior/render vẫn như baseline.

---

## Phase 3: User Story 1 - Văn bản dịch bám đúng vị trí trên OBS (Priority: P1) 🎯 MVP

**Goal**: OBS giữ đúng tỷ lệ, vị trí/clamp, căn lề và inset giống native ở mọi viewport được kiểm tra.

**Independent Test**: `node --test ReTran.Tests/Overlay/overlay-renderer.test.cjs` và `OverlayFeedServerTests` pass; browser reference cho box `500×281.25` thay vì `500×500`.

### Tests for User Story 1

- [ ] T004 [P] [US1] Tạo Node VM/fake-DOM regressions trong `ReTran.Tests/Overlay/overlay-renderer.test.cjs` cho reference geometry, fallback dimensions, clamp/zero-area, malformed payload giữ scene, empty payload clear, resize burst dùng payload mới nhất và một RAF; chạy `node --test ReTran.Tests/Overlay/overlay-renderer.test.cjs` để ghi RED.
- [ ] T005 [P] [US1] Thêm SSE contract tests cho `frameWidth`, `frameHeight` và payload rỗng trong `ReTran.Tests/Overlay/OverlayFeedServerTests.cs`; chạy class để ghi RED.

### Implementation for User Story 1

- [ ] T006 [US1] Implement dimensions trong `ReTran.App/Services/OverlayFeed/OverlayFeedServer.cs` theo `contracts/README.md` và `data-model.md` cho `SSE frame payload.frameWidth` cùng `SSE frame payload.frameHeight`, giữ `seq` và empty payload semantics; chạy `OverlayFeedServerTests` đến GREEN.
- [ ] T007 [US1] Implement frame-aware content rect, map/clamp, latest-payload render và RAF-coalesced resize trong `ReTran.App/wwwroot/overlay-feed/overlay.js`; chạy Node regressions đến GREEN cho geometry/fallback/resize.
- [ ] T008 [US1] Đồng bộ inset 4 px, căn trái/trên và font-fit theo inner dimensions trong `ReTran.App/wwwroot/overlay-feed/overlay.css` và `ReTran.App/wwwroot/overlay-feed/overlay.js`; giữ shrink/grow hiện có và kiểm tra computed style bằng browser harness.
- [ ] T009 [US1] Chạy lại toàn bộ US1 tests và browser acceptance trong `specs/002-obs-overlay-parity/quickstart.md`, ghi số đo rồi commit increment `ReTran.App`, `ReTran.Tests` và `specs/002-obs-overlay-parity`.

**Checkpoint**: US1 có thể demo độc lập; OBS không còn stretch/center khác native và vẫn mặc định bốn tick.

---

## Phase 4: User Story 2 - Bật/tắt đồng bộ bốn tick góc (Priority: P2)

**Goal**: Một setting được lưu, mặc định bật, đồng bộ preview/overlay game/OBS từ session capture tiếp theo.

**Independent Test**: Tắt setting rồi start session mới: cả ba bề mặt có 0 tick nhưng pill/text còn; bật lại cho session sau: mỗi box có bốn tick. Đổi giữa session không làm lệch session hiện tại.

### Tests for User Story 2

- [ ] T010 [P] [US2] Viết failing Core tests cho `core.start.overlay.cornerTicks`, `frame.translated.cornerTicks`, annotation snapshot và annotator off trong `ReTran.Tests/PipelineHostTests.cs`, `ReTran.Tests/TranslateCycleSinkTests.cs` và `ReTran.Tests/FrameAnnotatorTests.cs`; gồm non-boolean bị từ chối và session hiện tại giữ nguyên cờ khi settings đổi, chỉ session mới nhận giá trị mới; ghi RED bằng focused runner.
- [ ] T011 [P] [US2] Viết failing App tests cho `core.start`, `OverlayFrame` propagation, native render off và SSE flag trong `ReTran.Tests/PipelineControllerTests.cs`, `ReTran.Tests/Overlay/OverlayLayoutTests.cs`, `ReTran.Tests/Overlay/Win32OverlayHostRenderTests.cs` và `ReTran.Tests/Overlay/OverlayFeedServerTests.cs`; gồm `AppSettings` đổi giữa session không làm `OverlayFrame`/native/OBS của session đó thay đổi; ghi RED.
- [ ] T012 [P] [US2] Thêm renderer cases `cornerTicks=false`, field vắng và pill/text không đổi trong `ReTran.Tests/Overlay/overlay-renderer.test.cjs`; chạy Node test để ghi RED.

### Implementation for User Story 2

- [ ] T013 [US2] Implement Core propagation trong `ReTran.Core/Serve/PipelineHost.cs`, `ReTran.Core/Serve/TranslateCycleSink.cs` và `ReTran.Core/Serve/FrameAnnotator.cs`; dùng optional constructor/field defaults theo `data-model.md` cho `core.start.overlay.cornerTicks` và `AnnotSnapshot.CornerTicks`, rồi chạy Core tests đến GREEN.
- [ ] T014 [US2] Implement App propagation trong `ReTran.App/Core/PipelineController.cs`, `ReTran.App/Services/OverlayWindow/OverlayLayout.cs`, `ReTran.App/Services/OverlayWindow/Win32OverlayHost.cs` và `ReTran.App/Services/OverlayFeed/OverlayFeedServer.cs`, theo `data-model.md` cho `OverlayFrame.CornerTicks`, `DrawBox.CornerTicks` và `SSE frame payload.cornerTicks`; chạy App/Node tests đến GREEN.
- [ ] T015 [US2] Thêm nhóm Overlay, checkbox lưu `OverlayCornerTicks` theo `data-model.md` cho `AppSettings.OverlayCornerTicks` và hint “phiên capture tiếp theo” trong `ReTran.App/Components/Shared/SettingsPanel.razor` cùng chuỗi VI/EN trong `ReTran.App/Services/I18nStrings.cs`; không restart pipeline.
- [ ] T016 [US2] Chạy focused C# suites, Node test và acceptance đổi setting giữa session rồi bật/tắt qua hai sessions trong `specs/002-obs-overlay-parity/quickstart.md`; commit increment `ReTran.Core`, `ReTran.App`, `ReTran.Tests` và `specs/002-obs-overlay-parity`.

**Checkpoint**: Cả ba bề mặt dùng cùng trạng thái tick theo session; payload/client cũ vẫn mặc định bật.

---

## Phase 5: Polish & Cross-Cutting Concerns

- [ ] T017 Chạy full C# suite, Node test, frontend build và Release solution build theo `specs/002-obs-overlay-parity/quickstart.md`; ghi rõ environment skips và không tính chúng là pass.
- [ ] T018 Chạy `Tools/Perf/annotbench/annotbench.csproj` và browser/OBS acceptance, sau đó ghi số đo annotate 63-box và kết quả geometry/resize/tick vào `Docs/performance.md`.
- [ ] T019 Chạy `/speckit.converge` đối chiếu `specs/002-obs-overlay-parity/spec.md`, `plan.md`, `tasks.md`, xử lý gaps, cập nhật trạng thái artifacts và hoàn tất independent review trước PR.

---

## Dependencies & Execution Order

### Phase Dependencies

- **Phase 1 → Phase 2**: baseline sạch mới được viết regression.
- **Phase 2 → US1/US2**: optional fields phải giữ source/JSON compatibility trước renderer changes.
- **US1**: không phụ thuộc US2; là MVP độc lập.
- **US2**: dùng lại SSE payload và renderer của US1 nhưng có acceptance riêng về setting/session parity.
- **Phase 5**: chỉ chạy sau khi US1 và US2 đều GREEN.

### Within Each User Story

- Test tasks phải có RED trước implementation tasks tương ứng.
- Payload/contract trước renderer integration; Core propagation trước App propagation của cùng cờ.
- Không commit production change nếu test mới chưa chứng minh được RED ban đầu.

### Parallel Opportunities

- T004 và T005: Node renderer tests và C# SSE tests độc lập.
- T010, T011, T012: Core, App và JS tests độc lập.
- Documentation review của US1 có thể chạy song song với việc viết tests US2 nhưng không được đánh dấu US2 implementation đã xong trước khi tích hợp cờ.

## Implementation Strategy

1. Hoàn tất Foundation và US1, chạy demo/acceptance rồi commit MVP.
2. Thêm US2 bằng một session flag duy nhất, chạy acceptance hai sessions rồi commit.
3. Chạy full verification, performance, convergence và independent review trước khi mở PR.
4. Không mở rộng sang RCL, Appearance, OCR reconciliation hoặc PlayTranslate trong feature này.
