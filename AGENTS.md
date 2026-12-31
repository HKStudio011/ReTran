# ReTran — Agent Instructions

## Project Overview

**ReTran** is a Windows desktop application that captures the screen, individual app windows, or game frames, runs OCR to locate text on the frame, translates it, and shows the result to the user. Annotated frames can be exported to OBS (e.g. as an image source updated over obs-websocket).

## Ngôn ngữ làm việc (Working Language)

- **Tiếng Việt là ngôn ngữ chính** cho mọi giao tiếp với user: báo cáo kết quả, giải thích, hỏi đáp trong session.
- Kế hoạch (plans trong `Docs/superpowers/plans/`) và tài liệu thiết kế/quyết định (`Docs/`) được viết bằng tiếng Việt.
- Code, tên file, API, log và doc comments giữ nguyên quy ước hiện có (tiếng Anh / song ngữ theo mục Doc Comments) — không dịch code sang tiếng Việt.

## Working Rules (mandatory)

- **NEVER edit code without explicit user permission.** Default mode is: analyze, explain, propose — the user decides and executes (or approves execution).
- Report findings concisely and directly. No over-engineered analysis.
- When asked "does X work / load?", verify empirically (run a small real experiment) and report measured numbers — not code-reading answers.
- When asked about a tool/dependency in this project, check project code only; do not install packages or probe system-wide unless asked.

## Repository Layout

```
ReTran Project/
├── ReTran Project.slnx        # solution: ReTran.App + ReTran.Core + ReTran.OCR pyproj (no build) + ReTran.Tests
├── ReTran.App/                # .NET 10 MAUI Blazor Hybrid — controller surface / UI shell
│   ├── Components/            # Razor components (page: control /)
│   ├── Services/              # JsInteropService, TranslationCache, OverlayWindow/, FloatingMenu/
│   ├── Core/                  # CoreProcessClient, PipelineController, PreviewState, OverlayState
│   └── wwwroot/               # static assets (overlay-feed page for OBS Browser Source)
├── ReTran.UI/                 # Razor component library: SettingsPanel, Home, shared UI
│   ├── vite-project/          # Vite + TypeScript + Tailwind v4 frontend → builds to ../wwwroot/build
│   └── wwwroot/build/         # vite build output (served by the App WebView)
├── ReTran.Core/               # headless C# engine (NO UI): ReTran.Core.csproj, net10.0-windows console
│   ├── Cli/ Config/ JsonRpc/ OcrClient/ Serve/ Capture/ Ocr/  # (flattened, no src/ split)
│   └── Program.cs
├── ReTran.OCR/                # Python OCR sidecar project `retran-core` — uv-managed .venv (CPython 3.13)
│   └── hook/                  # Rust cdylib for exclusive-fullscreen game capture — real code (see Current state)
├── ReTran.Tests/              # xUnit v3 test project (core + app unit tests)
├── Docs/                      # design notes, decisions; superpowers/specs + superpowers/plans
└── Tools/Perf/                # script đo perf (probe, diag, benchmark annotate, CSV số đo)
```

Current state: M0 IPC backbone done (App launches Core, Core spawns sidecar, all pingable). M1 Capture done in sandbox, merged. App UI done: control page `/` with a large live preview. M2–M5 done: OCR spotting + translation cache, GDI/HDR capture fallback, GPU OCR (paddle cu129), and the M5 virtual camera — **removed 2026-10-25** (see `Docs/notes/2026-10-25-remove-virtual-camera.md`); the app now serves the overlay to OBS as a Browser Source from the overlay card on the control page. Rust D3D11 hook: real code on both sides (`ReTran.OCR/hook/` Rust cdylib + `ReTran.Core/Capture/Hook/` C# integration), built DLL staged at `ReTran.Core/native/retran_hook.dll`, windowed-fixture-measured in T029 (`Docs/performance.md`); exclusive-fullscreen acceptance still OPEN. In-process ONNX OCR engine (`ReTran.Core/Ocr/Onnx/`) implemented and wired behind the `ocrEngine: "onnx"` config flag — the Python sidecar remains the default. Enable by hand-editing `%LOCALAPPDATA%\ReTran\core\config.json` → `{"ocrEngine": "onnx"}` (no UI toggle yet; known gaps: the wizard does not probe onnx model artifacts and det/rec preselection still scans paddle `official_models` — details in `Docs/performance.md` §ONNX-OCR). The VC++ 2015–2022 runtime ships app-local beside `onnxruntime.dll` (`ReTran.Core/native/vcrt/` → OutDir root; onnxruntime.dll is a /MD build, so a clean Windows without the redistributable fails `NativeMethods` type-init — found by Windows Sandbox verification 2026-12-29, fixed and re-verified end-to-end there).

## Tech Stack & Role of Each Language

| Language                          | Role                                                                                                                                                                                                                                                           | Status                                               |
| --------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------- |
| **C#** (.NET 10)            | App shell (MAUI Blazor Hybrid controller surface) + headless core process (`ReTran.Core`, net10.0-windows console): Windows capture interop, JSON-RPC peer, OCR sidecar client, translation orchestration, annotated-frame rendering (GDI+ JPEG); EF Core + SQLite persistence in the App (planned) | done (M0 backbone, M1 capture, App UI) |
| **C++** (MSVC x64)          | None — the native DirectShow virtual-camera filter `ReTran.Camera.dll` was removed (2026-10-25) | removed |
| **TypeScript / JavaScript** | UI logic in the WebView (overlay drawing, result display); built by Vite from `ReTran.UI/vite-project`                                                                                                                                                       | scaffolded                                           |
| **HTML / CSS**              | WebView markup and styling (Tailwind v4)                                                                                                                                                                                                                       | scaffolded                                           |
| **Python**                  | OCR sidecar (`retran-core`): long-lived PaddleOCR process spawned by the C# core, JSON-RPC over stdio (OCR frames over shared memory `Local\ReTran.Ocr.V1`); local translation models later                                                                                                                        | working (paddleocr 3.7 / PP-OCRv6, paddlepaddle-gpu cu129, warmup on serve) — in-process C# ONNX engine (`ReTran.Core/Ocr/Onnx`) also exists behind the `ocrEngine: "onnx"` flag, not the default yet |
| **Rust**                    | Native hook DLL for exclusive fullscreen game capture (OBS-style D3D11 Present hook, injected into the game process)                                                                                                                                           | real code — cdylib + C# integration (`ReTran.Core/Capture/Hook/`), staged DLL; windowed fixture measured (T029); exclusive-fullscreen acceptance OPEN; `cargo` 1.100.1 installed |

## Product Pipeline

```
capture (screen / window / game) → OCR text spotting (boxes + text)
  → translation → display in app UI (annotated frame + translated text)
  → serve the overlay to OBS as a Browser Source (URL from the app's overlay card)
```

### Capture (3 modes, all required)

1. **Full screen** — DXGI Desktop Duplication.
2. **Window** — `PrintWindow`/BitBlt per HWND (covers borderless/windowed games too).
3. **Exclusive fullscreen game** — OBS-style GPU hook: a small native DLL injected into the game process hooks D3D11 `Present`, copies the back buffer to shared memory; the app reads it. The DLL exists as a Rust cdylib (`retran-hook`, `ReTran.OCR/hook/`) with C# integration in `ReTran.Core/Capture/Hook/`; injection via `CreateRemoteThread` + `LoadLibrary`. Exclusive-fullscreen acceptance is still open (windowed fixture measured, T029). The user must explicitly approve injection per target process (UI consent + allowlist in settings).

### OCR

Initial approach: **PaddleOCR** (https://github.com/PaddlePaddle/PaddleOCR) — specifically the **PP-OCR scene text spotting** pipeline (detection + recognition), e.g. PP-OCRv6 models. Notes:

- PaddleOCR-VL / PP-StructureV3 are for *document parsing* (PDFs, pages) — not the right tool for on-screen game/UI text spotting.
- Integration options (pick one when implementing, keep it swappable):
  1. Python sidecar process (long-lived, spawned by the C# core, JSON-RPC over stdio) — chosen; keeps the model resident in VRAM.
  2. ONNX Runtime inference in-process (C# or Rust) using exported PP-OCR models — lower latency for live frames.
- OCR engine must be behind an interface so the implementation can change later ("sau này có thể điều chỉnh").

### Translation

`ITranslator` interface with multiple swappable providers (user selects in UI; can mix per use):

- Google Translate official API (key)
- DeepL API (key)
- Local model (e.g. NLLB/m2m100 via ONNX Runtime — runs inside the Python sidecar alongside OCR)
- LLM via any OpenAI-compatible endpoint (Ollama, llama.cpp server, cloud)

Diff-based: only newly appearing text lines are sent to the translator. Results persist in SQLite (EF Core) **owned by the App** (Core performs cache lookups over IPC), keyed per content context — the game/app process name for window/hook capture, `screen:<monitor>` for full-screen capture — plus (text, src, dst). Translation must never block the capture/OCR pipeline.

## Data & Persistence

- **SQLite + EF Core** (`ReTranDbContext` in `ReTran.App/`) is the application database, **owned by the App**: translation cache (per content context), process allowlist, anything needing queries or history. DB file: `%LOCALAPPDATA%\ReTran\retran.db`. Use EF migrations from day one — no raw schema scripts. Core never opens this file; it asks the App over IPC for cache lookups/writes.
- **JSON** for app settings (`settings.json` beside the DB): provider keys/endpoint, capture defaults, OBS config, core/python executable paths — small startup-read data stays out of the DB.
- **Core's own state** (last-seen text set, session scratch) is JSON under `%LOCALAPPDATA%\ReTran\core\` — no database in Core.

## Fresh setup workflow (Settings rerun)

**Chạy lại setup** trong Settings là **fresh wizard**, không phải factory reset và không phải resume answers từ `SetupState` cũ. Mục tiêu là mở lại mọi màn hỏi trong khi giữ preselection và tái sử dụng artifacts hợp lệ cùng version.

### Data ownership — không được nhầm lẫn

- **`setup.json`** (`%LOCALAPPDATA%\ReTran\setup.json`): wizard progress, answers, `IsComplete`, `Version` và `BoundPath`. Answers gồm `Flavor`, `Dets`/`ActiveDet`, `Recs`/`ActiveRec`, `Langs`/`ActiveLang`, `LlmModels`/`ActiveLlm`. Legacy migration fields (`Language`, `Tiers`, `ActiveTier`, `ExtraLangs`) cũng phải bị reset để không tái tạo answers cũ.
- **`settings.json`**: app configuration hiện tại và nguồn preselect. Fresh reset không trực tiếp ghi file này. Deletion repair/rollback chạy trước reset có thể reconcile settings theo lifecycle hiện có; sau đó wizard answers mới được ghi qua Applying.
- **`model-deletion.json`**: deletion/rollback journal độc lập. Không xóa trong fresh setup. Chỉ deletion lifecycle hiện có được quyết định khi nào xóa nó sau khi settings đã được ghi và consistency check hoàn tất.
- **Artifacts**: OCR venv (`ReTran.OCR/.venv`), selected OCR models (`ReTran.OCR/models/official_models/<name>`), GGUF (`llm/models/<name>.gguf`), llama.cpp runtime (`llm/runtime/<flavor>/<tag>/llama-server.exe`) và `runtimes/win-x64/uv.exe`. `.partial` không được coi là installed.

`Langs = []` hoặc `LlmModels = []` nghĩa là đã hỏi nhưng không chọn; `null` nghĩa là chưa hỏi.

### Thứ tự bắt buộc

1. **Resolve deletion repair** bằng `ResolveDeletionBeforeSetupAsync()`. Nếu chưa xác nhận/không đọc được journal thì fail closed: không reset answers và không xóa rollback evidence. Repair/rollback thành công có thể reconcile `settings.json` trước fresh reset; đây là deletion lifecycle, không phải fresh reset ghi settings.
2. Reset run-scoped UX: stale errors, downloads/EMA, checklist và flavor-switch state.
3. Thay `SetupState` bằng `CreateFreshForRerun()` rồi **save ngay trước system check**. Factory chỉ giữ `BoundPath` và `Version = 1`; `Steps = null`, `IsComplete = false`, mọi answers/legacy/flavor fields = `null`.
4. Publish `Checking` và chạy system check lại để tính flavor mới.
5. Mở màn det/rec. Settings/catalog được phép preselect nhưng không được bỏ qua màn hỏi.
6. Mở màn legacy languages, rồi LLM, vẫn cho preselect. User phải xác nhận từng màn để tạo answers mới.
7. Chạy pipeline và validate artifacts: tái sử dụng artifacts hợp lệ cùng version, tải/sửa artifacts thiếu, hỏng hoặc `.partial`. Runtime llama.cpp hợp lệ nhưng outdated (`current != latest`) vẫn có thể update theo existing runtime lifecycle; đây không phải fresh reset. `Syncing` vẫn chạy frozen sync thật.
8. Applying ghi settings từ answers mới, sau đó lưu markers và `IsComplete = true`. Lần mở app sau chỉ đi `Done` khi artifacts còn đủ.

### Crash và failure invariants

- Save fresh state trước system check để crash không phục hồi `IsComplete` hoặc answers trước reset.
- Sau crash, chỉ resume answers **mới** đã xác nhận trong fresh run; không khôi phục answers trước reset.
- Không được che lỗi deletion repair/state persistence bằng fresh reset.
- Không reset `settings.json`, `model-deletion.json`, OCR models, GGUF, runtime, uv hoặc translation data khi làm fresh wizard.

### Verification cho thay đổi setup

Mọi thay đổi vùng này phải có regression cho: full legacy reset, mọi màn hỏi được mở, preselection không skip, deletion pending/unreadable, crash sau reset, reuse artifacts cùng version, repair artifacts thiếu/`.partial` và update runtime llama.cpp outdated. Chạy focused tests trong khi phát triển:

```powershell
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" -class "SetupStateTests" -class "SetupCoordinatorTests" -noAutoReporters -noLogo -noColor
```

Trước khi kết luận hoàn tất, chạy full suite với isolated TEMP/TMP và Release solution build:

```powershell
$testTemp = Join-Path $env:LOCALAPPDATA "Temp\opencode\retran-setup-tests"
New-Item -ItemType Directory -Force $testTemp | Out-Null
$env:TEMP = $testTemp
$env:TMP = $testTemp
dotnet build "ReTran.Tests/ReTran.Tests.csproj" --nologo -p:WindowsAppSdkBootstrapInitialize=false
dotnet "ReTran.Tests/bin/Debug/net10.0-windows10.0.19041.0/ReTran.Tests.dll" -noAutoReporters -noLogo -noColor -longRunning 30
dotnet build "ReTran Project.slnx" -c Release
```

Ghi rõ OCR environment skips; không tính skipped tests là pass, không cài package hoặc tạo OCR `.venv` chỉ để che skips.

## Performance Budget (hard requirement)

The app runs **while the user is gaming and streaming** — every component must stay within budget:

| Component                        | Budget                                                                   |
| -------------------------------- | ------------------------------------------------------------------------ |
| Capture (screen/window)          | < 2% CPU                                                                 |
| OCR (GPU, PP-OCRv6 small default) | throttled to ~3 fps, VRAM < 1 GB, drop frames if busy                    |
| Translation                      | diff-based (only new text), cached, fully async — never blocks pipeline |
| UI/overlay updates               | throttled to 10–15 fps                                                  |
| Đường annotate (GDI+)            | ≤ 40 ms/khung @ ~60 box (benchmark code thật, Debug) và ≤ 0,5 core @10 fps scripted |
| JSON-RPC stdio                   | khung annotated đi qua shared memory (`Local\ReTran.Preview.V1`) và khung OCR qua `Local\ReTran.Ocr.V1` ⇒ stdio ≈ 0 cho khung; mọi JSON-RPC khác ≤ 1,5 MB/s |
| Total extra footprint            | < 8% CPU, < 500 MB RAM while gaming + streaming                          |

Note (2026-10-21): RAM < 500 MB **chưa đạt** vì sidecar Paddle ~2 GB — open item (chờ quyết định), không phải regression.

Every milestone must measure against this budget with a real game running and record numbers in `Docs/performance.md`. No feature ships if it breaks the budget without an approved tradeoff.

## Build & Run Commands

Verified on this machine (Windows, .NET SDK 10.0.400, Node v24, uv 0.11.x; system Python is 3.11 but the sidecar runs on uv-provisioned CPython 3.13):

```bash
# C# — build the whole solution (verified clean 2026-09-09)
dotnet build "ReTran Project.slnx"

# C# — run tests (xUnit v3 / MTP runner per global.json; filter: dotnet test --project "ReTran.Tests/ReTran.Tests.csproj" -- --filter-class "TranslationCacheTests")
dotnet test --project "ReTran.Tests/ReTran.Tests.csproj"

# Frontend — from ReTran.UI/vite-project (output → ../wwwroot/build)
npm run dev      # watch mode
npm run build    # tsc && vite build

# Python sidecar — from ReTran.OCR/ (uv creates .venv with CPython 3.13; never use system/hermes Python)
uv sync
uv run pytest tests -v
```

- Python work runs through `uv run` from `ReTran.OCR/` — do not pollute the system Python or use other venvs.

## Code Conventions

- C# projects: `Nullable` enabled, implicit usings enabled. Follow standard .NET naming.
- TypeScript: strict project via `tsconfig.json`; Tailwind v4 (CSS-first config, no tailwind.config.js needed for most cases).
- Keep the OCR/translation/capture layers behind small interfaces; no layer may depend on a concrete engine.
- Log through the DI-provided logger in C# (`Microsoft.Extensions.Logging`), not `Console.WriteLine`.

## Doc Comments

These instructions apply when creating, reviewing, or modifying source code in this repository.

**Project-specific convention (applies on top of the per-language rules below):** C# public API documentation is bilingual — first sentence in English (IDE tooltip), immediately followed by the Vietnamese equivalent:

```csharp
/// <summary>
/// Captures the next frame from the active source.
/// Chụp khung hình tiếp theo từ nguồn đang hoạt động.
/// </summary>
```

### General Rules

- Document all new or materially modified public APIs.
- Document protected APIs intended for inheritance or extension.
- Document private APIs only when their behavior, constraints, side effects, or design decisions are not obvious.
- Describe purpose, parameters, return values, errors, side effects, constraints, and usage when relevant.
- Keep the first sentence concise and suitable for IDE tooltips.
- Use complete sentences.
- Do not merely translate the implementation into prose.
- Do not repeat information already clear from the declaration or type signature.
- Never invent behavior that cannot be verified from code, tests, or requirements.
- Preserve the repository's existing documentation style when it is consistent.
- Update documentation whenever behavior, parameters, return values, errors, side effects, or constraints change.
- Remove or correct outdated documentation.
- Do not add documentation to unrelated code.

### C#

Use XML documentation comments beginning with `///`.

Document public and protected:

- Classes, records, structs, interfaces, enums, and delegates
- Constructors
- Methods and extension methods
- Properties and indexers
- Events
- Constants and public fields

Use these XML tags when applicable:

- `<summary>`
- `<param>`
- `<typeparam>`
- `<returns>`
- `<value>`
- `<exception>`
- `<remarks>`
- `<example>`
- `<inheritdoc/>`
- `<see cref="..."/>`

Example:

```csharp
/// <summary>
/// Retrieves a user by identifier.
/// </summary>
/// <param name="userId">The unique identifier of the user.</param>
/// <param name="cancellationToken">
/// A token that can be used to cancel the operation.
/// </param>
/// <returns>
/// The matching user, or <see langword="null"/> when no user exists.
/// </returns>
/// <exception cref="ArgumentException">
/// Thrown when <paramref name="userId"/> is empty.
/// </exception>
public Task<User?> GetUserAsync(
    Guid userId,
    CancellationToken cancellationToken = default);
```

Additional rules:

- Use `<inheritdoc/>` when inherited behavior is unchanged.
- Document exceptions callers are expected to handle.
- Do not use ordinary `//` comments as public API documentation.

### Python

Use PEP 257-compatible docstrings with triple double quotes.

Use Google-style docstrings unless the repository already consistently uses NumPy or Sphinx style.

Document:

- Public modules and packages
- Public classes
- Public functions and methods
- Public properties
- Complex internal functions whose behavior is not obvious

Use these sections when applicable:

- `Args:`
- `Returns:`
- `Yields:`
- `Raises:`
- `Examples:`
- `Note:`
- `Warning:`

Example:

```python
def load_user(user_id: str, *, use_cache: bool = True) -> User | None:
    """Load a user by identifier.

    Args:
        user_id: Unique identifier of the user. Must not be empty.
        use_cache: Whether cached data may be returned.

    Returns:
        The matching user, or `None` when no user exists.

    Raises:
        ValueError: If `user_id` is empty.
        RepositoryError: If the repository cannot be accessed.
    """
```

For a simple function, use a one-line docstring:

```python
def is_active(self) -> bool:
    """Return whether the account is active."""
```

Additional rules:

- Do not repeat types already expressed clearly by type annotations.
- Explain value ranges, formats, units, and constraints when relevant.
- Do not use `#` comments as replacements for public API docstrings.

### TypeScript

Use JSDoc comments beginning with `/**`.

Document:

- Exported functions
- Exported classes and public members
- Interfaces, types, enums, and constants
- Callbacks and event payloads
- Non-obvious internal APIs

Use these tags when applicable:

- `@param`
- `@returns`
- `@throws`
- `@example`
- `@deprecated`
- `@see`
- `@remarks`
- `@typeParam`

Example:

```ts
/**
 * Loads a user by identifier.
 *
 * @param userId - Unique identifier of the user.
 * @param useCache - Whether cached data may be returned.
 * @returns The matching user, or `undefined` when no user exists.
 * @throws If `userId` is empty.
 */
export async function loadUser(
  userId: string,
  useCache = true,
): Promise<User | undefined> {
  // ...
}
```

Additional rules:

- Do not duplicate TypeScript types inside JSDoc.
- Keep types in the TypeScript declaration.
- Use JSDoc to explain meaning, constraints, behavior, errors, and usage.

Avoid redundant documentation such as:

```ts
/**
 * @param {string} userId
 * @returns {Promise<User>}
 */
```

### JavaScript

Use JSDoc comments beginning with `/**`.

Because JavaScript declarations do not contain static types, include JSDoc type annotations when they improve type checking or IDE support.

Example:

```js
/**
 * Loads a user by identifier.
 *
 * @param {string} userId - Unique identifier of the user.
 * @param {boolean} [useCache=true] - Whether cached data may be returned.
 * @returns {Promise<User | undefined>} The matching user, if one exists.
 * @throws {TypeError} If `userId` is not a string.
 * @throws {Error} If `userId` is empty.
 */
export async function loadUser(userId, useCache = true) {
  // ...
}
```

Additional rules:

- Use `@typedef`, `@callback`, and `@template` when useful.
- Document optional parameters and default values.
- Keep declared JSDoc types synchronized with runtime behavior.

### C++

Use Doxygen-compatible documentation comments.

Prefer:

- `///` for short documentation
- `/** ... */` for longer documentation blocks

Document public:

- Classes and structs
- Constructors and destructors
- Functions and methods
- Templates
- Enums and enumerators
- Type aliases
- Public fields and constants
- Namespaces when their purpose is not obvious

Use these commands when applicable:

- `@brief`
- `@param`
- `@tparam`
- `@return`
- `@throws`
- `@note`
- `@warning`
- `@pre`
- `@post`
- `@see`

Example:

```cpp
/**
 * @brief Retrieves a user by identifier.
 *
 * @param user_id Unique identifier of the user. Must not be empty.
 * @param use_cache Whether cached data may be returned.
 * @return The matching user, or std::nullopt when no user exists.
 *
 * @throws std::invalid_argument If user_id is empty.
 * @throws RepositoryError If the repository cannot be accessed.
 */
[[nodiscard]]
std::optional<User> load_user(
    std::string_view user_id,
    bool use_cache = true);
```

Template example:

```cpp
/**
 * @brief Finds an element matching the supplied predicate.
 *
 * @tparam Range Input range type.
 * @tparam Predicate Callable predicate type.
 * @param range Range to search.
 * @param predicate Predicate used to match an element.
 * @return An iterator to the matching element, or the end iterator.
 */
template <typename Range, typename Predicate>
auto find_matching(Range&& range, Predicate&& predicate);
```

Additional rules:

- Document ownership and lifetime requirements when relevant.
- Document thread-safety guarantees and invalidation behavior when relevant.
- Do not explain basic control flow line by line.

### Rust

Use rustdoc comments with Markdown formatting.

- Use `///` for the item following the comment.
- Use `//!` for crate-level or module-level documentation.
- Document all public items.
- Add runnable examples for important public APIs.
- Explicitly document errors, panics, and unsafe requirements.

Use these sections when applicable:

- `# Examples`
- `# Errors`
- `# Panics`
- `# Safety`
- `# Returns`
- `# Notes`

Example:

```rust
/// Loads a user by identifier.
///
/// Returns `Ok(None)` when no matching user exists.
///
/// # Errors
///
/// Returns [`RepositoryError`] when the repository cannot be accessed.
///
/// # Examples
///
/// ```
/// # async fn example(
/// #     repository: &UserRepository,
/// # ) -> Result<(), RepositoryError> {
/// let user = repository.load_user("user-123").await?;
/// assert!(user.is_some());
/// # Ok(())
/// # }
/// ```
pub async fn load_user(
    &self,
    user_id: &str,
) -> Result<Option<User>, RepositoryError> {
    // ...
}
```

Use `//!` for modules or crates:

```rust
//! User repository abstractions.
//!
//! This module contains types used to store and retrieve users.
```

Unsafe public APIs must include a `# Safety` section:

```rust
/// Creates a user reference from a raw pointer.
///
/// # Safety
///
/// `ptr` must be non-null, properly aligned, and point to a valid `User`
/// that remains alive for the returned lifetime.
pub unsafe fn user_from_ptr<'a>(ptr: *const User) -> &'a User {
    // ...
}
```

### Existing Code

When modifying an existing API:

1. Preserve correct existing documentation.
2. Update documentation when behavior changes.
3. Remove inaccurate or obsolete descriptions.
4. Follow the documentation style used by surrounding code.
5. Do not rewrite documentation only for cosmetic wording changes.
6. Do not add documentation to unrelated code.

### Quality Checks

Before completing a task, verify that:

- Every documented parameter exists.
- Generic parameters are documented when necessary.
- Return-value documentation matches the implementation.
- Documented exceptions and errors are actually possible.
- Examples are syntactically valid.
- Symbol references resolve where tooling supports validation.
- Documentation does not expose secrets or sensitive implementation details.
- Documentation describes current behavior, not planned future behavior.
- Comments provide value beyond what is immediately obvious from the code.

## Agent Tooling & Skill Usage

Các công cụ/skill dưới đây đã được cài sẵn trong OpenCode. Chọn đúng vai trò của từng công cụ và không tạo các plan/task list cạnh tranh nhau cho cùng một deliverable.

- **Superpowers (OpenCode plugin):** dùng cho brainstorming, làm rõ thiết kế, TDD, triển khai, delegation, review và verification. Dùng process skill trước khi hành động: `systematic-debugging` cho bug, `test-driven-development` khi triển khai/sửa behavior, `subagent-driven-development` cho thay đổi lớn gồm nhiều task, và `verification-before-completion` trước khi tuyên bố hoàn tất. Đọc và làm theo skill hiện hành thay vì dựa vào trí nhớ.
- **SpecKit (OpenCode commands):** quản lý spec, technical plan, tasks và acceptance criteria; đây là nguồn sự thật duy nhất của dự án cho những artifact đó. Dùng các command theo nhu cầu: `constitution → specify → clarify → plan → tasks → analyze → implement → converge`.
- **CodeGraph (đã cài sẵn):** khảo sát structure, symbol, source theo ngữ cảnh, call path và blast radius. Khi repo có `.codegraph/`, dùng `codegraph_explore` trước grep/read. Nếu không có index, dùng công cụ tìm kiếm thông thường và không tự `codegraph init` khi user chưa yêu cầu. Có thể dùng shell `codegraph explore "<symbol hoặc câu hỏi>"` khi không gọi được MCP tool.
- **OCR delegate (đã cài sẵn):** tạo review spec và phân phạm vi review cho host agent; không thay thế judgment của host và không gắn nhãn review thủ công tự do là OCR delegate.
- **`security-audit` (đã cài sẵn skill):** dùng cho security review, vulnerability research, audit hoặc penetration test rõ ràng; không dùng thay cho debugging thông thường. Chỉ chạy full workflow khi user yêu cầu audit/pen-test/full review hoặc report artifact; không tự mở rộng phạm vi hoặc cài công cụ.
- **`frontend-design` (đã cài sẵn skill):** dùng khi tạo UI mới hoặc thay đổi đáng kể visual direction — typography, spacing, color, component identity và tính nhất quán. Dùng sau process skill phù hợp; không biến UI thành template mới nếu task chỉ sửa behavior hoặc giữ style hiện có.
- **Visual Companion (Superpowers `brainstorming`):** dùng khi mockup, diagram, side-by-side designs hoặc prototype giúp user quyết định nhanh hơn text. Requirements, scope và tradeoffs vẫn chốt bằng text; không bắt buộc cho mọi UI task và không đề xuất lại sau khi user từ chối.
- **Matt Pocock Skills (đã cài sẵn):** bổ trợ các kỹ thuật chuyên biệt gồm `grilling`, `domain-modeling`, `codebase-design`, `diagnosing-bugs`, `code-review` và các skill khác khi phù hợp; không tạo tài liệu hoặc workflow song song với SpecKit/Superpowers.
- **Ponytail (đã cài sẵn):** hướng tới giải pháp nhỏ nhất đáp ứng đầy đủ yêu cầu, ưu tiên tái sử dụng code hiện có và hạn chế abstraction, dependency hoặc code không cần thiết; không hy sinh correctness, security, error handling, tests hoặc khả năng bảo trì.

## Agent Workflow

Sử dụng **SpecKit và Superpowers như một quy trình thống nhất**, kết hợp **Matt Pocock Skills và Ponytail** làm công cụ bổ trợ:

- **SpecKit** quản lý spec, technical plan, tasks và acceptance criteria, đồng thời là nguồn sự thật duy nhất của dự án.
- **Superpowers** phụ trách brainstorming, thiết kế, TDD, triển khai, delegation, review và verification dựa trên artifact của SpecKit.
- **Matt Pocock Skills** bổ trợ các kỹ thuật chuyên biệt: `grilling` để làm rõ yêu cầu, `domain-modeling` và `codebase-design` để hỗ trợ thiết kế, `diagnosing-bugs` để chẩn đoán lỗi, `code-review` để đánh giá chất lượng code và các skill khác khi phù hợp.
- **Ponytail** áp dụng xuyên suốt thiết kế, triển khai và review nhằm ưu tiên tái sử dụng code, giải pháp đơn giản, hạn chế abstraction, dependency và code không cần thiết. Không đánh đổi tính đúng đắn, bảo mật, xử lý lỗi, kiểm thử hoặc khả năng bảo trì để giảm số dòng code.
- **Không tạo spec, plan hoặc task list trùng lặp.** Nếu phạm vi hoặc thiết kế thay đổi, cập nhật artifact của SpecKit trước khi tiếp tục. Một plan đã được duyệt trong SpecKit không được sao chép thành một Superpowers implementation plan cạnh tranh.

**Quy trình phát triển:**

**CodeGraph khảo sát → Superpowers brainstorming + Matt Pocock `grilling` (khi cần) → SpecKit lập spec/plan/tasks + `domain-modeling`/`codebase-design` (khi cần) → Superpowers triển khai + Ponytail + TDD → test + Matt Pocock `code-review` + Ponytail review + OCR delegate/security-audit (theo rủi ro) → SpecKit convergence.**

**Nguyên tắc thực thi:**

1. **CodeGraph:** Khảo sát codebase, dependencies, kiến trúc hiện tại và phạm vi ảnh hưởng trước khi thay đổi. Tận dụng kết quả khảo sát trong brainstorming, planning và review.

2. **Brainstorming và Grilling:** Superpowers điều phối quá trình làm rõ yêu cầu và thiết kế. Kích hoạt Matt Pocock `grilling` khi yêu cầu mơ hồ, thiếu ràng buộc hoặc có quyết định quan trọng chưa được xác định. Tránh đặt câu hỏi trùng lặp.

3. **Specification và Planning:** SpecKit quản lý toàn bộ spec, technical plan, tasks và acceptance criteria. Matt Pocock `domain-modeling` và `codebase-design` chỉ bổ trợ phân tích, không tạo hệ thống tài liệu hoặc kế hoạch song song.

4. **Implementation:** Superpowers điều phối triển khai, delegation và TDD. Ponytail định hướng lựa chọn giải pháp đơn giản nhất đáp ứng spec. Ưu tiên sửa đổi và tái sử dụng code hiện có trước khi tạo abstraction, module hoặc dependency mới.

5. **Testing và Debugging:** Áp dụng TDD cho logic phù hợp, bổ sung regression tests khi sửa lỗi. Sử dụng Matt Pocock `diagnosing-bugs` cho lỗi phức tạp hoặc chưa rõ nguyên nhân. Không thay thế việc xác minh thực tế bằng suy đoán.

6. **Review và Security:** Kết hợp Superpowers review, Matt Pocock `code-review` và Ponytail review khi phù hợp, với một review chính và các review bổ trợ theo rủi ro để tránh trùng lặp. Sử dụng OCR delegate để review độc lập và `security-audit` cho thay đổi có rủi ro bảo mật. Tổng hợp phát hiện, loại bỏ trùng lặp và xử lý hết Critical/Important trước khi tiếp tục.

7. **Frontend và Visual Verification:** Sử dụng `frontend-design` và Visual Companion khi nhiệm vụ liên quan đến thiết kế, triển khai hoặc đánh giá giao diện. Xác minh kết quả trực quan khi có thể, nhưng phải hỏi user trước khi chụp hoặc gửi hình ảnh; dùng DOM/text/numeric evidence khi phù hợp.

8. **Điều phối Skills:** Chỉ kích hoạt các skill phù hợp với nhiệm vụ. Không chạy nhiều workflow có cùng chức năng, không tạo vòng lặp planning/review không cần thiết. Superpowers giữ vai trò điều phối chính.

9. **Phạm vi thay đổi:** Không tự ý mở rộng yêu cầu, refactor ngoài phạm vi hoặc bổ sung dependency không cần thiết. Nếu phát hiện thay đổi cần thiết ngoài spec, phải cập nhật SpecKit và xác nhận các quyết định ảnh hưởng đáng kể trước khi triển khai.

10. **Thứ tự ưu tiên:** SpecKit quyết định yêu cầu và acceptance criteria; Superpowers điều phối quy trình; Matt Pocock cung cấp kỹ thuật chuyên biệt; Ponytail kiểm soát tính đơn giản. Khi có xung đột, ưu tiên yêu cầu trực tiếp của người dùng, tính đúng đắn, bảo mật và khả năng kiểm chứng.

11. **Quy trình linh hoạt:** Với nhiệm vụ nhỏ, rõ ràng và ít rủi ro, có thể rút gọn brainstorming, grilling, planning và review không cần thiết. Tuy nhiên, không bỏ qua việc kiểm thử hoặc xác minh kết quả.

12. **Convergence:** Chỉ đánh dấu hoàn thành khi implementation đáp ứng spec, acceptance criteria và đã được kiểm thử hoặc xác minh. Sau implementation, dùng `/speckit.converge` để đối chiếu current code với `spec.md`, `plan.md`, `tasks.md` và acceptance criteria, xử lý phần lệch hoặc cập nhật spec trước khi kết luận. `/speckit.analyze` là bước phân tích consistency giữa artifacts trước implementation, không thay thế post-implementation convergence. Cập nhật trạng thái tasks và báo cáo rõ những phần chưa kiểm chứng hoặc rủi ro còn lại.

13. **Git:** Có thể tạo branch nhưng **không tạo worktree trừ khi được yêu cầu**. Quy tắc áp dụng cho cả agent chính và subagent. Không push mà chưa có user approval.

### OCR delegate khi cần scoped review

- Dùng đúng chuỗi host-agent delegation, không cần LLM endpoint:
  1. `ocr delegate preview --from <base-ref> --to <target-ref> --background-file <requirements.md> --format json` để lấy metadata/phạm vi.
  2. `ocr delegate rule --from <base-ref> --to <target-ref> --background-file <requirements.md> --format json <paths...>` để lấy review spec theo nhóm nội dung.
  3. Host agent (session chính hoặc subagent được dispatch) đọc rule JSON và review theo spec đó; không phải review tự do.
- Chỉ dùng `ocr_review` hoặc `ocr scan` khi workflow cần LLM trực tiếp. Dùng `ocr_health` để kiểm tra cấu hình và `preview=true` để xem phạm vi trước khi review commit/range.
- Nếu thiếu endpoint, báo đúng blocker cho các workflow cần LLM; không cấu hình credential khi chưa được phép và không tuyên bố OCR đã chạy thành công.
