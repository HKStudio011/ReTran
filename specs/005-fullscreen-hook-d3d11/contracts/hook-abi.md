# Shared-Memory ABI v1: Rust Hook ↔ Core

## General rules

- Windows x64 only; all scalar fields are fixed-width little-endian values with natural alignment. No pointers, Rust/C# bool, enums with implicit representation, or variable-length strings are stored in mappings.
- Named objects are under `Local\` with ACLs limited to the current user. Names contain PID and nonzero session generation; frame names also contain frame-map generation.
- Session nonce is 128 random bits and must match control/frame headers. Handles are never inherited by child processes.
- Both sides validate magic/version/size/nonce/dimensions/stride/payload/mapping length with checked arithmetic before accessing a pixel. Capacity is capped at 3840×2160 and total frame mapping bytes at 100,000,000; violations are typed protocol errors before any native staging, Core mapping, or managed pixel allocation. All reserved bytes are zero.

## Names

```text
Local\ReTran.Hook.Control.V1.<pid>
Local\ReTran.Hook.ControlEvent.V1.<pid>
Local\ReTran.Hook.Frames.V1.<pid>.<sessionGeneration>.<frameMapGeneration>
Local\ReTran.Hook.FrameEvent.V1.<pid>.<sessionGeneration>.<frameMapGeneration>
Local\ReTran.Hook.SessionMutex.V1.<pid>
```

The PID-stable control mapping/event are the bootstrap channel that `LoadLibraryW` cannot otherwise provide. The DLL discovers them from its own PID; no generation is passed through `DllMain` and no exported start API is needed. Session generation and nonce live in the validated control header. Frame objects include both generations so a same-sized mapping from an older session can never be reopened accidentally.

The mutex prevents two active ReTran capture sessions in one game process. A loaded dormant DLL may wait for a future control event but may not install a second detour set.

## Control mapping — 256 bytes

| Offset | Field | Type |
|---:|---|---|
| 0 | Magic ASCII `RTHKCTL1` | 8 bytes |
| 8 | ABI version = 1 | `u32` |
| 12 | Control bytes = 256 | `u32` |
| 16 | Process ID | `u32` |
| 20 | Requested state | atomic `u32` |
| 24 | Target HWND numeric value | `i64` |
| 32 | Session generation | `u64` |
| 40 | Session nonce | 16 bytes |
| 56 | Capture FPS | `u32` |
| 60 | Backend API | `u32` |
| 64 | Backend state | atomic `u32` |
| 68 | Terminal status | atomic `u32` |
| 72 | Required width | `u32` |
| 76 | Required height | `u32` |
| 80 | Frame-map generation | `u64` |
| 88 | Core heartbeat QPC | atomic `i64` |
| 96 | Hook heartbeat QPC | atomic `i64` |
| 104 | Last native HRESULT | `i32` |
| 108 | Frame-map ready | atomic `u32` |
| 112 | Latest published sequence | atomic `u64` |
| 120 | Dropped capture ticks | atomic `u64` |
| 128 | Detour calls | atomic `u64` |
| 136 | Completed readbacks | atomic `u64` |
| 144 | Last Present duration QPC | `i64` |
| 152 | Last completed readback QPC | `i64` |
| 160 | Required mapping bytes | `u64` |
| 168 | Last Present completed sequence | atomic `u64` |
| 176 | Last readback sequence | atomic `u64` |
| 184 | Reserved zero | 72 bytes |

Enum values are defined in `data-model.md`. QPC values come from `QueryPerformanceCounter` / `Stopwatch.GetTimestamp`; each side measures timeout against its own local QPC, never wall-clock time.

### Timing metrics publication and sampling

- `DetourCalls` (128) is incremented when a detour starts. For a call that reaches capture, the producer stores `LastPresentDurationQpc` (144) first, then release-stores that call's sequence in `LastPresentCompletedSequence` (168). An early return has no completed duration; a later sequence gap is a miss, not a sample. `DetourCalls - LastPresentCompletedSequence` distinguishes calls still in flight at a stable final snapshot.
- A frame and `LatestPublishedSequence` (112) are fully published before readback completion QPC. The producer stores `LastCompletedReadbackQpc` (152), release-stores the published frame sequence in `LastReadbackSequence` (176), then release-increments `CompletedReadbacks` (136). Metrics are recorded only when frame publication returns a real sequence. Consequently latest publication, completion counter, and readback sequence advance together for published readbacks.
- A timing reader acquire-reads the relevant sequence/counter before payload and revalidates sequence, counter, timestamps, session/frame generations, and slot sequence after payload. A detour sample is allowed only when `DetourCalls == LastPresentCompletedSequence`; a readback sample is allowed only when `LatestPublishedSequence == CompletedReadbacks == LastReadbackSequence == slot.Sequence`. Any in-flight next call/publication, changed field, counter/sequence mismatch, or duplicate completion is discarded or recorded as an explicit miss/protocol error; samples never mix calls, publications, or generations.
- Final detour accounting is exactly `samples + misses + in_flight = final_detour_calls - initial_detour_calls`. Final readback completion accounting remains `samples + misses = final_completed_readbacks - initial_completed_readbacks`, and the in-flight distinction also reconciles `samples + misses + in_flight = final_latest_published_sequence - initial_latest_published_sequence`. Percentiles are computed only over coherent completed samples; misses and discarded reads remain visible.
- This extension uses former reserved offsets 168 and 176 without changing ABI version, transport, frame publication, or capture behavior. Bytes 184–255 remain reserved-zero.

## Bootstrap and reattach

1. Core acquires the PID session mutex before touching control state. Failure/timeout means another active owner and no control bytes are changed. An abandoned mutex may be claimed only after the old Core is confirmed dead and the old hook is dormant or its heartbeat is stale and disable completes within the bounded wait.
2. For a new control object, Core initializes `SessionGeneration=1`. For an existing valid object, it reads the last nonzero generation and increments it with checked arithmetic; generation wrap is a protocol error. An invalid active header is never reset blindly.
3. Core requires `BackendState=Dormant` (or no live backend), then creates a fresh nonce and replaces the complete control contents with reserved bytes zero, `RequestedState=Disabled`, `BackendState=Initializing`, and `FrameMapReady=0`. Only after the full header validates does it release-store `RequestedState=Enabled` and signal the PID-stable control event.
4. On first load, the DLL worker opens the control mapping/event by PID. On reattach, the existing dormant worker receives that event. Both validate magic/version/PID/generation/nonce before using the session. A generation change invalidates old frame mappings and pending readbacks; detours are installed only once and remain dormant while disabled.
5. If initialization fails or Core disappears, requested state becomes Disabled/heartbeat expires, backend releases frame resources and returns to Dormant without unloading the DLL. The worker keeps the PID-stable control/event handles so a later Core can repeat this handshake.

## Frame-map handshake

1. After bootstrap, the control mapping has `RequestedState=Enabled`, `BackendState=Initializing`, and `FrameMapReady=0`; Core injects only for a first load, not for an already-loaded dormant DLL.
2. Rust finds the consented swapchain, validates BGRA8/SDR, writes required dimensions/bytes and `BackendState=AwaitingFrameMap`, then signals the control event.
3. Core checks the values, increments `FrameMapGeneration` within the session (initial value 1), creates the unique frame mapping/event whose names include both generations, initializes the complete header/all slots `Free`, and only then release-stores `FrameMapReady=1` and signals control.
4. Rust acquire-reads ready, validates the mapping/header/nonce/session generation/frame-map generation, opens it, marks `BackendState=Active`, and begins publishing.
5. If new dimensions exceed capacity, Rust stops new writes, drains or invalidates pending slots, sets `FrameMapReady=0` and `BackendState=ResizeRequired`. Core repeats steps 3–4 with a new frame-map generation. Smaller frames may reuse capacity with per-slot dimensions.
6. Core never unmaps a frame region while its own reader is active. Rust closes its old handle before acknowledging the replacement; a handle held by the other process keeps memory alive during teardown.

## Frame mapping header — 128 bytes

| Offset | Field | Type |
|---:|---|---|
| 0 | Magic ASCII `RTHKFRM1` | 8 bytes |
| 8 | ABI version = 1 | `u32` |
| 12 | Header bytes = 128 | `u32` |
| 16 | Frame-map generation | `u64` |
| 24 | Session nonce | 16 bytes |
| 40 | Capacity width | `u32` |
| 44 | Capacity height | `u32` |
| 48 | Capacity stride = width × 4 | `u32` |
| 52 | Format = 1 (BGRA8) | `u32` |
| 56 | Slot count = 3 | `u32` |
| 60 | Slot header bytes = 64 | `u32` |
| 64 | Slot stride bytes | `u64` |
| 72 | Total mapping bytes | `u64` |
| 80 | Reserved zero | 48 bytes |

Slots start at offset 128. `SlotStrideBytes = align64(64 + CapacityStride × CapacityHeight)` and `TotalMappingBytes = 128 + 3 × SlotStrideBytes`, all checked. `CapacityWidth ≤ 3840`, `CapacityHeight ≤ 2160`, and `TotalMappingBytes ≤ 100,000,000` are mandatory on both sides. Exact 3840×2160 uses 99,533,120 bytes and is accepted; any excess is rejected before allocation.

## Slot header — 64 bytes

| Offset | Field | Type |
|---:|---|---|
| 0 | Sequence | `u64` |
| 8 | Slot state | atomic `u32` |
| 12 | Format = 1 | `u32` |
| 16 | Frame width | `u32` |
| 20 | Frame height | `u32` |
| 24 | Frame stride = width × 4 | `u32` |
| 28 | Payload bytes = stride × height | `u32` |
| 32 | Timestamp QPC | `i64` |
| 40 | Payload offset = 64 | `u64` |
| 48 | Reserved zero | 16 bytes |

## Publication and consumption

- Producer: CAS `Free(0) → Writing(1)`; write sequence/metadata/pixels; release-store `Ready(2)`; update latest sequence and signal the frame event.
- Consumer: claim every currently `Ready` slot through CAS `Ready → Reading(3)`, revalidate header/capacity/payload, copy only the greatest sequence into an owned `Frame`, and release-store every claimed slot `Free(0)`. Older/duplicate sequences are discarded without emission so a stale `Ready` slot can never be emitted after a newer one.
- A full ring drops the new capture tick. `Reading` is never reclaimed by Rust. Consumer disposes older owned frames through the existing `LatestFrameBuffer` behavior.
- `Sequence=0` means uninitialized. First published sequence is 1; wrap to 0 is `ProtocolError`.
- Stop/heartbeat timeout first sets requested state Disabled/Stop. No new `Writing` transition is allowed afterward. Cleanup has a bounded wait and terminal status is published before resources close.

## Cross-language deterministic vector

`src/bin/abi_vector.rs` emits `ReTran.Tests/Hook/Fixtures/abi-v1-2x2.bin`, a small 2×2 BGRA mapping with three slots and known slot 1 sequence/pixel values. This is an intentional golden test fixture, not a build artifact. Rust tests and `HookProtocolTests`/`HookFrameRingTests` read the same file; expected magic, offsets, state, stride, payload length, and sixteen pixel bytes are asserted, not merely round-tripped through one implementation.
