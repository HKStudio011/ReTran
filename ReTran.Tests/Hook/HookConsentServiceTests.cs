using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ReTran_App;
using ReTran_App.Core;
using ReTran_App.Data;
using ReTran_App.Services;

namespace ReTran.Tests.Hook;

public sealed class HookConsentServiceTests : IDisposable
{
    private const string HashA = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string HashB = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
    private const string HookHwnd = "0x0000000000010A3C";
    private const string HookPermit = "6e2f1c8d-86f4-4d5b-a0b3-28e0ebdbf8c3";
    private static readonly string HookPath = Path.Combine(
        Path.GetTempPath(), "ReTran Hook Consent", "d3d11_fixture.exe");

    private readonly string _dbPath = Path.Combine(
        Path.GetTempPath(), $"retran-hook-consent-{Guid.NewGuid():N}.db");
    private readonly string _settingsPath = Path.Combine(
        Path.GetTempPath(), $"retran-hook-consent-{Guid.NewGuid():N}.json");
    private readonly DbContextOptions<RetranDbContext> _options;
    private RetranDbContext? _db;

    public HookConsentServiceTests()
    {
        _options = new DbContextOptionsBuilder<RetranDbContext>()
            .UseSqlite($"Data Source={_dbPath};Pooling=False")
            .Options;
        using var db = new RetranDbContext(_options);
        db.Database.Migrate();
    }

    public void Dispose()
    {
        _db?.Dispose();
        foreach (string path in new[] { _dbPath, _settingsPath })
        {
            foreach (string suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(path + suffix); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    [Fact]
    public async Task Inspect_ReportsCurrentAllowedStateWithoutGranting()
    {
        var peer = new FakeCorePeer { IsStarted = true };
        HookConsentService service = CreateService(peer, out _, out HookAllowlist allowlist);

        HookConsentInfo before = await service.InspectAsync(HookSource(), Ct);

        Assert.False(before.IsAllowed);
        Assert.Equal(new HookIdentityInfo(1234, HookHwnd, HookPath, HashA, "d3d11_fixture.exe"),
            before.Identity);
        Assert.Empty(await _db!.HookAllowlist.AsNoTracking().ToListAsync(Ct));

        await allowlist.GrantAsync(HookPath, HashA, "d3d11_fixture.exe", Ct);
        HookConsentInfo after = await service.InspectAsync(HookSource(), Ct);

        Assert.True(after.IsAllowed);
        Assert.Equal(new[] { "hook.inspect", "hook.inspect" }, peer.Calls.Select(call => call.Method));
    }

    [Fact]
    public async Task Grant_ExplicitlyUpsertsAndListsOnlyDurableFields()
    {
        var peer = new FakeCorePeer { IsStarted = true };
        HookConsentService service = CreateService(peer, out _, out _);
        var identity = new HookIdentityInfo(1234, HookHwnd, HookPath, HashA, "Old name");

        await service.GrantAsync(identity, Ct);
        HookAllowlistEntry first = await _db!.HookAllowlist.AsNoTracking().SingleAsync(Ct);
        await Task.Delay(20, Ct);
        string differentCase = string.Concat(HookPath.Select(c =>
            char.IsAsciiLetter(c) && char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)));
        await service.GrantAsync(identity with
        {
            ExecutablePath = differentCase,
            DisplayName = "New name",
        }, Ct);

        HookAllowlistEntry row = Assert.Single(await _db.HookAllowlist.AsNoTracking().ToListAsync(Ct));
        Assert.Equal(first.Id, row.Id);
        Assert.Equal(Path.GetFullPath(differentCase), row.ExecutablePath);
        Assert.Equal("New name", row.DisplayName);
        Assert.True(row.ConsentedAtUtc > first.ConsentedAtUtc);
        HookAllowlistInfo listed = Assert.Single(await service.ListEnabledAsync(Ct));
        Assert.Equal(row.ExecutablePath, listed.ExecutablePath);
        Assert.Equal(HashA, listed.Sha256);
        Assert.Equal("New name", listed.DisplayName);
        Assert.Equal(row.ConsentedAtUtc, listed.ConsentedAtUtc);
        Assert.Empty(peer.Calls);
    }

    [Fact]
    public async Task ChangedHash_RequiresAnotherExplicitGrant()
    {
        var peer = new FakeCorePeer { IsStarted = true };
        HookConsentService service = CreateService(peer, out _, out _);
        HookConsentInfo original = await service.InspectAsync(HookSource(), Ct);
        await service.GrantAsync(original.Identity, Ct);
        peer.Hash = HashB;

        HookConsentInfo changed = await service.InspectAsync(HookSource(), Ct);

        Assert.False(changed.IsAllowed);
        Assert.Equal(HashB, changed.Identity.Sha256);
        Assert.Equal(HashA, Assert.Single(await service.ListEnabledAsync(Ct)).Sha256);

        await service.GrantAsync(changed.Identity, Ct);
        HookConsentInfo regranted = await service.InspectAsync(HookSource(), Ct);

        Assert.True(regranted.IsAllowed);
        Assert.Equal(HashB, Assert.Single(await service.ListEnabledAsync(Ct)).Sha256);
    }

    [Fact]
    public async Task Revoke_DisablesDurablyBeforeCoreRevokeThenStopsMatchingActive()
    {
        var peer = new FakeCorePeer { IsStarted = true };
        HookConsentService service = CreateService(peer, out PipelineController controller, out _);
        await GrantAndStartAsync(service, controller);
        peer.Calls.Clear();
        bool? deniedAtCoreRevoke = null;
        peer.AsyncReply = async (method, _, _) =>
        {
            if (method == "hook.revoke")
            {
                await using var db = new RetranDbContext(_options);
                deniedAtCoreRevoke = !await new HookAllowlist(db).IsAllowedAsync(HookPath, HashA, Ct);
                return new JsonObject { ["revoked"] = true };
            }
            return new JsonObject { ["running"] = false };
        };

        await service.RevokeAsync(HookPath, Ct);

        Assert.True(deniedAtCoreRevoke);
        Assert.Equal(new[] { "hook.revoke", "core.stop" }, peer.Calls.Select(call => call.Method));
        Assert.False(controller.IsRunning);
        Assert.False((await _db!.HookAllowlist.SingleAsync(Ct)).Enabled);
        Assert.Empty(await service.ListEnabledAsync(Ct));
    }

    [Fact]
    public async Task Revoke_CleanupFailureSurfacesAndKeepsEntryDenied()
    {
        var peer = new FakeCorePeer { IsStarted = true };
        HookConsentService service = CreateService(peer, out PipelineController controller, out _);
        await GrantAndStartAsync(service, controller);
        peer.Calls.Clear();
        peer.Reply = method => method == "hook.revoke"
            ? throw new RpcException(-32603, "Core unavailable")
            : null;

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RevokeAsync(HookPath, Ct));

        Assert.Contains("Core unavailable", error.Message, StringComparison.Ordinal);
        Assert.Equal(new[] { "hook.revoke", "core.stop" }, peer.Calls.Select(call => call.Method));
        Assert.False((await _db!.HookAllowlist.SingleAsync(Ct)).Enabled);
        Assert.Empty(await service.ListEnabledAsync(Ct));
        Assert.False(controller.IsRunning);
    }

    [Fact]
    public async Task Inspect_DatabaseErrorDoesNotFailOpen()
    {
        var failure = new FailingCommandInterceptor();
        var options = new DbContextOptionsBuilder<RetranDbContext>()
            .UseSqlite($"Data Source={_dbPath};Pooling=False")
            .AddInterceptors(failure)
            .Options;
        var peer = new FakeCorePeer { IsStarted = true };
        HookConsentService service = CreateService(peer, out _, out HookAllowlist allowlist, options);
        await allowlist.GrantAsync(HookPath, HashA, "d3d11_fixture.exe", Ct);
        peer.Calls.Clear();
        failure.IsEnabled = true;

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.InspectAsync(HookSource(), Ct));

        Assert.Contains("database unavailable", error.Message, StringComparison.Ordinal);
        Assert.Equal("hook.inspect", Assert.Single(peer.Calls).Method);
    }

    [Fact]
    public async Task Revoke_DatabaseErrorSurfacesBeforeAnyCoreCleanup()
    {
        var failure = new FailingCommandInterceptor();
        var options = new DbContextOptionsBuilder<RetranDbContext>()
            .UseSqlite($"Data Source={_dbPath};Pooling=False")
            .AddInterceptors(failure)
            .Options;
        var peer = new FakeCorePeer { IsStarted = true };
        HookConsentService service = CreateService(peer, out PipelineController controller, out _, options);
        await GrantAndStartAsync(service, controller);
        peer.Calls.Clear();
        failure.IsEnabled = true;

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RevokeAsync(HookPath, Ct));

        Assert.Contains("database unavailable", error.Message, StringComparison.Ordinal);
        Assert.Empty(peer.Calls);
        Assert.True(controller.IsRunning);
        failure.IsEnabled = false;
        Assert.True((await _db!.HookAllowlist.SingleAsync(Ct)).Enabled);
    }

    [Fact]
    public void MauiRegistration_ForwardsOneConsentServiceAndPipelineController()
    {
        using var db = new RetranDbContext(_options);
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton<HookAllowlist>();
        services.AddSingleton(new AppSettingsService(_settingsPath));
        services.AddSingleton(new TranslationCache(db));
        services.AddSingleton(new OverlayState());
        services.AddSingleton<ICorePeer>(new FakeCorePeer { IsStarted = true });
        services.AddSingleton<ILogger<PipelineController>>(NullLogger<PipelineController>.Instance);

        MauiProgram.AddPipelineServices(services);
        using ServiceProvider provider = services.BuildServiceProvider();

        HookConsentService concrete = provider.GetRequiredService<HookConsentService>();
        Assert.Same(concrete, provider.GetRequiredService<IHookConsentService>());
        PipelineController controller = provider.GetRequiredService<PipelineController>();
        Assert.Same(controller, provider.GetRequiredService<IPipelineControl>());
        Assert.Same(controller, provider.GetRequiredService<IPipelineUi>());
    }

    private HookConsentService CreateService(
        FakeCorePeer peer,
        out PipelineController controller,
        out HookAllowlist allowlist,
        DbContextOptions<RetranDbContext>? options = null)
    {
        _db = new RetranDbContext(options ?? _options);
        allowlist = new HookAllowlist(_db);
        controller = new PipelineController(
            peer,
            new AppSettingsService(_settingsPath),
            new TranslationCache(_db),
            new OverlayState(),
            NullLogger<PipelineController>.Instance,
            previewMapName: $@"Local\ReTran.Preview.Test.Consent.{Guid.NewGuid():N}",
            hookAllowlist: allowlist);
        return new HookConsentService(controller, allowlist);
    }

    private static async Task GrantAndStartAsync(
        HookConsentService service, PipelineController controller)
    {
        HookConsentInfo consent = await service.InspectAsync(HookSource(), Ct);
        await service.GrantAsync(consent.Identity, Ct);
        await controller.StartAsync(HookSource(), Ct);
    }

    private static SourceSelection HookSource() =>
        new(UseWindow: true, Monitor: 0, HwndHex: HookHwnd, UseHook: true);

    private static JsonObject Inspection(string hash) => new()
    {
        ["processId"] = 1234,
        ["hwnd"] = HookHwnd,
        ["path"] = HookPath,
        ["sha256"] = hash,
        ["displayName"] = "d3d11_fixture.exe",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FailingCommandInterceptor : DbCommandInterceptor
    {
        public bool IsEnabled { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (IsEnabled) throw new InvalidOperationException("database unavailable");
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class FakeCorePeer : ICorePeer
    {
        public bool IsStarted { get; set; }
        public string Hash { get; set; } = HashA;
        public List<(string Method, JsonNode? Params)> Calls { get; } = new();
        public Func<string, JsonNode?>? Reply { get; set; }
        public Func<string, JsonNode?, CancellationToken, Task<JsonNode?>>? AsyncReply { get; set; }
        public event Action<string, JsonNode?>? NotificationReceived;
        public event Action<Exception>? HandlerError;
        public event Action<int>? Exited;

        public Task StartCoreAsync(CancellationToken ct)
        {
            IsStarted = true;
            return Task.CompletedTask;
        }

        public Task<JsonNode?> CallAsync(string method, JsonNode? @params, CancellationToken ct)
        {
            Calls.Add((method, @params));
            if (AsyncReply is not null) return AsyncReply(method, @params, ct);
            ct.ThrowIfCancellationRequested();
            JsonNode? result = (Reply?.Invoke(method)) ?? method switch
            {
                "hook.inspect" => Inspection(Hash),
                "hook.authorize" => new JsonObject { ["permit"] = HookPermit },
                "core.start" => new JsonObject { ["running"] = true },
                _ => new JsonObject { ["running"] = false },
            };
            return Task.FromResult<JsonNode?>(result);
        }

        public void SetRequestHandler(Func<string, JsonNode?, Task<JsonNode?>> handler) { }
        public void RaiseNotification(string method, JsonNode? @params) => NotificationReceived?.Invoke(method, @params);
        public void RaiseHandlerError(Exception ex) => HandlerError?.Invoke(ex);
        public void RaiseExited(int exitCode) => Exited?.Invoke(exitCode);
    }
}
