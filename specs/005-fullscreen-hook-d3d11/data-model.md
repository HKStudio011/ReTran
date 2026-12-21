# Data Model: Exclusive Fullscreen Hook — D3D11 Vertical Slice

## HookAllowlistEntry (App-owned SQLite)

| Field | Type | Validation / semantics |
|---|---|---|
| `Id` | `int` | Surrogate primary key, autoincrement |
| `PathKey` | `string` | Required; `Path.GetFullPath(path).ToUpperInvariant()`; unique across rows |
| `ExecutablePath` | `string` | Required normalized full path in display form; never a relative/user-supplied DLL path |
| `Sha256` | `string` | Required exactly 64 lowercase hexadecimal characters; hash of the executable at consent |
| `DisplayName` | `string` | Required non-empty process/display name; no PID persistence |
| `ConsentedAtUtc` | `DateTime` | Required UTC timestamp of latest explicit consent |
| `Enabled` | `bool` | `true` only while consent is active; revoke sets `false` |

**Rules:**
- `IsAllowed(path, sha256)` requires an enabled row whose `PathKey` and exact hash both match.
- Grant is an upsert by `PathKey` after explicit user action. A changed hash updates only through a new grant.
- Revoke sets `Enabled = false`; it does not delete translations or other App settings.
- Core never opens this entity/database; it receives only allow/deny over IPC.

## HookTarget

| Field | Type | Validation / semantics |
|---|---|---|
| `ProcessId` | `int` | Greater than zero; resolved from the selected HWND |
| `Hwnd` | `nint` | Nonzero; must still belong to `ProcessId` at inspect/start |

## HookProcessIdentity

| Field | Type | Validation / semantics |
|---|---|---|
| `ProcessId` | `int` | Greater than zero |
| `Hwnd` | `nint` | Nonzero and owned by the process |
| `ExecutablePath` | `string` | Absolute canonical path read from the process, not from JSON |
| `Sha256` | `string` | Lowercase SHA-256 of the executable computed by Core |
| `DisplayName` | `string` | Process name used for display and translation context |

The identity is re-read for Start. The prepared source owns a process handle so exit/PID reuse is detected; the identity record itself does not authorize injection.

## HookConsentPermit (Core memory only)

| Field | Type | Validation / semantics |
|---|---|---|
| `PermitId` | `Guid` | Nonzero cryptographically random identifier returned only by `hook.authorize` |
| `ProcessId` | `int` | Greater than zero; must exactly match the authorized identity |
| `Hwnd` | `nint` | Nonzero; must exactly match the authorized identity |
| `PathKey` | `string` | Same normalized path key as the App allowlist entry |
| `Sha256` | `string` | Same 64-lowercase-hex executable hash as the authorized identity |
| `IssuedAtUtc` | `DateTimeOffset` | UTC issue time set by Core |
| `ExpiresAtUtc` | `DateTimeOffset` | Exactly 60 seconds after issue; applies only before first bind |
| `Bound` | `bool` | Initially `false`; atomically becomes `true` for one prepared source and cannot be reused |
| `Revoked` | `bool` | Initially `false`; revoke makes every current/future validation fail |

**Rules:**
- `hook.authorize` revalidates identity and creates a permit without creating mappings, changing OCR state, or injecting.
- A permit must be bound within 60 seconds. Binding happens before OCR mutation in `PipelineHost`; a bound permit remains valid for that session until stop/release/revoke, so slow startup or a long game session does not expire it.
- `HookCaptureSource.Start` requires `Bound=true`, `Revoked=false`, matching current identity, and the same owning prepared source immediately before injection.
- Releasing a failed/stopped prepared source makes its permit unusable. A later Start requires a new `hook.authorize` permit.
- The permit is not persisted and is not a replacement for the App's durable allowlist; it only carries one App-authorized start through Core without a nested JSON-RPC callback.

## HookSessionControl

| Field | Type | Validation / semantics |
|---|---|---|
| `Generation` | `u64` | Nonzero; read from the PID-stable control and incremented with checked arithmetic for every reattach; starts at 1 for a new control object |
| `Nonce` | 128 bits | Cryptographically random; must match control/frame headers |
| `CaptureFps` | `u32` | Existing Core range 1–60; default 10 |
| `RequestedState` | `u32` | `0=Disabled`, `1=Enabled`, `2=Stop` |
| `BackendApi` | `u32` | `0=Unknown`, `1=D3D11`; other values unsupported in this feature |
| `BackendState` | `u32` | `0=Initializing`, `1=AwaitingFrameMap`, `2=Active`, `3=ResizeRequired`, `4=Dormant`, `5=Error` |
| `TerminalStatus` | `u32` | `0=None`, `1=UnsupportedFormat`, `2=DeviceLost`, `3=ProtocolError`, `4=BackendPanic`, `5=HookTimeout`, `6=AccessDenied`, `7=DuplicateSession` |
| `RequiredWidth` | `u32` | Nonzero and at most 3840 before frame-map creation; checked multiplication/allocation |
| `RequiredHeight` | `u32` | Nonzero and at most 2160 before frame-map creation; checked multiplication/allocation |
| `FrameMapGeneration` | `u64` | Nonzero; incremented whenever a new frame mapping is required |
| `FrameMapReady` | `u32` | `0=No`, `1=Ready`; Core sets after publishing a complete frame mapping |
| `CoreHeartbeatQpc` | `i64` | Monotonic QPC sample from Core; reader checks freshness locally |
| `HookHeartbeatQpc` | `i64` | Monotonic QPC sample from Rust; stale heartbeat disables collection |
| `LastErrorHResult` | `i32` | Last native failure for diagnostics; never a pointer or formatted remote string |
| `DetourCalls` | atomic `u64` | Offset 128; incremented at detour entry, including a call that later returns before capture |
| `CompletedReadbacks` | atomic `u64` | Offset 136; release-incremented after readback timestamp and sequence, once per successfully published frame |
| `LastPresentDurationQpc` | atomic `i64` | Offset 144; duration payload stored before the matching completed sequence |
| `LastCompletedReadbackQpc` | atomic `i64` | Offset 152; completion payload stored before sequence and counter publication |
| `LastPresentCompletedSequence` | atomic `u64` | Offset 168; equals the detour call whose duration is fully stored; release-published only after duration |
| `LastReadbackSequence` | atomic `u64` | Offset 176; equals the published frame sequence; release-published before `CompletedReadbacks` |

**Timing metrics order:** store Present duration (144) → release `LastPresentCompletedSequence` (168). After complete frame and `LatestPublishedSequence` (112) publication, store readback timestamp (152) → release `LastReadbackSequence` (176) → release-increment `CompletedReadbacks` (136). Offsets 184–255 are reserved-zero. Readers acquire-check the sequence/counter on both sides of payload, require stable session/frame generations and slot metadata, discard changes, and turn sequence gaps into misses. A detour sample requires `DetourCalls == LastPresentCompletedSequence`; a readback sample requires `LatestPublishedSequence == CompletedReadbacks == LastReadbackSequence == slot.Sequence`, so an in-flight next call/publication is never assigned to the previous completion. Final detours reconcile `samples + misses + in_flight` with the final call delta. Final readbacks reconcile `samples + misses` with the completion delta and `samples + misses + in_flight` with the latest-publication delta.

## FrameMapHeader

| Field | Type | Validation / semantics |
|---|---|---|
| `Magic` | 8 bytes | ASCII `RTHKFRM1` |
| `AbiVersion` | `u32` | Exactly `1` |
| `HeaderBytes` | `u32` | Exactly `128` |
| `Generation` | `u64` | Matches the control `FrameMapGeneration` |
| `Nonce` | 128 bits | Matches hook session nonce |
| `Width` | `u32` | Current mapping capacity, nonzero and at most 3840 |
| `Height` | `u32` | Current mapping capacity, nonzero and at most 2160 |
| `Stride` | `u32` | Exactly `Width * 4` with checked arithmetic |
| `Format` | `u32` | Exactly `1=Bgra8` |
| `SlotCount` | `u32` | Exactly `3` |
| `SlotHeaderBytes` | `u32` | Exactly `64` |
| `SlotStrideBytes` | `u64` | `64 + Stride * Height`, checked and 64-byte aligned |
| `MappingBytes` | `u64` | Exact header + three slot strides; must equal actual mapping length and be at most 100,000,000 bytes |

All integer fields are little-endian fixed-width values. Pointer-sized values and Rust/C# bools are forbidden in the ABI. Reserved bytes must be zero.

## FrameSlotHeader

| Field | Type | Validation / semantics |
|---|---|---|
| `Sequence` | `u64` | Strictly increasing per published frame; wrap is a protocol error |
| `State` | atomic `u32` | `0=Free`, `1=Writing`, `2=Ready`, `3=Reading` |
| `Format` | `u32` | Exactly `1=Bgra8` |
| `Width` | `u32` | Nonzero and no greater than mapping capacity |
| `Height` | `u32` | Nonzero and no greater than mapping capacity |
| `Stride` | `u32` | Exactly `Width * 4`; row bytes do not exceed slot payload |
| `PayloadBytes` | `u32` | Exactly `Stride * Height` with checked arithmetic |
| `TimestampQpc` | `i64` | Monotonic capture timestamp |
| `PayloadOffset` | `u64` | Exactly `64`, relative to the slot header |

**State transition:** `Free → Writing → Ready → Reading → Free`.

- Producer uses CAS `Free → Writing`; if no slot is free it increments the drop counter and does not publish.
- Pixel/metadata writes complete before release-store `Ready`.
- Consumer acquires every currently `Ready` slot, selects only the greatest complete sequence for an owned `Frame` copy, and moves every stale slot through `Reading → Free` without emitting it. A sequence no greater than the last emitted sequence is also stale and is never published again.
- A slot in `Reading` is never reclaimed by the producer. No transition waits indefinitely.

## SourceSelection extension

| Field | Type | Default / semantics |
|---|---|---|
| `UseWindow` | `bool` | Existing required argument; `true` for Window and Game so HWND overlay anchoring remains valid |
| `Monitor` | `int` | Existing required argument; zero for Window/Game, nonnegative monitor index for Screen |
| `HwndHex` | `string?` | Existing required argument; non-null parseable HWND for Window/Game, null for Screen |
| `UseHook` | `bool` | Optional, default `false`; when true, `UseWindow=true` for HWND overlay anchoring |
| `ProcessId` | `int` | Optional, default `0`; filled after inspect before `core.start` |

`UseHook=true` requires `HwndHex` and a positive `ProcessId` at the Core boundary. Existing Screen/Window JSON remains unchanged.
