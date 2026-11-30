# Feature Specification: Fresh setup khi chạy lại wizard từ Settings

**Feature Branch**: `fresh-setup-rerun`

**Created**: 2026-11-29

**Status**: Implemented — pending final whole-branch review

**Input**: Khi người dùng nhấn **Chạy lại setup** trong Settings, mở lại toàn bộ wizard từ đầu thay vì resume answers cũ. Vẫn cho preselect từ settings/catalog hiện tại, giữ artifacts và hoàn tất deletion repair trước khi reset.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Chạy lại wizard như lần đầu (Priority: P1)

Người dùng đã hoàn tất setup và muốn thay đổi lựa chọn OCR/LLM. Họ mở Settings và nhấn **Chạy lại setup** để trả lời lại mọi màn hỏi, nhưng không phải tải lại artifacts hợp lệ cùng version hoặc cấu hình lại toàn bộ app. Runtime llama.cpp hợp lệ nhưng outdated vẫn có thể update theo lifecycle hiện có.

**Why this priority**: Đây là toàn bộ giá trị của feature: cho phép fresh reconfiguration mà không mất dữ liệu lớn hoặc phá settings hiện tại.

**Independent Test**: Với state hoàn tất chứa answers cũ, nhấn rerun phải mở lại system check và từng màn hỏi đúng thứ tự. Chỉ sau khi người dùng xác nhận từng màn, pipeline mới chạy và có thể dùng lại artifacts hợp lệ cùng version; runtime llama.cpp outdated vẫn đi qua update flow hiện có.

**Acceptance Scenarios**:

1. **Given** `setup.json` hoàn tất với answers và legacy fields, **When** người dùng nhấn rerun, **Then** wizard answers/progress cũ bị reset và mọi màn hỏi xuất hiện lại đúng thứ tự.
2. **Given** settings/catalog có lựa chọn hiện có, **When** mở từng màn hỏi, **Then** preselect được hiển thị để xác nhận hoặc sửa nhưng màn hỏi không bị bỏ qua.
3. **Given** artifacts hợp lệ cùng version đã tồn tại, **When** người dùng trả lời lại và hoàn tất, **Then** artifacts được tái sử dụng và chỉ artifact thiếu/hỏng/`.partial` được tải hoặc sửa; runtime llama.cpp hợp lệ nhưng `current != latest` vẫn có thể update.
4. **Given** rerun vừa reset state, **When** app đóng trước khi trả lời, **Then** lần mở sau chỉ tiếp tục từ answers mới được xác nhận, không phục hồi answers trước reset.
5. **Given** deletion repair chưa xác nhận, **When** người dùng nhấn rerun, **Then** rerun dừng fail-closed, không reset answers và không xóa deletion journal.

### Edge Cases

- Legacy fields từ wizard cũ không được migrate thành answers sau fresh reset.
- `Langs=[]` và `LlmModels=[]` vẫn là answers đã hỏi nhưng không chọn; không được nhầm với `null` là chưa hỏi.
- Artifact `.partial` không được coi là đã cài; runtime llama.cpp hợp lệ nhưng outdated vẫn có thể update ngay cả khi không `.partial`.
- Crash sau khi vừa reset nhưng trước system check không được phục hồi `IsComplete=true` hoặc answers cũ.
- Deletion repair thành công mới được phép tiếp tục fresh reset; repair lỗi phải giữ rollback evidence.
- State và settings ghi lỗi phải hiển thị lỗi, không được che bằng fresh reset.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: Rerun từ Settings MUST mở lại toàn bộ wizard từ system check và tất cả màn hỏi đúng thứ tự thay vì resume answers cũ.
- **FR-002**: Fresh reset MUST xóa wizard answers, progress, `IsComplete` và legacy fields, chỉ giữ `BoundPath` và `Version` của state file.
- **FR-003**: Fresh state MUST được lưu trước system check để crash không phục hồi state hoàn tất hoặc answers trước reset.
- **FR-004**: Wizard MAY preselect từ `settings.json` và catalog hiện tại, nhưng preselect MUST NOT bỏ qua màn hỏi hoặc tự xác nhận answers.
- **FR-005**: Deletion repair MUST hoàn tất trước fresh reset; nếu chưa xác nhận hoặc lỗi, rerun MUST dừng và giữ nguyên answers cùng deletion journal.
- **FR-006**: Fresh reset MUST NOT trực tiếp ghi hoặc reset `settings.json`, API keys, prompts và cấu hình app hiện tại. Deletion repair/rollback MAY reconcile settings trước reset theo lifecycle hiện có; wizard answers mới được ghi settings ở Applying.
- **FR-007**: `model-deletion.json` MUST NOT bị xóa trong fresh wizard; chỉ lifecycle repair hiện có mới được quyết định khi nào nó được xóa.
- **FR-008**: Valid same-version OCR venv/models, GGUF, llama.cpp runtime, `uv.exe` và translation data MUST được giữ/tái sử dụng; chỉ artifact thiếu, hỏng hoặc `.partial` mới được tải/sửa sau khi người dùng trả lời. Valid llama.cpp runtime nhưng `current != latest` MAY update theo existing runtime lifecycle và không bị coi là fresh reset.
- **FR-009**: Errors, download progress và flavor-switch state từ run trước MUST NOT hiển thị lại trong fresh run.
- **FR-010**: Sau khi wizard hoàn tất, `IsComplete` và markers mới MUST được lưu; lần mở app sau phải đi `Done` khi artifacts còn đủ.
- **FR-011**: `AGENTS.md` MUST mô tả chi tiết data ownership, deletion-first order, fresh reset, preselection, crash semantics, artifact preservation và verification commands cho thay đổi setup tương lai.

### Key Entities *(include if feature involves data)*

- **Wizard state (`setup.json`)**: answers, progress, `IsComplete`, `Version` và đường dẫn lưu state; nguồn resume cho wizard thường nhưng bị thay mới trong fresh rerun.
- **App settings (`settings.json`)**: cấu hình app hiện tại và nguồn preselect; không thuộc phạm vi fresh reset, nhưng deletion lifecycle và Applying có thể cập nhật có chủ đích.
- **Model deletion journal (`model-deletion.json`)**: bằng chứng deletion/rollback độc lập với wizard state và phải được giải quyết trước reset.
- **Artifacts**: OCR venv/models, GGUF, llama.cpp runtime và `uv.exe`; valid same-version artifacts được tái sử dụng, missing/partial artifacts được repair và runtime llama.cpp outdated có thể update; không phải answers.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: Trong test rerun với answers cũ, 100% các màn `Checking → det/rec → languages → LLM` được mở trước pipeline; không màn nào bị bỏ qua do preselection.
- **SC-002**: Sau reset và reload, không còn bất kỳ answer hoặc legacy answer nào từ trước reset; `Version = 1` và state vẫn ghi về cùng path.
- **SC-003**: `settings.json`, deletion journal và artifact fixtures không bị fresh reset thay đổi; các thay đổi có chủ đích chỉ đến từ answers mới ở Applying, deletion repair/rollback, repair artifact thiếu/hỏng/`.partial` hoặc llama.cpp runtime update khi `current != latest`.
- **SC-004**: Crash sau reset chỉ khôi phục answers được xác nhận trong fresh run; không khôi phục bất kỳ answer nào trước reset.
- **SC-005**: Unconfirmed deletion giữ nguyên answers và journal; không fresh reset xảy ra.
- **SC-006**: Tất cả force-rerun tests và full C# suite có 0 failures; mọi environment skips được ghi rõ, không tính là pass.
- **SC-007**: `AGENTS.md` có đủ quy trình và invariants để một agent khác thực hiện thay đổi setup mà không nhầm answers với artifacts hoặc xóa deletion journal.

## Assumptions

- Người dùng muốn fresh wizard answers, không phải factory reset hoặc xóa toàn bộ dữ liệu/model đã tải.
- Preselection từ `settings.json`/catalog là giá trị gợi ý được chấp nhận, không được coi là resume.
- `StartAsync(force: true)` tiếp tục là entry point của Settings rerun; không thêm nút Resume riêng.
- Valid same-version artifacts có thể được tái sử dụng sau khi người dùng xác nhận lại lựa chọn; valid llama.cpp runtime nhưng outdated vẫn có thể update theo existing lifecycle.
- Workflow của dự án dùng SpecKit làm nguồn spec/plan/tasks duy nhất và Superpowers cho TDD, review và verification.
