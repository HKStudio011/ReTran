using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ReTran.Core.Capture;
using ReTran.Core.Capture.Hook;
using ReTran.Core.JsonRpc;
using ReTran.Core.OcrClient;
using ReTran.Core.Serve;
using ReTran.Core.Translate;
using ReTran_App;
using ReTran_App.Core;
using ReTran_App.Data;
using ReTran_App.Services;

namespace ReTranHookConsentSmoke;

internal static class Program
{
    private const int ProcessId = 1234;
    private const string HookHwnd = "0x0000000000010A3C";
    private const string HashA = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string HashB = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
    private static readonly nint TargetHwnd = 0x10A3C;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly CancellationToken Ct = CancellationToken.None;

    public static async Task<int> Main(string[] args)
    {
        string directory = Path.GetFullPath(args.Length == 2 && args[0] == "--evidence-directory"
            ? args[1]
            : throw new ArgumentException("Usage: --evidence-directory <local-empty-run-directory>"));
        Directory.CreateDirectory(directory);
        var assertions = new List<AssertionEvidence>();

        await RunCase(directory, assertions, "consent.cancel_no_grant_start_or_injection", 0, 0, async h =>
        {
            HookConsentInfo consent = await h.Service.InspectAsync(HookSource(), Ct);
            string decision = consent.IsAllowed ? "start" : "cancel";
            Require(!consent.IsAllowed && decision == "cancel", "Cancel must leave an unallowed prompt without Start.");
            Require((await h.RowsAsync()).Count == 0, "Cancel created a durable row.");
            Require(h.GrantCount == 0 && h.Peer.Count("core.start") == 0, "Cancel granted or started.");
            return new { decision, durableRows = 0, grantCalls = h.GrantCount, coreStartCalls = 0 };
        });

        await RunCase(directory, assertions, "consent.allow_one_grant_then_inspected_start", 1, 1, async h =>
        {
            HookConsentInfo consent = await h.Service.InspectAsync(HookSource(), Ct);
            Require(!consent.IsAllowed, "Fresh isolated consent unexpectedly started allowed.");
            await h.GrantAsync(consent.Identity);
            await h.Controller.StartAsync(HookSelection(consent.Identity), Ct);

            JsonObject start = h.Peer.LastParameters("core.start")!;
            JsonObject source = start["source"]!.AsObject();
            InjectionRecord injection = h.Injector.Calls.Single();
            var rows = await h.RowsAsync();
            Require(h.GrantCount == 1 && rows.Count == 1 && rows[0].Enabled,
                "Allow did not perform exactly one durable grant.");
            Require(source["processId"]!.GetValue<int>() == consent.Identity.ProcessId
                && source["hwnd"]!.GetValue<string>() == consent.Identity.HwndHex
                && source["permit"]!.GetValue<string>() == injection.PermitId.ToString()
                && injection.ProcessId == consent.Identity.ProcessId
                && injection.Hwnd == consent.Identity.HwndHex
                && injection.PathKey == consent.Identity.ExecutablePath.ToUpperInvariant()
                && injection.Sha256 == consent.Identity.Sha256,
                "Start did not use the inspected identity and its permit.");
            Require(h.Peer.Count("hook.authorize") == 1, "Allow did not issue exactly one permit.");
            return new
            {
                grantCalls = h.GrantCount,
                inspectedIdentity = consent.Identity,
                coreStartSource = source.DeepClone(),
                intendedFakeInjection = injection,
                durableRows = rows.Count,
            };
        });

        await RunCase(directory, assertions, "consent.changed_hash_requires_new_grant", 0, 0, async h =>
        {
            HookConsentInfo original = await h.Service.InspectAsync(HookSource(), Ct);
            await h.GrantAsync(original.Identity);
            h.Inspector.Identity = h.Inspector.Identity with { Sha256 = HashB };
            HookConsentInfo changed = await h.Service.InspectAsync(HookSource(), Ct);
            string decision = changed.IsAllowed ? "start" : "consent-required";
            if (changed.IsAllowed) await h.Controller.StartAsync(HookSelection(changed.Identity), Ct);
            var rows = await h.RowsAsync();
            Require(decision == "consent-required" && !changed.IsAllowed && changed.Identity.Sha256 == HashB,
                "Changed hash did not require consent again.");
            Require(rows.Count == 1 && rows[0].Sha256 == HashA, "Changed hash silently rewrote durable consent.");
            return new { decision, originalHash = HashA, inspectedHash = changed.Identity.Sha256,
                durableHash = rows[0].Sha256, startSuppressed = true };
        });

        await RunCase(directory, assertions, "permit.wrong_pid_denied_zero_injection", 0, 0, async h =>
        {
            Guid permit = await AuthorizeAsync(h);
            object denial = await DenyCoreStartAsync(h, CoreHookSource(ProcessId + 1, HookHwnd, permit.ToString()));
            return new { permit, denial };
        });

        await RunCase(directory, assertions, "permit.wrong_hwnd_denied_zero_injection", 0, 0, async h =>
        {
            Guid permit = await AuthorizeAsync(h);
            object denial = await DenyCoreStartAsync(h,
                CoreHookSource(ProcessId, "0x0000000000010A3D", permit.ToString()));
            return new { permit, denial };
        });

        await RunCase(directory, assertions, "permit.malformed_denied_zero_injection", 0, 0, async h =>
        {
            object denial = await DenyCoreStartAsync(h, CoreHookSource(ProcessId, HookHwnd, "not-a-guid"));
            return new { malformedPermit = "not-a-guid", denial };
        });

        await RunCase(directory, assertions, "permit.missing_denied_zero_injection", 0, 0, async h =>
        {
            object denial = await DenyCoreStartAsync(h,
                CoreHookSource(ProcessId, HookHwnd, null, includePermit: false));
            return new { permitMissing = true, denial };
        });

        await RunCase(directory, assertions, "permit.expired_denied_zero_injection", 0, 0, async h =>
        {
            Guid permit = await AuthorizeAsync(h);
            h.Clock.Advance(TimeSpan.FromSeconds(60));
            object denial = await DenyCoreStartAsync(h, CoreHookSource(ProcessId, HookHwnd, permit.ToString()));
            return new { permit, advancedSeconds = 60, denial };
        });

        await RunCase(directory, assertions, "permit.already_used_denied_zero_injection", 0, 0, async h =>
        {
            Guid permit = await AuthorizeAsync(h);
            using HookPermitBinding binding = await h.Manager.BindAsync(Target(), permit, Ct);
            object denial = await DenyCoreStartAsync(h, CoreHookSource(ProcessId, HookHwnd, permit.ToString()));
            return new { permit, firstBindInjected = false, secondBindDenied = denial };
        });

        await RunCase(directory, assertions, "revoke.active_disables_stops_and_denies_next_start", 1, 1, async h =>
        {
            await GrantAndStartAsync(h);
            bool? disabledAtCoreRevoke = null;
            h.Peer.BeforeReply = async (method, _) =>
            {
                if (method == "hook.revoke")
                    disabledAtCoreRevoke = !await h.Allowlist.IsAllowedAsync(h.HookPath, HashA, Ct);
            };
            int beforeRevoke = h.Injector.CallCount;
            await h.Service.RevokeAsync(h.HookPath, Ct);
            int afterRevoke = h.Injector.CallCount;
            var rows = await h.RowsAsync();
            string[] methods = h.Peer.MethodNames;
            Require(disabledAtCoreRevoke == true, "Core revoke ran before durable disable.");
            Require(Array.IndexOf(methods, "hook.revoke") >= 0
                && Array.IndexOf(methods, "hook.revoke") < Array.LastIndexOf(methods, "core.stop"),
                "Active revoke did not revoke before core.stop.");
            Require(!h.Controller.IsRunning && h.Controller.ActiveSource is null
                && rows.Count == 1 && !rows[0].Enabled && beforeRevoke == afterRevoke,
                "Active revoke did not disable and stop without new injection.");
            object nextStart = await ExpectNextStartDeniedAsync(h);
            return new { disabledAtCoreRevoke, activeSessionStopped = true,
                revokeInjectorDelta = afterRevoke - beforeRevoke, durableEnabled = rows[0].Enabled, nextStart };
        });

        await RunCase(directory, assertions, "revoke.pending_cancels_and_denies_next_start", 0, 0, async h =>
        {
            new AppSettingsService(h.SettingsPath).Save(AppSettings.Default with
            {
                Provider = "llm",
                LlmMode = "local",
                LlmActiveModel = "fake-local-only-model",
            });
            HookConsentInfo consent = await h.Service.InspectAsync(HookSource(), Ct);
            await h.GrantAsync(consent.Identity);
            h.Peer.PendingStatus = true;
            bool? disabledAtCleanup = null;
            h.Peer.BeforeReply = async (method, _) =>
            {
                if (method == "llm.server.stop")
                    disabledAtCleanup = !await h.Allowlist.IsAllowedAsync(h.HookPath, HashA, Ct);
            };
            Task start = h.Controller.StartAsync(HookSelection(consent.Identity), Ct);
            await h.Peer.StatusEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await h.Service.RevokeAsync(h.HookPath, Ct);
            Exception startError = await CaptureExceptionAsync(() => start);
            var rows = await h.RowsAsync();
            Require(startError is OperationCanceledException, "Pending Start was not cancelled by revoke.");
            Require(disabledAtCleanup == true && !h.Controller.IsRunning
                && h.Peer.Count("core.start") == 0 && h.Peer.Count("hook.authorize") == 0
                && rows.Count == 1 && !rows[0].Enabled,
                "Pending revoke did not disable and cancel before Core Start.");
            object nextStart = await ExpectNextStartDeniedAsync(h);
            return new { startError = ErrorInfo(startError), disabledAtCleanup,
                pendingStartCancelled = true, coreStartCalls = 0, nextStart };
        });

        await RunCase(directory, assertions, "revoke.cleanup_failure_never_reenables", 1, 1, async h =>
        {
            await GrantAndStartAsync(h);
            h.Peer.FailMethods.Add("hook.revoke");
            Exception error = await CaptureExceptionAsync(() => h.Service.RevokeAsync(h.HookPath, Ct));
            var rows = await h.RowsAsync();
            Require(error is InvalidOperationException && error.Message.Contains("simulated hook.revoke failure"),
                "Cleanup failure was not surfaced.");
            Require(h.Peer.Count("core.stop") == 1 && !h.Controller.IsRunning
                && rows.Count == 1 && !rows[0].Enabled,
                "Cleanup failure re-enabled consent or left the active session running.");
            object nextStart = await ExpectNextStartDeniedAsync(h);
            return new { cleanupError = ErrorInfo(error), durableEnabled = rows[0].Enabled,
                cleanupFailureSurfaced = true, nextStart };
        });

        await RunCase(directory, assertions, "source.screen_start_unchanged_zero_injection", 0, 1, async h =>
        {
            var selection = new SourceSelection(UseWindow: false, Monitor: 2, HwndHex: null);
            await h.Controller.StartAsync(selection, Ct);
            JsonObject source = h.Peer.LastParameters("core.start")!["source"]!.AsObject();
            Require(source["kind"]!.GetValue<string>() == "screen"
                && source["monitor"]!.GetValue<int>() == 2
                && h.Peer.Count("hook.inspect") == 0 && h.Peer.Count("hook.authorize") == 0
                && h.Controller.IsRunning && (await h.RowsAsync()).Count == 0,
                "Screen Start changed its existing contract.");
            return new { selection, coreStartSource = source.DeepClone(), hookCalls = 0 };
        });

        await RunCase(directory, assertions, "source.window_start_unchanged_zero_injection", 0, 1, async h =>
        {
            var selection = new SourceSelection(UseWindow: true, Monitor: 0, HwndHex: HookHwnd, UseHook: false);
            await h.Controller.StartAsync(selection, Ct);
            JsonObject source = h.Peer.LastParameters("core.start")!["source"]!.AsObject();
            Require(source["kind"]!.GetValue<string>() == "window"
                && source["hwnd"]!.GetValue<string>() == HookHwnd
                && h.Peer.Count("hook.inspect") == 0 && h.Peer.Count("hook.authorize") == 0
                && h.Controller.IsRunning && (await h.RowsAsync()).Count == 0,
                "Window Start changed its existing contract.");
            return new { selection, coreStartSource = source.DeepClone(), hookCalls = 0 };
        });

        int unintended = assertions.Sum(a => a.UnexpectedInjectorCalls);
        string status = assertions.All(a => a.Status == "pass") && unintended == 0 ? "PASS" : "FAIL";
        var summary = new
        {
            schema_version = 1,
            status,
            mode = "consent",
            evidence_scope = "FAKE-INJECTION consent UI/service/controller smoke only; not native or exclusive acceptance.",
            fake_injection_only = true,
            native_injection_performed = false,
            native_hook_acceptance = false,
            exclusive_proof = false,
            exclusive_acceptance = false,
            core_process_started = false,
            real_user_database_or_settings_used = false,
            external_providers_used = false,
            screenshots_captured_or_sent = false,
            assertions_passed = assertions.Count(a => a.Status == "pass"),
            assertions_total = assertions.Count,
            unintended_injection_calls = unintended,
            no_unintended_injection = unintended == 0,
            assertions,
            unrun = assertions.Where(a => a.Status == "unrun").Select(a => a.Name).ToArray(),
            evidence_directory = directory,
        };
        WriteJson(Path.Combine(directory, "assertions.json"), assertions);
        WriteJson(Path.Combine(directory, "summary.json"), summary);
        Console.WriteLine($"Hook consent fake-injection smoke: {status}");
        Console.WriteLine($"Evidence: {directory}");
        return status == "PASS" ? 0 : 1;
    }

    private static async Task RunCase(
        string root,
        List<AssertionEvidence> assertions,
        string name,
        int expectedInjectorDelta,
        int expectedCoreStartDelta,
        Func<Harness, Task<object>> body)
    {
        string scenarioDirectory = Path.Combine(root, "scenarios", name);
        Harness? h = null;
        object? caseDetails = null;
        object? error = null;
        JsonNode? durableRows = null;
        int injectorBefore = 0;
        int coreStartBefore = 0;
        try
        {
            h = await Harness.CreateAsync(scenarioDirectory);
            injectorBefore = h.Injector.CallCount;
            coreStartBefore = h.Peer.Count("core.start");
            caseDetails = await body(h);
            durableRows = JsonSerializer.SerializeToNode(await h.RowsAsync(), JsonOptions);
        }
        catch (Exception ex)
        {
            error = ErrorInfo(ex);
        }
        finally
        {
            if (h is not null) await h.DisposeAsync();
        }

        int injectorDelta = (h?.Injector.CallCount ?? 0) - injectorBefore;
        int coreStartDelta = (h?.Peer.Count("core.start") ?? 0) - coreStartBefore;
        int unintended = Math.Max(0, injectorDelta - expectedInjectorDelta);
        bool passed = error is null && injectorDelta == expectedInjectorDelta
            && coreStartDelta == expectedCoreStartDelta && h?.CleanupErrors.Count == 0;
        var details = JsonSerializer.SerializeToNode(new
        {
            scenario = caseDetails,
            error,
            durableRows,
            expectedInjectorDelta,
            actualInjectorDelta = injectorDelta,
            expectedCoreStartDelta,
            actualCoreStartDelta = coreStartDelta,
            unexpectedInjectorCalls = unintended,
            cleanupErrors = h?.CleanupErrors,
            inspectorCalls = h?.Inspector.CallCount ?? 0,
            peerCalls = h?.Peer.Evidence,
            injectorCalls = h?.Injector.Calls,
            fakeInjectorOnly = true,
            nativeInjectorUsed = false,
        }, JsonOptions);
        var assertion = new AssertionEvidence
        {
            Name = name,
            Status = passed ? "pass" : "fail",
            UnexpectedInjectorCalls = unintended,
            Details = details,
        };
        assertions.Add(assertion);
        WriteJson(Path.Combine(scenarioDirectory, "assertion.json"), assertion);
        if (h is not null)
        {
            WriteJson(Path.Combine(scenarioDirectory, "peer-calls.json"), h.Peer.Evidence);
            WriteJson(Path.Combine(scenarioDirectory, "injector-calls.json"), h.Injector.Calls);
            if (durableRows is not null)
                WriteJson(Path.Combine(scenarioDirectory, "durable-consent.json"), durableRows);
        }
    }

    private static async Task<object> DenyCoreStartAsync(Harness h, JsonObject source)
    {
        var sidecar = new ThrowingSidecar();
        var host = new PipelineHost(sidecar, new TranslatorRegistry(), new JsonRpcServer(), new StringWriter(),
            sourceFactory: null, annotator: null, annotatorFps: 10,
            preparedHookFactory: h.Manager.PrepareSourceAsync);
        Exception error;
        try
        {
            error = await CaptureExceptionAsync(() => host.StartAsync(new JsonObject
            {
                ["source"] = source,
                ["translate"] = new JsonObject { ["provider"] = "fake-local-only", ["src"] = "en", ["dst"] = "vi" },
                ["ocrFps"] = 10,
                ["captureFps"] = 10,
            }, Ct));
            Require(IsCoreDenial(error), $"Core permit denial was not typed: {error.Message}");
            Require(sidecar.CallCount == 0, "Denied Core Start reached OCR sidecar.");
            return new { error = ErrorInfo(error), sidecarCalls = sidecar.CallCount,
                newInjectorCalls = h.Injector.CallCount, denialObserved = true };
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    private static async Task<HookIdentityInfo> GrantAndStartAsync(Harness h)
    {
        HookConsentInfo consent = await h.Service.InspectAsync(HookSource(), Ct);
        Require(!consent.IsAllowed, "Fresh revoke scenario unexpectedly allowed.");
        await h.GrantAsync(consent.Identity);
        await h.Controller.StartAsync(HookSelection(consent.Identity), Ct);
        return consent.Identity;
    }

    private static async Task<object> ExpectNextStartDeniedAsync(Harness h)
    {
        int injectorBefore = h.Injector.CallCount;
        int coreStartBefore = h.Peer.Count("core.start");
        int authorizeBefore = h.Peer.Count("hook.authorize");
        Exception error = await CaptureExceptionAsync(() => h.Controller.StartAsync(HookSource(), Ct));
        Require(error.Message.Contains("capture-error:consent-denied", StringComparison.Ordinal),
            $"Next Start was not consent-denied: {error.Message}");
        int injectorDelta = h.Injector.CallCount - injectorBefore;
        int coreStartDelta = h.Peer.Count("core.start") - coreStartBefore;
        int authorizeDelta = h.Peer.Count("hook.authorize") - authorizeBefore;
        Require(injectorDelta == 0 && coreStartDelta == 0 && authorizeDelta == 0,
            "Denied next Start caused a new permit, core.start, or injection.");
        return new { error = ErrorInfo(error), injectorDelta, coreStartDelta, authorizeDelta,
            deniedBeforeInjection = true };
    }

    private static async Task<Guid> AuthorizeAsync(Harness h)
    {
        JsonNode result = (await h.Manager.AuthorizeAsync(new JsonObject
        {
            ["processId"] = ProcessId,
            ["hwnd"] = HookHwnd,
        }, Ct))!;
        return Guid.Parse(result["permit"]!.GetValue<string>());
    }

    private static JsonObject CoreHookSource(int processId, string hwnd, string? permit, bool includePermit = true)
    {
        var source = new JsonObject { ["kind"] = "hook", ["processId"] = processId, ["hwnd"] = hwnd };
        if (includePermit) source["permit"] = permit;
        return source;
    }

    private static SourceSelection HookSource() =>
        new(UseWindow: true, Monitor: 0, HwndHex: HookHwnd, UseHook: true, ProcessId: 0);

    private static SourceSelection HookSelection(HookIdentityInfo identity) =>
        new(UseWindow: true, Monitor: 0, HwndHex: identity.HwndHex, UseHook: true, ProcessId: identity.ProcessId);

    private static HookTarget Target() => new(ProcessId, TargetHwnd);

    private static bool IsCoreDenial(Exception error) => error is RpcMethodException rpc
        && (rpc.Code == RpcErrorCodes.InvalidParams
            || rpc.Message.Contains("capture-error:consent-denied", StringComparison.Ordinal));

    private static async Task<Exception> CaptureExceptionAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { return ex; }
        throw new InvalidDataException("Expected operation to fail, but it succeeded.");
    }

    private static object ErrorInfo(Exception error) => new
    {
        type = error.GetType().FullName,
        code = error switch
        {
            RpcMethodException rpc => rpc.Code,
            RpcException rpc => rpc.Code,
            _ => (int?)null,
        },
        message = error.Message,
    };

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static void WriteJson(string path, object value) =>
        File.WriteAllText(path, JsonSerializer.Serialize(value, JsonOptions));

    private sealed class AssertionEvidence
    {
        public string Name { get; init; } = "";
        public string Mode => "consent";
        public string Status { get; init; } = "unrun";
        public DateTimeOffset TimestampUtc { get; } = DateTimeOffset.UtcNow;
        public int UnexpectedInjectorCalls { get; init; }
        public JsonNode? Details { get; init; }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private Harness(string directory)
        {
            Directory.CreateDirectory(directory);
            DbPath = Path.Combine(directory, "isolated-consent.db");
            SettingsPath = Path.Combine(directory, "isolated-settings.json");
            HookPath = Path.Combine(directory, "fake-game", "d3d11_fixture.exe");
            Options = new DbContextOptionsBuilder<RetranDbContext>()
                .UseSqlite($"Data Source={DbPath};Pooling=False").Options;
            Db = new RetranDbContext(Options);
            Clock = new FakeClock(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
            Inspector = new FakeProcessInspector(HookPath);
            Injector = new FakeInjector();
            Manager = new HookSessionManager(Inspector, Injector, Clock);
            Peer = new FakeCorePeer(Manager, Injector);
            Allowlist = new HookAllowlist(Db);
            Controller = new PipelineController(Peer, new AppSettingsService(SettingsPath),
                new TranslationCache(Db), new OverlayState(), NullLogger<PipelineController>.Instance,
                previewMapName: $@"Local\ReTran.Preview.Test.ConsentSmoke.{Guid.NewGuid():N}",
                hookAllowlist: Allowlist);
            Service = new HookConsentService(Controller, Allowlist);
        }

        public string DbPath { get; }
        public string SettingsPath { get; }
        public string HookPath { get; }
        public DbContextOptions<RetranDbContext> Options { get; }
        public RetranDbContext Db { get; }
        public FakeClock Clock { get; }
        public FakeProcessInspector Inspector { get; }
        public FakeInjector Injector { get; }
        public HookSessionManager Manager { get; }
        public FakeCorePeer Peer { get; }
        public HookAllowlist Allowlist { get; }
        public PipelineController Controller { get; }
        public HookConsentService Service { get; }
        public List<string> CleanupErrors { get; } = [];
        public int GrantCount { get; private set; }
        private bool _disposed;

        public static async Task<Harness> CreateAsync(string directory)
        {
            var h = new Harness(directory);
            await h.Db.Database.MigrateAsync(Ct);
            return h;
        }

        public async Task GrantAsync(HookIdentityInfo identity)
        {
            GrantCount++;
            await Service.GrantAsync(identity, Ct);
        }

        public async Task<List<HookAllowlistEntry>> RowsAsync()
        {
            await using var db = new RetranDbContext(Options);
            return await db.HookAllowlist.AsNoTracking().OrderBy(row => row.Id).ToListAsync(Ct);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            if (Controller.IsRunning)
            {
                try { await Controller.StopAsync(Ct); }
                catch (Exception ex) { CleanupErrors.Add("controller.stop: " + ex.Message); }
            }
            try { Peer.DisposeBinding(); }
            catch (Exception ex) { CleanupErrors.Add("binding.dispose: " + ex.Message); }
            try { Manager.Dispose(); }
            catch (Exception ex) { CleanupErrors.Add("manager.dispose: " + ex.Message); }
            Db.Dispose();
        }
    }

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeProcessInspector(string executablePath) : IHookProcessInspector
    {
        public HookProcessIdentity Identity { get; set; } = new(
            ProcessId, TargetHwnd, executablePath, HashA, "d3d11_fixture.exe");
        public int CallCount { get; private set; }

        public Task<HookProcessInspection> InspectAsync(int processId, nint hwnd, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult(new HookProcessInspection(Identity, new FakeProcessLease()));
        }
    }

    private sealed class FakeProcessLease : IHookProcessLease
    {
        public Microsoft.Win32.SafeHandles.SafeProcessHandle Handle { get; } =
            new(4000, ownsHandle: false);
        public bool HasExited => false;
        public void Dispose() { }
    }

    private sealed class FakeInjector : IHookInjector
    {
        public List<InjectionRecord> Calls { get; } = [];
        public int CallCount => Calls.Count;
        public void Inject(HookPermitBinding binding) => Calls.Add(new InjectionRecord(
            binding.Permit.PermitId, binding.Permit.ProcessId, $"0x{binding.Permit.Hwnd:X16}",
            binding.Permit.PathKey, binding.Permit.Sha256));
    }

    private sealed record InjectionRecord(
        Guid PermitId, int ProcessId, string Hwnd, string PathKey, string Sha256);

    private sealed record PeerCall(string Method, JsonNode? Parameters, DateTimeOffset TimestampUtc);

    private sealed class FakeCorePeer(HookSessionManager manager, FakeInjector injector) : ICorePeer
    {
        private readonly object _gate = new();
        private readonly List<PeerCall> _calls = [];
        private HookPermitBinding? _activeBinding;

        public bool IsStarted { get; set; } = true;
        public bool PendingStatus { get; set; }
        public HashSet<string> FailMethods { get; } = new(StringComparer.Ordinal);
        public Func<string, CancellationToken, Task>? BeforeReply { get; set; }
        public TaskCompletionSource StatusEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string[] MethodNames { get { lock (_gate) return _calls.Select(call => call.Method).ToArray(); } }
        public JsonArray Evidence
        {
            get
            {
                PeerCall[] snapshot;
                lock (_gate) snapshot = _calls.ToArray();
                return JsonSerializer.SerializeToNode(snapshot, JsonOptions)!.AsArray();
            }
        }

        public event Action<string, JsonNode?>? NotificationReceived { add { } remove { } }
        public event Action<Exception>? HandlerError { add { } remove { } }
        public event Action<int>? Exited { add { } remove { } }

        public Task StartCoreAsync(CancellationToken ct)
        {
            IsStarted = true;
            return Task.CompletedTask;
        }

        public int Count(string method) { lock (_gate) return _calls.Count(call => call.Method == method); }

        public JsonObject? LastParameters(string method)
        {
            lock (_gate) return _calls.LastOrDefault(call => call.Method == method)?
                .Parameters?.DeepClone().AsObject();
        }

        public async Task<JsonNode?> CallAsync(string method, JsonNode? @params, CancellationToken ct)
        {
            lock (_gate) _calls.Add(new PeerCall(method, @params?.DeepClone(), DateTimeOffset.UtcNow));
            if (BeforeReply is not null) await BeforeReply(method, ct);
            if (FailMethods.Contains(method)) throw new RpcException(-32603, $"simulated {method} failure");
            switch (method)
            {
                case "hook.inspect": return await manager.InspectAsync(@params, ct);
                case "hook.authorize": return await manager.AuthorizeAsync(@params, ct);
                case "hook.revoke": return await manager.RevokeAsync(@params, ct);
                case "core.start": return await StartAsync(@params, ct);
                case "core.stop":
                    DisposeBinding();
                    return new JsonObject { ["running"] = false };
                case "llm.models.set": return new JsonObject { ["accepted"] = true };
                case "llm.server.start":
                    return new JsonObject { ["accepted"] = true, ["attempt"] = 1L, ["model"] = "fake-local-only-model" };
                case "llm.server.status" when PendingStatus:
                    StatusEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    throw new OperationCanceledException(ct);
                case "llm.server.status":
                    return new JsonObject { ["attempt"] = 1L, ["state"] = "ready", ["phase"] = "ready" };
                case "llm.server.stop": return new JsonObject { ["stopped"] = true };
                default: return new JsonObject { ["running"] = false };
            }
        }

        public void SetRequestHandler(Func<string, JsonNode?, Task<JsonNode?>> handler) { }
        public void DisposeBinding() => Interlocked.Exchange(ref _activeBinding, null)?.Dispose();

        private async Task<JsonNode?> StartAsync(JsonNode? parameters, CancellationToken ct)
        {
            JsonObject source = parameters!["source"]!.AsObject();
            if (source["kind"]!.GetValue<string>() == "hook")
            {
                int processId = source["processId"]!.GetValue<int>();
                nint hwnd = checked((nint)Convert.ToInt64(source["hwnd"]!.GetValue<string>().Substring(2), 16));
                Guid permit = Guid.Parse(source["permit"]!.GetValue<string>());
                HookPermitBinding binding = await manager.BindAsync(new HookTarget(processId, hwnd), permit, ct);
                DisposeBinding();
                _activeBinding = binding;
                injector.Inject(binding);
            }
            return new JsonObject { ["running"] = true };
        }
    }

    private sealed class ThrowingSidecar : ISidecarRpc
    {
        public int CallCount { get; private set; }
        public Task<JsonNode?> CallAsync(string method, JsonNode? parameters, CancellationToken ct)
        {
            CallCount++;
            throw new InvalidOperationException("Denied Core Start must not reach OCR sidecar.");
        }
    }
}
