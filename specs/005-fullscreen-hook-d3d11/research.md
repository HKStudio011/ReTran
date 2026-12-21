# Research: Exclusive Fullscreen Hook — D3D11 Vertical Slice

**Date:** 2026-12-15
**Status:** All implementation choices resolved from the approved design and current code seams

## Decision 1 — Deliver D3D11 before planning D3D12 implementation

- **Decision:** This feature ends at a working D3D11 vertical slice. A separate D3D12 spec/plan starts from the resulting ABI and measured evidence.
- **Rationale:** D3D12 requires command-queue association and cross-queue fence synchronization; combining it with consent, injection, packaging, and D3D11 would hide too many independent failure modes in one review.
- **Alternatives rejected:** One implementation plan for both backends; D3D12 first; WGC/PrintWindow as a substitute for exclusive capture.

## Decision 2 — Official `windows` crate and direct vtable detours

- **Decision:** Use one Rust cdylib with the official `windows` crate. Create temporary DXGI/D3D11 objects inside the target process to obtain its actual vtables, replace Present/Present1/ResizeBuffers entries, and retain original function pointers.
- **Rationale:** The vtable is obtained in the same process and can cover a swapchain created before injection. Matching `OutputWindow` selects only the consented HWND. The discovery swapchain uses a hidden helper window owned by the hook worker—not the game HWND—because flip model permits only one swapchain per window; helper objects are destroyed after vtable discovery. Direct entry replacement avoids a new detour dependency and does not require a code trampoline.
- **Alternatives rejected:** Hooking only swapchain-creation APIs (misses already-running games); parsing exports/memory signatures (brittle); adding a third-party detour framework.

## Decision 3 — D3D11 event queries + bounded staging ring

- **Decision:** At a capture deadline, submit back-buffer copy into a free staging slot and an event query. Later Present callbacks poll earlier queries with no flush; only completed slots are mapped/read into shared memory.
- **Rationale:** Present never waits for the frame just submitted. A full query/staging/shared-memory ring drops the capture tick and prevents pending work from growing.
- **Alternatives rejected:** Blocking `Map` in every Present; a capture thread performing unbounded copies; per-frame GPU shared textures for this CPU/BGRA vertical slice.

## Decision 4 — Read-only inspect plus single-use Core permit

- **Decision:** Add `hook.inspect {hwnd}` so App can show PID/path/hash without duplicating Win32 inspection. After App verifies an enabled path + SHA-256 row, it calls `hook.authorize`; Core revalidates identity and issues a random single-use permit that must bind within 60 seconds. `core.start` carries that permit, and `hook.revoke` invalidates it.
- **Rationale:** `JsonRpcServer.RunAsync` awaits each inbound handler before reading the next message. A Core → App consent call made inside `core.start` can therefore wait for a response that the same read loop cannot process. The permit preserves an App-owned durable consent decision and a Core-enforced start gate without nested JSON-RPC dispatch.
- **Alternatives rejected:** Nested `hook.consent_check` inside `core.start` (deadlock race); making all request dispatch concurrent (large blast radius); trusting process name/PID; arbitrary DLL path; standalone CLI hook bypass.

## Decision 5 — Prepared source, delayed injection

- **Decision:** `HookSessionManager.PrepareSourceAsync` validates/binds the permit and returns a source that owns the validated process handle but has not injected. `PipelineHost` disposes/releases that prepared source if later OCR validation fails. On the background capture thread, `HookCaptureSource.Start` revalidates PID/HWND/path/hash and checks that the same bound permit is not revoked immediately before creating mappings/injecting.
- **Rationale:** Permit binding occurs before OCR config mutation, while injection occurs only after all start prerequisites pass. The final local-permit check needs no JSON response and works safely on the background capture thread. Revoke also cancels/stops a matching pending/active App session, so the remaining tiny race is bounded by rollback and dormant-DLL cleanup.
- **Alternatives rejected:** Injecting during `hook.inspect`/`hook.authorize`; making `ICaptureSource` async across all current sources; relying on a delayed callback that can race the end of `core.start` dispatch.

## Decision 6 — Dynamic per-generation frame mappings

- **Decision:** Control mapping is stable for a hook session. Frame mapping names include a frame-map generation; Core creates each map after Rust reports required dimensions, and repeats the handshake when a resize exceeds current capacity.
- **Rationale:** Allocating current swapchain dimensions avoids a permanent 95 MiB 4K allocation on 1080p games. Unique generation names avoid accidentally reopening an old mapping while handles are draining.
- **Alternatives rejected:** Always allocating 3840×2160×4×3; single-slot seqlock with possible torn frames; fixed 1080p-only support.

## Decision 7 — Dormant DLL instead of remote unload

- **Decision:** Stop marks detours inactive, releases capture resources, and leaves Rust code resident/dormant until process exit. Restart reuses it with a new session generation.
- **Rationale:** A remote thread can still be inside a detour when `FreeLibrary` runs; no safe unload claim is made without proving quiescence.
- **Alternatives rejected:** Remote `FreeLibrary`; suspending arbitrary game threads; terminating the game on Stop.

## Decision 8 — App SQLite consent with normalized path key

- **Decision:** Add `HookAllowlistEntry` and an EF migration. `PathKey` is uppercase normalized full path for Windows case-insensitive uniqueness; `ExecutablePath` preserves display form. Re-consent updates hash/time and enables the row; revoke disables it.
- **Rationale:** Path alone is durable identity, SHA-256 detects executable replacement/update, and revocation does not destroy audit metadata or translation data.
- **Alternatives rejected:** Process name only; PID persisted in settings; Core opening the DB; deleting translation/context data on revoke.

## Decision 9 — Minimal UI additions in existing surfaces

- **Decision:** Add Game to Home's existing source selector and an allowlist card to Settings' existing Capture section. Use a small consent dialog; do not add a new settings navigation section or visual direction.
- **Rationale:** This is the smallest complete user flow and follows current Razor/test seams.
- **Alternatives rejected:** Global auto-consent setting; separate consent application; automatic injection for all visible D3D windows.

## Decision 10 — Explicit native build step and fail-closed release gate

- **Decision:** `Tools/Hook/BuildHook.ps1` builds/copies the DLL to ignored Core native staging. CI/release call it explicitly; .NET unit tests do not require Cargo. Release merge requires `native/retran_hook.dll` and checks its x64 machine type.
- **Rationale:** Local C# development stays fast and non-invasive while packaged artifacts cannot silently omit the hook.
- **Alternatives rejected:** Running Cargo from every `dotnet build`; committing DLL binaries; downloading a hook DLL at runtime; allowing a missing DLL in release.

## Decision 11 — PID-stable control bootstrap

- **Decision:** Control mapping/event names contain only the PID. They carry the current session generation and nonce in their validated header. Frame mapping/event names contain both session and frame-map generations.
- **Rationale:** `CreateRemoteThread + LoadLibraryW` gives `DllMain` no generation argument. A PID-stable control object is discoverable by the DLL on first load and wakes the dormant worker on reattach. Core uses the session mutex to increment the last generation safely and resets control only after the old backend is dormant; the nonce prevents stale-session acceptance and dual-generation frame names prevent stale map reuse.
- **Alternatives rejected:** Guessing/enumerating generation values; an exported start function plus remote address resolution (more injection surface and pointer-lifetime complexity); a generation-named control object with no bootstrap channel.
