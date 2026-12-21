using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using ReTran.Core.Capture;
using ReTran.Core.Capture.Hook;
using ReTran.Core.JsonRpc;

namespace RetranCore.Tests.Hook;

public sealed class HookSessionManagerTests
{
    private const int ProcessId = 1234;
    private static readonly nint Hwnd = 0x10A3C;
    private const string ExecutablePath = @"C:\Games\Fixture\d3d11_fixture.exe";
    private const string Sha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Inspect_DoesNotInject()
    {
        var h = new Harness();

        JsonNode result = (await h.Manager.InspectAsync(
            new JsonObject { ["hwnd"] = "0x0000000000010A3C" }, Ct))!;

        Assert.Equal(ProcessId, result["processId"]!.GetValue<int>());
        Assert.Equal("0x0000000000010A3C", result["hwnd"]!.GetValue<string>());
        Assert.Equal(ExecutablePath, result["path"]!.GetValue<string>());
        Assert.Equal(Sha256, result["sha256"]!.GetValue<string>());
        Assert.Equal("d3d11_fixture.exe", result["displayName"]!.GetValue<string>());
        Assert.Equal(1, h.Inspector.ReadOnlyCallCount);
        Assert.Equal(0, h.Inspector.InjectionCallCount);
        AssertNoSideEffects(h);
    }

    [Fact]
    public async Task Authorize_DoesNotInjectOrMutateOcr()
    {
        var h = new Harness();

        Guid permit = await AuthorizeAsync(h);

        Assert.NotEqual(Guid.Empty, permit);
        Assert.Equal(1, h.Inspector.InjectionCallCount);
        Assert.Equal(0, h.Inspector.ReadOnlyCallCount);
        AssertNoSideEffects(h);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-window")]
    [InlineData("0x0")]
    [InlineData("0")]
    public async Task Inspect_InvalidHwnd_IsInvalidParams(string? hwnd)
    {
        var h = new Harness();
        var parameters = new JsonObject();
        if (hwnd is not null) parameters["hwnd"] = hwnd;

        RpcMethodException ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => h.Manager.InspectAsync(parameters, Ct));

        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
        AssertNoSideEffects(h);
    }

    [Theory]
    [InlineData(0, "0x10A3C")]
    [InlineData(-1, "0x10A3C")]
    [InlineData(ProcessId, "0x0")]
    [InlineData(ProcessId, "bad")]
    public async Task Authorize_InvalidPidOrHwnd_IsInvalidParams(int processId, string hwnd)
    {
        var h = new Harness();

        RpcMethodException ex = await Assert.ThrowsAsync<RpcMethodException>(() =>
            h.Manager.AuthorizeAsync(new JsonObject
            {
                ["processId"] = processId,
                ["hwnd"] = hwnd,
            }, Ct));

        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
        AssertNoSideEffects(h);
    }

    [Fact]
    public async Task Inspect_DeadOrMismatchedProcess_FailsWithoutInjection()
    {
        var h = new Harness();
        h.Inspector.Failure = ConsentDenied("process exited or HWND ownership changed");

        RpcMethodException ex = await Assert.ThrowsAsync<RpcMethodException>(() =>
            h.Manager.InspectAsync(new JsonObject { ["hwnd"] = "0x10A3C" }, Ct));

        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.StartsWith("hook-inspect-failed: ", ex.Message, StringComparison.Ordinal);
        AssertNoSideEffects(h);
    }

    [Theory]
    [InlineData("unsupported process architecture")]
    [InlineData("process access denied")]
    public async Task Authorize_ArchitectureOrAccessFailure_Denies(string reason)
    {
        var h = new Harness();
        h.Inspector.Failure = ConsentDenied(reason);

        RpcMethodException ex = await Assert.ThrowsAsync<RpcMethodException>(() =>
            AuthorizeAsync(h));

        AssertConsentDenied(ex, h);
    }

    [Fact]
    public async Task AuthorizeAndRevoke_UseExactWireShapesAndPermitLifetime()
    {
        var h = new Harness();
        JsonNode authorized = (await h.Manager.AuthorizeAsync(AuthorizeParameters(), Ct))!;
        KeyValuePair<string, JsonNode?> property = Assert.Single(authorized.AsObject());
        Assert.Equal("permit", property.Key);
        Assert.True(Guid.TryParse(property.Value!.GetValue<string>(), out Guid permit));
        Assert.NotEqual(Guid.Empty, permit);

        HookPermitBinding binding = await h.Manager.BindAsync(Target(), permit, Ct);
        Assert.Equal(permit, binding.Permit.PermitId);
        Assert.Equal(ProcessId, binding.Permit.ProcessId);
        Assert.Equal(Hwnd, binding.Permit.Hwnd);
        Assert.Equal(ExecutablePath.ToUpperInvariant(), binding.Permit.PathKey);
        Assert.Equal(Sha256, binding.Permit.Sha256);
        Assert.Equal(h.Clock.GetUtcNow(), binding.Permit.IssuedAtUtc);
        Assert.Equal(h.Clock.GetUtcNow().AddSeconds(60), binding.Permit.ExpiresAtUtc);
        Assert.True(binding.Permit.Bound);
        Assert.False(binding.Permit.Revoked);

        JsonNode revoked = (await h.Manager.RevokeAsync(
            new JsonObject { ["permit"] = permit.ToString() }, Ct))!;
        Assert.Equal("{\"revoked\":true}", revoked.ToJsonString());
        JsonNode revokedAgain = (await h.Manager.RevokeAsync(
            new JsonObject { ["permit"] = permit.ToString() }, Ct))!;
        Assert.Equal("{\"revoked\":true}", revokedAgain.ToJsonString());
        JsonNode unknown = (await h.Manager.RevokeAsync(
            new JsonObject { ["permit"] = Guid.NewGuid().ToString() }, Ct))!;
        Assert.Equal("{\"revoked\":false}", unknown.ToJsonString());
        AssertNoSideEffects(h);
        binding.Dispose();
    }

    [Fact]
    public async Task BindAfter60Seconds_Denies()
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        h.Clock.Advance(TimeSpan.FromSeconds(60));

        HookCaptureException ex = await AssertBindDenied(h, Target(), permit);

        Assert.Equal("consent-denied", ex.Reason);
        Assert.Equal(1, h.Inspector.Leases[0].DisposeCount);
    }

    [Fact]
    public async Task BoundPermit_DoesNotExpireDuringSession()
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        h.Clock.Advance(TimeSpan.FromSeconds(59));
        HookPermitBinding binding = await h.Manager.BindAsync(Target(), permit, Ct);

        h.Clock.Advance(TimeSpan.FromDays(30));
        await binding.ValidateAsync(Ct);

        Assert.True(binding.Permit.Bound);
        Assert.False(binding.Permit.Revoked);
        AssertNoSideEffects(h);
        binding.Dispose();
    }

    [Fact]
    public async Task DuplicateBind_DeniesWithoutReleasingFirstBinding()
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        HookPermitBinding binding = await h.Manager.BindAsync(Target(), permit, Ct);

        await AssertBindDenied(h, Target(), permit);

        Assert.Equal(0, h.Inspector.Leases[0].DisposeCount);
        await binding.ValidateAsync(Ct);
        binding.Dispose();
    }

    [Theory]
    [InlineData(0, 0x10A3C)]
    [InlineData(ProcessId, 0)]
    public async Task DuplicateBind_MalformedTarget_DeniesWithoutReleasingValidBinding(
        int processId, int hwnd)
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        HookPermitBinding binding = await h.Manager.BindAsync(Target(), permit, Ct);

        await AssertBindDenied(h, new HookTarget(processId, hwnd), permit);

        Assert.Equal(0, h.Inspector.Leases[0].DisposeCount);
        await binding.ValidateAsync(Ct);
        Assert.False(binding.IsReleased);
        Assert.Equal(0, h.Inspector.Leases[0].DisposeCount);
        binding.Dispose();
    }

    [Fact]
    public async Task ConcurrentBind_OnlyOneClaimSucceeds()
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        var pendingInspection = new TaskCompletionSource<HookProcessInspection>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        h.Inspector.PendingInspection = pendingInspection;

        Task<HookPermitBinding> bindA = h.Manager.BindAsync(Target(), permit, Ct);
        Assert.False(bindA.IsCompleted);
        Assert.Equal(2, h.Inspector.CallCount);
        Task<HookPermitBinding> bindB = h.Manager.BindAsync(Target(), permit, Ct);
        HookCaptureException ex = await Assert.ThrowsAsync<HookCaptureException>(() => bindB);
        Assert.Equal("consent-denied", ex.Reason);

        pendingInspection.SetResult(h.Inspector.CreateInspection());
        HookPermitBinding binding = await bindA;

        Assert.Equal(0, h.Inspector.Leases[0].DisposeCount);
        await binding.ValidateAsync(Ct);
        Assert.False(binding.IsReleased);
        Assert.Equal(0, h.Inspector.Leases[0].DisposeCount);
        AssertNoSideEffects(h);
        binding.Dispose();
    }

    [Fact]
    public void ProcessLease_ActualExitCode259_SignaledHandleMeansExited()
    {
        using Process process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = "/c exit 259",
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        using var handle = new SafeProcessHandle(process.Handle, ownsHandle: false);
        using IHookProcessLease lease = CreateWin32ProcessLease(handle);

        Assert.True(process.WaitForExit(10_000), "child process did not exit within 10 seconds");
        Assert.Equal(259, process.ExitCode);
        Assert.True(lease.HasExited);
    }

    [Fact]
    public void ProcessLease_ActiveProcess_WaitTimeoutMeansAlive()
    {
        using Process process = Process.GetCurrentProcess();
        using var handle = new SafeProcessHandle(process.Handle, ownsHandle: false);
        using IHookProcessLease lease = CreateWin32ProcessLease(handle);

        Assert.False(lease.HasExited);
    }

    [Theory]
    [InlineData("path")]
    [InlineData("hash")]
    public async Task Bind_IdentityMismatch_Denies(string changedField)
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        h.Inspector.Identity = changedField == "path"
            ? h.Inspector.Identity with { ExecutablePath = @"C:\Games\Fixture\updated.exe" }
            : h.Inspector.Identity with { Sha256 = new string('f', 64) };

        await AssertBindDenied(h, Target(), permit);

        Assert.Equal(1, h.Inspector.Leases[0].DisposeCount);
    }

    [Fact]
    public async Task Bind_TargetMismatch_DeniesBeforeInspection()
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        int calls = h.Inspector.CallCount;

        await AssertBindDenied(h, new HookTarget(ProcessId, Hwnd + 1), permit);

        Assert.Equal(calls, h.Inspector.CallCount);
        Assert.Equal(1, h.Inspector.Leases[0].DisposeCount);
    }

    [Fact]
    public async Task Bind_DeadPidOrPidReuse_Denies()
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        h.Inspector.Leases[0].HasExited = true;

        await AssertBindDenied(h, Target(), permit);

        Assert.Equal(1, h.Inspector.CallCount);
        Assert.Equal(1, h.Inspector.Leases[0].DisposeCount);
    }

    [Fact]
    public async Task BoundValidation_DeadPid_DeniesAndReleases()
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        HookPermitBinding binding = await h.Manager.BindAsync(Target(), permit, Ct);
        h.Inspector.Leases[0].HasExited = true;

        HookCaptureException ex = await Assert.ThrowsAsync<HookCaptureException>(
            () => binding.ValidateAsync(Ct));

        Assert.Equal("consent-denied", ex.Reason);
        Assert.Equal(1, h.Inspector.Leases[0].DisposeCount);
        AssertNoSideEffects(h);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Revoke_MalformedPermit_IsInvalidParams(string? permit)
    {
        var h = new Harness();
        var parameters = new JsonObject();
        if (permit is not null) parameters["permit"] = permit;

        RpcMethodException ex = await Assert.ThrowsAsync<RpcMethodException>(
            () => h.Manager.RevokeAsync(parameters, Ct));

        Assert.Equal(RpcErrorCodes.InvalidParams, ex.Code);
        AssertNoSideEffects(h);
    }

    [Fact]
    public async Task Bind_MalformedOrUnknownPermit_Denies()
    {
        var h = new Harness();

        await AssertBindDenied(h, Target(), Guid.Empty);
        await AssertBindDenied(h, Target(), Guid.NewGuid());
    }

    [Fact]
    public async Task RevokeBeforeBind_DeniesAndReleasesProcessHandle()
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        await h.Manager.RevokeAsync(new JsonObject { ["permit"] = permit.ToString() }, Ct);

        await AssertBindDenied(h, Target(), permit);

        Assert.Equal(1, h.Inspector.Leases[0].DisposeCount);
    }

    [Fact]
    public async Task RevokeBoundPermit_ValidationDenies()
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        HookPermitBinding binding = await h.Manager.BindAsync(Target(), permit, Ct);
        await h.Manager.RevokeAsync(new JsonObject { ["permit"] = permit.ToString() }, Ct);

        HookCaptureException ex = await Assert.ThrowsAsync<HookCaptureException>(
            () => binding.ValidateAsync(Ct));

        Assert.Equal("consent-denied", ex.Reason);
        Assert.True(binding.Permit.Revoked);
        Assert.Equal(1, h.Inspector.Leases[0].DisposeCount);
        AssertNoSideEffects(h);
    }

    [Fact]
    public async Task ReleasedPermit_CannotBeReusedOrRevoked()
    {
        var h = new Harness();
        Guid permit = await AuthorizeAsync(h);
        HookPermitBinding binding = await h.Manager.BindAsync(Target(), permit, Ct);
        binding.Dispose();

        await AssertBindDenied(h, Target(), permit);
        JsonNode revoked = (await h.Manager.RevokeAsync(
            new JsonObject { ["permit"] = permit.ToString() }, Ct))!;
        Assert.False(revoked["revoked"]!.GetValue<bool>());
        Assert.Equal(1, h.Inspector.Leases[0].DisposeCount);
    }

    [Fact]
    public async Task Authorize_DuplicateActiveSession_Denies()
    {
        var h = new Harness();
        Guid first = await AuthorizeAsync(h);
        HookPermitBinding binding = await h.Manager.BindAsync(Target(), first, Ct);

        RpcMethodException ex = await Assert.ThrowsAsync<RpcMethodException>(() => AuthorizeAsync(h));

        AssertConsentDenied(ex, h);
        binding.Dispose();
    }

    private static HookTarget Target() => new(ProcessId, Hwnd);

    private static JsonObject AuthorizeParameters() => new()
    {
        ["processId"] = ProcessId,
        ["hwnd"] = "0x0000000000010A3C",
    };

    private static async Task<Guid> AuthorizeAsync(Harness h)
    {
        JsonNode result = (await h.Manager.AuthorizeAsync(AuthorizeParameters(), Ct))!;
        return Guid.Parse(result["permit"]!.GetValue<string>());
    }

    private static HookCaptureException ConsentDenied(string message) => new("consent-denied", message);

    private static IHookProcessLease CreateWin32ProcessLease(SafeProcessHandle handle)
    {
        Type leaseType = typeof(HookProcessInspector).GetNestedType(
            "Win32HookProcessLease", BindingFlags.NonPublic)!;
        return (IHookProcessLease)Activator.CreateInstance(
            leaseType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null, args: [handle], culture: null)!;
    }

    private static async Task<HookCaptureException> AssertBindDenied(
        Harness h, HookTarget target, Guid permit)
    {
        HookCaptureException ex = await Assert.ThrowsAsync<HookCaptureException>(
            () => h.Manager.BindAsync(target, permit, Ct));
        Assert.Equal("consent-denied", ex.Reason);
        AssertNoSideEffects(h);
        return ex;
    }

    private static void AssertConsentDenied(RpcMethodException ex, Harness h)
    {
        Assert.Equal(RpcErrorCodes.InternalError, ex.Code);
        Assert.StartsWith("capture-error:consent-denied", ex.Message, StringComparison.Ordinal);
        AssertNoSideEffects(h);
    }

    private static void AssertNoSideEffects(Harness h)
    {
        Assert.Equal(0, h.Injector.CallCount);
        Assert.Equal(0, h.Inspector.NestedConsentCallCount);
        Assert.Equal(0, h.Inspector.OcrMutationCount);
    }

    private sealed class Harness
    {
        public Harness()
        {
            Clock = new FakeClock(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            Inspector = new FakeProcessInspector();
            Injector = new FakeInjector();
            Manager = new HookSessionManager(Inspector, Injector, Clock);
        }

        public FakeClock Clock { get; }
        public FakeProcessInspector Inspector { get; }
        public FakeInjector Injector { get; }
        public HookSessionManager Manager { get; }
    }

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeProcessInspector : IHookProcessInspector
    {
        private readonly object _gate = new();
        public HookProcessIdentity Identity { get; set; } = new(
            ProcessId, Hwnd, ExecutablePath, Sha256, "d3d11_fixture.exe");
        public Exception? Failure { get; set; }
        public TaskCompletionSource<HookProcessInspection>? PendingInspection { get; set; }
        public int CallCount { get; private set; }
        public int ReadOnlyCallCount { get; private set; }
        public int InjectionCallCount { get; private set; }
        public int NestedConsentCallCount { get; private set; }
        public int OcrMutationCount { get; private set; }
        public List<FakeProcessLease> Leases { get; } = [];

        public Task<HookProcessInspection> InspectAsync(
            int processId, nint hwnd, CancellationToken ct)
        {
            ReadOnlyCallCount++;
            return InspectCore(processId, hwnd, ct);
        }

        public Task<HookProcessInspection> InspectForInjectionAsync(
            int processId, nint hwnd, CancellationToken ct)
        {
            InjectionCallCount++;
            return InspectCore(processId, hwnd, ct);
        }

        private Task<HookProcessInspection> InspectCore(
            int processId, nint hwnd, CancellationToken ct)
        {
            lock (_gate)
            {
                CallCount++;
                if (Failure is not null) throw Failure;
                if (PendingInspection is { } pending)
                {
                    PendingInspection = null;
                    return pending.Task;
                }
                return Task.FromResult(CreateInspectionUnderLock());
            }
        }

        public HookProcessInspection CreateInspection()
        {
            lock (_gate) return CreateInspectionUnderLock();
        }

        private HookProcessInspection CreateInspectionUnderLock()
        {
            var lease = new FakeProcessLease();
            Leases.Add(lease);
            return new HookProcessInspection(Identity, lease);
        }

        // Test tripwires: production has no consent or OCR dependency through which to alter these.
        public void RequestNestedConsent() => NestedConsentCallCount++;
        public void MutateOcr() => OcrMutationCount++;
    }

    private sealed class FakeProcessLease : IHookProcessLease
    {
        private static int _nextHandle = 2000;
        public SafeProcessHandle Handle { get; } =
            new((nint)Interlocked.Increment(ref _nextHandle), ownsHandle: false);
        public bool HasExited { get; set; }
        public int DisposeCount { get; private set; }
        public void Dispose() => DisposeCount++;
    }

    private sealed class FakeInjector : IHookInjector
    {
        public int CallCount { get; private set; }
        public void Inject(HookPermitBinding binding) => CallCount++;
    }
}
