using System.Text.Json;
using System.Text.Json.Nodes;
using ReTran.Core.Cli;
using ReTran.Core.JsonRpc;

namespace ReTran.Core.Capture.Hook;

internal interface IHookInjector
{
    void Inject(HookPermitBinding binding);
}

/// <summary>
/// Owns hook inspection and single-use permits without performing nested App callbacks or injection.
/// Sở hữu hook inspection và permit dùng một lần mà không callback lồng về App hoặc inject.
/// </summary>
public sealed class HookSessionManager : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, HookConsentPermit> _permits = new();
    private readonly HashSet<HookPermitBinding> _bindings = new();
    private readonly IHookProcessInspector _inspector;
    private readonly TimeProvider _clock;
    private bool _disposed;

    /// <summary>
    /// Creates a manager using live Win32 inspection and the system clock.
    /// Tạo manager dùng Win32 inspection thật và đồng hồ hệ thống.
    /// </summary>
    public HookSessionManager()
        : this(new HookProcessInspector(), new ProcessInjector(), TimeProvider.System)
    {
    }

    internal HookSessionManager(
        IHookProcessInspector inspector, IHookInjector? injector, TimeProvider clock)
    {
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        Injector = injector;
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    internal IHookInjector? Injector { get; }

    /// <summary>
    /// Implements <c>hook.inspect</c> by resolving the HWND's current process identity.
    /// Cài đặt <c>hook.inspect</c> bằng cách resolve identity process hiện tại của HWND.
    /// </summary>
    /// <param name="parameters">JSON object containing a nonzero <c>hwnd</c>. Object JSON chứa <c>hwnd</c> khác không.</param>
    /// <param name="ct">Token used to cancel inspection. Token để hủy inspection.</param>
    /// <returns>A JSON identity with <c>processId</c>, <c>hwnd</c>, <c>path</c>, <c>sha256</c>, and <c>displayName</c>. Identity JSON gồm các trường theo contract.</returns>
    /// <exception cref="RpcMethodException">Invalid parameters return -32602; inspection failures return -32603 with <c>hook-inspect-failed</c>. Tham số sai trả -32602; lỗi inspection trả -32603 với <c>hook-inspect-failed</c>.</exception>
    public async Task<JsonNode?> InspectAsync(JsonNode? parameters, CancellationToken ct)
    {
        nint hwnd = ReadHwnd(parameters);
        try
        {
            using HookProcessInspection inspection = await _inspector.InspectAsync(0, hwnd, ct).ConfigureAwait(false);
            HookProcessIdentity identity = NormalizeIdentity(inspection.Identity);
            return new JsonObject
            {
                ["processId"] = identity.ProcessId,
                ["hwnd"] = FormatHwnd(identity.Hwnd),
                ["path"] = identity.ExecutablePath,
                ["sha256"] = identity.Sha256,
                ["displayName"] = identity.DisplayName,
            };
        }
        catch (HookCaptureException ex)
        {
            throw new RpcMethodException(RpcErrorCodes.InternalError, $"hook-inspect-failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Implements <c>hook.authorize</c> by re-resolving identity and issuing a 60-second pre-bind permit.
    /// Cài đặt <c>hook.authorize</c> bằng cách resolve lại identity và cấp permit có hạn 60 giây trước bind.
    /// </summary>
    /// <param name="parameters">JSON object containing positive <c>processId</c> and nonzero <c>hwnd</c>. Object JSON chứa <c>processId</c> dương và <c>hwnd</c> khác không.</param>
    /// <param name="ct">Token used to cancel inspection. Token để hủy inspection.</param>
    /// <returns>A JSON object containing only the nonzero random <c>permit</c> GUID. Object JSON chỉ chứa GUID <c>permit</c> ngẫu nhiên khác không.</returns>
    /// <exception cref="RpcMethodException">Invalid parameters return -32602; denied identity or duplicate active sessions return -32603 with <c>capture-error:consent-denied</c>. Tham số sai trả -32602; identity bị từ chối hoặc session trùng trả -32603 với <c>capture-error:consent-denied</c>.</exception>
    public async Task<JsonNode?> AuthorizeAsync(JsonNode? parameters, CancellationToken ct)
    {
        HookTarget target = ReadTarget(parameters);
        HookProcessInspection? inspection = null;
        try
        {
            inspection = await _inspector.InspectForInjectionAsync(target.ProcessId, target.Hwnd, ct).ConfigureAwait(false);
            HookProcessIdentity identity = ValidateIdentity(inspection.Identity, target);
            lock (_gate)
            {
                ThrowIfDisposed();
                if (HasActiveSession(target.ProcessId, except: null))
                    throw Denied("an active hook session already exists for this process.");

                DateTimeOffset issuedAt = _clock.GetUtcNow().ToUniversalTime();
                Guid permitId;
                do { permitId = Guid.NewGuid(); }
                while (permitId == Guid.Empty || _permits.ContainsKey(permitId));

                var permit = new HookConsentPermit(
                    permitId, identity, identity.ExecutablePath.ToUpperInvariant(),
                    issuedAt, inspection.TakeProcessLease());
                _permits.Add(permitId, permit);
                return new JsonObject { ["permit"] = permitId.ToString() };
            }
        }
        catch (HookCaptureException ex)
        {
            throw ConsentRpcDenied(ex);
        }
        finally
        {
            inspection?.Dispose();
        }
    }

    /// <summary>
    /// Implements idempotent <c>hook.revoke</c> and invalidates all current and future binding validation.
    /// Cài đặt <c>hook.revoke</c> idempotent và vô hiệu mọi validation binding hiện tại và sau này.
    /// </summary>
    /// <param name="parameters">JSON object containing a nonzero GUID string in <c>permit</c>. Object JSON chứa GUID khác không dạng string trong <c>permit</c>.</param>
    /// <param name="ct">Token checked before revocation. Token được kiểm tra trước khi revoke.</param>
    /// <returns><c>{revoked:true}</c> for a known permit, otherwise <c>{revoked:false}</c>. Trả true cho permit đã biết, ngược lại false.</returns>
    /// <exception cref="RpcMethodException">Thrown with -32602 for a missing, malformed, or zero permit. Ném -32602 khi permit thiếu, sai định dạng hoặc bằng zero.</exception>
    public Task<JsonNode?> RevokeAsync(JsonNode? parameters, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Guid permitId = ReadPermit(parameters);
        IHookProcessLease? unboundLease = null;
        bool revoked;
        lock (_gate)
        {
            if (_permits.TryGetValue(permitId, out HookConsentPermit? permit))
            {
                revoked = true;
                if (!permit.Bound && !permit.Revoked)
                    unboundLease = permit.TakeProcessLease();
                permit.Revoked = true;
            }
            else
            {
                revoked = false;
            }
        }
        unboundLease?.Dispose();
        return Task.FromResult<JsonNode?>(new JsonObject { ["revoked"] = revoked });
    }

    internal async Task<HookPermitBinding> BindAsync(
        HookTarget target, Guid permitId, CancellationToken ct)
    {
        if (permitId == Guid.Empty)
            throw Denied("permit is malformed.");

        HookConsentPermit permit;
        IHookProcessLease? denialLease = null;
        string? denial = null;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_permits.TryGetValue(permitId, out permit!))
                throw Denied("permit is unknown or has already been released.");
            if (permit.Bound)
                throw Denied("permit has already been bound.");

            if (target.ProcessId <= 0 || target.Hwnd == 0)
                denial = "target is malformed.";
            else if (permit.Revoked) denial = "permit has been revoked.";
            else if (target.ProcessId != permit.ProcessId || target.Hwnd != permit.Hwnd)
                denial = "target does not match the permit.";
            else if (_clock.GetUtcNow() >= permit.ExpiresAtUtc)
                denial = "permit expired before binding.";
            else if (HasActiveSession(target.ProcessId, permit))
                denial = "an active hook session already exists for this process.";
            else if (permit.ProcessLease is null || permit.ProcessLease.HasExited)
                denial = "authorized process has exited.";

            if (denial is not null)
            {
                _permits.Remove(permitId);
                denialLease = permit.TakeProcessLease();
            }
            else
            {
                // Claim before awaiting identity I/O so a second bind cannot race this one.
                permit.Bound = true;
            }
        }

        denialLease?.Dispose();
        if (denial is not null) throw Denied(denial);

        HookProcessInspection? current = null;
        try
        {
            current = await _inspector.InspectAsync(target.ProcessId, target.Hwnd, ct).ConfigureAwait(false);
            ValidateIdentity(current.Identity, target);
            lock (_gate)
            {
                ThrowIfDisposed();
                if (!_permits.TryGetValue(permitId, out HookConsentPermit? found) || !ReferenceEquals(found, permit))
                    throw Denied("permit was released during binding.");
                if (permit.Revoked) throw Denied("permit has been revoked.");
                if (permit.ProcessLease is null || permit.ProcessLease.HasExited)
                    throw Denied("authorized process has exited.");
                if (!IdentityMatches(permit, current.Identity))
                    throw Denied("current process identity does not match the permit.");

                var binding = new HookPermitBinding(this, permit, permit.TakeProcessLease()!);
                _bindings.Add(binding);
                return binding;
            }
        }
        catch
        {
            ReleaseClaim(permit);
            throw;
        }
        finally
        {
            current?.Dispose();
        }
    }

    internal async Task ValidateBoundAsync(HookPermitBinding binding, CancellationToken ct)
    {
        HookConsentPermit permit = binding.Permit;
        string? denial;
        lock (_gate) denial = BindingDenial(binding);
        if (denial is not null)
        {
            binding.Dispose();
            throw Denied(denial);
        }

        HookProcessInspection? current = null;
        try
        {
            var target = new HookTarget(permit.ProcessId, permit.Hwnd);
            current = await _inspector.InspectAsync(target.ProcessId, target.Hwnd, ct).ConfigureAwait(false);
            ValidateIdentity(current.Identity, target);
            lock (_gate)
            {
                string? currentDenial = BindingDenial(binding);
                if (currentDenial is not null) throw Denied(currentDenial);
                if (!IdentityMatches(permit, current.Identity))
                    throw Denied("current process identity does not match the bound permit.");
            }
        }
        catch
        {
            binding.Dispose();
            throw;
        }
        finally
        {
            current?.Dispose();
        }
    }

    /// <summary>
    /// Binds a single-use permit to a prepared hook source without starting capture or injecting.
    /// Bind permit dùng một lần vào hook source đã chuẩn bị mà không start capture hoặc inject.
    /// </summary>
    /// <param name="target">Authorized process and window. Process và cửa sổ đã được cấp phép.</param>
    /// <param name="permitId">Nonzero permit returned by <c>hook.authorize</c>. Permit khác zero do <c>hook.authorize</c> trả về.</param>
    /// <param name="captureFps">Native capture cadence in frames per second (1–60). Nhịp capture native theo khung hình/giây (1–60).</param>
    /// <param name="ct">Token used to cancel binding. Token để hủy binding.</param>
    /// <returns>The unstarted source owning the bound permit. Source chưa start và sở hữu permit đã bind.</returns>
    /// <exception cref="HookCaptureException">The permit or current identity is denied. Permit hoặc identity hiện tại bị từ chối.</exception>
    public async Task<ICaptureSource> PrepareSourceAsync(
        HookTarget target, Guid permitId, int captureFps, CancellationToken ct)
    {
        HookPermitBinding binding = await BindAsync(target, permitId, ct).ConfigureAwait(false);
        try
        {
            IHookInjector injector = Injector ?? throw Denied("hook injection is unavailable.");
            return new HookCaptureSource(binding, injector,
                static (hookTarget, fps) => new HookSharedMemory(hookTarget, fps), new HookCaptureTiming(), captureFps);
        }
        catch
        {
            binding.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Revokes all permits and releases every process handle owned by this manager.
    /// Thu hồi mọi permit và giải phóng mọi process handle do manager sở hữu.
    /// </summary>
    public void Dispose()
    {
        List<IHookProcessLease> leases = [];
        HookPermitBinding[] bindings;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (HookConsentPermit permit in _permits.Values)
            {
                permit.Revoked = true;
                if (permit.TakeProcessLease() is { } lease) leases.Add(lease);
            }
            _permits.Clear();
            bindings = [.. _bindings];
        }
        foreach (HookPermitBinding binding in bindings) binding.Dispose();
        foreach (IHookProcessLease lease in leases) lease.Dispose();
    }

    private string? BindingDenial(HookPermitBinding binding)
    {
        if (_disposed) return "hook session manager has been disposed.";
        if (binding.IsReleased) return "prepared source has been released.";
        HookConsentPermit permit = binding.Permit;
        if (!_permits.TryGetValue(permit.PermitId, out HookConsentPermit? found) || !ReferenceEquals(found, permit))
            return "permit has been released.";
        if (!permit.Bound) return "permit is not bound.";
        if (permit.Revoked) return "permit has been revoked.";
        if (binding.ProcessLease is null || binding.ProcessLease.HasExited)
            return "authorized process has exited.";
        return null;
    }

    private bool HasActiveSession(int processId, HookConsentPermit? except) =>
        _permits.Values.Any(permit => !ReferenceEquals(permit, except)
            && permit.Bound && !permit.Revoked && permit.ProcessId == processId);

    private void ReleaseClaim(HookConsentPermit permit)
    {
        IHookProcessLease? lease = null;
        lock (_gate)
        {
            if (_permits.TryGetValue(permit.PermitId, out HookConsentPermit? found)
                && ReferenceEquals(found, permit))
            {
                _permits.Remove(permit.PermitId);
                lease = permit.TakeProcessLease();
            }
        }
        lease?.Dispose();
    }

    internal void Release(HookPermitBinding binding, IHookProcessLease? lease)
    {
        lock (_gate)
        {
            _bindings.Remove(binding);
            if (_permits.TryGetValue(binding.Permit.PermitId, out HookConsentPermit? permit)
                && ReferenceEquals(permit, binding.Permit))
            {
                _permits.Remove(permit.PermitId);
            }
        }
        lease?.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw Denied("hook session manager has been disposed.");
    }

    private static HookTarget ReadTarget(JsonNode? parameters)
    {
        if (parameters is not JsonObject obj
            || obj["processId"] is not JsonValue pidNode
            || pidNode.GetValueKind() != JsonValueKind.Number
            || !pidNode.TryGetValue(out int processId)
            || processId <= 0)
        {
            throw InvalidTargetParams();
        }
        return new HookTarget(processId, ReadHwnd(parameters));
    }

    private static nint ReadHwnd(JsonNode? parameters)
    {
        if (parameters is not JsonObject obj
            || obj["hwnd"] is not JsonValue hwndNode
            || hwndNode.GetValueKind() != JsonValueKind.String
            || !hwndNode.TryGetValue(out string? text))
        {
            throw InvalidTargetParams();
        }
        try
        {
            nint hwnd = CaptureCommands.ParseHwnd(text);
            if (hwnd == 0) throw InvalidTargetParams();
            return hwnd;
        }
        catch (FormatException ex)
        {
            throw new RpcMethodException(RpcErrorCodes.InvalidParams, ex.Message);
        }
    }

    private static Guid ReadPermit(JsonNode? parameters)
    {
        if (parameters is JsonObject obj
            && obj["permit"] is JsonValue node
            && node.GetValueKind() == JsonValueKind.String
            && node.TryGetValue(out string? text)
            && Guid.TryParse(text, out Guid permitId)
            && permitId != Guid.Empty)
        {
            return permitId;
        }
        throw new RpcMethodException(RpcErrorCodes.InvalidParams,
            "missing or invalid 'permit' (nonzero GUID string).");
    }

    private static HookProcessIdentity NormalizeIdentity(HookProcessIdentity identity)
    {
        HookTarget target = new(identity.ProcessId, identity.Hwnd);
        return ValidateIdentity(identity, target);
    }

    private static HookProcessIdentity ValidateIdentity(HookProcessIdentity identity, HookTarget target)
    {
        if (identity.ProcessId <= 0 || identity.Hwnd == 0
            || identity.ProcessId != target.ProcessId || identity.Hwnd != target.Hwnd)
        {
            throw Denied("inspected PID/HWND does not match the requested target.");
        }
        if (string.IsNullOrWhiteSpace(identity.DisplayName))
            throw Denied("process display name is empty.");
        if (identity.Sha256 is not { Length: 64 }
            || identity.Sha256.Any(c => c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))))
        {
            throw Denied("process SHA-256 is not 64 lowercase hexadecimal characters.");
        }

        try
        {
            if (!Path.IsPathFullyQualified(identity.ExecutablePath))
                throw Denied("process executable path is not absolute.");
            return identity with { ExecutablePath = Path.GetFullPath(identity.ExecutablePath) };
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw Denied($"process executable path is invalid: {ex.Message}", ex);
        }
    }

    private static bool IdentityMatches(HookConsentPermit permit, HookProcessIdentity identity) =>
        permit.ProcessId == identity.ProcessId
        && permit.Hwnd == identity.Hwnd
        && permit.PathKey == Path.GetFullPath(identity.ExecutablePath).ToUpperInvariant()
        && permit.Sha256 == identity.Sha256;

    private static string FormatHwnd(nint hwnd) => $"0x{hwnd:X16}";

    private static RpcMethodException InvalidTargetParams() => new(RpcErrorCodes.InvalidParams,
        "expected positive integer 'processId' where required and nonzero 'hwnd' (0xHEX or decimal).");

    private static HookCaptureException Denied(string message, Exception? inner = null) =>
        new("consent-denied", message, inner);

    private static RpcMethodException ConsentRpcDenied(HookCaptureException ex) =>
        new(RpcErrorCodes.InternalError, $"capture-error:consent-denied: {ex.Message}");
}

internal sealed class HookPermitBinding : IDisposable
{
    private readonly HookSessionManager _owner;
    private IHookProcessLease? _processLease;
    private int _released;

    internal HookPermitBinding(
        HookSessionManager owner, HookConsentPermit permit, IHookProcessLease processLease)
    {
        _owner = owner;
        Permit = permit;
        _processLease = processLease;
    }

    public HookConsentPermit Permit { get; }
    public bool IsReleased => Volatile.Read(ref _released) != 0;
    internal IHookProcessLease? ProcessLease => _processLease;

    public Task ValidateAsync(CancellationToken ct) => _owner.ValidateBoundAsync(this, ct);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        _owner.Release(this, Interlocked.Exchange(ref _processLease, null));
    }
}
