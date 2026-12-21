using Microsoft.EntityFrameworkCore;
using ReTran_App.Data;

namespace ReTran_App.Services;

/// <summary>
/// App-owned durable hook consent store with explicit grant, exact hash checks, listing, and revocation.
/// Kho consent hook bền vững do App sở hữu, hỗ trợ grant tường minh, kiểm tra hash chính xác, liệt kê và revoke.
/// </summary>
/// <param name="db">Context used for all allowlist access. Context dùng cho mọi thao tác allowlist.</param>
public sealed class HookAllowlist(RetranDbContext db)
{
    private readonly RetranDbContext _db = db ?? throw new ArgumentNullException(nameof(db));
    private readonly SemaphoreSlim _gate = db.OperationGate;

    /// <summary>
    /// Explicitly grants or refreshes consent for one executable, upserting by normalized path.
    /// Grant hoặc làm mới consent tường minh cho một executable, upsert theo path đã chuẩn hóa.
    /// </summary>
    /// <param name="executablePath">Executable path to normalize and preserve for display. Path executable cần chuẩn hóa và giữ để hiển thị.</param>
    /// <param name="sha256">Exactly 64 lowercase hexadecimal SHA-256 characters. Chính xác 64 ký tự hex thường của SHA-256.</param>
    /// <param name="displayName">Non-empty process or display name. Tên process hoặc tên hiển thị không rỗng.</param>
    /// <param name="ct">Token used to cancel the write. Token dùng để hủy việc ghi.</param>
    /// <returns>A task that completes once consent is committed. Task hoàn tất khi consent đã được commit.</returns>
    /// <exception cref="ArgumentException">Thrown when the path, hash, or display name is invalid. Ném khi path, hash hoặc tên hiển thị không hợp lệ.</exception>
    public async Task GrantAsync(
        string executablePath, string sha256, string displayName, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            (string fullPath, string pathKey) = NormalizePath(executablePath);
            if (!IsValidHash(sha256))
                throw new ArgumentException("SHA-256 must contain exactly 64 lowercase hexadecimal characters.", nameof(sha256));
            ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

            HookAllowlistEntry? row = await _db.HookAllowlist
                .SingleOrDefaultAsync(e => e.PathKey == pathKey, ct);
            if (row is null)
            {
                row = new HookAllowlistEntry { PathKey = pathKey };
                _db.HookAllowlist.Add(row);
            }

            row.ExecutablePath = fullPath;
            row.Sha256 = sha256;
            row.DisplayName = displayName;
            row.ConsentedAtUtc = DateTime.UtcNow;
            row.Enabled = true;
            try { await _db.SaveChangesAsync(ct); }
            finally { _db.ChangeTracker.Clear(); }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Checks that an enabled consent row matches both the normalized path and exact lowercase hash.
    /// Kiểm tra dòng consent đang bật khớp cả path đã chuẩn hóa lẫn hash thường chính xác.
    /// </summary>
    /// <param name="executablePath">Executable path to normalize for the lookup. Path executable cần chuẩn hóa để tra cứu.</param>
    /// <param name="sha256">Candidate executable SHA-256. SHA-256 candidate của executable.</param>
    /// <param name="ct">Token used to cancel the query. Token dùng để hủy truy vấn.</param>
    /// <returns><see langword="true"/> only for an enabled exact match; otherwise <see langword="false"/>. <see langword="true"/> chỉ khi có dòng đang bật khớp chính xác; ngược lại <see langword="false"/>.</returns>
    public async Task<bool> IsAllowedAsync(string executablePath, string sha256, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ArgumentNullException.ThrowIfNull(executablePath);
            ArgumentNullException.ThrowIfNull(sha256);
            if (!IsValidHash(sha256)) return false;

            string pathKey = Path.GetFullPath(executablePath).ToUpperInvariant();
            return await _db.HookAllowlist.AsNoTracking().AnyAsync(
                e => e.Enabled && e.PathKey == pathKey && e.Sha256 == sha256, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Lists enabled durable consent rows without tracking them in the context.
    /// Liệt kê các dòng consent bền vững đang bật mà không tracking trong context.
    /// </summary>
    /// <param name="ct">Token used to cancel the query. Token dùng để hủy truy vấn.</param>
    /// <returns>Enabled consent rows. Các dòng consent đang bật.</returns>
    public async Task<IReadOnlyList<HookAllowlistEntry>> ListEnabledAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await _db.HookAllowlist.AsNoTracking().Where(e => e.Enabled).ToListAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Disables consent for a normalized executable path without deleting the row or other App data.
    /// Tắt consent theo path executable đã chuẩn hóa mà không xóa dòng hoặc dữ liệu App khác.
    /// </summary>
    /// <param name="executablePath">Executable path whose consent is revoked. Path executable cần revoke consent.</param>
    /// <param name="ct">Token used to cancel the write. Token dùng để hủy việc ghi.</param>
    /// <returns>A task that completes once revocation is committed; unknown paths are a no-op. Task hoàn tất khi revoke đã commit; path không tồn tại được bỏ qua.</returns>
    public async Task RevokeAsync(string executablePath, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            string pathKey = Path.GetFullPath(executablePath).ToUpperInvariant();
            HookAllowlistEntry? row = await _db.HookAllowlist
                .SingleOrDefaultAsync(e => e.PathKey == pathKey, ct);
            if (row is null || !row.Enabled)
            {
                _db.ChangeTracker.Clear();
                return;
            }

            row.Enabled = false;
            try { await _db.SaveChangesAsync(ct); }
            finally { _db.ChangeTracker.Clear(); }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static (string FullPath, string PathKey) NormalizePath(string executablePath)
    {
        ArgumentNullException.ThrowIfNull(executablePath);
        string fullPath = Path.GetFullPath(executablePath);
        return (fullPath, fullPath.ToUpperInvariant());
    }

    private static bool IsValidHash(string? sha256) =>
        sha256 is { Length: 64 } && sha256.All(c =>
            c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
