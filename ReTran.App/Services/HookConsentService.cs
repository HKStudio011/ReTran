using ReTran_App.Core;

namespace ReTran_App.Services;

/// <summary>
/// App-facing per-game hook consent service backed by durable allowlist state and the existing pipeline hook seams.
/// Service consent hook theo game phía App, dựa trên allowlist bền vững và các seam hook hiện có của pipeline.
/// </summary>
/// <param name="pipeline">Concrete controller used only for inspection and matching permit/session cleanup. Controller cụ thể chỉ dùng để inspect và cleanup permit/session khớp.</param>
/// <param name="allowlist">App-owned durable consent store. Kho consent bền vững do App sở hữu.</param>
public sealed class HookConsentService(PipelineController pipeline, HookAllowlist allowlist) : IHookConsentService
{
    private readonly PipelineController _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
    private readonly HookAllowlist _allowlist = allowlist ?? throw new ArgumentNullException(nameof(allowlist));

    /// <inheritdoc/>
    public async Task<HookConsentInfo> InspectAsync(SourceSelection source, CancellationToken ct)
    {
        HookIdentityInfo identity = await _pipeline.InspectHookAsync(source, ct);
        bool isAllowed = await _allowlist.IsAllowedAsync(identity.ExecutablePath, identity.Sha256, ct);
        return new HookConsentInfo(identity, isAllowed);
    }

    /// <inheritdoc/>
    public Task GrantAsync(HookIdentityInfo identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return _allowlist.GrantAsync(
            identity.ExecutablePath, identity.Sha256, identity.DisplayName, ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<HookAllowlistInfo>> ListEnabledAsync(CancellationToken ct) =>
        (await _allowlist.ListEnabledAsync(ct))
            .Select(entry => new HookAllowlistInfo(
                entry.ExecutablePath, entry.Sha256, entry.DisplayName, entry.ConsentedAtUtc))
            .ToArray();

    /// <inheritdoc/>
    public async Task RevokeAsync(string executablePath, CancellationToken ct)
    {
        await _allowlist.RevokeAsync(executablePath, ct);
        await _pipeline.RevokeHookAsync(executablePath, ct);
    }
}
