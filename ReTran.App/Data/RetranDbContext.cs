using Microsoft.EntityFrameworkCore;

namespace ReTran_App.Data;

/// <summary>
/// SQLite-backed DbContext for App-owned translations and hook consent (%LOCALAPPDATA%\ReTran\retran.db).
/// DbContext dùng SQLite cho bản dịch và consent hook do App sở hữu (%LOCALAPPDATA%\ReTran\retran.db).
/// </summary>
/// <param name="options">Context options for the configured provider. Tùy chọn context với provider đã cấu hình.</param>
public sealed class RetranDbContext(DbContextOptions<RetranDbContext> options) : DbContext(options)
{
    /// <summary>
    /// Cached translation rows. Các dòng bản dịch đã cache.
    /// </summary>
    public DbSet<TranslationEntry> Translations => Set<TranslationEntry>();

    /// <summary>
    /// Durable per-executable hook consent rows. Các dòng consent hook bền vững theo executable.
    /// </summary>
    public DbSet<HookAllowlistEntry> HookAllowlist => Set<HookAllowlistEntry>();

    internal SemaphoreSlim OperationGate { get; } = new(1, 1);

    /// <summary>
    /// Configures the unique translation cache and normalized hook path keys.
    /// Cấu hình các key độc nhất cho cache dịch thuật và path hook đã chuẩn hóa.
    /// </summary>
    /// <param name="modelBuilder">Builder used to configure entity mappings. Builder dùng để cấu hình ánh xạ entity.</param>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TranslationEntry>(entity =>
        {
            entity.HasIndex(e => new { e.Context, e.Text, e.Src, e.Dst }).IsUnique();
        });
        modelBuilder.Entity<HookAllowlistEntry>(entity =>
        {
            entity.HasIndex(e => e.PathKey).IsUnique();
        });
    }
}
