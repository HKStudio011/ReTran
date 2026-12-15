# IPC Contract: Hook Inspection, Permit, Start, and Errors

All messages use the existing JSON-RPC 2.0 newline transport. No message contains pixel data or a user-selectable native DLL path. No consent flow makes a Core → App callback from inside an inbound Core handler: the current server dispatches inbound requests sequentially, so that design can deadlock.

## `hook.inspect` — App → Core

Read-only inspection used before the consent dialog. It never creates mappings, loads the hook, opens an injector thread, changes OCR state, or issues a permit.

**Request**

```json
{
  "hwnd": "0x0000000000010A3C"
}
```

**Result**

```json
{
  "processId": 1234,
  "hwnd": "0x0000000000010A3C",
  "path": "C:\\Games\\Fixture\\d3d11_fixture.exe",
  "sha256": "64 lowercase hexadecimal characters",
  "displayName": "d3d11_fixture.exe"
}
```

- `hwnd` uses the existing `CaptureCommands.ParseHwnd` accepted hex/decimal syntax.
- Invalid input returns `-32602`. Dead/mismatched/inaccessible process returns `-32603` with `hook-inspect-failed: <reason>`.
- Inspection alone does not imply consent and does not require an allowlist row.

### C# surfaces

```csharp
public sealed record HookTarget(int ProcessId, nint Hwnd) : CaptureTarget;

public sealed record HookProcessIdentity(
    int ProcessId, nint Hwnd, string ExecutablePath, string Sha256, string DisplayName);

public Task<JsonNode?> InspectAsync(JsonNode? parameters, CancellationToken ct);
```

## `hook.authorize` — App → Core

Called only after App verifies the current enabled SQLite `PathKey + Sha256` entry. Core re-resolves the process identity and issues a permit; it does not trust the path/hash copied from JSON.

**Request**

```json
{
  "processId": 1234,
  "hwnd": "0x0000000000010A3C"
}
```

**Result**

```json
{
  "permit": "6e2f1c8d-86f4-4d5b-a0b3-28e0ebdbf8c3"
}
```

- Core validates PID/HWND ownership, architecture, process access, current path/hash, and duplicate active session before issuing the permit.
- `PermitId` is a nonzero random GUID. It must bind to a prepared source within 60 seconds and can bind only once.
- Missing/invalid identity, unsupported architecture/access, existing session, or malformed request returns `capture-error:consent-denied` or a parameter error; no permit is issued and no injection occurs.
- `hook.authorize` creates no mapping and changes no OCR state. The App keeps the permit only in pending/active memory, never in SQLite.

### C# surfaces

```csharp
public Task<JsonNode?> AuthorizeAsync(JsonNode? parameters, CancellationToken ct);
public Task<JsonNode?> RevokeAsync(JsonNode? parameters, CancellationToken ct);
public Task<ICaptureSource> PrepareSourceAsync(
    HookTarget target, Guid permitId, CancellationToken ct);
```

`HookSessionManager` owns permits under one lock. Permit state is exactly `HookConsentPermit` in `data-model.md`.

## `hook.revoke` — App → Core

**Request / result**

```json
{ "permit": "6e2f1c8d-86f4-4d5b-a0b3-28e0ebdbf8c3" }
```

```json
{ "revoked": true }
```

Revoke is idempotent for a known permit and returns `revoked:false` for an unknown/already-released ID. App disables the durable SQLite entry first so every new Start is denied even if Core is unavailable, then calls `hook.revoke` and cancels/stops the matching session. A cleanup failure is reported and never re-enables the row; heartbeat remains the final disconnect fallback. A new Start always needs a new permit.

## `core.start` — App → Core

Existing Screen and Window source objects are unchanged. Game adds:

```json
{
  "source": {
    "kind": "hook",
    "processId": 1234,
    "hwnd": "0x0000000000010A3C",
    "permit": "6e2f1c8d-86f4-4d5b-a0b3-28e0ebdbf8c3"
  }
}
```

- `processId` must be an integer greater than zero, `hwnd` must parse to nonzero, and `permit` must be a nonzero GUID.
- `PipelineHost.ParseStart` produces `StartSpec.Hook : HookTarget?` plus `HookPermit : Guid?`; hook also keeps `UseWindow=true` only for existing HWND-based options.
- Before OCR config/model mutation, `PipelineHost` awaits its optional hook source factory. The default is `HookSessionManager.PrepareSourceAsync(HookTarget, Guid, CancellationToken)`, which validates/binds the permit without nested JSON-RPC.
- The prepared `ICaptureSource` has not injected yet. It is disposed/released if any later start prerequisite fails so its permit cannot be reused.
- On the background capture thread, `HookCaptureSource.Start` revalidates PID/HWND/path/hash and requires the same bound, non-revoked permit immediately before mapping/injection; denial produces zero injector calls. A bound permit does not expire during an active session.
- Standalone `OcrLoop.CreateSource` has no hook branch and therefore no permit bypass.

### App source record

```csharp
public sealed record SourceSelection(
    bool UseWindow,
    int Monitor,
    string? HwndHex,
    bool UseHook = false,
    int ProcessId = 0);
```

Existing three-argument callers keep their current behavior. App obtains `ProcessId` through `hook.inspect` and checks the durable allowlist early to fail fast. It re-checks the current row after any local LLM startup, then calls `hook.authorize` immediately before `core.start`; therefore model loading cannot consume the 60-second pre-bind lifetime. The permit is local Start state, not a `SourceSelection` field.

## Fatal reasons

`pipeline.state {running:false, reason}` preserves known capture reasons instead of collapsing them to `internal` or a first-frame timeout:

```text
capture-error:consent-denied
capture-error:injection-failed
capture-error:hook-timeout
capture-error:unsupported-format
capture-error:device-lost
capture-error:protocol-error
capture-error:backend-panic
```

`HookCaptureException(string Reason, string Message, Exception? InnerException = null)` carries the suffix inside Core. `OcrLoop.RunAsync` catches it, logs the message, invokes `onFatal("capture-error:" + Reason)`, and returns failure. Existing `capture-error`, `sidecar-exited`, cancellation, and other source behavior remain unchanged.

For a terminal failure after the first frame, `HookCaptureSource` implements a small optional surface rather than changing all existing sources:

```csharp
public interface ICaptureFailureSource
{
    event EventHandler<CaptureFailedEventArgs>? Failed;
}

public sealed class CaptureFailedEventArgs(string reason, string message) : EventArgs;
```

`PipelineHost` subscribes before starting either loop, publishes `capture-error:{Reason}` once, and cancels the session. It unsubscribes during the existing single source-disposal path. This prevents late device/heartbeat errors from becoming a silent no-new-frame state.

## App consent service

```csharp
public sealed record HookIdentityInfo(
    int ProcessId,
    string HwndHex,
    string ExecutablePath,
    string Sha256,
    string DisplayName);

public sealed record HookConsentInfo(
    HookIdentityInfo Identity,
    bool IsAllowed);

public sealed record HookAllowlistInfo(
    string ExecutablePath,
    string Sha256,
    string DisplayName,
    DateTime ConsentedAtUtc);

public interface IHookConsentService
{
    Task<HookConsentInfo> InspectAsync(SourceSelection source, CancellationToken ct);
    Task GrantAsync(HookIdentityInfo identity, CancellationToken ct);
    Task<IReadOnlyList<HookAllowlistInfo>> ListEnabledAsync(CancellationToken ct);
    Task RevokeAsync(string executablePath, CancellationToken ct);
}
```

`GrantAsync` is called only by the dialog's affirmative action. `RevokeAsync` disables the durable entry first, then asks `PipelineController` to revoke the Core permit and cancel a matching pending hook Start or stop a matching active hook. Cleanup errors leave the entry disabled and are surfaced to the user. `ListEnabledAsync` returns durable `HookAllowlistInfo`, not `HookIdentityInfo`, because PID/HWND are intentionally not persisted. UI code never accesses `RetranDbContext` directly.

The concrete App controller exposes this read-only seam to `HookConsentService`; it is not added to the portable `IPipelineControl` surface:

```csharp
public Task<HookIdentityInfo> InspectHookAsync(
    SourceSelection source, CancellationToken ct);
```
