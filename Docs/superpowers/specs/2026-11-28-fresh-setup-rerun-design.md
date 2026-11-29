# Fresh setup khi chạy lại wizard từ Settings

## Intent

Nút **Chạy lại setup** trong Settings hiện gọi `SetupCoordinator.StartAsync(force: true)`, nhưng `force` chỉ xóa step markers và giữ wizard answers. Kết quả là mọi lần rerun đều resume `Dets`, `Recs`, `Langs`, `ActiveLlm`, v.v. Yêu cầu mới: nút này phải mở lại **toàn bộ wizard như lần đầu**, đồng thời vẫn cho preselect từ settings/catalog hiện tại và không xóa artifacts đã tải.

## Goals

- Mở lại đủ các màn: system check → det/rec → legacy languages → LLM → pipeline.
- Reset toàn bộ `SetupState` cũ: answers, progress, `IsComplete` và legacy fields.
- Cho phép preselect từ `settings.json` và catalog đã cài, nhưng không được coi đó là resume từ `SetupState`.
- Lưu state mới ngay khi bắt đầu rerun để crash không phục hồi trạng thái hoàn tất cũ.
- Tái sử dụng artifacts hợp lệ cùng version và tải/sửa artifact thiếu, hỏng hoặc `.partial`; runtime llama.cpp hợp lệ nhưng outdated vẫn có thể update theo lifecycle hiện có.
- Hoàn tất model-deletion repair trước khi reset wizard state.

## Non-goals / anti-goals

- Không factory-reset venv, OCR models, llama.cpp runtime hoặc GGUF models; existing update/repair lifecycle vẫn được giữ.
- Không reset `settings.json`, API keys, prompts hoặc cấu hình app hiện tại.
- Không xóa translation cache/database.
- Không xóa `model-deletion.json` hoặc bỏ qua deletion repair đang dở.
- Không thêm nút Resume riêng và không thay đổi fresh thành factory reset.
- Không thay đổi update/signing/release behavior ngoài phạm vi wizard.

## Approaches đã xem xét

1. **Reset wizard state, giữ artifacts — được chọn.** Tạo state mới, mở lại mọi màn hỏi và cho preselect từ settings/catalog. Ít rủi ro mất dữ liệu và không bắt người dùng tải lại file lớn cùng version; runtime llama.cpp outdated vẫn update theo flow hiện có.
2. Reset cả wizard và artifacts. Bị loại vì xóa dữ liệu lớn và buộc tải lại không cần thiết.
3. Hai nút Resume và Fresh riêng. Bị loại trong yêu cầu này vì nút hiện tại đã được xác định là Fresh setup.

## Quyết định thiết kế

### 1. Phạm vi reset

Khi `StartAsync(force: true)` được gọi:

1. Giữ bước `ResolveDeletionBeforeSetupAsync()` ở đầu run. Nếu deletion repair chưa hoàn tất hoặc fail closed, không reset wizard state và không tiếp tục rerun.
2. Reset run-scoped UX state để không hiển thị lỗi/notice/flavor-switch/download cũ.
3. Thay toàn bộ `SetupState` bằng state mới với `Steps = null`, `IsComplete = false`, `Version = 1`, answers và legacy fields đều `null`, nhưng giữ `BoundPath` hiện tại.
4. Save state mới ngay trước system check. Không sửa lẻ từng answer vì legacy fields có thể tái tạo answers khi load/migrate.

Fresh reset không trực tiếp ghi `settings.json`. Deletion repair/rollback ở bước 1 có thể reconcile settings trước reset theo lifecycle hiện có; wizard answers mới được ghi settings ở Applying.

`SetupState` mới phải có dạng:

- Progress: chưa hoàn tất, chưa có step nào.
- Answers: chưa có det/rec/language/LLM answer nào.
- `Flavor`: chưa quyết định; system check tính lại.
- `Version = 1`, `BoundPath`: giữ đúng file hiện tại.

### 2. Preselect không phải resume

Các màn hỏi vẫn được phép đọc `settings.json` và catalog để tick sẵn lựa chọn hiện có. Đây là giá trị gợi ý để người dùng xác nhận hoặc sửa, không phải việc khôi phục `SetupState` cũ.

Không cần xóa lựa chọn khỏi `settings.json`. Chỉ khi người dùng xác nhận màn hỏi mới lưu answers mới vào `SetupState`.

### 3. Luồng wizard

- Sau reset, publish `Checking` và chạy system check lại.
- Do answers bắt đầu bằng `null`, wizard tự đi qua từng màn hỏi đúng thứ tự; preselect không được phép bỏ qua màn hỏi.
- Khi người dùng xác nhận từng màn, answers mới được lưu như lần setup đầu.
- Pipeline giữ semantics hiện có: tái sử dụng artifacts hợp lệ cùng version; tải/sửa artifact thiếu/hỏng/`.partial`; runtime llama.cpp hợp lệ nhưng `current != latest` vẫn có thể update; `Syncing` vẫn chạy frozen sync thật.
- Khi hoàn tất, lưu `IsComplete = true` và markers mới. Lần mở app sau đi thẳng `Done` nếu artifacts còn đủ.

### 4. Dữ liệu được giữ

- `settings.json` không bị fresh reset ghi trực tiếp; deletion lifecycle và Applying vẫn có thể cập nhật có chủ đích.
- `model-deletion.json` cho tới khi deletion repair hoàn tất.
- OCR venv và model cache.
- GGUF models và llama.cpp runtime hợp lệ cùng version; runtime outdated vẫn có thể update theo lifecycle hiện có.
- `uv.exe`, OCR source và mọi artifact khác không thuộc reset.
- Translation cache/database.

### 5. Crash và failure

- Save state mới trước system check để crash không phục hồi `IsComplete` hoặc answers cũ.
- Nếu crash giữa wizard, lần mở sau chỉ tiếp tục từ answers **mới** đã xác nhận; không được khôi phục answers trước fresh run.
- Lỗi/deletion repair không được che giấu bằng fresh reset.

## Phạm vi code và test dự kiến

- `ReTran.App/Services/Setup/SetupCoordinator.cs`: thay semantics của `force` từ “clear markers, preserve answers” thành “fresh wizard state”, giữ deletion-first ordering.
- `ReTran.App/Components/Shared/SettingsPanel.razor`: cập nhật comment nếu cần để mô tả đúng nút Fresh setup.
- Tests trong `ReTran.Tests/Setup/SetupCoordinatorTests.cs` và `SetupStateTests.cs` nếu cần:
  - Rerun xóa toàn bộ answers/legacy fields và mở lại mọi màn hỏi.
  - Preselect từ settings/catalog vẫn hoạt động mà không bỏ qua màn hỏi.
  - `settings.json`, artifacts và deletion journal không bị xóa.
  - Deletion repair chạy trước reset; repair fail thì không reset.
  - Crash sau reset không phục hồi answers cũ.
  - Hoàn tất wizard tạo `IsComplete = true` và lần mở sau đi `Done`.

Không thêm dependency mới. Public C# API docs phải cập nhật song ngữ theo semantics mới. TDD bắt buộc: cập nhật/viết regression tests trước production change, giữ RED/GREEN evidence và chạy full suite trước khi commit.
