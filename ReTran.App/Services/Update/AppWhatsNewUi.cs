namespace ReTran_App.Services.Update;

/// <summary>
/// Forwards the What's New UI contract to the existing update and settings singletons.
/// Forward contract What's New của UI tới các singleton update và settings hiện có.
/// </summary>
internal sealed class AppWhatsNewUi : IWhatsNewUi
{
    private readonly IAppUpdateService _updates;
    private readonly AppSettingsService _settings;

    /// <summary>
    /// Creates a facade over the supplied update and settings services.
    /// Tạo facade trên các service update và settings được cung cấp.
    /// </summary>
    /// <param name="updates">The existing application update service. Service update ứng dụng hiện có.</param>
    /// <param name="settings">The existing application settings service. Service settings ứng dụng hiện có.</param>
    public AppWhatsNewUi(IAppUpdateService updates, AppSettingsService settings)
    {
        _updates = updates;
        _settings = settings;
    }

    /// <inheritdoc/>
    public string CurrentVersion => _updates.CurrentVersion;

    /// <inheritdoc/>
    public string? LastSeenVersion => _settings.Load().LastSeenWhatsNewVersion;

    /// <inheritdoc/>
    public void MarkCurrentSeen() =>
        _settings.Update(current => current with { LastSeenWhatsNewVersion = _updates.CurrentVersion });
}
