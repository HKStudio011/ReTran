# Shared-Memory ABI v1: Rust Hook ↔ Core

## General rules

- Windows x64 only; all scalar fields are fixed-width little-endian values with natural alignment. No pointers, Rust/C# bool, enums with implicit representation, or variable-length strings are stored in mappings.
- Named objects are under `Local\` with ACLs limited to the current user. Names contain PID and nonzero session generation; frame names also contain frame-map generation.
- Session nonce is 128 random bits and must match control/frame headers. Handles are never inherited by child processes.
- Both sides validate magic/version/size/nonce/dimensions/stride/payload/mapping length with checked arithmetic before accessing a pixel. All reserved bytes are zero.

## Names

```text
Local\ReTran.Hook.Control.V1.<pid>.<sessionGeneration>
Local\ReTran.Hook.ControlEvent.V1.<pid>.<sessionGeneration>
Local\ReTran.Hook.Frames.V1.<pid>.<frameMapGeneration>
Local\ReTran.Hook.FrameEvent.V1.<pid>.<frameMapGeneration>
Local\ReTran.Hook.SessionMutex.V1.<pid>
```

The mutex prevents two active ReTran capture sessions in one game process. A loaded dormant DLL may wait for a future control mapping but may not install a second detour set.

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
| 168 | Reserved zero | 88 bytes |

Enum values are defined in `data-model.md`. QPC values come from `QueryPerformanceCounter` / `Stopwatch.GetTimestamp`; each side measures timeout against its own local QPC, never wall-clock time.

## Frame-map handshake

1. Core creates the control mapping with `RequestedState=Enabled`, `BackendState=Initializing`, and `FrameMapReady=0`, then injects.
2. Rust finds the consented swapchain, validates BGRA8/SDR, writes required dimensions/bytes and `BackendState=AwaitingFrameMap`, then signals the control event.
3. Core checks the values, increments `FrameMapGeneration`, creates the unique frame mapping/event, initializes the complete header/all slots `Free`, and only then release-stores `FrameMapReady=1` and signals control.
4. Rust acquire-reads ready, validates the mapping/header/nonce/generation, opens it, marks `BackendState=Active`, and begins publishing.
5. If new dimensions exceed capacity, Rust stops new writes, drains or invalidates pending slots, sets `FrameMapReady=0` and `BackendState=ResizeRequired`. Core repeats steps 3–4 with a new generation. Smaller frames may reuse capacity with per-slot dimensions.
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

Slots start at offset 128. `SlotStrideBytes = align64(64 + CapacityStride × CapacityHeight)` and `TotalMappingBytes = 128 + 3 × SlotStrideBytes`, all checked.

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
