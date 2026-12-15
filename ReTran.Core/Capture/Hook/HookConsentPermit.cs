namespace ReTran.Core.Capture.Hook;

/// <summary>
/// Core-memory-only, single-use authorization for one prepared hook source.
/// Quyền cấp phép dùng một lần, chỉ nằm trong bộ nhớ Core, cho một hook source được chuẩn bị.
/// </summary>
public sealed class HookConsentPermit
{
    private IHookProcessLease? _processLease;

    internal HookConsentPermit(
        Guid permitId,
        HookProcessIdentity identity,
        string pathKey,
        DateTimeOffset issuedAtUtc,
        IHookProcessLease processLease)
    {
        PermitId = permitId;
        ProcessId = identity.ProcessId;
        Hwnd = identity.Hwnd;
        PathKey = pathKey;
        Sha256 = identity.Sha256;
        IssuedAtUtc = issuedAtUtc;
        ExpiresAtUtc = issuedAtUtc.AddSeconds(60);
        _processLease = processLease;
    }

    /// <summary>Nonzero cryptographically random permit identifier. ID permit ngẫu nhiên cryptographically khác không.</summary>
    public Guid PermitId { get; }

    /// <summary>Authorized process identifier. Process ID được cấp phép.</summary>
    public int ProcessId { get; }

    /// <summary>Authorized window handle. HWND được cấp phép.</summary>
    public nint Hwnd { get; }

    /// <summary>Uppercase normalized full path matching the App allowlist key. Full path chuẩn hóa viết hoa khớp key allowlist của App.</summary>
    public string PathKey { get; }

    /// <summary>Lowercase executable SHA-256. SHA-256 executable viết thường.</summary>
    public string Sha256 { get; }

    /// <summary>UTC issue time. Thời điểm cấp theo UTC.</summary>
    public DateTimeOffset IssuedAtUtc { get; }

    /// <summary>Pre-bind expiry, exactly 60 seconds after issue. Hạn trước bind, đúng 60 giây sau khi cấp.</summary>
    public DateTimeOffset ExpiresAtUtc { get; }

    /// <summary>Whether the permit has been atomically claimed by one binding. Permit đã được một binding claim nguyên tử hay chưa.</summary>
    public bool Bound { get; internal set; }

    /// <summary>Whether consent has been revoked, denying every future validation. Consent đã bị thu hồi, làm mọi validation sau đó bị từ chối.</summary>
    public bool Revoked { get; internal set; }

    internal IHookProcessLease? ProcessLease => _processLease;

    internal IHookProcessLease? TakeProcessLease()
    {
        IHookProcessLease? lease = _processLease;
        _processLease = null;
        return lease;
    }
}
