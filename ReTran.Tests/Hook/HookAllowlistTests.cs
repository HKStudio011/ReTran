using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ReTran_App.Data;
using ReTran_App.Services;

namespace ReTran.Tests.Hook;

public sealed class HookAllowlistTests : IDisposable
{
    private const string HashA = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string HashB = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private readonly string _dbPath = Path.Combine(
        Path.GetTempPath(), $"retran-hook-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<RetranDbContext> _options;

    public HookAllowlistTests()
    {
        _options = new DbContextOptionsBuilder<RetranDbContext>()
            .UseSqlite($"Data Source={_dbPath};Pooling=False")
            .Options;
        using var db = new RetranDbContext(_options);
        db.Database.Migrate();
    }

    public void Dispose()
    {
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Grant_Check_List_And_Revoke_RoundTrip()
    {
        string path = ExePath("Game.exe");
        await using var db = new RetranDbContext(_options);
        var allowlist = new HookAllowlist(db);

        Assert.False(await allowlist.IsAllowedAsync(path, HashA, Ct));
        Assert.Empty(await allowlist.ListEnabledAsync(Ct));

        DateTime beforeGrant = DateTime.UtcNow;
        await allowlist.GrantAsync(path, HashA, "Game", Ct);
        DateTime afterGrant = DateTime.UtcNow;

        Assert.True(await allowlist.IsAllowedAsync(path, HashA, Ct));
        HookAllowlistEntry listed = Assert.Single(await allowlist.ListEnabledAsync(Ct));
        Assert.Equal(path, listed.ExecutablePath);
        Assert.Equal(HashA, listed.Sha256);
        Assert.Equal("Game", listed.DisplayName);
        Assert.True(listed.Enabled);
        Assert.InRange(listed.ConsentedAtUtc, beforeGrant, afterGrant);

        await allowlist.RevokeAsync(path, Ct);

        Assert.False(await allowlist.IsAllowedAsync(path, HashA, Ct));
        Assert.Empty(await allowlist.ListEnabledAsync(Ct));
        HookAllowlistEntry revoked = await db.HookAllowlist.SingleAsync(Ct);
        Assert.False(revoked.Enabled);
    }

    [Fact]
    public async Task Grant_PathCaseDifference_UpsertsSingleNormalizedRow()
    {
        string path = ExePath("Game.exe");
        string differentCase = string.Concat(path.Select(c =>
            char.IsAsciiLetter(c) && char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)));
        await using var db = new RetranDbContext(_options);
        var allowlist = new HookAllowlist(db);

        await allowlist.GrantAsync(path, HashA, "Old name", Ct);
        HookAllowlistEntry first = await db.HookAllowlist.AsNoTracking().SingleAsync(Ct);
        await Task.Delay(20, Ct);
        await allowlist.GrantAsync(differentCase, HashB, "New name", Ct);

        HookAllowlistEntry row = Assert.Single(await db.HookAllowlist.AsNoTracking().ToListAsync(Ct));
        Assert.Equal(first.Id, row.Id);
        Assert.Equal(Path.GetFullPath(path).ToUpperInvariant(), row.PathKey);
        Assert.Equal(Path.GetFullPath(differentCase), row.ExecutablePath);
        Assert.Equal(HashB, row.Sha256);
        Assert.Equal("New name", row.DisplayName);
        Assert.True(row.ConsentedAtUtc > first.ConsentedAtUtc);
        Assert.True(await allowlist.IsAllowedAsync(path, HashB, Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeff")]
    public async Task Grant_InvalidHash_IsRejectedWithoutCreatingConsent(string sha256)
    {
        await using var db = new RetranDbContext(_options);
        var allowlist = new HookAllowlist(db);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            allowlist.GrantAsync(ExePath("Game.exe"), sha256, "Game", Ct));

        Assert.Empty(await db.HookAllowlist.ToListAsync(Ct));
    }

    [Fact]
    public async Task IsAllowed_MalformedOrChangedHash_Denies()
    {
        string path = ExePath("Game.exe");
        await using var db = new RetranDbContext(_options);
        var allowlist = new HookAllowlist(db);
        await allowlist.GrantAsync(path, HashA, "Game", Ct);

        Assert.False(await allowlist.IsAllowedAsync(path, HashB, Ct));
        Assert.False(await allowlist.IsAllowedAsync(path, HashA.ToUpperInvariant(), Ct));
        Assert.False(await allowlist.IsAllowedAsync(path, "not-a-sha256", Ct));
        Assert.True(await allowlist.IsAllowedAsync(path, HashA, Ct));
    }

    [Fact]
    public async Task Migrate_FreshTemporarySqlite_CreatesAllowlistSchema()
    {
        string freshPath = Path.Combine(Path.GetTempPath(), $"retran-hook-migrate-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<RetranDbContext>()
            .UseSqlite($"Data Source={freshPath};Pooling=False")
            .Options;

        try
        {
            Assert.False(File.Exists(freshPath));
            await using var db = new RetranDbContext(options);
            await db.Database.MigrateAsync(Ct);
            var allowlist = new HookAllowlist(db);

            await allowlist.GrantAsync(ExePath("Game.exe"), HashA, "Game", Ct);

            Assert.True(await allowlist.IsAllowedAsync(ExePath("game.exe"), HashA, Ct));
        }
        finally
        {
            foreach (string suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(freshPath + suffix); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    [Fact]
    public async Task Revoke_PreservesTranslationsAndDisabledConsent()
    {
        string path = ExePath("Game.exe");
        await using var db = new RetranDbContext(_options);
        db.Translations.Add(new TranslationEntry
        {
            Context = "Game",
            Text = "Play",
            Src = "en",
            Dst = "vi",
            Translated = "Chơi",
            CreatedAtUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(Ct);
        var allowlist = new HookAllowlist(db);
        await allowlist.GrantAsync(path, HashA, "Game", Ct);

        await allowlist.RevokeAsync(path, Ct);

        TranslationEntry translation = await db.Translations.SingleAsync(Ct);
        Assert.Equal("Chơi", translation.Translated);
        HookAllowlistEntry row = await db.HookAllowlist.SingleAsync(Ct);
        Assert.False(row.Enabled);
        Assert.False(await allowlist.IsAllowedAsync(path, HashA, Ct));
    }

    [Fact]
    public async Task Grant_And_Revoke_ClearChangeTrackerAfterWrites()
    {
        string path = ExePath("Game.exe");
        await using var db = new RetranDbContext(_options);
        var allowlist = new HookAllowlist(db);

        await allowlist.GrantAsync(path, HashA, "Game", Ct);
        Assert.Empty(db.ChangeTracker.Entries());

        await allowlist.RevokeAsync(path, Ct);
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.False(await allowlist.IsAllowedAsync(path, HashA, Ct));
    }

    [Fact]
    public async Task ConcurrentOperations_AreSerializedOnSharedContext()
    {
        var blocker = new BlockingCommandInterceptor();
        var options = new DbContextOptionsBuilder<RetranDbContext>()
            .UseSqlite($"Data Source={_dbPath};Pooling=False")
            .AddInterceptors(blocker)
            .Options;
        await using var db = new RetranDbContext(options);
        var allowlist = new HookAllowlist(db);
        string path = ExePath("Game.exe");
        blocker.IsEnabled = true;

        Task grant = allowlist.GrantAsync(path, HashA, "Game", Ct);
        await blocker.FirstCommand.Task.WaitAsync(Ct);
        Task<bool> check = allowlist.IsAllowedAsync(path, HashA, Ct);
        blocker.Release();

        await grant;
        Assert.True(await check);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task CacheAndAllowlistOperations_AreSerializedOnSharedContext()
    {
        var blocker = new BlockingCommandInterceptor();
        var options = new DbContextOptionsBuilder<RetranDbContext>()
            .UseSqlite($"Data Source={_dbPath};Pooling=False")
            .AddInterceptors(blocker)
            .Options;
        await using var db = new RetranDbContext(options);
        var cache = new TranslationCache(db);
        var allowlist = new HookAllowlist(db);
        string path = ExePath("Game.exe");
        blocker.IsEnabled = true;

        Task<CacheLookupResult> lookup = cache.LookupAsync(
            "game.exe", "en", "vi", new[] { "Play" }, Ct);
        await blocker.FirstCommand.Task.WaitAsync(Ct);
        Task grant = allowlist.GrantAsync(path, HashA, "Game", Ct);
        blocker.Release();

        await lookup;
        await grant;
        Assert.True(await allowlist.IsAllowedAsync(path, HashA, Ct));
    }

    [Fact]
    public async Task Revoke_UnknownPath_IsNoOpAndLeavesOtherConsentEnabled()
    {
        string path = ExePath("Game.exe");
        await using var db = new RetranDbContext(_options);
        var allowlist = new HookAllowlist(db);
        await allowlist.GrantAsync(path, HashA, "Game", Ct);

        await allowlist.RevokeAsync(ExePath("Other.exe"), Ct);

        Assert.True(await allowlist.IsAllowedAsync(path, HashA, Ct));
        HookAllowlistEntry row = Assert.Single(await db.HookAllowlist.AsNoTracking().ToListAsync(Ct));
        Assert.True(row.Enabled);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    private sealed class BlockingCommandInterceptor : DbCommandInterceptor
    {
        private int _armed = 1;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsEnabled { get; set; }
        public TaskCompletionSource FirstCommand { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (IsEnabled && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                FirstCommand.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }

        public void Release() => _release.TrySetResult();
    }

    private static string ExePath(string fileName) =>
        Path.Combine(Path.GetTempPath(), "ReTran Games", fileName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
