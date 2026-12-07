---
description: "Task list for Settings modal, Appearance và What’s New"
---

# Tasks: Settings modal, Appearance và What’s New

**Input**: Design documents from `specs/004-settings-appearance/`

**Prerequisites**: plan.md, spec.md, research.md, data-model.md, contracts/, quickstart.md

**Tests**: TDD bắt buộc. Trong mỗi implementation task: viết/chạy failing regression và xác nhận lỗi đúng → implement tối thiểu → chạy lại GREEN/runtime smoke → independent review → commit. Controller chỉ đánh checkbox sau khi evidence/review hoàn tất.

**Organization**: US1 Settings modal, US2 Appearance WebView/native menu, US3 result parity, US4 What’s New.

## Phase 1: Setup

- [ ] T001 Xác nhận branch `settings-appearance` từ `master`, không worktree mới; chạy baseline theo `specs/004-settings-appearance/quickstart.md`, bảo toàn bốn untracked docs tiền tồn và commit approved design + SpecKit artifacts mà không sửa production code.

---

## Phase 2: Foundational — Settings navigation

- [ ] T002 Trước mọi production change của US1, viết và chạy failing regressions trong `ReTran.Tests/Architecture/UiSettingsContractTests.cs`, `ReTran.Tests/SettingsModalStateTests.cs`, `ReTran.Tests/SettingsPanelSyncTests.cs`, `ReTran.Tests/Services/JsInteropServiceTests.cs` và browser modal harness cho: query parsing, update badge → System, CTA → Appearance, active-section không tạo generation mới, `/settings` không còn trang dài, keyboard/focus trap/restore, Escape/backdrop, reduced motion, responsive rail→tabs, draft preservation và không tăng catalog/schema requests. Ghi đúng RED của navigation API và modal/focus/CSS chưa tồn tại; sau đó chỉ implement `SettingsSection`/`SettingsNavigation` theo `data-model.md` và `contracts/appearance-ui.md` để navigation contract thuần GREEN. Không scaffold modal markup, focus exports hoặc CSS trong T002; các US1 regressions còn RED được bàn giao nguyên trạng cho T003.

**Checkpoint**: Navigation contract thuần đã GREEN; toàn bộ US1 behavior regressions đã được viết/chạy trước production modal và có RED evidence; chưa thay Appearance schema hoặc business state của Settings.

---

## Phase 3: User Story 1 - Quản lý Settings theo từng mục lớn (Priority: P1) 🎯 MVP

**Goal**: Centered modal với năm sections, giữ draft/async/singleton/save behavior và deep-link.

**Independent Test**: Đổi tab với draft, keyboard/resize/deep-link và chạy toàn bộ existing Settings runtime tests mà không dùng Appearance mới.

- [ ] T003 [US1] Với toàn bộ US1 regressions từ T002 đã RED, implement `ReTran.UI/Components/Shared/SettingsModal.razor`, tách section wrappers trong `SettingsPanel.razor` mà vẫn một state owner, cập nhật `MainLayout.razor` và `Pages/Settings.razor` cho deep-link `/?settings=<section>`; thêm modal CSS trong `ReTran.UI/vite-project/src/css/deck.css`, focus exports trong `src/ts/modal-focus.ts` và đủ vi/en navigation keys trong `ReTran.UI/Services/I18nStrings.cs` theo `contracts/appearance-ui.md`, giữ Profiles/Setup/Update priority và không đổi business methods. Chạy lại các regressions T002 sau implementation; không chờ tới T004 mới tạo keyboard/focus/reduced-motion/responsive tests.
- [ ] T004 [US1] Chỉ hoàn tất GREEN/runtime/review: chạy lại toàn bộ navigation/modal/draft/request-count/keyboard/focus/reduced-motion/responsive regressions đã viết ở T002, existing `UiSettingsContractTests` và runtime/browser modal smoke; xác nhận focus trap/restore, Escape/backdrop và rail→tabs đều GREEN rồi hoàn tất US1 review/commit. Không thêm test scope hoặc production scope mới trong T004; nếu còn RED thì quay lại phần implementation T003 tương ứng.

**Checkpoint**: US1 có thể demo độc lập; mọi Settings workflow cũ vẫn hoạt động và không có duplicate singleton/request.

---

## Phase 4: User Story 2 - Tùy chỉnh giao diện và menu nổi (Priority: P2)

**Goal**: Appearance controls/assets hoạt động trên WebView và native menu mà không cần capture.

**Independent Test**: Import/round-trip/restart wallpaper, đổi mọi control và kiểm tra Light/Dark + native palette mà không Start pipeline.

- [ ] T005 [US2] Viết failing defaults/round-trip/sanitize/revision/overflow tests trong `ReTran.Tests/AppSettingsServiceTests.cs` và `ReTran.Tests/Appearance/AppearanceRulesTests.cs`; implement optional Appearance fields trong `ReTran.UI/Contracts/IAppSettingsStore.cs` cùng `AppearancePreferenceUpdate`/`AppearanceRules` trong `ReTran.UI/Services/AppearanceRules.cs` theo `data-model.md` cho `AppearancePreference.AppearanceGlass`, `.AppearanceGlassStrength`, `.WallpaperAssetId`, `.WallpaperFit`, `.WallpaperOpacity`, `.WallpaperBlur`, `.WallpaperFade` và `.AppearanceRevision`; xác nhận file cũ có Glass Off/no wallpaper, Off + wallpaper giữ base solid và blend theo opacity và unrelated `with` updates giữ fields. Không assert/migrate theme trong `AppSettingsServiceTests`: stored Light/Dark/System preference được giữ và System chỉ là fallback khi thiếu preference sẽ có preservation tests ở theme/UI layer trong T008.
- [ ] T006 [US2] Viết failing wallpaper source-lifecycle/security tests trong `ReTran.Tests/Appearance/AppWallpaperStoreTests.cs` cho PNG/JPEG hợp lệ, sai signature, >10 MB, >4096×4096, normalized/prepared PNG >64 MiB, replace/remove source-file atomicity, missing/corrupt, path traversal và prepared-cache eviction; implement `IWallpaperStore`/`WallpaperAssetInfo` theo `contracts/appearance-ui.md` và `data-model.md` cho `WallpaperAssetInfo.Id`, `.Width`, `.Height`, `.LengthBytes`, `.ContentType` (test trước khi tạo App implementation). Source delete/eviction không được nhắm vào session-copy namespace; active-copy lifetime regressions thuộc T011/T014.
- [ ] T007 [US2] Implement `ReTran.App/Services/Appearance/AppWallpaperStore.cs` và `WallpaperImage.cs` với normalized app-owned PNG ≤64 MiB, source stream read/delete, `PrepareAsync(assetId,blur)` ngoài frame loop và tối đa hai prepared variants/asset; đăng ký cùng singleton trong `ReTran.App/MauiProgram.cs`, chạy T006 đến GREEN và xác nhận RCL không tham chiếu MAUI/System.Drawing/Win32. Không xóa immutable session copies khi source replace/remove/evict.
- [ ] T008 [US2] Viết failing Appearance UI/JS regressions trong `ReTran.Tests/Architecture/UiSettingsContractTests.cs`, `ReTran.Tests/Appearance/AppearanceRulesTests.cs`, `ReTran.Tests/Services/JsInteropServiceTests.cs` và theme/browser harness, gồm settings-update failure phải xóa asset mới/giữ asset cũ, rollback preview và theme preservation với seeded `retran-theme=light/dark/system`: Appearance init/apply/reload không ghi đè preference, chỉ absent preference fallback System và `applyAppearance` không đổi `data-theme`/`retran-theme`. Các preservation assertions thuộc theme/UI layer, không thuộc `AppSettingsServiceTests`. Implement `AppearanceSection.razor` trong `ReTran.UI/Components/Shared`, tích hợp `SettingsPanel`, `appearance-manager.ts`, `appearance.css`, `JsInteropService`, đủ vi/en keys trong `ReTran.UI/Services/I18nStrings.cs` và tracked build output theo `contracts/appearance-ui.md`, gồm preset 60/25/candidate 8/fade, debounce persist, stream object URL revoke và preview Fill/Fit/Stretch.
- [ ] T009 [P] [US2] Viết failing native menu material/golden tests trong `ReTran.Tests/FloatingMenu/FloatingMenuRendererTests.cs`; implement `ReTran.App/Services/Appearance/WallpaperRenderCache.cs` và cập nhật `FloatingMenuRenderer.cs` để clip cùng vật liệu trong panel/chip, giữ palette tối khi WebView Light, giữ layout/hit-test/drag/redraw throttle và dispose/cache bounds theo `data-model.md` → `Cache invariants`.
- [ ] T010 [US2] Chạy WebView/native runtime smoke cho Off/Transparent/Frosted (có và không wallpaper), Light/Dark/System, mọi wallpaper control, restart và lỗi lưu/import; ghi focused perf/memory evidence trong `Docs/performance.md`, xử lý regressions và hoàn tất independent US2 review/commit.

**Checkpoint**: US2 demo độc lập không capture; settings/assets an toàn và WebView/native menu dùng cùng Glass + wallpaper.

---

## Phase 5: User Story 3 - Đồng bộ textbox trên preview, in-game và OBS (Priority: P3)

**Goal**: Một effective style snapshot cho preview/in-game/OBS, wallpaper chỉ trong result pill và đạt performance gates.

**Independent Test**: Cùng fixtures chạy capture, so golden/native/OBS, edit giữa session, resize và kiểm tra endpoint/performance.

- [ ] T011 [US3] Viết failing `core.start`/effective-frame/mid-session/session-copy tests trong `ReTran.Tests/PipelineControllerTests.cs`, `ReTran.Tests/PipelineHostTests.cs`, `ReTran.Tests/OverlayStateTests.cs` và App wallpaper session-store tests; phải có replace/remove source giữa session không mutate/delete active copy, current + previous retention, deferred cleanup sau scene/session references và Start-failure cleanup. Implement App `OverlayAppearanceSnapshot` + `OverlayFrame.Appearance` với `HasWallpaper`, immutable session-copy preparation/retention keyed bằng `AppearanceRevision` trong App store, Core `OverlayAppearance` parser/snapshot và wire trong `PipelineController.cs`, `PipelineHost.cs`, `AnnotationSnapshot.cs` theo `contracts/capture-appearance.md` và `data-model.md` cho `.Glass`, `.Strength`, `.Fit`, `.Opacity`, `.Blur`, `.Fade`, `.Revision`, `.HasWallpaper`; `PipelineController` gửi read-only session-copy path, Core không trả path/asset id, missing/mismatch → Off và `hasWallpaper` fallback đồng bộ.
- [ ] T012 [US3] Viết failing native pill crop/alpha/geometry/cache tests trong `ReTran.Tests/Overlay/Win32OverlayHostRenderTests.cs`; mở rộng `WallpaperRenderCache.cs` và `Win32OverlayHost.cs` theo `contracts/capture-appearance.md` để render base fill → spatial wallpaper crop/fade → border/ticks → text cho Transparent/Frosted và Off + wallpaper với base solid/opacity blend, giữ pill-grow/geometry và tối đa hai content-sized RGBA surfaces theo `data-model.md` → `Cache invariants`.
- [ ] T013 [US3] Viết failing Core annotate parity/fallback tests trong `ReTran.Tests/FrameAnnotatorTests.cs`; implement prepared asset load/cache trong `ReTran.Core/Serve/OverlayAppearance.cs` và `FrameAnnotator.cs` với Off + no wallpaper fast path, Off + wallpaper với base solid/opacity blend, no file lock/per-frame blur, cùng crop/render order và Core memory bounds theo `data-model.md` → `Cache invariants`.
- [ ] T014 [US3] Viết failing payload/loopback security/session-lifetime tests trong `ReTran.Tests/Overlay/OverlayFeedServerTests.cs`; bắt buộc có replace và remove source giữa session rồi late OBS request/reload với active revision vẫn trả đúng session-copy bytes, không lookup source id/blur; current + previous retention, revision cũ ngoài window/read mới →404 và physical cleanup chỉ sau open response/scene/session references kết thúc. Mở rộng `OverlayFeedServer.cs` cho optional appearance metadata và `GET /appearance/wallpaper?revision=N` xác nhận latest session snapshot rồi mở App-owned session copy theo revision; revision mismatch/no wallpaper/path attempt →404, response PNG ≤64 MiB có cache/dispose bounds và empty-frame clear theo `contracts/capture-appearance.md`.
- [ ] T015 [P] [US3] Viết failing OBS appearance/crop/legacy-payload regressions trong `ReTran.Tests/Overlay/overlay-renderer.test.cjs`; implement `ReTran.App/wwwroot/overlay-feed/overlay.js` và `overlay.css` với validated optional appearance, revisioned wallpaper layer, Fill/Fit/Stretch/opacity/fade, Off + wallpaper với base solid/opacity blend, pill clip/alpha và resize mapping theo `contracts/capture-appearance.md`, giữ toàn bộ 36 legacy tests GREEN.
- [ ] T016 [US3] Chạy cross-surface golden/browser smoke, gồm replace/remove giữa session + late OBS reload và current/previous deferred cleanup, cùng `Tools/Perf` appearance benchmark cho Off + no wallpaper baseline, Off + wallpaper, Transparent và Frosted + wallpaper; giữ mọi batch, đo blur 8→4→2 theo `quickstart.md`, ghi `Docs/performance.md`, dừng trước merge nếu 2 px vẫn fail và chỉ chốt mức vượt toàn bộ Core/native/WebView/OBS/CPU/memory gates.

**Checkpoint**: Preview/in-game/OBS cùng effective revision/style; replace/remove giữa session không phá active copy hoặc late OBS reads, current/previous retention có deferred cleanup; vùng ngoài pill alpha 0, geometry không đổi và mức blur công bố có evidence.

---

## Phase 6: User Story 4 - Nhận giới thiệu tính năng mới một lần (Priority: P4)

**Goal**: Versioned What’s New tự mở đúng lúc, CTA đúng mục và xem lại thủ công mà không cần release mới.

**Independent Test**: Fake current versions + shell states cho version/gate/dismiss/CTA/manual/persistence failure.

- [ ] T017 [US4] Viết failing version/gate/catalog tests trong `ReTran.Tests/Appearance/WhatsNewModalStateTests.cs`, gồm empty/missing i18n content bị loại; implement `WhatsNewCatalog`, `WhatsNewContent`, `WhatsNewState` và `WhatsNewModalState.ShouldAutoShow` trong `ReTran.UI/Services`, local original illustration trong `ReTran.UI/wwwroot/whats-new/settings-appearance.svg` và i18n keys theo `data-model.md` cho `WhatsNewContent.Version`, `.TitleKey`, `.HeroAssetPath`, `.Features` (1–3 rows, đủ vi/en) và `WhatsNewState.CurrentVersion`, `.LastSeenVersion`, `.SetupReady`, `.UpdateBusy`, `.LlmStartupVisible`, `.CaptureRunning`, `.OtherModalOpen`, `.Manual`.
- [ ] T018 [P] [US4] Viết failing current/last-seen/mark-seen/DI tests trong `ReTran.Tests/Update/UpdateUiContractTests.cs`; thêm optional `LastSeenWhatsNewVersion` vào `ReTran.UI/Contracts/IAppSettingsStore.cs` theo `data-model.md`, implement `ReTran.UI/Contracts/IWhatsNewUi.cs`, `ReTran.App/Services/Update/AppWhatsNewUi.cs` và same-singleton registrations trong `ReTran.App/MauiProgram.cs` theo `contracts/appearance-ui.md`; mark-seen không tăng `AppearanceRevision` và không yêu cầu GitHub release mới.
- [ ] T019 [US4] Viết failing shell integration tests trong `ReTran.Tests/Appearance/WhatsNewModalStateTests.cs` và `ReTran.Tests/Architecture/UiSettingsContractTests.cs`; implement `WhatsNewModal.razor`, MainLayout orchestration và Settings → System manual entry cho fresh/upgrade/downgrade/no-content, mọi modal gates, tray capture close-without-seen, mark-seen failure toast, CTA → Appearance và manual close → System theo `data-model.md` → `WhatsNewState` visibility transitions.
- [ ] T020 [US4] Chạy fake-version runtime smoke cho auto/dismiss/CTA/manual và modal priority với Setup/Update/LLM/capture; xác nhận không fetch release notes/external assets, không đánh seen khi chỉ render và hoàn tất independent US4 review/commit.

**Checkpoint**: What’s New auto đúng một lần/eligible version, không cản workflow và luôn xem lại được; UpdateModal contract giữ nguyên.

---

## Phase 7: Polish & Cross-Cutting Concerns

- [ ] T021 Chạy full verification theo `specs/004-settings-appearance/quickstart.md`: isolated TEMP/TMP full C# suite, toàn bộ Node tests, `npm ci && npm run build`, Release solution build, clean self-contained publish/runtime smoke cho RCL/What’s New/overlay wallpaper assets; ghi OCR environment skips và mọi manual/game + streaming/UpdateModal exclusions.
- [ ] T022 Chạy scoped independent code/security review cho wallpaper path/HTTP/cache và toàn branch, xử lý hết Critical/Important; hoàn tất `Docs/performance.md`, `/speckit.converge` cho `specs/004-settings-appearance` và final acceptance trước khi trình bày integration options, không push mà chưa có user approval.

---

## Dependencies & Execution Order

### Phase Dependencies

- **Phase 1 → Phase 2**: approved design/SpecKit và baseline sạch.
- **Phase 2 → US1**: navigation contract thuần phải GREEN và toàn bộ US1 regressions (kể cả keyboard/focus/reduced-motion/responsive) phải có RED evidence trước T003; Appearance schema chưa được thêm trong US1.
- **US1 → US2 → US3 → US4**: tuần tự theo priority; US2 thêm Appearance schema/assets, US3 dùng chúng cho result surfaces, US4 thêm last-seen field riêng và dùng Settings navigation từ US1.
- **Polish**: chỉ chạy khi story checkpoints và performance gate cần thiết đã hoàn tất.

### Within Each Task

1. Viết failing regression và chạy để xác nhận RED đúng.
2. Implement tối thiểu theo contracts/data model; không thay scope/default để làm test dễ hơn.
3. Chạy focused GREEN + runtime smoke liên quan; giữ existing regressions.
4. Independent reviewer kiểm tra diff/behavior/performance; xử lý Critical/Important.
5. Commit logical increment và controller cập nhật canonical checkbox.

### Parallel Opportunities

- T009 có thể triển khai native menu song song phần còn lại của US2 sau T007 vì files renderer/cache khác UI/JS, nhưng integration smoke T010 phải đợi cả hai.
- T015 có thể viết JS renderer/tests song song T014 từ cùng `contracts/capture-appearance.md`; integration T016 phải đợi endpoint + payload.
- T018 có thể triển khai App version facade song song T017; shell T019 phải đợi cả hai.

## Implementation Strategy

1. Hoàn tất navigation Foundation và US1 để có Settings modal an toàn làm MVP mà chưa đổi Appearance schema.
2. Thêm US2 với Appearance persistence, asset lifecycle và preview không capture.
3. Mở rộng US3 bằng session snapshot, prepared rendering và measured gates.
4. Thêm US4 bằng fake-version tests, rồi full verification/review/convergence.
5. Không sửa `getViewportSize`, không đưa PlayTranslate/host/contracts project mới vào branch và không tạo Superpowers plan cạnh tranh với `tasks.md`.
